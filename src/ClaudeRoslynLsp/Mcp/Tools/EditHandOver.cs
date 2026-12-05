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
/// reports it so, where 1.2.0 happened not to (C82). The evaluation adds the file one target framework
/// at a time, so "a project has it" is not yet "every consumer sees it" (C83). The tool therefore asks
/// Roslyn which projects hold each created and each deleted file
/// (<c>textDocument/_vs_getProjectContexts</c>) until a created one has every context an existing
/// document of its project has and a deleted one has none, inside
/// <see cref="RoslynToolContext.ProjectCatchUpBudget"/>, and a file still lagging after it is named in
/// the answer rather than waited for longer.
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
    /// Waits, inside a budget, for Roslyn's projects to hold every created file in each of their target
    /// frameworks and no deleted file in any.
    /// </summary>
    /// <remarks>
    /// Only the files C33's project nudge is sent for are waited on — a <c>.cs</c> file with a project
    /// file above it — because those are the ones a project evaluation adds or removes; anything else
    /// would only spend the budget. A failure other than Roslyn's refusal ends the wait without a
    /// verdict: a backend that has gone loads the files from disk when it comes back (D57).
    /// </remarks>
    /// <param name="engine">The Roslyn session.</param>
    /// <param name="files">The files the plan changed, after they were written.</param>
    /// <param name="guard">The workspace root, where the search for a project file stops, and how paths compare.</param>
    /// <param name="budget">How long to wait in all.</param>
    /// <param name="cancellationToken">The client's cancellation, which ends the wait and nothing else.</param>
    /// <returns>The workspace-relative paths Roslyn had not caught up with when the budget ran out.</returns>
    internal static async Task<IReadOnlyList<string>> AwaitProjectsAsync(
        IRoslynEngine engine,
        IReadOnlyList<PlannedFile> files,
        WorkspacePathGuard guard,
        TimeSpan budget,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(guard);

        var pending = ExpectedMembership(files, guard.Root);

        if (pending.Count == 0)
        {
            return [];
        }

        var membership = new ProjectMembership(engine, files, guard);
        var started = Stopwatch.GetTimestamp();

        try
        {
            while (true)
            {
                for (var index = pending.Count - 1; index >= 0; index--)
                {
                    if (await membership.IsSettledAsync(pending[index], cancellationToken).ConfigureAwait(false))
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
    private static List<Expectation> ExpectedMembership(IReadOnlyList<PlannedFile> files, string root)
    {
        var expected = new List<Expectation>();

        void Expect(string path, string relativePath, bool present, FileChangeType type)
        {
            if (FileWatchBridge.NeedsProjectNudge(path, (int) type)
                && FileWatchBridge.NearestProjectFile(path, root) is { } project)
            {
                expected.Add(new Expectation(path, WorkspacePathGuard.ToUri(path), relativePath, present, project));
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
    /// The fallback for a Roslyn that refuses <c>textDocument/_vs_getProjectContexts</c>. Any answer to
    /// <c>textDocument/documentSymbol</c> means some project holds the file, and a refusal — "Document is
    /// null when it was required" on the pin (C82) — means none does. "Some" is not "every framework's"
    /// (C83), so this is right for a project with one target framework and early for one with more.
    /// "Content modified" or "cancelled" is the workspace moving under the question, asked again on the
    /// next round.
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

    /// <summary>A file the edit created or deleted, and the project file whose evaluation adds or removes it.</summary>
    /// <param name="Path">The absolute path.</param>
    /// <param name="Uri">Its <c>file:</c> URI.</param>
    /// <param name="RelativePath">The workspace-relative path the note names.</param>
    /// <param name="Present">True for a file the project has to gain, false for one it has to lose.</param>
    /// <param name="ProjectFile">The nearest project file above it, as C33's nudge chose it.</param>
    private sealed record Expectation(string Path, string Uri, string RelativePath, bool Present, string ProjectFile);

    /// <summary>
    /// What "every framework's project holds it" means for one project file: the contexts an existing
    /// document of the project has, or failing that how many target frameworks its file states (D78).
    /// </summary>
    /// <param name="Ids">The project-context ids an existing document has, when one answered.</param>
    /// <param name="Count">How many non-misc contexts are needed when no document answered.</param>
    private sealed record ExpectedContexts(IReadOnlySet<string>? Ids, int Count)
    {
        /// <summary>Whether a created file's contexts include every one expected.</summary>
        /// <param name="held">Its non-misc contexts.</param>
        internal bool IsMetBy(IReadOnlyList<ProjectContext> held) =>
            Ids is { } ids
                ? ids.All(id => held.Any(context => string.Equals(context.Id, id, StringComparison.Ordinal)))
                : held.Count >= Count;
    }

    /// <summary>
    /// Asks Roslyn which projects hold a created or deleted file, and compares that with what an existing
    /// document of the same project file has (C83).
    /// </summary>
    /// <remarks>
    /// A project's evaluation adds a new document one target framework at a time, so a request about
    /// the document itself answers as soon as the first framework has it, while a consumer compiled
    /// against another still reports the type missing — seconds, on the fixture's two-framework
    /// project. <c>textDocument/_vs_getProjectContexts</c> answers with one context per project holding
    /// the file, so a created file is in once it has every context an existing document of the same
    /// project file has: the file the type was moved out of when the edit rewrote one, else another C#
    /// file beside it or at the project's root, else as many as the project file states frameworks. A
    /// deleted file is out when no project holds it. A Roslyn that refuses the request falls back to
    /// <c>textDocument/documentSymbol</c> for the rest of the wait.
    /// </remarks>
    /// <param name="engine">The Roslyn session.</param>
    /// <param name="files">The files the plan changed.</param>
    /// <param name="guard">The workspace root, and how paths compare.</param>
    private sealed class ProjectMembership(IRoslynEngine engine, IReadOnlyList<PlannedFile> files, WorkspacePathGuard guard)
    {
        /// <summary>How many existing documents are asked before a project's framework count is used instead.</summary>
        private const int MaxReferences = 4;

        private readonly Dictionary<string, ExpectedContexts> _expected = new(guard.PathComparer);
        private bool _contextsRefused;

        /// <summary>Whether a file is where the edit put it, in or out of every project it belongs to.</summary>
        /// <param name="expectation">The file.</param>
        /// <param name="cancellationToken">The client's cancellation.</param>
        internal async Task<bool> IsSettledAsync(Expectation expectation, CancellationToken cancellationToken)
        {
            if (!_contextsRefused)
            {
                try
                {
                    var held = Held(await engine.ProjectContextsAsync(expectation.Uri, cancellationToken).ConfigureAwait(false));

                    if (!expectation.Present)
                    {
                        return held.Count == 0;
                    }

                    if (held.Count == 0)
                    {
                        return false;
                    }

                    var expected = await ExpectedAsync(expectation, cancellationToken).ConfigureAwait(false);
                    return expected.IsMetBy(held);
                }
                catch (RoslynRequestException exception) when (exception.IsRetryable)
                {
                    return false;
                }
                catch (RoslynRequestException)
                {
                    _contextsRefused = true;
                }
            }

            return await IsInWorkspaceAsync(engine, expectation.Uri, cancellationToken).ConfigureAwait(false) == expectation.Present;
        }

        /// <summary>The contexts of the solution's own projects, without Roslyn's misc-files project (C28).</summary>
        private static IReadOnlyList<ProjectContext> Held(IReadOnlyList<ProjectContext>? contexts) =>
            contexts is null ? [] : [.. contexts.Where(context => !context.IsMiscellaneous)];

        /// <summary>What a created file's contexts have to include, once per project file.</summary>
        private async Task<ExpectedContexts> ExpectedAsync(Expectation expectation, CancellationToken cancellationToken)
        {
            if (_expected.TryGetValue(expectation.ProjectFile, out var known))
            {
                return known;
            }

            foreach (var candidate in ReferenceCandidates(expectation).Take(MaxReferences))
            {
                var held = Held(await engine
                    .ProjectContextsAsync(WorkspacePathGuard.ToUri(candidate), cancellationToken)
                    .ConfigureAwait(false));

                if (held.Count > 0)
                {
                    return _expected[expectation.ProjectFile] = new ExpectedContexts(
                        held.Select(context => context.Id).ToHashSet(StringComparer.Ordinal),
                        held.Count);
                }
            }

            var frameworks = WorkspaceProjects.ReadTargetFrameworks(expectation.ProjectFile).Count;
            return _expected[expectation.ProjectFile] = new ExpectedContexts(null, Math.Max(1, frameworks));
        }

        /// <summary>
        /// Existing C# files of the same project file: those the edit rewrote in place first, then others
        /// beside the new file and at the project's root, never one the edit created, moved or deleted.
        /// </summary>
        private IEnumerable<string> ReferenceCandidates(Expectation expectation)
        {
            var planned = new HashSet<string>(guard.PathComparer);

            foreach (var file in files)
            {
                planned.Add(file.Path);

                if (file.MovedToPath is { } moved)
                {
                    planned.Add(moved);
                }
            }

            var rewritten = files
                .Where(file => IsRewrittenDocument(file) && file.Path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
                .Select(file => file.Path);

            var beside = new[] { Path.GetDirectoryName(expectation.Path), Path.GetDirectoryName(expectation.ProjectFile) }
                .OfType<string>()
                .Distinct(guard.PathComparer)
                .SelectMany(CSharpFilesIn)
                .Where(path => !planned.Contains(path));

            return rewritten
                .Concat(beside)
                .Where(path => guard.PathComparer.Equals(FileWatchBridge.NearestProjectFile(path, guard.Root), expectation.ProjectFile));
        }

        /// <summary>The C# files directly in a directory, or none when it cannot be listed.</summary>
        private static string[] CSharpFilesIn(string directory)
        {
            try
            {
                return Directory.GetFiles(directory, "*.cs", SearchOption.TopDirectoryOnly);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return [];
            }
        }
    }
}
