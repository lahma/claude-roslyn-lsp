using System.Text.Json.Serialization;

using ClaudeRoslynLsp.Mcp.Engine;

namespace ClaudeRoslynLsp.Mcp.Models;

/// <summary>What <c>getWorkspaceStatus</c> reports.</summary>
/// <param name="Status">ok, loading or failed.</param>
/// <param name="Solution">The solution or project file that was opened, workspace-relative.</param>
/// <param name="ProjectsLoaded">How many projects have finished loading.</param>
/// <param name="ProjectsTotal">How many there are.</param>
/// <param name="Projects">The projects, with their target frameworks.</param>
/// <param name="LoadErrors">What went wrong while loading.</param>
/// <param name="RoslynVersion">The Roslyn build this session is running.</param>
/// <param name="ProcessId">The process that holds the workspace (C45).</param>
/// <param name="MemoryMegabytes">That process's working set.</param>
/// <param name="Note">What to do next, when the answer is not a real one.</param>
/// <param name="Engine">
/// How this server got its Roslyn: <c>owned</c> when it launched one of its own, <c>attached</c> when
/// it is sharing the one another <c>claude-roslyn-lsp</c> process launched for the same solution
/// (D23). A session running both the <c>lsp</c> and the <c>mcp</c> server answers <c>attached</c> from
/// one of them, and that is where "one Roslyn, not two" stops being a paragraph in a README.
/// </param>
/// <param name="HostProcessId">
/// The adapter process hosting the shared Roslyn, when this one is attached to it — the process to
/// look at when the memory question comes up, since <c>processId</c> names Roslyn itself.
/// </param>
/// <param name="PrivateMegabytes">
/// That process's private bytes. Beside <c>memoryMegabytes</c>, the working set, because on Windows an
/// idle process's working set is trimmed to a fraction of what it holds (D100).
/// </param>
/// <param name="Recycles">
/// How many times the language server was stopped while the session was idle and relaunched on the
/// next call (D96) — the reason a call after a quiet spell can take as long as the first one did.
/// </param>
/// <param name="BaselineMegabytes">Its memory once the workspace had settled, which the recycle threshold is measured from.</param>
/// <param name="LastRecycleAt">When it was last recycled, in ISO 8601.</param>
internal sealed record WorkspaceStatusResult(
    string Status,
    string? Solution = null,
    int ProjectsLoaded = 0,
    int ProjectsTotal = 0,
    IReadOnlyList<ProjectSummary>? Projects = null,
    IReadOnlyList<string>? LoadErrors = null,
    string? RoslynVersion = null,
    int? ProcessId = null,
    int? MemoryMegabytes = null,
    string? Note = null,
    string? Engine = null,
    int? HostProcessId = null,
    int? PrivateMegabytes = null,
    int? Recycles = null,
    int? BaselineMegabytes = null,
    string? LastRecycleAt = null);

/// <summary>One project of the loaded workspace.</summary>
/// <param name="Name">The project's name.</param>
/// <param name="Path">Its workspace-relative path.</param>
/// <param name="TargetFrameworks">Its target frameworks.</param>
internal sealed record ProjectSummary(string Name, string Path, IReadOnlyList<string> TargetFrameworks);

/// <summary>One symbol, at a position a caller can hand to the <c>LSP</c> tool.</summary>
/// <param name="Name">The symbol's simple name.</param>
/// <param name="FullName">Its name with the container Roslyn reported, when there is one.</param>
/// <param name="Kind">Its kind: class, method, property, ....</param>
/// <param name="Path">The workspace-relative file it is declared in.</param>
/// <param name="Line">The 1-based line of the declaration.</param>
/// <param name="Column">The 1-based column of the declaration.</param>
/// <param name="EndLine">The 1-based line the declaration ends on.</param>
/// <param name="EndColumn">The 1-based column the declaration ends at.</param>
/// <param name="Container">Roslyn's container text, which names the project and its target frameworks.</param>
/// <param name="Signature">The signature line from hover, when one was asked for.</param>
internal sealed record SymbolMatch(
    string Name,
    string FullName,
    string Kind,
    string Path,
    int Line,
    int Column,
    int EndLine,
    int EndColumn,
    string? Container = null,
    string? Signature = null);

/// <summary>What <c>resolveSymbol</c> reports.</summary>
/// <param name="Status">ok, loading or failed.</param>
/// <param name="Query">The symbol argument as it was given.</param>
/// <param name="TotalCount">How many matches there were before the cap.</param>
/// <param name="Matches">The matches.</param>
/// <param name="HasMore">Whether the cap cut the list.</param>
/// <param name="Note">What to do next.</param>
internal sealed record SymbolResolveResult(
    string Status,
    string Query,
    int TotalCount = 0,
    IReadOnlyList<SymbolMatch>? Matches = null,
    bool HasMore = false,
    string? Note = null);

/// <summary>One member of a type.</summary>
/// <remarks>
/// <c>Detail</c> is last, with a default, so that the output schema does not list it as required: it
/// is left out when it only repeats the name, which for a member Roslyn reports is every time —
/// <c>"name":"EnsureReadyAsync(CancellationToken) : Task&lt;WorkspaceState&gt;"</c> came with the same
/// text again as its detail, and writing both doubled the result (D116). A client that validates
/// structured content against the schema would otherwise refuse each such member. Its type is
/// unchanged, and so is where it is written: the property order puts it after <c>kind</c>, as before.
/// </remarks>
/// <param name="Name">The member's name, which for Roslyn is its signature.</param>
/// <param name="Kind">Its kind.</param>
/// <param name="Line">The 1-based line it is declared on.</param>
/// <param name="Column">The 1-based column.</param>
/// <param name="Detail">Roslyn's signature-ish detail text, when it says more than the name.</param>
internal sealed record TypeMember(
    string Name,
    string Kind,
    [property: JsonPropertyOrder(1)] int Line,
    [property: JsonPropertyOrder(1)] int Column,
    string? Detail = null);

/// <summary>What <c>getTypeMembers</c> reports.</summary>
/// <param name="Status">ok, loading or failed.</param>
/// <param name="Type">The type that was resolved.</param>
/// <param name="Members">Its members, in declaration order.</param>
/// <param name="TotalCount">How many members there were before the cap.</param>
/// <param name="HasMore">Whether the cap cut the list.</param>
/// <param name="Note">What to do next.</param>
internal sealed record TypeMembersResult(
    string Status,
    SymbolMatch? Type = null,
    IReadOnlyList<TypeMember>? Members = null,
    int TotalCount = 0,
    bool HasMore = false,
    string? Note = null);

/// <summary>One place in the source: a reference to a symbol, or the declaration of an implementation of it.</summary>
/// <remarks>
/// One shape for both, because they are the same thing to a caller — a place to read, with its line
/// beside it — and <c>Mcp/Tools/WorkspaceLocations</c> makes both out of an LSP location the same way
/// (D119).
/// </remarks>
/// <param name="Path">The workspace-relative file.</param>
/// <param name="Line">The 1-based line.</param>
/// <param name="Column">The 1-based column.</param>
/// <param name="EndLine">The 1-based line the name ends on.</param>
/// <param name="EndColumn">The 1-based column it ends at.</param>
/// <param name="LineText">The source line, read from disk and trimmed, so a caller does not have to open the file.</param>
internal sealed record ReferenceMatch(
    string Path,
    int Line,
    int Column,
    int EndLine,
    int EndColumn,
    string? LineText = null);

/// <summary>How many references one file holds.</summary>
/// <param name="Path">The workspace-relative file.</param>
/// <param name="Count">How many references are in it.</param>
internal sealed record ReferenceFileSummary(string Path, int Count);

/// <summary>What <c>findReferences</c> reports.</summary>
/// <param name="Status">ok, loading or failed.</param>
/// <param name="Symbol">The symbol argument as it was given.</param>
/// <param name="TotalCount">How many references there are in total.</param>
/// <param name="Offset">Where this page starts.</param>
/// <param name="HasMore">Whether there is another page.</param>
/// <param name="ByFile">One row per file, over the whole result rather than this page.</param>
/// <param name="References">This page of references.</param>
/// <param name="Note">What to do next.</param>
internal sealed record ReferencesResult(
    string Status,
    string Symbol,
    int TotalCount = 0,
    int Offset = 0,
    bool HasMore = false,
    IReadOnlyList<ReferenceFileSummary>? ByFile = null,
    IReadOnlyList<ReferenceMatch>? References = null,
    string? Note = null);

/// <summary>What <c>findImplementations</c> reports (D119).</summary>
/// <param name="Status">ok, loading or failed.</param>
/// <param name="Symbol">The symbol the argument resolved to, so a caller sees what was searched from.</param>
/// <param name="TotalCount">How many implementations there are in total.</param>
/// <param name="Offset">Where this page starts.</param>
/// <param name="HasMore">Whether there is another page.</param>
/// <param name="Implementations">This page: each declaration that implements, overrides or derives from the symbol.</param>
/// <param name="Note">What to do next, or what the answer means when it is the symbol's own declaration.</param>
internal sealed record ImplementationsResult(
    string Status,
    SymbolMatch? Symbol = null,
    int TotalCount = 0,
    int Offset = 0,
    bool HasMore = false,
    IReadOnlyList<ReferenceMatch>? Implementations = null,
    string? Note = null);

/// <summary>What <c>getSymbolSource</c> reports (D124).</summary>
/// <param name="Status">ok, loading or failed.</param>
/// <param name="Name">The symbol the argument resolved to.</param>
/// <param name="Kind">Its kind: class, method, property, ....</param>
/// <param name="Path">The workspace-relative file it is declared in.</param>
/// <param name="StartLine">The 1-based line the whole declaration starts on, its doc comment included.</param>
/// <param name="EndLine">The 1-based line it ends on.</param>
/// <param name="Offset">How many of its lines were skipped before <c>text</c>, as asked.</param>
/// <param name="Text">The declaration's lines, verbatim, joined with <c>\n</c>.</param>
/// <param name="HasMore">Whether the text was cut before the declaration's last line.</param>
/// <param name="Note">How to read on after a cut, or what the answer means.</param>
internal sealed record SymbolSourceResult(
    string Status,
    string? Name = null,
    string? Kind = null,
    string? Path = null,
    int StartLine = 0,
    int EndLine = 0,
    int Offset = 0,
    string? Text = null,
    bool HasMore = false,
    string? Note = null);

/// <summary>One line a call is made on (D125).</summary>
/// <param name="Line">The 1-based line.</param>
/// <param name="LineText">The source line, trimmed and cut at 500 characters, as a reference's is.</param>
internal sealed record CallSite(int Line, string? LineText = null);

/// <summary>A member that calls the symbol, or that the symbol calls, with where (D125).</summary>
/// <param name="Name">Roslyn's name for it: <c>Caller.CallOnce()</c>.</param>
/// <param name="Kind">Its kind.</param>
/// <param name="Container">The type it is declared in, namespace-qualified, when Roslyn says.</param>
/// <param name="Path">The workspace-relative file it is declared in; absent for an external callee.</param>
/// <param name="Line">The 1-based line of its name, so it can be passed back as a symbol.</param>
/// <param name="Column">The 1-based column of its name.</param>
/// <param name="External">Set for a callee declared outside the workspace: a referenced assembly or generated code.</param>
/// <param name="Sites">
/// The lines the calls are on: in the caller's own file for a caller, in the symbol's file for a
/// callee (LSP 3.17's <c>fromRanges</c>).
/// </param>
internal sealed record CallHierarchyEntry(
    string Name,
    string Kind,
    string? Container = null,
    string? Path = null,
    int? Line = null,
    int? Column = null,
    bool? External = null,
    IReadOnlyList<CallSite>? Sites = null);

/// <summary>What <c>getCallHierarchy</c> reports (D125).</summary>
/// <param name="Status">ok, loading or failed.</param>
/// <param name="Symbol">The symbol the argument resolved to.</param>
/// <param name="Direction">callers or callees.</param>
/// <param name="TotalCount">How many callers or callees there are in total.</param>
/// <param name="Offset">Where this page starts.</param>
/// <param name="HasMore">Whether there is another page.</param>
/// <param name="Calls">This page: one entry per calling or called member.</param>
/// <param name="Note">What to do next, or what an empty answer means.</param>
internal sealed record CallHierarchyResult(
    string Status,
    SymbolMatch? Symbol = null,
    string? Direction = null,
    int TotalCount = 0,
    int Offset = 0,
    bool HasMore = false,
    IReadOnlyList<CallHierarchyEntry>? Calls = null,
    string? Note = null);

/// <summary>One diagnostic.</summary>
/// <param name="Id">The diagnostic id: CS0029, IDE0005, CA1822.</param>
/// <param name="Severity">error, warning, information or hint.</param>
/// <param name="Message">Roslyn's message.</param>
/// <param name="Path">The workspace-relative file.</param>
/// <param name="Line">The 1-based line.</param>
/// <param name="Column">The 1-based column.</param>
/// <param name="EndLine">The 1-based line it ends on.</param>
/// <param name="EndColumn">The 1-based column it ends at.</param>
/// <param name="Tags">LSP tags only: <c>unnecessary</c>, <c>deprecated</c> (C16).</param>
/// <param name="HelpUri">The rule's documentation, when the analyzer supplies one.</param>
internal sealed record DiagnosticEntry(
    string Id,
    string Severity,
    string Message,
    string Path,
    int Line,
    int Column,
    int EndLine,
    int EndColumn,
    IReadOnlyList<string>? Tags = null,
    string? HelpUri = null);

/// <summary>How many diagnostics of each severity the whole result held.</summary>
/// <param name="Error">Errors.</param>
/// <param name="Warning">Warnings.</param>
/// <param name="Information">Informational diagnostics.</param>
/// <param name="Hint">Hints.</param>
internal sealed record DiagnosticCounts(int Error, int Warning, int Information, int Hint);

/// <summary>What <c>getDiagnostics</c> reports.</summary>
/// <param name="Status">ok, loading or failed.</param>
/// <param name="Scope">file, project or solution.</param>
/// <param name="TotalCount">How many diagnostics matched before the cap.</param>
/// <param name="Counts">Severity counts over everything that matched.</param>
/// <param name="Diagnostics">This page, sorted by file then position.</param>
/// <param name="HasMore">
/// Whether there may be more than this list: the cap cut it, or the analysis pass behind a project or
/// solution answer has not covered its scope yet (D126) — the note says which.
/// </param>
/// <param name="Note">The design-time caveat, and what to do next; a partial answer's coverage first.</param>
internal sealed record DiagnosticsResult(
    string Status,
    string Scope,
    int TotalCount = 0,
    DiagnosticCounts? Counts = null,
    IReadOnlyList<DiagnosticEntry>? Diagnostics = null,
    bool HasMore = false,
    string? Note = null)
{
    /// <summary>
    /// Whether the answer does not cover its whole scope (D126). Not serialized: a model reads that in
    /// <c>status</c>, <c>hasMore</c> and the note, and <c>fixDiagnostics</c> reads it here so that
    /// "not found yet" is never reported as "not there".
    /// </summary>
    internal bool Incomplete { get; init; }
}

/// <summary>One offered code action.</summary>
/// <param name="Id">The short stable id to pass to <c>applyCodeAction</c>.</param>
/// <param name="Title">Roslyn's title, which <c>applyCodeAction</c> also accepts.</param>
/// <param name="Kind">quickfix, refactor, refactor.extract, ....</param>
/// <param name="DiagnosticIds">The diagnostics this action fixes, when Roslyn attached any.</param>
/// <param name="FixAllScopes">The <c>fixAllScope</c> values this action accepts, when it accepts any.</param>
/// <param name="Nested">Sub-actions, each addressable by its own id.</param>
internal sealed record CodeActionEntry(
    string Id,
    string Title,
    string? Kind = null,
    IReadOnlyList<string>? DiagnosticIds = null,
    IReadOnlyList<string>? FixAllScopes = null,
    IReadOnlyList<CodeActionEntry>? Nested = null);

/// <summary>What <c>getCodeActions</c> reports.</summary>
/// <param name="Status">ok, loading or failed.</param>
/// <param name="Path">The workspace-relative file the actions are for.</param>
/// <param name="Line">The 1-based line the selection starts on.</param>
/// <param name="Column">The 1-based column it starts at.</param>
/// <param name="Actions">The offered actions.</param>
/// <param name="Note">What to do next.</param>
internal sealed record CodeActionsResult(
    string Status,
    string? Path = null,
    int Line = 0,
    int Column = 0,
    IReadOnlyList<CodeActionEntry>? Actions = null,
    string? Note = null);

/// <summary>One file a workspace edit touched.</summary>
/// <param name="Path">The workspace-relative path.</param>
/// <param name="Edits">How many text edits landed in it.</param>
/// <param name="Created">The file did not exist before.</param>
/// <param name="Deleted">The file is gone.</param>
/// <param name="RenamedTo">Where the file moved to.</param>
internal sealed record EditedFile(
    string Path,
    int Edits,
    bool? Created = null,
    bool? Deleted = null,
    string? RenamedTo = null);

/// <summary>
/// What every mutating tool reports: what it did, to which files, and what the caller now has to do
/// about it.
/// </summary>
/// <remarks>
/// <para>
/// <b>The note is the load-bearing member (D62).</b> Claude Code's own <c>Edit</c> tool refuses to
/// edit a file that changed since its last <c>Read</c>, so a model that renamed a symbol and then
/// tries to edit one of the affected files gets a refusal it did not expect and cannot diagnose from
/// the message. Saying so in the result — in the same words every time, so it is recognisable — turns
/// that from a mystery into an instruction.
/// </para>
/// </remarks>
/// <param name="Status">ok, loading or failed.</param>
/// <param name="Applied">Whether anything was written. False for a preview.</param>
/// <param name="FilesChanged">How many files the edit touches.</param>
/// <param name="Edits">How many text edits it carries in total.</param>
/// <param name="Files">One row per file.</param>
/// <param name="Diff">A unified diff, budgeted.</param>
/// <param name="Note">What the caller has to do next.</param>
internal sealed record EditResult(
    string Status,
    bool Applied,
    int FilesChanged = 0,
    int Edits = 0,
    IReadOnlyList<EditedFile>? Files = null,
    string? Diff = null,
    string? Note = null)
{
    /// <summary>
    /// The note on every applied edit, word for word. Fixed text because a model learns to recognise
    /// it, and because a test can assert it.
    /// </summary>
    internal const string AppliedNote = "Files were changed on disk; re-read a file before editing it.";

    /// <summary>The note on a preview: nothing happened, and here is how to make it happen.</summary>
    internal const string PreviewNote =
        "Nothing was written. Call the same tool again with preview: false to apply exactly these edits.";

    /// <summary>The note when the operation resolved to no edits at all.</summary>
    internal const string NothingToDoNote = "There was nothing to change; no file was touched.";
}

/// <summary>One test that failed, as <c>runTests</c> reports it (D132).</summary>
/// <param name="Name">The test's display name, as the framework reported it.</param>
/// <param name="Message">Its failure message, de-indented.</param>
/// <param name="Stack">
/// Its stack trace, trimmed to the frames in workspace files with their paths workspace-relative, or
/// to the first frames when none of them is.
/// </param>
internal sealed record TestFailure(string Name, string Message, string? Stack = null);

/// <summary>One error from a build that failed, as <c>runTests</c> reads it off the build's output (D132).</summary>
/// <param name="Message">The error's text.</param>
/// <param name="Id">The error code: CS0029, MSB4019, NU1101.</param>
/// <param name="Path">The workspace-relative file, when it is one in the workspace.</param>
/// <param name="Line">The 1-based line, when the error has one.</param>
/// <param name="Column">The 1-based column, when the error has one.</param>
internal sealed record BuildError(
    string Message,
    string? Id = null,
    string? Path = null,
    int? Line = null,
    int? Column = null);

/// <summary>What <c>runTests</c> reports (D132).</summary>
/// <param name="Status">ok, loading or failed.</param>
/// <param name="Outcome">
/// passed, failed, buildFailed, noTests, or running when the run had not ended by the time the call
/// answered.
/// </param>
/// <param name="Target">What was run: the symbol it resolved to, or the file.</param>
/// <param name="Project">The project that was built.</param>
/// <param name="Passed">Tests that passed.</param>
/// <param name="Failed">Tests that failed.</param>
/// <param name="Skipped">Tests that were skipped.</param>
/// <param name="Total">Tests the run matched in the range.</param>
/// <param name="Failures">Each failed test, in the order the run reported them.</param>
/// <param name="BuildErrors">Each error of a build that failed, once.</param>
/// <param name="HasMore">Whether either list was cut.</param>
/// <param name="Note">What the outcome means and what to do next.</param>
internal sealed record TestRunResult(
    string Status,
    string? Outcome = null,
    string? Target = null,
    string? Project = null,
    int Passed = 0,
    int Failed = 0,
    int Skipped = 0,
    int Total = 0,
    IReadOnlyList<TestFailure>? Failures = null,
    IReadOnlyList<BuildError>? BuildErrors = null,
    bool HasMore = false,
    string? Note = null);

/// <summary>Builds the "the workspace is not ready" form of every result.</summary>
/// <remarks>
/// One place, so the gated tools cannot drift into as many slightly different ways of saying the
/// same thing — and so the shape a caller has to handle is identical whichever tool it called.
/// </remarks>
internal static class NotReadyResults
{
    /// <summary><c>getWorkspaceStatus</c>'s own not-ready form, which still carries everything known.</summary>
    /// <param name="state">The workspace state.</param>
    /// <param name="solution">The solution path, workspace-relative.</param>
    /// <param name="projects">The projects, when any are known.</param>
    internal static WorkspaceStatusResult Workspace(
        WorkspaceState state,
        string? solution,
        IReadOnlyList<ProjectSummary>? projects) =>
        new(
            ToolStatus.For(state),
            solution,
            state.ProjectsLoaded,
            state.ProjectsTotal,
            projects,
            state.LoadErrors,
            state.RoslynVersion,
            state.ProcessId,
            state.WorkingSetBytes is { } bytes ? (int) (bytes / 1024 / 1024) : null,
            ToolStatus.NoteFor(state),
            state.Engine,
            state.HostProcessId,
            state.PrivateBytes is { } privateBytes ? (int) (privateBytes / 1024 / 1024) : null,
            state.Recycles,
            state.BaselineBytes is { } baseline ? (int) (baseline / 1024 / 1024) : null,
            Iso8601(state.LastRecycleAt));

    /// <summary>A timestamp as a model reads it: ISO 8601, invariant, or nothing.</summary>
    /// <param name="value">The timestamp, or null.</param>
    internal static string? Iso8601(DateTimeOffset? value) =>
        value?.ToString("O", System.Globalization.CultureInfo.InvariantCulture);

    /// <inheritdoc cref="Workspace" />
    /// <param name="state">The workspace state.</param>
    /// <param name="query">The symbol argument.</param>
    internal static SymbolResolveResult Symbols(WorkspaceState state, string query) =>
        new(ToolStatus.For(state), query, Note: ToolStatus.NoteFor(state));

    /// <inheritdoc cref="Workspace" />
    /// <param name="state">The workspace state.</param>
    internal static TypeMembersResult TypeMembers(WorkspaceState state) =>
        new(ToolStatus.For(state), Note: ToolStatus.NoteFor(state));

    /// <inheritdoc cref="Workspace" />
    /// <param name="state">The workspace state.</param>
    /// <param name="symbol">The symbol argument.</param>
    internal static ReferencesResult References(WorkspaceState state, string symbol) =>
        new(ToolStatus.For(state), symbol, Note: ToolStatus.NoteFor(state));

    /// <inheritdoc cref="Workspace" />
    /// <param name="state">The workspace state.</param>
    internal static ImplementationsResult Implementations(WorkspaceState state) =>
        new(ToolStatus.For(state), Note: ToolStatus.NoteFor(state));

    /// <inheritdoc cref="Workspace" />
    /// <param name="state">The workspace state.</param>
    internal static SymbolSourceResult SymbolSource(WorkspaceState state) =>
        new(ToolStatus.For(state), Note: ToolStatus.NoteFor(state));

    /// <inheritdoc cref="Workspace" />
    /// <param name="state">The workspace state.</param>
    /// <param name="direction">The requested direction.</param>
    internal static CallHierarchyResult CallHierarchy(WorkspaceState state, string direction) =>
        new(ToolStatus.For(state), Direction: direction, Note: ToolStatus.NoteFor(state));

    /// <inheritdoc cref="Workspace" />
    /// <param name="state">The workspace state.</param>
    /// <param name="scope">The requested scope.</param>
    internal static DiagnosticsResult Diagnostics(WorkspaceState state, string scope) =>
        new(ToolStatus.For(state), scope, Note: ToolStatus.NoteFor(state));

    /// <inheritdoc cref="Workspace" />
    /// <param name="state">The workspace state.</param>
    /// <param name="path">The file the actions were asked for.</param>
    internal static CodeActionsResult CodeActions(WorkspaceState state, string? path) =>
        new(ToolStatus.For(state), path, Note: ToolStatus.NoteFor(state));

    /// <inheritdoc cref="Workspace" />
    /// <param name="state">The workspace state.</param>
    internal static EditResult Edit(WorkspaceState state) =>
        new(ToolStatus.For(state), Applied: false, Note: ToolStatus.NoteFor(state));

    /// <inheritdoc cref="Workspace" />
    /// <param name="state">The workspace state.</param>
    internal static TestRunResult TestRun(WorkspaceState state) =>
        new(ToolStatus.For(state), Note: ToolStatus.NoteFor(state));
}