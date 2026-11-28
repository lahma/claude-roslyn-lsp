using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

using Microsoft.Extensions.Logging;

namespace ClaudeRoslynLsp.Adapter;

/// <summary>
/// Turns the <c>roslyn-source-generated:</c> locations in a navigation answer into files a client can
/// read, and maps a request about one of those files back to the document Roslyn knows (D120, C69).
/// </summary>
/// <remarks>
/// <para>
/// <b>Materialise, as Roslyn does for metadata (C25); do not drop.</b> Roslyn names a generated
/// document <c>roslyn-source-generated://&lt;project id&gt;/&lt;hint name&gt;?documentId=…</c> and serves
/// its text through LSP 3.18's <c>workspace/textDocumentContent</c>; a client that knows neither — and
/// none of the agents this product serves does — is handed a location it cannot open. Dropping those
/// locations would be right for a partial class whose other half is a real file and wrong whenever the
/// generated location is the whole answer: implementation of a <c>[GeneratedRegex]</c> method, a
/// <c>[LibraryImport]</c> stub, a <c>JsonSerializerContext</c>'s <c>Default</c>. "Nothing found" is
/// worse than a location. So each generated document an answer names is fetched once, written under
/// the adapter's home, and the answer is rewritten to that file's <c>file:</c> URI. Positions stay as
/// they are, because the text is the same text, byte for byte.
/// </para>
/// <para>
/// <b>Only <c>uri</c> members, and never inside <c>data</c>.</b> A call-hierarchy item carries the
/// generated URI twice, once as its <c>uri</c> and once inside the opaque <c>data</c> the next request
/// has to give back verbatim (C24, C69). The walk rewrites the first and copies <c>data</c> untouched,
/// which keeps this class out of the business of modelling Roslyn's result shapes: Location,
/// SymbolInformation and CallHierarchyItem are all just objects with a <c>uri</c> in them.
/// </para>
/// <para>
/// <b>The way back.</b> A position request on one of the files reaches Roslyn as the generated
/// document, which the pinned server resolves without its ever having been opened (C69), so
/// navigation <em>from</em> generated code stays semantic rather than falling into misc-files mode
/// (C28). The mapping is by resolved path, because a client turns a URI into a path and back and the
/// spelling it sends is not necessarily the one it was given. It is forgotten when the backend is
/// replaced: project and document ids are minted per load, so the old URIs name nothing in the new
/// process (D98).
/// </para>
/// <para>
/// <b>Failure costs one location, never the answer.</b> A fetch that fails, times out or answers no
/// text drops that location when the answer has others and keeps it unchanged when it is all there is.
/// </para>
/// </remarks>
internal sealed partial class GeneratedDocuments
{
    /// <summary>The scheme Roslyn names a generated document with (C69).</summary>
    internal const string Scheme = "roslyn-source-generated";

    /// <summary>The LSP 3.18 request that serves a generated document's text (C69).</summary>
    internal const string ContentMethod = "workspace/textDocumentContent";

    /// <summary>How long one document's text may take before its location is given up on.</summary>
    /// <remarks>
    /// The client is waiting on the whole answer, and the pinned server serves the text out of a
    /// compilation it has already run for the request that named it — milliseconds, not seconds. Ten
    /// seconds is a backend that is not going to answer.
    /// </remarks>
    internal static readonly TimeSpan FetchTimeout = TimeSpan.FromSeconds(10);

    /// <summary>How long a document's directory has gone unwritten before a sweep removes it.</summary>
    /// <remarks>
    /// Every Roslyn mints new document ids (C69), so a directory nobody has pointed at for a week
    /// belongs to a process that has gone. A week rather than a day because a live session can run
    /// for days, and an answer that points at a file again writes it again anyway.
    /// </remarks>
    internal static readonly TimeSpan SweepAge = TimeSpan.FromDays(7);

    /// <summary>The methods whose answers carry locations.</summary>
    internal static readonly IReadOnlySet<string> Methods = new HashSet<string>(StringComparer.Ordinal)
    {
        "textDocument/definition",
        "textDocument/typeDefinition",
        "textDocument/implementation",
        "textDocument/references",
        "workspace/symbol",
        "textDocument/prepareCallHierarchy",
        "callHierarchy/incomingCalls",
        "callHierarchy/outgoingCalls",
    };

    /// <summary>How old a leftover temporary file has to be before the sweep removes it.</summary>
    private static readonly TimeSpan TemporaryAge = TimeSpan.FromMinutes(10);

    /// <summary>The text as written: UTF-8 with no mark, which a client would read as text (C67).</summary>
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);

    /// <summary>The characters no file name may hold on any platform this product ships for.</summary>
    private static readonly SearchValues<char> UnsafeNameCharacters = SearchValues.Create("/\\:*?\"<>|");

    private readonly Lock _lock = new();
    private readonly Dictionary<string, string> _documents;
    private readonly string _root;
    private readonly string _rootWithSeparator;
    private readonly StringComparison _comparison;
    private readonly byte[]? _marker;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly Action<string, byte[]> _write;

    private int _swept;

    /// <summary>Creates the component over a directory nobody else writes into.</summary>
    /// <param name="root">Where the files go: <c>&lt;home&gt;/generated</c> (D27).</param>
    /// <param name="time">The clock the fetch budget runs on.</param>
    /// <param name="logger">The stderr log.</param>
    /// <param name="write">
    /// How a document's bytes reach the disk; null writes them atomically and read-only. A parameter so
    /// that a test can make the writer fail the way a bug would, which no real file system does on
    /// demand — the session must still answer its client when that happens.
    /// </param>
    internal GeneratedDocuments(string root, TimeProvider time, ILogger logger, Action<string, byte[]>? write = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(logger);

        _root = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        _rootWithSeparator = _root + Path.DirectorySeparatorChar;
        _time = time;
        _logger = logger;
        _write = write ?? WriteFile;

        // The file systems' own rule: NTFS and APFS fold case, ext4 does not.
        _comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        _documents = new Dictionary<string, string>(
            _comparison == StringComparison.Ordinal ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);

        // A request about one of these files names the directory, and its last segment survives both
        // percent-encoding and JSON escaping unchanged when it is plain ASCII — so every other request
        // is passed over by one vectorised search instead of a parse.
        var name = Path.GetFileName(_root);
        _marker = name.Length > 0 && name.All(static c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')
            ? Encoding.ASCII.GetBytes(name)
            : null;
    }

    /// <summary>
    /// Asks Roslyn a question on the adapter's behalf — <see cref="IAdapterChannel.AskAsync"/>'s shape.
    /// </summary>
    /// <param name="method">The method.</param>
    /// <param name="rawParams">The encoded <c>params</c>.</param>
    /// <param name="cancellationToken">Abandons the request, which also cancels it at Roslyn.</param>
    internal delegate Task<JsonElement> AskRoslyn(string method, ReadOnlyMemory<byte> rawParams, CancellationToken cancellationToken);

    /// <summary>Whether a method's answer can name a generated document.</summary>
    /// <param name="method">The method the answer belongs to.</param>
    internal static bool Applies(string? method) => method is not null && Methods.Contains(method);

    /// <summary>
    /// Whether a message names a generated document at all — the test that keeps every other answer
    /// on its original bytes (D47) without a parse.
    /// </summary>
    /// <param name="body">The raw message.</param>
    internal static bool Mentions(ReadOnlySpan<byte> body) => body.IndexOf("roslyn-source-generated:"u8) >= 0;

    /// <summary>
    /// Materialises every generated document a result names and rewrites the result to point at the
    /// files, returning null when there was nothing to change.
    /// </summary>
    /// <remarks>
    /// Never throws: a failure costs a location (see the class remarks), and an exception here would
    /// cost the client its answer.
    /// </remarks>
    /// <param name="result">The answer's <c>result</c> member.</param>
    /// <param name="ask">How Roslyn is asked for a document's text.</param>
    /// <returns>The rewritten result, or null to send the original.</returns>
    internal async Task<byte[]?> MaterializeAsync(JsonElement result, AskRoslyn ask)
    {
        ArgumentNullException.ThrowIfNull(ask);

        var named = new HashSet<string>(StringComparer.Ordinal);
        CollectGenerated(result, named);

        if (named.Count == 0)
        {
            return null;
        }

        // Once per document per answer: references into one generated file name it once per hit.
        var uris = named.ToArray();
        var files = await Task.WhenAll(uris.Select(uri => MaterializeOneAsync(uri, ask))).ConfigureAwait(false);

        var resolved = new Dictionary<string, string?>(StringComparer.Ordinal);

        for (var index = 0; index < uris.Length; index++)
        {
            resolved[uris[index]] = files[index];
        }

        return Rewrite(result, resolved);
    }

    /// <summary>
    /// Rewrites a client request whose <c>uri</c> names a file this process materialised back to the
    /// generated document, returning null when it names none.
    /// </summary>
    /// <param name="body">The client's request.</param>
    internal byte[]? MapRequest(ReadOnlyMemory<byte> body)
    {
        lock (_lock)
        {
            if (_documents.Count == 0)
            {
                return null;
            }
        }

        if (_marker is not null && body.Span.IndexOf(_marker) < 0)
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            var mapped = false;

            var rewritten = Write(document.RootElement, uri =>
            {
                if (LocalPathOf(uri) is not { } path)
                {
                    return null;
                }

                lock (_lock)
                {
                    if (_documents.TryGetValue(path, out var generated))
                    {
                        mapped = true;
                        return generated;
                    }
                }

                return null;
            });

            return mapped ? rewritten : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Whether a document notification is about a file under this directory, which Roslyn must never
    /// be told about (D120).
    /// </summary>
    /// <remarks>
    /// By where the file is rather than by whether this process wrote it: a file a previous process
    /// materialised is Roslyn's text just the same. Reads only as far as <c>textDocument.uri</c>, which
    /// comes before a <c>didOpen</c>'s text, so a large document costs nothing here.
    /// </remarks>
    /// <param name="body">The raw notification.</param>
    internal bool IsGeneratedDocumentNotification(ReadOnlySpan<byte> body) =>
        (_marker is null || body.IndexOf(_marker) >= 0)
        && DocumentUriOf(body) is { } uri
        && LocalPathOf(uri) is { } path
        && path.StartsWith(_rootWithSeparator, _comparison);

    /// <summary>
    /// Forgets every mapping, because the backend that minted the ids in them is gone (D98, C69).
    /// </summary>
    internal void Forget()
    {
        lock (_lock)
        {
            _documents.Clear();
        }
    }

    /// <summary>Fetches one document's text and writes it, returning its <c>file:</c> URI or null.</summary>
    private async Task<string?> MaterializeOneAsync(string uri, AskRoslyn ask)
    {
        string? text;

        try
        {
            using var budget = new CancellationTokenSource(FetchTimeout, _time);

            var answer = await ask(ContentMethod, ContentParams(uri), budget.Token).ConfigureAwait(false);

            text = answer.ValueKind == JsonValueKind.Object
                   && answer.TryGetProperty("text"u8, out var value)
                   && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // A refusal, a timeout, a backend that went away mid-request: each of them is the same
            // outcome for the client — this location is not readable — and none of them may fail it.
            Log.FetchFailed(_logger, uri, exception.Message);
            return null;
        }

        if (text is null)
        {
            Log.NoText(_logger, uri);
            return null;
        }

        if (PathFor(uri) is not { } path)
        {
            Log.Unparseable(_logger, uri);
            return null;
        }

        try
        {
            _write(path, Utf8.GetBytes(text));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            Log.WriteFailed(_logger, path, exception.Message);
            return null;
        }

        lock (_lock)
        {
            _documents[path] = uri;
        }

        Log.Materialized(_logger, uri, path);
        return new Uri(path).AbsoluteUri;
    }

    /// <summary>
    /// Copies a result with every generated location rewritten, dropping an unreadable one when the
    /// answer has others to give.
    /// </summary>
    private byte[]? Rewrite(JsonElement result, Dictionary<string, string?> files)
    {
        string? Replacement(string uri) => files.TryGetValue(uri, out var file) ? file : null;

        if (result.ValueKind != JsonValueKind.Array)
        {
            // A single Location: rewritten when its text arrived, kept as it was when it did not —
            // it is the whole answer.
            return HasFailure(result, files) ? null : Write(result, Replacement);
        }

        var kept = new List<JsonElement>();
        var failed = 0;

        foreach (var entry in result.EnumerateArray())
        {
            if (HasFailure(entry, files))
            {
                failed++;
            }
            else
            {
                kept.Add(entry);
            }
        }

        // Every generated location failed and nothing else is left: the unreadable answer, unchanged,
        // beats "nothing found".
        if (kept.Count == 0)
        {
            return null;
        }

        var buffer = new ArrayBufferWriter<byte>(256 * kept.Count);

        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartArray();

            foreach (var entry in kept)
            {
                WriteValue(writer, entry, Replacement);
            }

            writer.WriteEndArray();
        }

        if (failed > 0)
        {
            Log.Dropped(_logger, failed);
        }

        return buffer.WrittenSpan.ToArray();
    }

    /// <summary>Whether an entry names a generated document whose text could not be had.</summary>
    private static bool HasFailure(JsonElement entry, Dictionary<string, string?> files)
    {
        var named = new HashSet<string>(StringComparer.Ordinal);
        CollectGenerated(entry, named);

        return named.Any(uri => files.TryGetValue(uri, out var file) && file is null);
    }

    /// <summary>Every generated URI a value names in a <c>uri</c> member, outside <c>data</c>.</summary>
    private static void CollectGenerated(JsonElement value, HashSet<string> into)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in value.EnumerateObject())
                {
                    if (property.NameEquals("data"u8))
                    {
                        continue;
                    }

                    if (property.NameEquals("uri"u8)
                        && property.Value.ValueKind == JsonValueKind.String
                        && property.Value.GetString() is { } uri
                        && uri.StartsWith(Scheme + ":", StringComparison.Ordinal))
                    {
                        into.Add(uri);
                        continue;
                    }

                    CollectGenerated(property.Value, into);
                }

                break;

            case JsonValueKind.Array:
                foreach (var item in value.EnumerateArray())
                {
                    CollectGenerated(item, into);
                }

                break;

            default:
                break;
        }
    }

    /// <summary>Copies a value, replacing the <c>uri</c> members a function maps, outside <c>data</c>.</summary>
    private static byte[] Write(JsonElement value, Func<string, string?> replace)
    {
        var buffer = new ArrayBufferWriter<byte>(1024);

        using (var writer = new Utf8JsonWriter(buffer))
        {
            WriteValue(writer, value, replace);
        }

        return buffer.WrittenSpan.ToArray();
    }

    private static void WriteValue(Utf8JsonWriter writer, JsonElement value, Func<string, string?> replace)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();

                foreach (var property in value.EnumerateObject())
                {
                    if (property.NameEquals("uri"u8)
                        && property.Value.ValueKind == JsonValueKind.String
                        && replace(property.Value.GetString()!) is { } replacement)
                    {
                        writer.WriteString(property.Name, replacement);
                    }
                    else if (property.NameEquals("data"u8))
                    {
                        // Opaque, and round-tripped by the next request exactly as Roslyn wrote it.
                        property.WriteTo(writer);
                    }
                    else
                    {
                        writer.WritePropertyName(property.Name);
                        WriteValue(writer, property.Value, replace);
                    }
                }

                writer.WriteEndObject();
                break;

            case JsonValueKind.Array:
                writer.WriteStartArray();

                foreach (var item in value.EnumerateArray())
                {
                    WriteValue(writer, item, replace);
                }

                writer.WriteEndArray();
                break;

            default:
                value.WriteTo(writer);
                break;
        }
    }

    /// <summary>The <c>params</c> of <c>workspace/textDocumentContent</c>: <c>{ uri }</c>.</summary>
    private static byte[] ContentParams(string uri)
    {
        var buffer = new ArrayBufferWriter<byte>(uri.Length + 16);

        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("uri"u8, uri);
            writer.WriteEndObject();
        }

        return buffer.WrittenSpan.ToArray();
    }

    /// <summary>
    /// Where a generated document is written: <c>&lt;root&gt;/&lt;document id&gt;/&lt;hint name&gt;</c>.
    /// </summary>
    /// <remarks>
    /// The document id rather than the project id the URI's host carries, because it is the identity
    /// Roslyn itself uses — one per project, generator and hint name — while two generators in one
    /// project may emit the same hint name. A URI with no readable id gets a hash of the whole URI
    /// instead, which is just as stable and just as unique.
    /// </remarks>
    private string? PathFor(string uri)
    {
        var prefix = Scheme + "://";

        if (!uri.StartsWith(prefix, StringComparison.Ordinal))
        {
            return null;
        }

        var queryStart = uri.IndexOf('?', StringComparison.Ordinal);
        var location = queryStart < 0 ? uri[prefix.Length..] : uri[prefix.Length..queryStart];
        string? documentId = null;
        string? hintName = null;

        if (queryStart >= 0)
        {
            foreach (var pair in uri[(queryStart + 1)..].Split('&'))
            {
                var equals = pair.IndexOf('=', StringComparison.Ordinal);

                if (equals <= 0)
                {
                    continue;
                }

                var value = Uri.UnescapeDataString(pair[(equals + 1)..]);

                switch (pair[..equals])
                {
                    case "documentId":
                        documentId = Guid.TryParse(value, out var id) ? id.ToString("D") : null;
                        break;

                    case "hintName":
                        hintName = value;
                        break;

                    default:
                        break;
                }
            }
        }

        if (hintName is null)
        {
            var slash = location.IndexOf('/', StringComparison.Ordinal);
            hintName = slash < 0 ? null : Uri.UnescapeDataString(location[(slash + 1)..]);
        }

        var directory = documentId ?? Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(uri)))[..16];

        return Path.Combine(_root, directory, SafeFileName(hintName));
    }

    /// <summary>
    /// A hint name as a file name that stays in its directory: separators and the characters a file
    /// system refuses become <c>_</c>, and a name with no C# or Visual Basic extension gets <c>.cs</c>.
    /// </summary>
    private static string SafeFileName(string? hintName)
    {
        var name = string.Create(hintName?.Length ?? 0, hintName, static (span, source) =>
        {
            for (var index = 0; index < span.Length; index++)
            {
                var c = source![index];
                span[index] = char.IsControl(c) || UnsafeNameCharacters.Contains(c) ? '_' : c;
            }
        });

        // Windows drops trailing dots and spaces, so "a." and "a" are one file there.
        name = name.TrimEnd('.', ' ');

        if (name.Length == 0 || name.All(static c => c == '.'))
        {
            return "generated.cs";
        }

        if (name.Length > 120)
        {
            var extension = Path.GetExtension(name);
            name = name[..(120 - extension.Length)] + extension;
        }

        return name.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".vb", StringComparison.OrdinalIgnoreCase)
            ? name
            : name + ".cs";
    }

    /// <summary>
    /// Writes a document whole, through a temporary file renamed over the real one, and leaves it
    /// read-only; does nothing but mark it current when the bytes are already there.
    /// </summary>
    /// <remarks>
    /// Atomic because a client may be reading the previous version while a newer answer refreshes it,
    /// and a half-written file would be a source file whose positions point at nothing. Read-only
    /// because it is Roslyn's text: an agent that edits it would be editing a copy nobody reads back,
    /// and a refusal from its editor says so better than silence. The rename is retried twice, as
    /// <c>SessionRegistry</c>'s is (D102), for a reader on Windows holding the file without delete
    /// sharing.
    /// </remarks>
    private void WriteFile(string path, byte[] bytes)
    {
        var directory = Path.GetDirectoryName(path)!;

        Directory.CreateDirectory(directory);
        SweepOnce(directory);

        if (HasBytes(path, bytes))
        {
            // Pointed at again: the sweep measures age from the last answer that named it.
            TrySetLastWriteTime(directory);
            return;
        }

        var temporary = Path.Combine(directory, "." + Guid.NewGuid().ToString("N") + ".tmp");

        try
        {
            File.WriteAllBytes(temporary, bytes);
            MakeReadOnly(temporary);

            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    // Windows refuses to replace a read-only file, so the mark comes off the old one
                    // first; the new one already carries its own.
                    MakeWritable(path);
                    File.Move(temporary, path, overwrite: true);
                    return;
                }
                catch (Exception exception) when (attempt < 3 && exception is IOException or UnauthorizedAccessException)
                {
                    Thread.Sleep(25);
                }
            }
        }
        finally
        {
            if (File.Exists(temporary))
            {
                MakeWritable(temporary);
                TryDelete(temporary);
            }
        }
    }

    /// <summary>
    /// Removes the document directories nobody has pointed at for <see cref="SweepAge"/>, once per
    /// process, at its first write.
    /// </summary>
    /// <remarks>
    /// At the first write rather than at startup, so a session that never meets generated code never
    /// touches the directory at all. Best effort throughout: another process may be sweeping the same
    /// directory, and a sweep that fails must not cost the answer it is running inside.
    /// </remarks>
    private void SweepOnce(string current)
    {
        if (Interlocked.Exchange(ref _swept, 1) != 0)
        {
            return;
        }

        var now = _time.GetUtcNow().UtcDateTime;

        try
        {
            foreach (var directory in Directory.EnumerateDirectories(_root))
            {
                if (string.Equals(directory, current, _comparison))
                {
                    continue;
                }

                if (now - Directory.GetLastWriteTimeUtc(directory) > SweepAge)
                {
                    DeleteTree(directory);
                    continue;
                }

                foreach (var file in Directory.EnumerateFiles(directory, ".*.tmp"))
                {
                    if (now - File.GetLastWriteTimeUtc(file) > TemporaryAge)
                    {
                        MakeWritable(file);
                        TryDelete(file);
                    }
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Log.SweepFailed(_logger, _root, exception.Message);
        }
    }

    private void DeleteTree(string directory)
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
            {
                MakeWritable(file);
            }

            Directory.Delete(directory, recursive: true);
            Log.Swept(_logger, directory);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Log.SweepFailed(_logger, directory, exception.Message);
        }
    }

    private static bool HasBytes(string path, byte[] bytes)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists && info.Length == bytes.Length && File.ReadAllBytes(path).AsSpan().SequenceEqual(bytes);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static void MakeReadOnly(string path)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                File.SetAttributes(path, File.GetAttributes(path) | FileAttributes.ReadOnly);
            }
            else
            {
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Where the platform does not allow it the file is merely writable, which is what it was.
        }
    }

    /// <summary>
    /// Takes the read-only mark off a file on Windows, where it blocks a replace and a delete; a Unix
    /// rename or unlink asks the directory, not the file, so there is nothing to do there.
    /// </summary>
    private static void MakeWritable(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            if (File.Exists(path) && File.GetAttributes(path) is var attributes && attributes.HasFlag(FileAttributes.ReadOnly))
            {
                File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    private void TrySetLastWriteTime(string directory)
    {
        try
        {
            Directory.SetLastWriteTimeUtc(directory, _time.GetUtcNow().UtcDateTime);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>The full local path a <c>file:</c> URI names, or null for anything else.</summary>
    private static string? LocalPathOf(string uri)
    {
        if (!Uri.TryCreate(uri, UriKind.Absolute, out var parsed) || !parsed.IsFile)
        {
            return null;
        }

        try
        {
            return Path.GetFullPath(parsed.LocalPath);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    /// <summary>
    /// Reads <c>params.textDocument.uri</c> and stops there, so the document's text is never scanned.
    /// </summary>
    private static string? DocumentUriOf(ReadOnlySpan<byte> body)
    {
        try
        {
            var reader = new Utf8JsonReader(body);

            return reader.Read()
                   && reader.TokenType == JsonTokenType.StartObject
                   && SeekProperty(ref reader, "params"u8)
                   && reader.TokenType == JsonTokenType.StartObject
                   && SeekProperty(ref reader, "textDocument"u8)
                   && reader.TokenType == JsonTokenType.StartObject
                   && SeekProperty(ref reader, "uri"u8)
                   && reader.TokenType == JsonTokenType.String
                ? reader.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Moves the reader, positioned on an object's start, to the value of one of its properties,
    /// skipping the values of the others.
    /// </summary>
    private static bool SeekProperty(ref Utf8JsonReader reader, ReadOnlySpan<byte> name)
    {
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            var match = reader.ValueTextEquals(name);

            if (!reader.Read())
            {
                return false;
            }

            if (match)
            {
                return true;
            }

            reader.Skip();
        }

        return false;
    }

    /// <summary>Source-generated log methods (CA1873).</summary>
    private static partial class Log
    {
        [LoggerMessage(
            EventId = 1900,
            Level = LogLevel.Debug,
            Message = "Wrote the generated document {Uri} to {Path}.")]
        internal static partial void Materialized(ILogger logger, string uri, string path);

        [LoggerMessage(
            EventId = 1901,
            Level = LogLevel.Debug,
            Message = "Roslyn did not serve the text of {Uri} ({Reason}); its location is dropped where the answer has others.")]
        internal static partial void FetchFailed(ILogger logger, string uri, string reason);

        [LoggerMessage(
            EventId = 1902,
            Level = LogLevel.Debug,
            Message = "Roslyn answered workspace/textDocumentContent for {Uri} with no text.")]
        internal static partial void NoText(ILogger logger, string uri);

        [LoggerMessage(
            EventId = 1903,
            Level = LogLevel.Debug,
            Message = "The generated document URI {Uri} could not be read; its location is left as it was.")]
        internal static partial void Unparseable(ILogger logger, string uri);

        [LoggerMessage(
            EventId = 1904,
            Level = LogLevel.Debug,
            Message = "The generated document could not be written to {Path}: {Reason}")]
        internal static partial void WriteFailed(ILogger logger, string path, string reason);

        [LoggerMessage(
            EventId = 1905,
            Level = LogLevel.Debug,
            Message = "Dropped {Count} generated location(s) whose text could not be had; the answer kept the others.")]
        internal static partial void Dropped(ILogger logger, int count);

        [LoggerMessage(
            EventId = 1906,
            Level = LogLevel.Debug,
            Message = "Swept the unused generated documents in {Directory}.")]
        internal static partial void Swept(ILogger logger, string directory);

        [LoggerMessage(
            EventId = 1907,
            Level = LogLevel.Debug,
            Message = "Sweeping {Directory} failed: {Reason}")]
        internal static partial void SweepFailed(ILogger logger, string directory, string reason);
    }
}
