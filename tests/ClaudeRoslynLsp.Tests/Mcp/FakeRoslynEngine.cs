using System.Text.Json;

using ClaudeRoslynLsp.Adapter;
using ClaudeRoslynLsp.Mcp.Engine;
using ClaudeRoslynLsp.Protocol;

namespace ClaudeRoslynLsp.Tests.Mcp;

/// <summary>
/// A scriptable <see cref="IRoslynEngine"/>: canned answers in, a record of what was asked out.
/// </summary>
/// <remarks>
/// <para>
/// This is the whole point of the engine seam (D60). Every judgement the tool layer makes — symbol
/// addressing, de-duplication across target frameworks, code-action ids, diagnostic filtering, the
/// preview-to-apply cache, the edit applier — is exercised here in milliseconds against payloads
/// shaped exactly like the ones the WP0 spikes captured off the real server, instead of against a
/// quarter-gigabyte child process that takes nine seconds to load a solution.
/// </para>
/// <para>
/// It records rather than asserts: <see cref="Calls"/>, <see cref="NotifiedChanges"/>,
/// <see cref="CompilerScope"/> and <see cref="OrganizeImportsOnFormat"/> are what let a test say
/// "and it told Roslyn about the files it wrote", which is the failure that would otherwise be
/// invisible until an answer went stale.
/// </para>
/// </remarks>
internal sealed class FakeRoslynEngine : IRoslynEngine
{
    /// <summary>What <see cref="EnsureReadyAsync"/> answers.</summary>
    internal WorkspaceState State { get; set; } = new(
        WorkspaceLoadStatus.Ready,
        ProjectsLoaded: 2,
        ProjectsTotal: 2,
        RoslynVersion: "5.12.0-1.26426.8",
        ProcessId: 4242,
        WorkingSetBytes: 253L * 1024 * 1024);

    /// <summary>What <c>workspace/symbol</c> answers, for every query.</summary>
    internal List<SymbolInformation> Symbols { get; } = [];

    /// <summary>What <c>textDocument/references</c> answers.</summary>
    internal List<LspLocation> References { get; } = [];

    /// <summary>What <c>textDocument/implementation</c> answers.</summary>
    internal List<LspLocation> Implementations { get; } = [];

    /// <summary>What <c>textDocument/documentSymbol</c> answers, keyed by URI.</summary>
    internal Dictionary<string, List<DocumentSymbolNode>> DocumentSymbols { get; } = new(StringComparer.Ordinal);

    /// <summary>What <c>textDocument/codeAction</c> answers.</summary>
    internal List<RawCodeAction> CodeActions { get; } = [];

    /// <summary>What <c>codeAction/resolve</c> answers, keyed by action title.</summary>
    internal Dictionary<string, WorkspaceEdit> ResolvedEdits { get; } = new(StringComparer.Ordinal);

    /// <summary>What <c>codeAction/resolveFixAll</c> answers.</summary>
    internal WorkspaceEdit? FixAllEdit { get; set; }

    /// <summary>What <c>textDocument/prepareRename</c> answers; <see langword="null"/> means "not renamable".</summary>
    internal LspRange? PrepareRename { get; set; } = new();

    /// <summary>What <c>textDocument/rename</c> answers.</summary>
    internal WorkspaceEdit? RenameEdit { get; set; }

    /// <summary>What <c>textDocument/formatting</c> answers, keyed by URI.</summary>
    internal Dictionary<string, List<LspTextEdit>> FormattingEdits { get; } = new(StringComparer.Ordinal);

    /// <summary>What <c>textDocument/diagnostic</c> answers, keyed by URI.</summary>
    internal Dictionary<string, DocumentDiagnosticReport> DocumentDiagnostics { get; } = new(StringComparer.Ordinal);

    /// <summary>What <c>workspace/diagnostic</c> answers.</summary>
    internal WorkspaceDiagnosticReport WorkspaceDiagnostics { get; set; } = new();

    /// <summary>How much of its scope a <c>workspace/diagnostic</c> answer covers; the whole of it by default (D126).</summary>
    internal WorkspaceDiagnosticCoverage WorkspaceCoverage { get; set; } = WorkspaceDiagnosticCoverage.Whole;

    /// <inheritdoc />
    public int ChangeCount { get; set; }

    /// <inheritdoc />
    public int BuildInputCount { get; set; }

    /// <inheritdoc />
    public bool OpensWorkspace { get; set; }

    /// <summary>The project the last workspace pull asked about, or null for the solution.</summary>
    internal string? WorkspaceDiagnosticProject { get; private set; }

    /// <summary>The budget the last workspace pull was given.</summary>
    internal TimeSpan? WorkspaceDiagnosticBudget { get; private set; }

    /// <summary>What <c>textDocument/hover</c> answers.</summary>
    internal string? Hover { get; set; }

    /// <summary>
    /// What <c>textDocument/hover</c> fails with at a place, if anything: a refusal, a backend that
    /// went away, a cancellation. A null answer, like a null hook, means it answers
    /// <see cref="Hover"/>.
    /// </summary>
    internal Func<string, LspPosition, Exception?>? HoverFailure { get; set; }

    /// <summary>Every method name that was called, in order.</summary>
    internal List<string> Calls { get; } = [];

    /// <summary>The documents currently open, as <c>didOpen</c> and <c>didClose</c> left them.</summary>
    internal HashSet<string> OpenDocuments { get; } = new(StringComparer.Ordinal);

    /// <summary>Everything <c>workspace/didChangeWatchedFiles</c> was told about.</summary>
    internal List<FileChange> NotifiedChanges { get; } = [];

    /// <summary>The last compiler diagnostics scope that was set, if any.</summary>
    internal CompilerDiagnosticsScope? CompilerScope { get; private set; }

    /// <summary>The last analyzer scope that was pushed, if any (D82).</summary>
    internal CompilerDiagnosticsScope? AnalyzerScope { get; private set; }

    /// <summary>The last organize-imports-on-format setting, if any.</summary>
    internal bool? OrganizeImportsOnFormat { get; private set; }

    /// <summary>The scope the last <c>resolveFixAll</c> asked for.</summary>
    internal FixAllScope? RequestedFixAllScope { get; private set; }

    /// <summary>The title the last <c>resolveFixAll</c> asked for.</summary>
    internal string? RequestedFixAllTitle { get; private set; }

    /// <summary>The new name the last <c>rename</c> asked for.</summary>
    internal string? RequestedNewName { get; private set; }

    /// <summary>
    /// Where the last <c>textDocument/references</c> asked, which is how a test tells which of two
    /// symbols of one name the tool resolved.
    /// </summary>
    internal LspLocation? ReferencesAt { get; private set; }

    /// <summary>Where the last <c>textDocument/implementation</c> asked.</summary>
    internal LspLocation? ImplementationsAt { get; private set; }

    /// <summary>Where the last <c>textDocument/rename</c> asked.</summary>
    internal LspLocation? RenameAt { get; private set; }

    /// <summary>How many times the workspace pull ran, so a test can prove a cache hit skipped it.</summary>
    internal int WorkspaceDiagnosticCalls { get; private set; }

    /// <summary>
    /// What <c>textDocument/definition</c> answers at a place; null, like an answer of null, means
    /// nothing is there — whitespace, a keyword, a modifier (D123).
    /// </summary>
    internal Func<string, LspPosition, IReadOnlyList<LspLocation>?>? Definition { get; set; }

    /// <summary>Where the last <c>textDocument/hover</c> asked.</summary>
    internal LspLocation? HoverAt { get; private set; }

    /// <summary>Where the last <c>textDocument/prepareRename</c> asked.</summary>
    internal LspLocation? PrepareRenameAt { get; private set; }

    /// <summary>What <c>textDocument/prepareCallHierarchy</c> answers (D125).</summary>
    internal List<CallHierarchyItem> CallHierarchyItems { get; } = [];

    /// <summary>Where the last <c>textDocument/prepareCallHierarchy</c> asked.</summary>
    internal LspLocation? CallHierarchyAt { get; private set; }

    /// <summary>What <c>callHierarchy/incomingCalls</c> answers, by the item's name.</summary>
    internal Dictionary<string, List<CallHierarchyIncomingCall>> IncomingCalls { get; } = new(StringComparer.Ordinal);

    /// <summary>What <c>callHierarchy/outgoingCalls</c> answers, by the item's name.</summary>
    internal Dictionary<string, List<CallHierarchyOutgoingCall>> OutgoingCalls { get; } = new(StringComparer.Ordinal);

    /// <summary>Every item a <c>callHierarchy/*</c> request was made with, as it was sent.</summary>
    internal List<CallHierarchyItem> CallHierarchyRequests { get; } = [];

    /// <inheritdoc />
    public Task<WorkspaceState> EnsureReadyAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        Calls.Add(nameof(EnsureReadyAsync));
        return Task.FromResult(State);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<SymbolInformation>> WorkspaceSymbolAsync(string query, CancellationToken cancellationToken)
    {
        Calls.Add(nameof(WorkspaceSymbolAsync) + ":" + query);
        return Task.FromResult<IReadOnlyList<SymbolInformation>>(Symbols);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<LspLocation>> ReferencesAsync(
        string uri,
        LspPosition position,
        bool includeDeclaration,
        CancellationToken cancellationToken)
    {
        Calls.Add(nameof(ReferencesAsync));
        ReferencesAt = new LspLocation { Uri = uri, Range = LspRange.At(position) };
        return Task.FromResult<IReadOnlyList<LspLocation>>(References);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<LspLocation>> ImplementationsAsync(
        string uri,
        LspPosition position,
        CancellationToken cancellationToken)
    {
        Calls.Add(nameof(ImplementationsAsync));
        ImplementationsAt = new LspLocation { Uri = uri, Range = LspRange.At(position) };
        return Task.FromResult<IReadOnlyList<LspLocation>>(Implementations);
    }

    /// <inheritdoc />
    public Task<LspRange?> PrepareRenameAsync(string uri, LspPosition position, CancellationToken cancellationToken)
    {
        Calls.Add(nameof(PrepareRenameAsync));
        PrepareRenameAt = new LspLocation { Uri = uri, Range = LspRange.At(position) };
        return Task.FromResult(PrepareRename);
    }

    /// <inheritdoc />
    public Task<WorkspaceEdit?> RenameAsync(
        string uri,
        LspPosition position,
        string newName,
        CancellationToken cancellationToken)
    {
        Calls.Add(nameof(RenameAsync));
        RequestedNewName = newName;
        RenameAt = new LspLocation { Uri = uri, Range = LspRange.At(position) };
        return Task.FromResult(RenameEdit);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<RawCodeAction>> CodeActionsAsync(
        string uri,
        LspRange range,
        IReadOnlyList<RawDiagnostic>? diagnostics,
        CancellationToken cancellationToken)
    {
        Calls.Add(nameof(CodeActionsAsync));
        return Task.FromResult<IReadOnlyList<RawCodeAction>>(CodeActions);
    }

    /// <inheritdoc />
    public Task<RawCodeAction> ResolveCodeActionAsync(RawCodeAction action, CancellationToken cancellationToken)
    {
        Calls.Add(nameof(ResolveCodeActionAsync) + ":" + action.Title);

        return Task.FromResult(ResolvedEdits.TryGetValue(action.Title, out var edit)
            ? action with { Edit = edit }
            : action);
    }

    /// <inheritdoc />
    public Task<WorkspaceEdit?> ResolveFixAllAsync(
        string title,
        JsonElement data,
        FixAllScope scope,
        CancellationToken cancellationToken)
    {
        Calls.Add(nameof(ResolveFixAllAsync) + ":" + title + ":" + scope);
        RequestedFixAllTitle = title;
        RequestedFixAllScope = scope;
        return Task.FromResult(FixAllEdit);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<LspTextEdit>> FormattingAsync(
        string uri,
        LspFormattingOptions options,
        CancellationToken cancellationToken)
    {
        Calls.Add(nameof(FormattingAsync));

        return Task.FromResult<IReadOnlyList<LspTextEdit>>(
            FormattingEdits.TryGetValue(uri, out var edits) ? edits : []);
    }

    /// <inheritdoc />
    public Task<DocumentDiagnosticReport> DocumentDiagnosticAsync(string uri, CancellationToken cancellationToken)
    {
        Calls.Add(nameof(DocumentDiagnosticAsync));

        return Task.FromResult(DocumentDiagnostics.TryGetValue(uri, out var report) ? report : new DocumentDiagnosticReport());
    }

    /// <inheritdoc />
    public Task<WorkspaceDiagnosticAnswer> WorkspaceDiagnosticAsync(
        string? projectPath,
        TimeSpan budget,
        CancellationToken cancellationToken)
    {
        Calls.Add(nameof(WorkspaceDiagnosticAsync));
        WorkspaceDiagnosticCalls++;
        WorkspaceDiagnosticProject = projectPath;
        WorkspaceDiagnosticBudget = budget;
        return Task.FromResult(new WorkspaceDiagnosticAnswer(WorkspaceDiagnostics.Items, WorkspaceCoverage));
    }

    /// <summary>What <c>textDocument/runTests</c> answers: a completed run with nothing in it unless a test sets one.</summary>
    internal TestRunSnapshot TestRun { get; set; } = new(TestRunState.Completed, [], TimeSpan.FromSeconds(3));

    /// <summary>The updates a run streams to the waiting call, in order, before it answers.</summary>
    internal List<TestRunUpdate> TestRunUpdates { get; } = [];

    /// <summary>What a run waits for between its last update and its answer; nothing unless a test sets one.</summary>
    internal Task TestRunHold { get; set; } = Task.CompletedTask;

    /// <summary>Where the last run was asked for, and with what budget.</summary>
    internal (string Uri, LspRange Range, TimeSpan Budget)? TestRunAsked { get; private set; }

    /// <inheritdoc />
    public async Task<TestRunSnapshot> RunTestsAsync(
        string uri,
        LspRange range,
        TimeSpan budget,
        Action<TestRunUpdate>? onUpdate,
        CancellationToken cancellationToken)
    {
        Calls.Add(nameof(RunTestsAsync));
        TestRunAsked = (uri, range, budget);

        foreach (var update in TestRunUpdates)
        {
            onUpdate?.Invoke(update);
        }

        await TestRunHold.WaitAsync(cancellationToken).ConfigureAwait(false);
        return TestRun;
    }

    /// <inheritdoc />
    public Task SetCompilerDiagnosticsScopeAsync(CompilerDiagnosticsScope scope, CancellationToken cancellationToken)
    {
        Calls.Add(nameof(SetCompilerDiagnosticsScopeAsync) + ":" + scope);
        CompilerScope = scope;
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task SetAnalyzerDiagnosticsScopeAsync(CompilerDiagnosticsScope scope, CancellationToken cancellationToken)
    {
        Calls.Add(nameof(SetAnalyzerDiagnosticsScopeAsync) + ":" + scope);
        AnalyzerScope = scope;
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task SetOrganizeImportsOnFormatAsync(bool enabled, CancellationToken cancellationToken)
    {
        Calls.Add(nameof(SetOrganizeImportsOnFormatAsync) + ":" + enabled);
        OrganizeImportsOnFormat = enabled;
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task OpenDocumentAsync(string uri, string text, CancellationToken cancellationToken)
    {
        Calls.Add(nameof(OpenDocumentAsync));
        OpenDocuments.Add(uri);
        OpenedTexts.Add((uri, text));
        return Task.CompletedTask;
    }

    /// <summary>Every document opened, with the text it was opened with, in order.</summary>
    internal List<(string Uri, string Text)> OpenedTexts { get; } = [];

    /// <inheritdoc />
    public Task CloseDocumentAsync(string uri, CancellationToken cancellationToken)
    {
        Calls.Add(nameof(CloseDocumentAsync));
        OpenDocuments.Remove(uri);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public bool IsDocumentOpen(string uri) => OpenDocuments.Contains(uri);

    /// <summary>
    /// What a client holding a document open has sent for it, by URI — the text Roslyn would compute
    /// an edit against (D112). Empty unless a test arranges a client's buffer.
    /// </summary>
    internal Dictionary<string, string> ClientTexts { get; } = new(StringComparer.Ordinal);

    /// <inheritdoc />
    public Task<string?> OpenTextAsync(string uri, CancellationToken cancellationToken) =>
        Task.FromResult(ClientTexts.TryGetValue(uri, out var text) ? text : null);

    /// <inheritdoc />
    public Task<IReadOnlyList<DocumentSymbolNode>> DocumentSymbolAsync(string uri, CancellationToken cancellationToken)
    {
        Calls.Add(nameof(DocumentSymbolAsync));

        if (DocumentSymbolFailure?.Invoke(uri) is { } failure)
        {
            return Task.FromException<IReadOnlyList<DocumentSymbolNode>>(failure);
        }

        return Task.FromResult<IReadOnlyList<DocumentSymbolNode>>(
            DocumentSymbols.TryGetValue(uri, out var symbols) ? symbols : []);
    }

    /// <summary>
    /// What <c>textDocument/documentSymbol</c> fails with for a URI, when anything: Roslyn refuses it for
    /// a closed file no project holds (C82).
    /// </summary>
    internal Func<string, Exception?>? DocumentSymbolFailure { get; set; }

    /// <inheritdoc />
    public Task<IReadOnlyList<ProjectContext>?> ProjectContextsAsync(string uri, CancellationToken cancellationToken)
    {
        Calls.Add(nameof(ProjectContextsAsync));

        if (ProjectContexts is null)
        {
            // A Roslyn without the method, which is what D128's fallback is for.
            return Task.FromException<IReadOnlyList<ProjectContext>?>(
                new RoslynRequestException("textDocument/_vs_getProjectContexts", JsonRpcErrors.MethodNotFound, "Unhandled method"));
        }

        try
        {
            return Task.FromResult(ProjectContexts(uri));
        }
        catch (Exception exception)
        {
            return Task.FromException<IReadOnlyList<ProjectContext>?>(exception);
        }
    }

    /// <summary>
    /// What <c>textDocument/_vs_getProjectContexts</c> answers for a URI (C83), or throws; unset, the
    /// method is refused as unknown.
    /// </summary>
    internal Func<string, IReadOnlyList<ProjectContext>?>? ProjectContexts { get; set; }

    /// <inheritdoc />
    public Task NotifyFilesChangedAsync(IReadOnlyList<FileChange> changes, CancellationToken cancellationToken)
    {
        Calls.Add(nameof(NotifyFilesChangedAsync));
        NotifiedChanges.AddRange(changes);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task<string?> HoverAsync(string uri, LspPosition position, CancellationToken cancellationToken)
    {
        Calls.Add(nameof(HoverAsync));
        HoverAt = new LspLocation { Uri = uri, Range = LspRange.At(position) };

        return HoverFailure?.Invoke(uri, position) is { } failure
            ? Task.FromException<string?>(failure)
            : Task.FromResult(Hover);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<LspLocation>> DefinitionAsync(
        string uri,
        LspPosition position,
        CancellationToken cancellationToken)
    {
        Calls.Add(nameof(DefinitionAsync));
        return Task.FromResult(Definition?.Invoke(uri, position) ?? []);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<CallHierarchyItem>> PrepareCallHierarchyAsync(
        string uri,
        LspPosition position,
        CancellationToken cancellationToken)
    {
        Calls.Add(nameof(PrepareCallHierarchyAsync));
        CallHierarchyAt = new LspLocation { Uri = uri, Range = LspRange.At(position) };
        return Task.FromResult<IReadOnlyList<CallHierarchyItem>>(CallHierarchyItems);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<CallHierarchyIncomingCall>> IncomingCallsAsync(
        CallHierarchyItem item,
        CancellationToken cancellationToken)
    {
        Calls.Add(nameof(IncomingCallsAsync));
        CallHierarchyRequests.Add(item);

        return Task.FromResult<IReadOnlyList<CallHierarchyIncomingCall>>(
            IncomingCalls.TryGetValue(item.Name, out var calls) ? calls : []);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<CallHierarchyOutgoingCall>> OutgoingCallsAsync(
        CallHierarchyItem item,
        CancellationToken cancellationToken)
    {
        Calls.Add(nameof(OutgoingCallsAsync));
        CallHierarchyRequests.Add(item);

        return Task.FromResult<IReadOnlyList<CallHierarchyOutgoingCall>>(
            OutgoingCalls.TryGetValue(item.Name, out var calls) ? calls : []);
    }
}