using System.Diagnostics;
using System.Globalization;

using ClaudeRoslynLsp.Adapter;
using ClaudeRoslynLsp.Edits;
using ClaudeRoslynLsp.Mcp.Engine;

namespace ClaudeRoslynLsp.Mcp.Tools;

/// <summary>
/// Puts an applied edit into Roslyn's workspace before the tool that wrote it answers (D128).
/// </summary>
/// <remarks>
/// <para>
/// <b>Why the watcher event is not enough (C80).</b> Roslyn handles
/// <c>workspace/didChangeWatchedFiles</c> outside its request queue, and its project system batches
/// file changes for 200 ms before it gives a closed document a loader over the new file
/// (<c>ProjectSystemProject</c>'s <c>_fileChangesToProcess</c> in dotnet/roslyn). Until then every
/// request is answered from the text before the edit: for 0.2-0.4 s on the fixture and 0.4-1.5 s on
/// Quartz.NET. A file-scoped <c>getDiagnostics</c> opens its file with the new text (D67) and compiles
/// it against the old declarations, so the error it reports names a real symbol — the one the edit
/// just renamed.
/// </para>
/// <para>
/// <b>Open, then close at once (C81).</b> <c>textDocument/didOpen</c> and <c>textDocument/didClose</c>
/// are mutating notifications, handled in order in Roslyn's queue ahead of any request sent after
/// them. The open pushes the text into the host workspace, and the close gives the document a loader
/// over the file on disk — the file this process has just written — rather than reverting it to what
/// the workspace held before (<c>LanguageServerWorkspace.TryOnDocumentOpenedAsync</c> and
/// <c>TryOnDocumentClosedAsync</c>). So the very next request sees the edit, with no settle window and
/// nothing left open: a workspace pull still reports the file (C15), the idle recycle has nothing held
/// to wait for (D100), and the held-text guard has no text to compare (D112). A document somebody
/// already has open is left alone — its text is that client's (D91, D112).
/// </para>
/// <para>
/// <b>A created or deleted file is waited for, bounded (C82).</b> A new <c>.cs</c> file joins its
/// project only when the project is evaluated again (C33), which an open cannot hurry: a document no
/// project has would only be put in misc-files mode (C28). Until then a type moved into it is missing
/// from the workspace — the file it left has already been handed over — and every user of the type
/// reports it so, where 1.2.0 happened not to (C82). The tool therefore asks Roslyn about
/// each created and each deleted file until it has, or no longer has, the document —
/// <c>textDocument/documentSymbol</c> is refused with "Document is null" for a closed file no project
/// holds — inside <see cref="RoslynToolContext.ProjectCatchUpBudget"/>, and a file still lagging
/// after it is named in the answer rather than waited for longer.
/// </para>
/// </remarks>
internal static class EditHandOver
{
    /// <summary>How often a created or deleted file is asked about while its project is evaluated again.</summary>
    internal static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(100);

    /// <summary>The files Roslyn holds as documents and the tools write: C#, and the C# in Razor files (C79).</summary>
    private static readonly string[] DocumentExtensions = [".cs", ".razor", ".cshtml"];

    /// <summary>
    /// Opens each document the edit rewrote with the text now on disk, and closes it again at once.
    /// </summary>
    /// <remarks>
    /// The text is read back from the file rather than taken from the plan, because the close hands
    /// Roslyn a loader over the file: what was opened and what the close loads are then the same text
    /// even if something else wrote the file in between. Never cancelled half way: an open without its
    /// close would leave a document Roslyn thinks a client owns.
    /// </remarks>
    /// <param name="engine">The Roslyn session.</param>
    /// <param name="files">The files the plan changed, after they were written.</param>
    internal static async Task HandOverAsync(IRoslynEngine engine, IReadOnlyList<PlannedFile> files)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(files);

        foreach (var file in files)
        {
            if (!IsRewrittenDocument(file))
            {
                continue;
            }

            var uri = WorkspacePathGuard.ToUri(file.Path);

            if (engine.IsDocumentOpen(uri))
            {
                continue;
            }

            string text;

            try
            {
                (text, _) = TextFileCodec.Read(file.Path);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Gone or locked since the write: the watcher event already sent is all there is to say.
                continue;
            }

            await engine.OpenDocumentAsync(uri, text, CancellationToken.None).ConfigureAwait(false);
            await engine.CloseDocumentAsync(uri, CancellationToken.None).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Waits, inside a budget, for Roslyn's projects to hold every created file and no deleted one.
    /// </summary>
    /// <remarks>
    /// Only the files C33's project nudge is sent for are waited on — a <c>.cs</c> file with a project
    /// file above it — because those are the ones a project evaluation adds or removes; anything else
    /// would only spend the budget. A failure other than Roslyn's refusal ends the wait without a
    /// verdict: a backend that has gone loads the files from disk when it comes back (D57).
    /// </remarks>
    /// <param name="engine">The Roslyn session.</param>
    /// <param name="files">The files the plan changed, after they were written.</param>
    /// <param name="root">The workspace root, where the search for a project file stops.</param>
    /// <param name="budget">How long to wait in all.</param>
    /// <param name="cancellationToken">The client's cancellation, which ends the wait and nothing else.</param>
    /// <returns>The workspace-relative paths Roslyn had not caught up with when the budget ran out.</returns>
    internal static async Task<IReadOnlyList<string>> AwaitProjectsAsync(
        IRoslynEngine engine,
        IReadOnlyList<PlannedFile> files,
        string root,
        TimeSpan budget,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(root);

        var pending = ExpectedMembership(files, root);

        if (pending.Count == 0)
        {
            return [];
        }

        var started = Stopwatch.GetTimestamp();

        try
        {
            while (true)
            {
                for (var index = pending.Count - 1; index >= 0; index--)
                {
                    var (uri, _, present) = pending[index];

                    if (await IsInWorkspaceAsync(engine, uri, cancellationToken).ConfigureAwait(false) == present)
                    {
                        pending.RemoveAt(index);
                    }
                }

                if (pending.Count == 0 || Stopwatch.GetElapsedTime(started) >= budget)
                {
                    break;
                }

                await Task.Delay(PollInterval, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The files are written and Roslyn was told; a caller who stopped waiting gets the answer.
            return [];
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return [];
        }

        return [.. pending.Select(entry => entry.RelativePath)];
    }

    /// <summary>The sentence an applied result carries for files Roslyn had not caught up with.</summary>
    /// <param name="lagging">The workspace-relative paths, as <see cref="AwaitProjectsAsync"/> returned them.</param>
    /// <param name="budget">How long was waited.</param>
    internal static string LaggingNote(IReadOnlyList<string> lagging, TimeSpan budget)
    {
        ArgumentNullException.ThrowIfNull(lagging);

        var named = lagging.Count == 1
            ? lagging[0]
            : string.Create(CultureInfo.InvariantCulture, $"{lagging[0]} and {lagging.Count - 1} more file(s)");

        return string.Create(
            CultureInfo.InvariantCulture,
            $"Roslyn had not finished adding or removing {named} in its project after {budget.TotalSeconds:0} s; until it has, answers about the types in them may lag.");
    }

    /// <summary>Whether a file was rewritten in place, as a document Roslyn already has under that URI.</summary>
    /// <param name="file">A changed file.</param>
    private static bool IsRewrittenDocument(PlannedFile file) =>
        file is { Created: false, Deleted: false, MovedToPath: null, MovedFromRelativePath: null, NewText: not null }
        && file.ContentChanged
        && IsDocument(file.Path);

    /// <summary>Whether a path names a file Roslyn holds as a document.</summary>
    /// <param name="path">The path.</param>
    private static bool IsDocument(string path) =>
        DocumentExtensions.Any(extension => path.EndsWith(extension, StringComparison.OrdinalIgnoreCase));

    /// <summary>The created files a project has to gain and the deleted ones it has to lose.</summary>
    /// <param name="files">The files the plan changed.</param>
    /// <param name="root">The workspace root.</param>
    private static List<(string Uri, string RelativePath, bool Present)> ExpectedMembership(
        IReadOnlyList<PlannedFile> files,
        string root)
    {
        var expected = new List<(string Uri, string RelativePath, bool Present)>();

        void Expect(string path, string relativePath, bool present, FileChangeType type)
        {
            if (FileWatchBridge.NeedsProjectNudge(path, (int) type)
                && FileWatchBridge.NearestProjectFile(path, root) is not null)
            {
                expected.Add((WorkspacePathGuard.ToUri(path), relativePath, present));
            }
        }

        foreach (var file in files)
        {
            if (file.MovedToPath is { } moved)
            {
                Expect(file.Path, file.RelativePath, present: false, FileChangeType.Deleted);
                Expect(moved, file.MovedToRelativePath ?? file.RelativePath, present: true, FileChangeType.Created);
            }
            else if (file.Deleted)
            {
                Expect(file.Path, file.RelativePath, present: false, FileChangeType.Deleted);
            }
            else if (file.Created)
            {
                Expect(file.Path, file.RelativePath, present: true, FileChangeType.Created);
            }
        }

        return expected;
    }

    /// <summary>Whether Roslyn's workspace holds a closed document, or null when it would not say.</summary>
    /// <remarks>
    /// Any answer to <c>textDocument/documentSymbol</c> means it does; a refusal means no project
    /// holds the file — "Document is null when it was required" on the pin (C82) — except a
    /// "content modified" or "cancelled", which is the workspace moving under the question and is
    /// asked again on the next round.
    /// </remarks>
    /// <param name="engine">The Roslyn session.</param>
    /// <param name="uri">The document.</param>
    /// <param name="cancellationToken">The client's cancellation.</param>
    private static async Task<bool?> IsInWorkspaceAsync(IRoslynEngine engine, string uri, CancellationToken cancellationToken)
    {
        try
        {
            await engine.DocumentSymbolAsync(uri, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (RoslynRequestException exception)
        {
            return exception.IsRetryable ? null : false;
        }
    }
}