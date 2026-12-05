using ClaudeRoslynLsp.Adapter;
using ClaudeRoslynLsp.Mcp.Engine;

using ModelContextProtocol;

namespace ClaudeRoslynLsp.Mcp.Tools;

/// <summary>What the Razor half of a project- or solution-scoped diagnostic query found (D126).</summary>
/// <param name="Diagnostics">Every diagnostic, at its position in the Razor file.</param>
/// <param name="Checked">How many Razor files were pulled.</param>
/// <param name="Total">How many there are in the scope.</param>
internal sealed record RazorPull(
    IReadOnlyList<(string Path, RawDiagnostic Diagnostic)> Diagnostics,
    int Checked,
    int Total)
{
    /// <summary>A scope with no Razor files in it.</summary>
    internal static RazorPull None { get; } = new([], 0, 0);
}

/// <summary>
/// The <c>.razor</c> and <c>.cshtml</c> files of a project or a solution, each pulled as a document.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why a document pull each (C78).</b> The workspace pull deliberately skips Razor documents —
/// <c>WorkspaceDiagnosticSourceHelpers.ShouldSkipDocument</c> in dotnet/roslyn: "Razor will directly ask
/// us for document diagnostics for any razor file they are interested in" — so a component's C# errors
/// reach it only through the generated <c>*_razor.g.cs</c> document, under <c>obj/</c> or a
/// source-generated URI, which C15's filter drops; a solution with a broken component was reported
/// clean. A <c>textDocument/diagnostic</c> for the Razor file itself is answered by Roslyn's Razor
/// cohosting at Razor positions, the way <c>scope: "file"</c> has always answered it, so that is what
/// this does: open with the bytes on disk unless already open, pull, close (D67). Mapping the generated
/// positions back is Razor's business, and doing it here would be a second, divergent copy of it.
/// </para>
/// <para>
/// <b>Only projects that build Razor.</b> A project file that names <c>Microsoft.NET.Sdk.Web</c>,
/// <c>Microsoft.NET.Sdk.Razor</c> or <c>Microsoft.NET.Sdk.BlazorWebAssembly</c> — a text scan, as D78's
/// framework list is. A <c>.cshtml</c> in any other project is content, and opening it would put it in
/// misc-files mode with diagnostics about nothing (C28).
/// </para>
/// <para>
/// <b>Bounded, and carried over.</b> Four at a time — each open and close is a solution change Roslyn
/// answers with a refresh (C78) — inside the same budget as the workspace pass the call is waiting on,
/// and a cut is counted so the note can say how many were not checked. What a file answered is kept in
/// <see cref="RazorResults"/> while the file and the engine's <see cref="IRoslynEngine.ChangeCount"/>
/// stay as they were, so the next call pulls the files the last one did not reach: OrchardCore's 1,617
/// Razor files did not fit in one call's 40 s, and without this every call started again from the
/// first.
/// </para>
/// </remarks>
internal static class RazorDocuments
{
    /// <summary>How many Razor files are pulled at once.</summary>
    internal const int Concurrency = 4;

    /// <summary>The most Razor files one call lists, so a monorepo's views cannot make a call unbounded.</summary>
    internal const int MaxFiles = 2000;

    private static readonly string[] Extensions = [".razor", ".cshtml"];

    private static readonly string[] RazorSdks =
        ["Microsoft.NET.Sdk.Web", "Microsoft.NET.Sdk.Razor", "Microsoft.NET.Sdk.BlazorWebAssembly"];

    private static readonly string[] SkippedDirectories = ["bin", "obj", "node_modules", ".git", ".vs"];

    /// <summary>The Razor files of the projects in scope, each listed once, in a stable order.</summary>
    /// <param name="context">The tool context.</param>
    /// <param name="projects">The solution's projects (D78).</param>
    /// <param name="only">The one project a project-scoped query asks about, or null for all of them.</param>
    internal static IReadOnlyList<string> Find(
        RoslynToolContext context,
        IReadOnlyList<WorkspaceProject> projects,
        WorkspaceProject? only)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(projects);

        var files = new List<string>();
        var seen = new HashSet<string>(context.Guard.PathComparer);

        foreach (var project in only is null ? projects : [only])
        {
            if (!BuildsRazor(project.Path) || Path.GetDirectoryName(Path.GetFullPath(project.Path)) is not { } directory)
            {
                continue;
            }

            foreach (var file in Enumerate(directory, isProjectRoot: true))
            {
                if (context.Guard.IsInsideRoot(file) && seen.Add(file))
                {
                    files.Add(file);

                    if (files.Count >= MaxFiles)
                    {
                        return files;
                    }
                }
            }
        }

        files.Sort(StringComparer.Ordinal);
        return files;
    }

    /// <summary>Pulls each file as a document, four at a time, until the files or the budget run out.</summary>
    /// <param name="context">The tool context.</param>
    /// <param name="files">The files, from <see cref="Find"/>.</param>
    /// <param name="budget">Ends the pulls not yet finished; what they would have said is counted as unchecked.</param>
    /// <param name="cancellationToken">The client's cancellation, which fails the call as it always has.</param>
    internal static async Task<RazorPull> PullAsync(
        RoslynToolContext context,
        IReadOnlyList<string> files,
        CancellationToken budget,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(files);

        if (files.Count == 0)
        {
            return RazorPull.None;
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(budget, cancellationToken);
        using var throttle = new SemaphoreSlim(Concurrency);

        var found = new IReadOnlyList<(string Path, RawDiagnostic Diagnostic)>?[files.Count];
        var changes = context.Engine.ChangeCount;
        var pulled = 0;
        var pending = new List<(string File, int Index)>(files.Count);

        for (var index = 0; index < files.Count; index++)
        {
            // A file a client has open is answered from its text, which no stamp on disk describes.
            if (!context.Engine.IsDocumentOpen(Edits.WorkspacePathGuard.ToUri(files[index]))
                && context.RazorResults.TryGet(files[index], changes, out var kept))
            {
                found[index] = kept;
                pulled++;
            }
            else
            {
                pending.Add((files[index], index));
            }
        }

        async Task PullOneAsync(string file, int index)
        {
            try
            {
                await throttle.WaitAsync(linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // The budget ran out before its turn: counted as not checked.
                return;
            }

            try
            {
                // Stamped before the pull, so an edit made while it runs leaves a stamp that no longer
                // matches and the next call pulls the file again.
                var stamp = RazorResults.StampOf(file);
                found[index] = await DiagnosticQuery.ForFileAsync(context, file, linked.Token).ConfigureAwait(false);
                context.RazorResults.Put(file, changes, stamp, found[index]!);
                Interlocked.Increment(ref pulled);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // The budget ran out under it: counted as not checked.
            }
            catch (Exception exception) when (exception is IOException or RoslynRequestException or McpException)
            {
                // One file that cannot be pulled — deleted since it was listed, refused by Roslyn — is
                // one file not checked, not a failed call.
            }
            finally
            {
                throttle.Release();
            }
        }

        await Task.WhenAll(pending.Select(entry => PullOneAsync(entry.File, entry.Index))).ConfigureAwait(false);

        cancellationToken.ThrowIfCancellationRequested();

        return new RazorPull(
            [.. found.SelectMany(static list => list ?? [])],
            pulled,
            files.Count);
    }

    /// <summary>Whether a project file names one of the SDKs that compile Razor.</summary>
    /// <param name="projectPath">The project file.</param>
    internal static bool BuildsRazor(string projectPath)
    {
        try
        {
            var text = File.ReadAllText(projectPath);
            return RazorSdks.Any(sdk => text.Contains(sdk, StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                                              or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>
    /// The Razor files under a project's directory, not descending into build output or into a nested
    /// directory that is a project of its own.
    /// </summary>
    private static IEnumerable<string> Enumerate(string directory, bool isProjectRoot)
    {
        string[] entries;
        string[] children;

        try
        {
            if (!isProjectRoot && Directory.EnumerateFiles(directory, "*.csproj").Any())
            {
                yield break;
            }

            entries = Directory.GetFiles(directory);
            children = Directory.GetDirectories(directory);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            yield break;
        }

        foreach (var file in entries)
        {
            if (Extensions.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase))
            {
                yield return Path.GetFullPath(file);
            }
        }

        foreach (var child in children)
        {
            if (SkippedDirectories.Contains(Path.GetFileName(child), StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            foreach (var file in Enumerate(child, isProjectRoot: false))
            {
                yield return file;
            }
        }
    }
}

/// <summary>
/// What each Razor file answered in an earlier call, kept while neither the file nor the engine's
/// <see cref="IRoslynEngine.ChangeCount"/> has moved (D126).
/// </summary>
/// <remarks>
/// A component's diagnostics depend on C# elsewhere in the solution, so any change this engine told
/// Roslyn about — a tool's edit, a watched file, a relaunched backend — drops every entry, and a file
/// whose own size or write time moved is pulled again. That makes the cache a way for successive calls
/// to cover a large set between changes, never a way to answer about code that has changed since.
/// </remarks>
internal sealed class RazorResults
{
    private readonly Lock _lock = new();
    private readonly Dictionary<string, (FileStamp Stamp, IReadOnlyList<(string Path, RawDiagnostic Diagnostic)> Diagnostics)> _entries =
        new(StringComparer.Ordinal);

    private int _changes = int.MinValue;

    /// <summary>A file's size and last write time, or nothing for a file that cannot be read.</summary>
    internal readonly record struct FileStamp(long Length, DateTime WrittenUtc);

    /// <summary>The stamp a file has now.</summary>
    /// <param name="path">The file.</param>
    internal static FileStamp? StampOf(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? new FileStamp(info.Length, info.LastWriteTimeUtc) : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>What a file answered, when it and the engine are as they were then.</summary>
    /// <param name="path">The file.</param>
    /// <param name="changes">The engine's change count now.</param>
    /// <param name="diagnostics">What it answered.</param>
    internal bool TryGet(string path, int changes, out IReadOnlyList<(string Path, RawDiagnostic Diagnostic)> diagnostics)
    {
        lock (_lock)
        {
            if (changes != _changes)
            {
                _entries.Clear();
                _changes = changes;
            }

            if (_entries.TryGetValue(path, out var entry) && entry.Stamp == StampOf(path))
            {
                diagnostics = entry.Diagnostics;
                return true;
            }
        }

        diagnostics = [];
        return false;
    }

    /// <summary>Keeps what a file answered, unless the engine has moved on since the pull began.</summary>
    /// <param name="path">The file.</param>
    /// <param name="changes">The engine's change count when the pull began.</param>
    /// <param name="stamp">The file's stamp when the pull began.</param>
    /// <param name="diagnostics">What it answered.</param>
    internal void Put(string path, int changes, FileStamp? stamp, IReadOnlyList<(string Path, RawDiagnostic Diagnostic)> diagnostics)
    {
        if (stamp is not { } known)
        {
            return;
        }

        lock (_lock)
        {
            if (changes == _changes)
            {
                _entries[path] = (known, diagnostics);
            }
        }
    }
}
