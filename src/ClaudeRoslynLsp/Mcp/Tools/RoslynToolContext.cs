using System.Globalization;

using ClaudeRoslynLsp.Configuration;
using ClaudeRoslynLsp.Edits;
using ClaudeRoslynLsp.Mcp.Engine;
using ClaudeRoslynLsp.Mcp.Models;

namespace ClaudeRoslynLsp.Mcp.Tools;

/// <summary>
/// Everything a tool method needs, as one injected collaborator.
/// </summary>
/// <remarks>
/// <para>
/// One parameter rather than five because every parameter a tool method declares is a parameter the
/// SDK has to be told <em>not</em> to put in the generated schema — it decides that by asking the
/// container whether the type is a service, so an unregistered collaborator silently becomes a
/// required argument the model then has to invent. One registration, one exclusion, and the schema
/// tests only have one name to watch for.
/// </para>
/// <para>
/// It also owns the two operations every tool shares: the readiness gate, and turning a resolved
/// <see cref="WorkspaceEdit"/> into an <see cref="EditResult"/>. Both are places where getting it
/// slightly different in five tools would be five slightly different products.
/// </para>
/// </remarks>
internal sealed class RoslynToolContext
{
    /// <summary>What is cut of a file row that alone is over the result budget: its path (D116).</summary>
    private static readonly ItemText<EditedFile> EditedFilePath =
        new("path", file => file.Path, (file, text) => file with { Path = text });

    /// <summary>Creates the context.</summary>
    /// <param name="engine">The Roslyn session.</param>
    /// <param name="options">The process's configuration.</param>
    /// <param name="guard">The workspace root every path is bounded by.</param>
    /// <param name="applier">The edit applier.</param>
    /// <param name="cache">The preview-to-apply cache.</param>
    internal RoslynToolContext(
        IRoslynEngine engine,
        ClaudeRoslynLspOptions options,
        WorkspacePathGuard guard,
        WorkspaceEditApplier applier,
        EditCache cache)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(guard);
        ArgumentNullException.ThrowIfNull(applier);
        ArgumentNullException.ThrowIfNull(cache);

        Engine = engine;
        Options = options;
        Guard = guard;
        Applier = applier;
        Cache = cache;
    }

    /// <summary>The Roslyn session.</summary>
    internal IRoslynEngine Engine { get; }

    /// <summary>The process's configuration.</summary>
    internal ClaudeRoslynLspOptions Options { get; }

    /// <summary>The workspace root every path is bounded by.</summary>
    internal WorkspacePathGuard Guard { get; }

    /// <summary>The edit applier.</summary>
    internal WorkspaceEditApplier Applier { get; }

    /// <summary>The preview-to-apply cache.</summary>
    internal EditCache Cache { get; }

    /// <summary>What earlier calls found in each Razor file, until a change makes it stale (D126).</summary>
    internal RazorResults RazorResults { get; } = new();

    /// <summary>
    /// How long an applied edit waits for Roslyn's projects to gain the files it created and lose the
    /// ones it deleted (D128).
    /// </summary>
    /// <remarks>
    /// Ten seconds, against a project evaluation that added a new file to both frameworks of the
    /// fixture's project within 1.3-4.8 s and to Quartz.NET's six-framework core project's first in
    /// 2.2 (C82, C83). Settable so that a test of what happens when it runs out does not have to spend it.
    /// </remarks>
    internal TimeSpan ProjectCatchUpBudget { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Waits for the workspace, for as long as <c>CLAUDE_ROSLYN_LSP_READY_TIMEOUT_SECONDS</c> allows.
    /// </summary>
    /// <param name="cancellationToken">The client's cancellation.</param>
    internal Task<WorkspaceState> EnsureReadyAsync(CancellationToken cancellationToken) =>
        Engine.EnsureReadyAsync(TimeSpan.FromSeconds(Options.ReadyTimeoutSeconds), cancellationToken);

    /// <summary>The <c>file:</c> URI for a path a model supplied.</summary>
    /// <param name="path">A workspace-relative or absolute path.</param>
    internal string UriFor(string? path) => WorkspacePathGuard.ToUri(Guard.FromModelPath(path));

    /// <summary>The workspace-relative path for a URI Roslyn reported, or <see langword="null"/> when it is outside the workspace.</summary>
    /// <param name="uri">The URI.</param>
    internal string? RelativeOrNull(string? uri) =>
        Guard.TryResolve(uri, out var path, out _) ? Guard.ToRelative(path) : null;

    /// <summary>
    /// The workspace-relative spelling of a local path, or the path unchanged when it sits outside
    /// the workspace.
    /// </summary>
    /// <remarks>
    /// Unlike <see cref="RelativeOrNull"/> this never returns <see langword="null"/>: the solution
    /// file and the project files it names are worth reporting even when a repository keeps them
    /// somewhere the guard would refuse to write to.
    /// </remarks>
    /// <param name="path">A local path, as configuration or MSBuild spelled it.</param>
    internal string RelativeFromPath(string path)
    {
        ArgumentNullException.ThrowIfNull(path);

        try
        {
            var full = Path.GetFullPath(path);
            return Guard.IsInsideRoot(full) ? Guard.ToRelative(full) : path;
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return path;
        }
    }

    /// <summary>
    /// Turns a resolved edit into the answer every mutating tool gives, applying it unless this is a
    /// preview.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The plan is computed identically either way (D62), so the diff a preview shows is the diff the
    /// apply writes. A preview stores the resolved edit under <paramref name="cacheKey"/>; the apply
    /// that follows reuses it, which is what stops the two calls from being about two different
    /// versions of the file.
    /// </para>
    /// <para>
    /// After a real write, Roslyn is told what changed. Without that the workspace it is answering
    /// from is the one from before the edit, and every later answer is confidently stale — which is
    /// the worst failure mode this product has (C33 for why a creation needs more than a create
    /// event; the engine owns that rule). Telling it is not enough on its own: the answer is given
    /// only once Roslyn's workspace holds the edit, so a read straight after it sees what was
    /// written (D128, <see cref="EditHandOver"/>).
    /// </para>
    /// </remarks>
    /// <param name="tool">The tool's MCP name, for error text.</param>
    /// <param name="cacheKey">The preview-to-apply key from <see cref="EditCache.KeyFor"/>.</param>
    /// <param name="edit">The resolved edit.</param>
    /// <param name="preview">Whether to write anything.</param>
    /// <param name="cancellationToken">The client's cancellation.</param>
    /// <param name="layouts">Whole-file layout rules by absolute path, for <c>formatCode</c> (D113).</param>
    internal async Task<EditResult> ApplyEditAsync(
        string tool,
        string cacheKey,
        WorkspaceEdit? edit,
        bool preview,
        CancellationToken cancellationToken,
        IReadOnlyDictionary<string, TextLayout>? layouts = null)
    {
        ArgumentNullException.ThrowIfNull(tool);
        ArgumentNullException.ThrowIfNull(cacheKey);

        var plan = Applier.Plan(edit, layouts);

        await RefuseEditsComputedAgainstOtherTextAsync(plan, cancellationToken).ConfigureAwait(false);

        if (plan.IsEmpty)
        {
            return new EditResult(ToolStatus.Ok, Applied: false, Note: EditResult.NothingToDoNote);
        }

        var changed = plan.ChangedFiles;

        var files = changed
            .Select(file => new EditedFile(
                file.RelativePath,
                file.EditCount,
                file.Created ? true : null,
                file is { Deleted: true, MovedToPath: null } ? true : null,
                file.MovedToRelativePath))
            .ToArray();

        var diff = UnifiedDiff.Render(plan);

        if (preview)
        {
            Cache.Store(cacheKey, edit!, plan);

            return Bound(new EditResult(
                ToolStatus.Ok,
                Applied: false,
                changed.Count,
                plan.TotalEditCount,
                files,
                diff,
                EditResult.PreviewNote));
        }

        WorkspaceEditApplier.Apply(plan);

        // Everything the cache remembered was computed against files this write has just changed.
        Cache.Clear();

        // D128: a watched-file event reaches Roslyn's workspace a few hundred milliseconds later (C80),
        // and the next tool call is usually sooner. So the rewritten documents are handed over now, in
        // Roslyn's queue (C81); the notification then leaves them out, because at the pin an entry for
        // one only reloads its project (C93), and the answer waits for created and deleted files to be
        // in or out of every framework's project (C82, C83).
        var handedOver = await EditHandOver.HandOverAsync(Engine, changed).ConfigureAwait(false);

        await Engine.NotifyFilesChangedAsync(FileChangesOf(changed, handedOver), cancellationToken).ConfigureAwait(false);

        var lagging = await EditHandOver
            .AwaitProjectsAsync(Engine, changed, Guard, ProjectCatchUpBudget, cancellationToken)
            .ConfigureAwait(false);

        return Bound(new EditResult(
            ToolStatus.Ok,
            Applied: true,
            changed.Count,
            plan.TotalEditCount,
            files,
            diff,
            lagging.Count == 0
                ? EditResult.AppliedNote
                : EditResult.AppliedNote + " " + EditHandOver.LaggingNote(lagging, ProjectCatchUpBudget)));
    }

    /// <summary>
    /// Keeps an edit's answer inside the result budget (D116).
    /// </summary>
    /// <remarks>
    /// A rename or a fix-all across a solution can touch a thousand files, and <c>formatCode</c> takes
    /// five hundred, at about a hundred characters a row; the diff beside them is budgeted by
    /// <see cref="UnifiedDiff"/> in lines and in characters. So the file list is what is cut, from the
    /// end, and the fixed sentence D62 promises still opens the note: <c>filesChanged</c> counts every
    /// file whether or not it is listed.
    /// </remarks>
    /// <param name="result">The answer, with every file listed.</param>
    private static EditResult Bound(EditResult result) =>
        ResultBudget.Fit(result, result.Files, EditedFilePath, (cut, kept) => cut with
        {
            Files = kept.Items,
            Note = ResultBudget.Note(
                cut.Note,
                string.Create(CultureInfo.InvariantCulture, $"files lists {kept.Count} of the {cut.FilesChanged} files changed"),
                "filesChanged counts them all",
                kept.Shortened),
        });

    /// <summary>
    /// Refuses a plan whose edits Roslyn computed against text that is not the file on disk (D112).
    /// </summary>
    /// <remarks>
    /// <para>
    /// Roslyn answers about the text it holds, and for a document an LSP client has open that is the
    /// client's text, not the file's. The applier writes the edits into the file as it is on disk
    /// (D61), so when the two differ — unsaved changes in an editor sharing the engine, a file a
    /// shell command rewrote that the client never re-sent (open documents are excluded from the
    /// watcher, D56) — every edit lands at an offset Roslyn never meant, and the result is written
    /// and reported as a success. Issue #3 was one instance; D111 removed that cause, and this is the
    /// guard for all of them.
    /// </para>
    /// <para>
    /// Line endings are compared away: LSP positions are a line and a character, so a client that
    /// holds the same lines with other terminators cannot move an edit, and the applier writes new
    /// text in the file's own convention anyway. Only files that received text edits are asked
    /// about; a file the edit creates has no text on either side.
    /// </para>
    /// </remarks>
    /// <param name="plan">The planned edit.</param>
    /// <param name="cancellationToken">The client's cancellation.</param>
    private async Task RefuseEditsComputedAgainstOtherTextAsync(WorkspaceEditPlan plan, CancellationToken cancellationToken)
    {
        foreach (var file in plan.Files)
        {
            if (file.EditCount == 0 || file.Created || file.MovedFromRelativePath is not null
                || file.OriginalText is not { } onDisk)
            {
                continue;
            }

            var held = await Engine
                .OpenTextAsync(WorkspacePathGuard.ToUri(file.Path), cancellationToken)
                .ConfigureAwait(false);

            if (held is not null
                && !string.Equals(
                    TextFileCodec.NormalizeNewLines(held, "\n"),
                    TextFileCodec.NormalizeNewLines(onDisk, "\n"),
                    StringComparison.Ordinal))
            {
                throw new WorkspaceEditRefusedException(
                    $"'{file.RelativePath}' is open in the language client with text that differs from the file "
                    + "on disk, and Roslyn computed the edit against the client's text, so it would land in the "
                    + "wrong place. Save the file in the client, or let the client send its current text (an "
                    + "edit through the client does), and call again");
            }
        }
    }

    private static List<FileChange> FileChangesOf(IReadOnlyList<PlannedFile> files, IReadOnlySet<string> handedOver)
    {
        var changes = new List<FileChange>(files.Count + 1);

        foreach (var file in files)
        {
            if (file.MovedToPath is { } moved)
            {
                changes.Add(new FileChange(WorkspacePathGuard.ToUri(file.Path), FileChangeType.Deleted));
                changes.Add(new FileChange(WorkspacePathGuard.ToUri(moved), FileChangeType.Created));
                continue;
            }

            var type = file switch
            {
                { Deleted: true } => FileChangeType.Deleted,
                { Created: true } => FileChangeType.Created,
                _ => FileChangeType.Changed,
            };

            var uri = WorkspacePathGuard.ToUri(file.Path);

            changes.Add(new FileChange(uri, type, HandedOver: type == FileChangeType.Changed && handedOver.Contains(uri)));
        }

        return changes;
    }
}
