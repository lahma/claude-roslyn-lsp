namespace ClaudeRoslynLsp.Mcp.Tools;

/// <summary>
/// The parameter descriptions more than one tool shares, written once.
/// </summary>
/// <remarks>
/// <para>
/// Every tool that takes one of these repeats its description in <c>tools/list</c>, which every
/// session that attaches the server pays for before any C# work happens (the budget of attention in
/// <c>Mcp/AGENTS.md</c>). So each is written once, here, and kept short by leaning on
/// <see cref="ServerInstructions"/>, which states the conventions for every tool: that lines and
/// columns are 1-based, that paths are workspace-relative with forward slashes, and what a
/// <c>symbol</c> accepts. Short, but each still stands alone, because some clients drop the
/// instructions. A tool that needs a sentence more appends it to the constant.
/// </para>
/// <para>
/// <c>ToolSchemaTests</c> fails on a description two parameters share that is not one of these, so a
/// copy cannot be added beside them and then drift away from them.
/// </para>
/// </remarks>
internal static class ParameterDescriptions
{
    /// <summary>A <c>symbol</c>: the name or position forms D63 accepts.</summary>
    internal const string Symbol = "A name (IScheduler.Start) or a 1-based path:line:col.";

    /// <summary>The <c>kind</c> filter of a tool that resolves a <c>symbol</c> by name.</summary>
    internal const string SymbolKind =
        "Only return symbols of this kind: class, interface, struct, enum, method, property, field, event, constructor, namespace.";

    /// <summary>The <c>path</c> of a tool that works on one file.</summary>
    internal const string File = "The workspace-relative file (src/A.cs).";

    /// <summary>The <c>path</c> of a tool whose <c>scope</c> defaults to one file.</summary>
    internal const string ScopedFile = File + " Required for scope: file.";

    /// <summary>A <c>project</c>, by name or by its project file.</summary>
    internal const string Project = "A project name (Quartz.Core) or workspace-relative .csproj path.";

    /// <summary>The <c>project</c> of a tool whose <c>scope</c> can be a project.</summary>
    internal const string ScopedProject = Project + " Required for scope: project unless path is given.";

    /// <summary>The values a <c>scope</c> takes and what each needs; each tool says what it scopes.</summary>
    internal const string Scope = "file (default, needs path), project (needs project, or path to infer it), or solution.";

    /// <summary>The <c>line</c> a selection starts on.</summary>
    internal const string StartLine = "1-based start line.";

    /// <summary>The <c>col</c> a selection starts at.</summary>
    internal const string StartColumn = "1-based start column.";

    /// <summary>The <c>endLine</c> of a selection.</summary>
    internal const string EndLine = "1-based end line. Defaults to line.";

    /// <summary>The <c>endCol</c> of a selection.</summary>
    internal const string EndColumn = "1-based end column. Defaults to col.";

    /// <summary>The <c>maxResults</c> of a paged tool: how long its page is.</summary>
    internal const string PageSize = "How many results to report in this page. Default 100.";

    /// <summary>The <c>offset</c> of a paged tool: where its page starts.</summary>
    internal const string PageOffset = "How many results to skip, for paging. Default 0.";

    /// <summary>The <c>preview</c> every mutating tool takes (D62).</summary>
    internal const string Preview = "Return the diff and write nothing. Default false.";
}
