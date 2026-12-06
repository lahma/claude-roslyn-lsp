using System.Buffers;
using System.Text.Json;

using ClaudeRoslynLsp.Edits;
using ClaudeRoslynLsp.Protocol;

namespace ClaudeRoslynLsp.Adapter.Sharing;

/// <summary>
/// What counts as a change to the code Roslyn answers about, and the notification a shared host tells its
/// attached clients one with: <c>claude-roslyn-lsp/workspaceChanged</c> (D133).
/// </summary>
/// <remarks>
/// <para>
/// <b>Why an attached client needs telling.</b> An MCP engine keeps what it cannot afford to compute twice —
/// a test run that ended while nobody waited (D132), a workspace diagnostic pass (D126), the Razor documents
/// it pulled — for as long as its change count has not moved. Its count moves for the edits it makes and
/// for the batches its own watcher sends; an attached engine has neither the host's watcher (Roslyn
/// registers it with the host, D88) nor the host's LSP client, so an edit that reached Roslyn through the
/// host was invisible to it, and what it kept was delivered as current.
/// </para>
/// <para>
/// A client moves its own count once per announcement; the host's count rides along for a log line and a
/// test, not for comparison, because a client that attaches to another host would meet the same numbers
/// again. Written and read by hand, as <see cref="BackendChange"/> is: one number, this product's own
/// vocabulary on its own pipe.
/// </para>
/// </remarks>
internal static class WorkspaceChange
{
    /// <summary>The method name. It is in the host's fan-out list (D89), with <see cref="BackendChange.Method"/>.</summary>
    internal const string Method = "claude-roslyn-lsp/workspaceChanged";

    /// <summary>
    /// Whether one document notification that has reached Roslyn changed what it answers from, or the file
    /// a build reads (D133).
    /// </summary>
    /// <remarks>
    /// <para>
    /// <c>didChange</c> always: it is new text. <c>didSave</c> always: Roslyn's text is unchanged, but the
    /// file on disk now holds it, and a test run builds from the disk (C87) — while the watcher skips a
    /// document a client holds open (D56), so the save is the only word of it.
    /// </para>
    /// <para>
    /// <c>didOpen</c> only when the text differs from the file on disk, because that text is an unsaved
    /// edit Roslyn now answers from; opening a file as it is changes nothing Roslyn answers, and Claude Code
    /// opens every file it reads — counting those would throw away a solution pass for every file looked at.
    /// <c>didClose</c> by the same rule from the other side: Roslyn goes back to the disk, which changes
    /// something only if the text it held was not the disk's. Line endings are compared away, as D112
    /// compares them, because LSP addresses a line and a character and a client holding the same lines with
    /// other terminators moves nothing; an unreadable notification or file counts, because a check that
    /// cannot judge must not be what keeps a stale answer.
    /// </para>
    /// </remarks>
    /// <param name="method">The notification's method.</param>
    /// <param name="uri">The document's URI, or null when it could not be read.</param>
    /// <param name="text">For a <c>didOpen</c> the text it opens with; for a <c>didClose</c> the text Roslyn held until then.</param>
    internal static bool Counts(string method, string? uri, string? text) => method switch
    {
        "textDocument/didChange" or "textDocument/didSave" => true,
        "textDocument/didOpen" or "textDocument/didClose" => uri is null || text is null || DiffersFromDisk(uri, text),
        _ => false,
    };

    /// <summary>Renders the notification for one value of the host's count.</summary>
    /// <param name="changes">How many changes the host has seen.</param>
    internal static byte[] Build(int changes)
    {
        var buffer = new ArrayBufferWriter<byte>(32);

        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteNumber("changes"u8, changes);
            writer.WriteEndObject();
        }

        return JsonRpcErrors.Notification(Method, buffer.WrittenSpan);
    }

    /// <summary>Reads the host's count back, treating anything unreadable as absent.</summary>
    /// <param name="body">The whole message.</param>
    internal static int? TryParse(ReadOnlySpan<byte> body)
    {
        try
        {
            using var document = JsonDocument.Parse(body.ToArray());

            return document.RootElement.TryGetProperty("params", out var parameters)
                   && parameters.ValueKind == JsonValueKind.Object
                   && parameters.TryGetProperty("changes", out var changes)
                   && changes.ValueKind == JsonValueKind.Number
                   && changes.TryGetInt32(out var value)
                ? value
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Whether a document's text differs from its file's, line endings aside.</summary>
    /// <param name="uri">The document's URI.</param>
    /// <param name="text">The text to compare.</param>
    private static bool DiffersFromDisk(string uri, string text)
    {
        if (!Uri.TryCreate(uri, UriKind.Absolute, out var parsed) || !parsed.IsFile)
        {
            return true;
        }

        string disk;

        try
        {
            (disk, _) = TextFileCodec.Read(parsed.LocalPath);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                                              or ArgumentException or NotSupportedException)
        {
            return true;
        }

        return !string.Equals(
            TextFileCodec.NormalizeNewLines(disk, "\n"),
            TextFileCodec.NormalizeNewLines(text, "\n"),
            StringComparison.Ordinal);
    }
}
