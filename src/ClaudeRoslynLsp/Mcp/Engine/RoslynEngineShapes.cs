using System.Text.Json;
using System.Text.Json.Serialization;

namespace ClaudeRoslynLsp.Mcp.Engine;

/// <summary>A zero-based LSP position. The tool layer converts to and from 1-based (D63).</summary>
internal sealed record LspPosition
{
    /// <summary>Zero-based line.</summary>
    [JsonPropertyName("line")]
    public int Line { get; init; }

    /// <summary>Zero-based UTF-16 code unit offset within the line (D14 pins `utf-16`).</summary>
    [JsonPropertyName("character")]
    public int Character { get; init; }

    /// <summary>Builds a position from 1-based line and column numbers.</summary>
    internal static LspPosition FromOneBased(int line, int column) =>
        new() { Line = line - 1, Character = column - 1 };

    /// <summary>The 1-based line number this position sits on.</summary>
    [JsonIgnore]
    internal int OneBasedLine => Line + 1;

    /// <summary>The 1-based column number this position sits on.</summary>
    [JsonIgnore]
    internal int OneBasedColumn => Character + 1;
}

/// <summary>A zero-based LSP range.</summary>
internal sealed record LspRange
{
    /// <summary>The inclusive start.</summary>
    [JsonPropertyName("start")]
    public LspPosition Start { get; init; } = new();

    /// <summary>The exclusive end.</summary>
    [JsonPropertyName("end")]
    public LspPosition End { get; init; } = new();

    /// <summary>An empty range at one position.</summary>
    internal static LspRange At(LspPosition position) => new() { Start = position, End = position };

    /// <summary>A range from 1-based coordinates.</summary>
    internal static LspRange FromOneBased(int line, int column, int endLine, int endColumn) =>
        new()
        {
            Start = LspPosition.FromOneBased(line, column),
            End = LspPosition.FromOneBased(endLine, endColumn),
        };
}

/// <summary>An LSP location: a document and a range inside it.</summary>
internal sealed record LspLocation
{
    /// <summary>The document's <c>file:</c> URI.</summary>
    [JsonPropertyName("uri")]
    public string Uri { get; init; } = string.Empty;

    /// <summary>The range inside it.</summary>
    [JsonPropertyName("range")]
    public LspRange Range { get; init; } = new();
}

/// <summary>
/// An LSP <c>LocationLink</c>: the other shape <c>textDocument/definition</c> may answer with.
/// </summary>
/// <remarks>
/// The authored <c>initialize</c> declares <c>linkSupport: false</c> (D14), so the pinned server
/// answers <c>Location[]</c>; LSP 3.17 still lets a server answer links, and a build that did would
/// otherwise read as "no definition" and send every usage address to its enclosing declaration
/// (D123). Reading both costs one record.
/// </remarks>
internal sealed record LspLocationLink
{
    /// <summary>The target document's URI.</summary>
    [JsonPropertyName("targetUri")]
    public string TargetUri { get; init; } = string.Empty;

    /// <summary>The whole target declaration.</summary>
    [JsonPropertyName("targetRange")]
    public LspRange TargetRange { get; init; } = new();

    /// <summary>The part of it to select: the name.</summary>
    [JsonPropertyName("targetSelectionRange")]
    public LspRange? TargetSelectionRange { get; init; }
}

/// <summary>One replacement inside a document.</summary>
internal sealed record LspTextEdit
{
    /// <summary>The range being replaced.</summary>
    [JsonPropertyName("range")]
    public LspRange Range { get; init; } = new();

    /// <summary>The replacement text. May itself mix <c>\r\n</c> and <c>\n</c> (C22).</summary>
    [JsonPropertyName("newText")]
    public string NewText { get; init; } = string.Empty;
}

/// <summary>The document a <c>TextDocumentEdit</c> addresses. Roslyn always sends a null version (C21).</summary>
internal sealed record OptionalVersionedTextDocumentIdentifier
{
    /// <summary>The document's <c>file:</c> URI.</summary>
    [JsonPropertyName("uri")]
    public string Uri { get; init; } = string.Empty;

    /// <summary>Always <see langword="null"/> from this Roslyn build (C21); modelled because LSP allows a number.</summary>
    [JsonPropertyName("version")]
    public int? Version { get; init; }
}

/// <summary>
/// One entry of a <see cref="WorkspaceEdit"/>'s <c>documentChanges</c> array, flattened.
/// </summary>
/// <remarks>
/// LSP models this position as a union of four shapes — <c>TextDocumentEdit</c>, and the
/// <c>create</c>/<c>rename</c>/<c>delete</c> resource operations — discriminated by the presence of
/// a <c>kind</c> member. A polymorphic converter would need a type discriminator the specification
/// does not provide in the form <c>System.Text.Json</c>'s source generator wants, so the union is
/// flattened into one record whose members are all optional and <c>Kind</c> is read as the
/// discriminator. That is a modelling choice, not a protocol one: every member below is spelled
/// exactly as the specification spells it.
/// </remarks>
internal sealed record DocumentChange
{
    /// <summary><c>create</c>, <c>rename</c> or <c>delete</c>; absent for a <c>TextDocumentEdit</c>.</summary>
    [JsonPropertyName("kind")]
    public string? Kind { get; init; }

    /// <summary>The target of a <c>create</c> or <c>delete</c>.</summary>
    [JsonPropertyName("uri")]
    public string? Uri { get; init; }

    /// <summary>The source of a <c>rename</c>.</summary>
    [JsonPropertyName("oldUri")]
    public string? OldUri { get; init; }

    /// <summary>The destination of a <c>rename</c>.</summary>
    [JsonPropertyName("newUri")]
    public string? NewUri { get; init; }

    /// <summary>The resource operation's options.</summary>
    [JsonPropertyName("options")]
    public ResourceOperationOptions? Options { get; init; }

    /// <summary>The document a <c>TextDocumentEdit</c> addresses.</summary>
    [JsonPropertyName("textDocument")]
    public OptionalVersionedTextDocumentIdentifier? TextDocument { get; init; }

    /// <summary>The edits a <c>TextDocumentEdit</c> carries.</summary>
    [JsonPropertyName("edits")]
    public LspTextEdit[]? Edits { get; init; }
}

/// <summary>The options a create/rename/delete resource operation may carry.</summary>
internal sealed record ResourceOperationOptions
{
    /// <summary>Overwrite an existing destination.</summary>
    [JsonPropertyName("overwrite")]
    public bool? Overwrite { get; init; }

    /// <summary>Do nothing if the destination already exists.</summary>
    [JsonPropertyName("ignoreIfExists")]
    public bool? IgnoreIfExists { get; init; }

    /// <summary>Delete a directory and everything under it.</summary>
    [JsonPropertyName("recursive")]
    public bool? Recursive { get; init; }

    /// <summary>Do nothing if the target does not exist.</summary>
    [JsonPropertyName("ignoreIfNotExists")]
    public bool? IgnoreIfNotExists { get; init; }
}

/// <summary>
/// A resolved workspace edit. Roslyn always answers with <c>documentChanges</c> (C21), so the
/// <c>changes</c> map LSP also allows is deliberately absent — modelling it would invite an applier
/// branch nothing ever reaches.
/// </summary>
internal sealed record WorkspaceEdit
{
    /// <summary>The ordered changes. Create-before-edit ordering is load-bearing (C21).</summary>
    [JsonPropertyName("documentChanges")]
    public DocumentChange[]? DocumentChanges { get; init; }
}

/// <summary>One diagnostic as Roslyn reports it.</summary>
internal sealed record RawDiagnostic
{
    /// <summary>Where it sits.</summary>
    [JsonPropertyName("range")]
    public LspRange Range { get; init; } = new();

    /// <summary>1 = Error, 2 = Warning, 3 = Information, 4 = Hint.</summary>
    [JsonPropertyName("severity")]
    public int? Severity { get; init; }

    /// <summary>
    /// The diagnostic id. LSP allows <c>integer | string</c>, so it is kept as a
    /// <see cref="JsonElement"/> and read through <see cref="CodeText"/>.
    /// </summary>
    [JsonPropertyName("code")]
    public JsonElement? Code { get; init; }

    /// <summary>The documentation link, when the analyzer supplies one.</summary>
    [JsonPropertyName("codeDescription")]
    public CodeDescription? CodeDescription { get; init; }

    /// <summary>The human-readable message.</summary>
    [JsonPropertyName("message")]
    public string Message { get; init; } = string.Empty;

    /// <summary>
    /// LSP tags (1 = Unnecessary, 2 = Deprecated) mixed with VS-private values
    /// 2147483640-2147483645 that must never be forwarded (C16).
    /// </summary>
    [JsonPropertyName("tags")]
    public int[]? Tags { get; init; }

    /// <summary>The reporting source, when Roslyn names one.</summary>
    [JsonPropertyName("source")]
    public string? Source { get; init; }

    /// <summary>The diagnostic id as text, whichever JSON type it arrived as.</summary>
    [JsonIgnore]
    internal string CodeText => Code switch
    {
        { ValueKind: JsonValueKind.String } code => code.GetString() ?? string.Empty,
        { ValueKind: JsonValueKind.Number } code => code.GetRawText(),
        _ => string.Empty,
    };
}

/// <summary>The documentation link on a diagnostic.</summary>
internal sealed record CodeDescription
{
    /// <summary>The URL.</summary>
    [JsonPropertyName("href")]
    public string? Href { get; init; }
}

/// <summary>A <c>textDocument/diagnostic</c> report.</summary>
internal sealed record DocumentDiagnosticReport
{
    /// <summary><c>full</c> or <c>unchanged</c> (C12).</summary>
    [JsonPropertyName("kind")]
    public string Kind { get; init; } = "full";

    /// <summary>The token to pass back as a <c>previousResultId</c>; absent when a source has nothing to say (C10).</summary>
    [JsonPropertyName("resultId")]
    public string? ResultId { get; init; }

    /// <summary>The diagnostics.</summary>
    [JsonPropertyName("items")]
    public RawDiagnostic[] Items { get; init; } = [];
}

/// <summary>One document's entry in a <c>workspace/diagnostic</c> report.</summary>
internal sealed record WorkspaceDocumentDiagnosticReport
{
    /// <summary>The document's <c>file:</c> URI. A multi-targeted project appears once per TFM (C15).</summary>
    [JsonPropertyName("uri")]
    public string Uri { get; init; } = string.Empty;

    /// <summary><c>full</c> or <c>unchanged</c>.</summary>
    [JsonPropertyName("kind")]
    public string Kind { get; init; } = "full";

    /// <summary>The token to pass back as a <c>previousResultId</c>.</summary>
    [JsonPropertyName("resultId")]
    public string? ResultId { get; init; }

    /// <summary>The diagnostics.</summary>
    [JsonPropertyName("items")]
    public RawDiagnostic[] Items { get; init; } = [];
}

/// <summary>A <c>workspace/diagnostic</c> report.</summary>
internal sealed record WorkspaceDiagnosticReport
{
    /// <summary>One entry per document Roslyn looked at.</summary>
    [JsonPropertyName("items")]
    public WorkspaceDocumentDiagnosticReport[] Items { get; init; } = [];
}

/// <summary>One code action, with its <c>data</c> kept verbatim (C18).</summary>
internal sealed record RawCodeAction
{
    /// <summary>The action's title, which is also how a fix-all entry is addressed (C20).</summary>
    [JsonPropertyName("title")]
    public string Title { get; init; } = string.Empty;

    /// <summary><c>quickfix</c>, <c>refactor</c>, <c>refactor.extract</c>, ....</summary>
    [JsonPropertyName("kind")]
    public string? Kind { get; init; }

    /// <summary>The diagnostics this action addresses. Frequently empty even for a quick fix (S4).</summary>
    [JsonPropertyName("diagnostics")]
    public RawDiagnostic[]? Diagnostics { get; init; }

    /// <summary>The edit, present only after a resolve.</summary>
    [JsonPropertyName("edit")]
    public WorkspaceEdit? Edit { get; init; }

    /// <summary>
    /// The client-side marker command (<c>roslyn.client.fixAllCodeAction</c>,
    /// <c>roslyn.client.nestedCodeAction</c>). <c>executeCommandProvider.commands</c> is empty, so
    /// these are never executed — they are read (C19).
    /// </summary>
    [JsonPropertyName("command")]
    public CodeActionCommand? Command { get; init; }

    /// <summary>
    /// <c>CodeActionResolveData</c>, kept as a <see cref="JsonElement"/> and round-tripped verbatim:
    /// its members are PascalCase, its contents are Roslyn's business, and re-serialising it would
    /// put this repository in the business of modelling them (C18).
    /// </summary>
    [JsonPropertyName("data")]
    public JsonElement? Data { get; init; }
}

/// <summary>A code action's client-side marker command.</summary>
internal sealed record CodeActionCommand
{
    /// <summary>The command's own title, normally equal to the action's.</summary>
    [JsonPropertyName("title")]
    public string? Title { get; init; }

    /// <summary>The command identifier.</summary>
    [JsonPropertyName("command")]
    public string? Command { get; init; }

    /// <summary>The arguments; argument zero is another <c>CodeActionResolveData</c> (C18).</summary>
    [JsonPropertyName("arguments")]
    public JsonElement[]? Arguments { get; init; }
}

/// <summary>A <c>workspace/symbol</c> hit.</summary>
internal sealed record SymbolInformation
{
    /// <summary>The symbol's simple name.</summary>
    [JsonPropertyName("name")]
    public string Name { get; init; } = string.Empty;

    /// <summary>The LSP <c>SymbolKind</c> number.</summary>
    [JsonPropertyName("kind")]
    public int Kind { get; init; }

    /// <summary>Roslyn's container text, e.g. <c>project Fixture.Core (net10.0, netstandard2.0)</c>.</summary>
    [JsonPropertyName("containerName")]
    public string? ContainerName { get; init; }

    /// <summary>Where the symbol is declared.</summary>
    [JsonPropertyName("location")]
    public LspLocation Location { get; init; } = new();
}

/// <summary>One project that holds a document, as <c>textDocument/_vs_getProjectContexts</c> names it (C83).</summary>
internal sealed record ProjectContext
{
    /// <summary>The project's name and target framework: <c>Hello.Core (net10.0)</c>.</summary>
    [JsonPropertyName("_vs_label")]
    public string Label { get; init; } = string.Empty;

    /// <summary>
    /// The project's id, file and framework: <c>&lt;guid&gt;|&lt;path&gt; ($net10.0)</c>, one per target
    /// framework of a multi-targeted project.
    /// </summary>
    [JsonPropertyName("_vs_id")]
    public string Id { get; init; } = string.Empty;

    /// <summary>Whether this is Roslyn's misc-files project rather than one of the solution's (C28).</summary>
    [JsonPropertyName("_vs_is_miscellaneous")]
    public bool IsMiscellaneous { get; init; }
}

/// <summary>
/// The answer to <c>textDocument/_vs_getProjectContexts</c> for a document some project holds; a
/// document no project holds is answered <c>null</c> (C83).
/// </summary>
internal sealed record ProjectContextList
{
    /// <summary>One entry per project — per target framework — whose documents include the file.</summary>
    [JsonPropertyName("_vs_projectContexts")]
    public ProjectContext[]? ProjectContexts { get; init; }
}

/// <summary>A hierarchical <c>textDocument/documentSymbol</c> node.</summary>
internal sealed record DocumentSymbolNode
{
    /// <summary>The symbol's name.</summary>
    [JsonPropertyName("name")]
    public string Name { get; init; } = string.Empty;

    /// <summary>Roslyn's signature-ish detail text.</summary>
    [JsonPropertyName("detail")]
    public string? Detail { get; init; }

    /// <summary>The LSP <c>SymbolKind</c> number.</summary>
    [JsonPropertyName("kind")]
    public int Kind { get; init; }

    /// <summary>The whole declaration.</summary>
    [JsonPropertyName("range")]
    public LspRange Range { get; init; } = new();

    /// <summary>The identifier alone.</summary>
    [JsonPropertyName("selectionRange")]
    public LspRange SelectionRange { get; init; } = new();

    /// <summary>Nested symbols.</summary>
    [JsonPropertyName("children")]
    public DocumentSymbolNode[]? Children { get; init; }
}

/// <summary>One <c>CallHierarchyItem</c>: a member that calls or is called (D125).</summary>
/// <remarks>
/// <c>data</c> is Roslyn's — a symbol key, a project id and a document (C24) — and the next
/// <c>callHierarchy/*</c> request has to hand it back verbatim, so it is kept as a
/// <see cref="JsonElement"/> and never modelled, as a code action's is (C18). A multi-targeted
/// project answers one item per target framework, identical but for the project id inside it.
/// </remarks>
internal sealed record CallHierarchyItem
{
    /// <summary>Roslyn's display name: <c>Calculator.Compute()</c>.</summary>
    [JsonPropertyName("name")]
    public string Name { get; init; } = string.Empty;

    /// <summary>The LSP <c>SymbolKind</c> number.</summary>
    [JsonPropertyName("kind")]
    public int Kind { get; init; }

    /// <summary>LSP symbol tags (1 = Deprecated), passed back as they came.</summary>
    [JsonPropertyName("tags")]
    public int[]? Tags { get; init; }

    /// <summary>The containing type, namespace-qualified: <c>Hello.Core.Calculator</c>.</summary>
    [JsonPropertyName("detail")]
    public string? Detail { get; init; }

    /// <summary>The document the member is declared in.</summary>
    [JsonPropertyName("uri")]
    public string Uri { get; init; } = string.Empty;

    /// <summary>The whole declaration.</summary>
    [JsonPropertyName("range")]
    public LspRange Range { get; init; } = new();

    /// <summary>The member's name: the identity D58 de-duplicates by.</summary>
    [JsonPropertyName("selectionRange")]
    public LspRange SelectionRange { get; init; } = new();

    /// <summary>Roslyn's opaque payload, round-tripped verbatim.</summary>
    [JsonPropertyName("data")]
    public JsonElement? Data { get; init; }
}

/// <summary>One <c>callHierarchy/incomingCalls</c> answer: a caller and where it makes the calls.</summary>
internal sealed record CallHierarchyIncomingCall
{
    /// <summary>The calling member.</summary>
    [JsonPropertyName("from")]
    public CallHierarchyItem From { get; init; } = new();

    /// <summary>The calls, in the caller's own document (LSP 3.17, <c>CallHierarchyIncomingCall</c>).</summary>
    [JsonPropertyName("fromRanges")]
    public LspRange[] FromRanges { get; init; } = [];
}

/// <summary>One <c>callHierarchy/outgoingCalls</c> answer: a callee and where it is called.</summary>
internal sealed record CallHierarchyOutgoingCall
{
    /// <summary>The called member.</summary>
    [JsonPropertyName("to")]
    public CallHierarchyItem To { get; init; } = new();

    /// <summary>
    /// The calls, in the document of the item the request was made for — not the callee's (LSP 3.17,
    /// <c>CallHierarchyOutgoingCall</c>).
    /// </summary>
    [JsonPropertyName("fromRanges")]
    public LspRange[] FromRanges { get; init; } = [];
}

/// <summary>The formatting options a <c>textDocument/formatting</c> request carries.</summary>
/// <remarks>
/// <b>Use <see cref="Default"/>, never <c>new LspFormattingOptions()</c>.</b> A positional record
/// struct's parameter defaults belong to the primary constructor, and the parameterless one a struct
/// always has zeroes every field instead — so <c>new LspFormattingOptions()</c> sends
/// <c>tabSize: 0</c>, which Roslyn's formatter answers with an assertion failure rather than an
/// error (C59). A live run found that; nothing in the type system does.
/// </remarks>
/// <param name="TabSize">Indent width.</param>
/// <param name="InsertSpaces">Indent with spaces rather than tabs.</param>
internal readonly record struct LspFormattingOptions(int TabSize = 4, bool InsertSpaces = true)
{
    /// <summary>Four spaces, which is what <c>.editorconfig</c> overrides where it has an opinion.</summary>
    internal static LspFormattingOptions Default { get; } = new(TabSize: 4, InsertSpaces: true);
}

/// <summary>What happened to a file, for <c>workspace/didChangeWatchedFiles</c>.</summary>
internal enum FileChangeType
{
    /// <summary>The file appeared.</summary>
    Created = 1,

    /// <summary>The file's contents changed.</summary>
    Changed = 2,

    /// <summary>The file was removed.</summary>
    Deleted = 3,
}

/// <summary>One watched-file change.</summary>
/// <param name="Uri">The file's <c>file:</c> URI.</param>
/// <param name="Type">What happened to it.</param>
/// <param name="HandedOver">
/// Whether the document was already handed to Roslyn as text (D128), so that the notification leaves
/// it out (C93); the change still counts.
/// </param>
internal readonly record struct FileChange(string Uri, FileChangeType Type, bool HandedOver = false);

/// <summary>
/// Which documents Roslyn computes diagnostics for.
/// </summary>
/// <remarks>
/// The value goes into <c>csharp|background_analysis.dotnet_compiler_diagnostics_scope</c> (and its
/// analyzer twin). <c>fullSolution</c> is the only setting under which <c>workspace/diagnostic</c>
/// reports closed files at all (C14), and it is also the expensive one — which is why the adapter's
/// standing answer is <c>openFiles</c> (D48) and the MCP half raises it deliberately and per call.
/// </remarks>
internal enum CompilerDiagnosticsScope
{
    /// <summary>Only documents the client has opened. The adapter's default (D48).</summary>
    OpenFiles,

    /// <summary>Every document in the solution. What a solution-wide pull needs (C14).</summary>
    FullSolution,
}

/// <summary>How far a fix-all reaches. The spelling is case-sensitive on the wire (C20).</summary>
internal enum FixAllScope
{
    /// <summary>The file the action was requested in.</summary>
    Document,

    /// <summary>Every file of the owning project.</summary>
    Project,

    /// <summary>Every file of the solution.</summary>
    Solution,
}

/// <summary>Whether the workspace can answer questions yet.</summary>
internal enum WorkspaceLoadStatus
{
    /// <summary>Roslyn is starting or the solution is still loading (C31).</summary>
    Loading,

    /// <summary><c>workspace/projectInitializationComplete</c> has arrived.</summary>
    Ready,

    /// <summary>The backend could not be started or the solution could not be opened.</summary>
    Failed,
}

/// <summary>One project of the loaded workspace.</summary>
/// <param name="Name">The project's name.</param>
/// <param name="Path">Its absolute file path.</param>
/// <param name="TargetFrameworks">Its target frameworks, which is why a document can appear twice in a pull (C15).</param>
internal sealed record WorkspaceProject(string Name, string Path, IReadOnlyList<string> TargetFrameworks);

/// <summary>
/// What <c>getWorkspaceStatus</c> reports and every other tool gates on.
/// </summary>
/// <param name="Status">Loading, ready or failed.</param>
/// <param name="SolutionPath">The solution or project file that was opened, when there is one.</param>
/// <param name="ProjectsLoaded">How many projects have finished loading.</param>
/// <param name="ProjectsTotal">How many there are in total, when that is known.</param>
/// <param name="Projects">The projects, with their target frameworks.</param>
/// <param name="LoadErrors">What went wrong while loading, verbatim.</param>
/// <param name="RoslynVersion">The pinned Roslyn version this session is running.</param>
/// <param name="ProcessId">The process that actually holds the workspace (C45), not the one that was launched.</param>
/// <param name="WorkingSetBytes">That process's working set, because a loaded solution is a quarter of a gigabyte (C38).</param>
/// <param name="Message">Why the workspace is not ready, when it is not.</param>
/// <param name="Engine">
/// How this process got its Roslyn: <c>owned</c> for one it launched itself, <c>attached</c> for one
/// another <c>claude-roslyn-lsp</c> process is hosting (D23). Reporting the distinction is what makes
/// "there is one Roslyn, not two" observable in an answer rather than only in a log.
/// </param>
/// <param name="HostProcessId">
/// The <c>claude-roslyn-lsp</c> process hosting the shared Roslyn, when this one is attached to it.
/// Null for an owned engine, where the answer would be this process.
/// </param>
/// <param name="PrivateBytes">
/// That process's private bytes, beside the working set because on Windows an idle child's working
/// set is trimmed to a fraction of what it actually holds (D100).
/// </param>
/// <param name="Recycles">How many times the backend has been recycled while idle (D96).</param>
/// <param name="BaselineBytes">Its memory once the workspace had settled, which the recycle threshold is measured from.</param>
/// <param name="LastRecycleAt">When it was last recycled.</param>
internal sealed record WorkspaceState(
    WorkspaceLoadStatus Status,
    string? SolutionPath = null,
    int ProjectsLoaded = 0,
    int ProjectsTotal = 0,
    IReadOnlyList<WorkspaceProject>? Projects = null,
    IReadOnlyList<string>? LoadErrors = null,
    string? RoslynVersion = null,
    int? ProcessId = null,
    long? WorkingSetBytes = null,
    string? Message = null,
    string? Engine = null,
    int? HostProcessId = null,
    long? PrivateBytes = null,
    int? Recycles = null,
    long? BaselineBytes = null,
    DateTimeOffset? LastRecycleAt = null)
{
    /// <summary>Whether the workspace will answer a question truthfully rather than emptily (C27).</summary>
    internal bool IsReady => Status == WorkspaceLoadStatus.Ready;
}

/// <summary>
/// One streamed message of a <c>textDocument/runTests</c> run: a stage's name, one line or block of
/// output, and the counts once tests are running (C87).
/// </summary>
/// <remarks>
/// <c>RunTestsPartialResult</c> in <c>src/LanguageServer/Protocol/Handler/Testing/RunTestsPartialResult.cs</c>
/// of dotnet/roslyn at the pin. The stage names are Roslyn's localized resources (<c>Building project...</c>,
/// <c>Discovering tests...</c>, <c>Running tests...</c> in English), so nothing above the engine compares
/// them to a literal: it reads the order they arrive in.
/// </remarks>
internal sealed record TestRunPartial
{
    /// <summary>The stage this message belongs to, as Roslyn names it.</summary>
    [JsonPropertyName("stage")]
    public string Stage { get; init; } = string.Empty;

    /// <summary>One line of <c>dotnet build</c>'s output, a discovery message, or a batch of test results.</summary>
    [JsonPropertyName("message")]
    public string Message { get; init; } = string.Empty;

    /// <summary>The counts so far; present on every message of the run stage and on none before it.</summary>
    [JsonPropertyName("progress")]
    public TestRunCounts? Progress { get; init; }
}

/// <summary>A run's counts, as <c>TestProgress</c> in Roslyn's <c>Handler/Testing/TestProgress.cs</c> reports them.</summary>
internal sealed record TestRunCounts
{
    /// <summary>Tests that passed so far.</summary>
    [JsonPropertyName("testsPassed")]
    public long TestsPassed { get; init; }

    /// <summary>Tests that failed so far.</summary>
    [JsonPropertyName("testsFailed")]
    public long TestsFailed { get; init; }

    /// <summary>Tests that were skipped so far.</summary>
    [JsonPropertyName("testsSkipped")]
    public long TestsSkipped { get; init; }

    /// <summary>The tests discovery matched in the range: the run's total from its first message.</summary>
    [JsonPropertyName("totalTests")]
    public long TotalTests { get; init; }
}
