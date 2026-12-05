using System.Text;

using ClaudeRoslynLsp.Edits;
using ClaudeRoslynLsp.Mcp.Engine;
using ClaudeRoslynLsp.Mcp.Models;
using ClaudeRoslynLsp.Mcp.Tools;
using ClaudeRoslynLsp.Tests.Mcp;

using ModelContextProtocol;

using NUnit.Framework;

namespace ClaudeRoslynLsp.Tests.Tools;

/// <summary>
/// <c>getSymbolSource</c> (D124): one declaration's lines, with what is written above it, cut at whole
/// lines when it is long.
/// </summary>
/// <remarks>
/// The <c>documentSymbol</c> ranges are shaped as the pinned server sends them for C# (C74): a member's
/// range is its syntax node — its attributes included, its doc comment not — and a field's is its
/// declarator alone.
/// </remarks>
public class SymbolSourceTests
{
    private const string CalculatorSource =
        "using System;\n"
        + "\n"
        + "namespace Core;\n"
        + "\n"
        + "public sealed class Calculator\n"
        + "{\n"
        + "    /// <summary>A count.</summary>\n"
        + "    [NonSerialized]\n"
        + "    private int _count = 1;\n"
        + "\n"
        + "    /// <summary>The answer.</summary>\n"
        + "    [Obsolete(\"Use Answer.\")]\n"
        + "    public int Compute()\n"
        + "    {\n"
        + "        var doubled = _count * 2;\n"
        + "        return doubled * 21;\n"
        + "    }\n"
        + "}\n";

    private static CancellationToken Cancellation => TestContext.CurrentContext.CancellationToken;

    /// <summary>
    /// A method comes with its doc comment, which Roslyn's range leaves out, and its attribute, which
    /// the range already covers — verbatim, indentation included.
    /// </summary>
    [Test]
    public async Task AMethodComesWithItsDocCommentAndItsAttributes()
    {
        using var workspace = TempWorkspace.Create("source-method");
        var (context, _, _) = Calculator(workspace);

        var result = await SymbolTools.GetSymbolSourceAsync(context, "Calculator.Compute", cancellationToken: Cancellation);

        Assert.That(result.Status, Is.EqualTo(ToolStatus.Ok));
        Assert.That(result.Name, Is.EqualTo("Calculator.Compute"));
        Assert.That(result.Kind, Is.EqualTo("method"));
        Assert.That(result.Path, Is.EqualTo("Core/Calculator.cs"));
        Assert.That((result.StartLine, result.EndLine), Is.EqualTo((11, 17)));
        Assert.That(result.HasMore, Is.False);
        Assert.That(result.Note, Is.Null);
        Assert.That(
            result.Text,
            Is.EqualTo(
                "    /// <summary>The answer.</summary>\n"
                + "    [Obsolete(\"Use Answer.\")]\n"
                + "    public int Compute()\n"
                + "    {\n"
                + "        var doubled = _count * 2;\n"
                + "        return doubled * 21;\n"
                + "    }"));
    }

    /// <summary>
    /// A field's range is its declarator alone, so its modifiers, type and semicolon come back by
    /// reading whole lines, and its attribute and doc comment by reading upward.
    /// </summary>
    [Test]
    public async Task AFieldsDeclaratorIsWidenedToItsWholeDeclaration()
    {
        using var workspace = TempWorkspace.Create("source-field");
        var (context, _, _) = Calculator(workspace);

        var result = await SymbolTools.GetSymbolSourceAsync(context, "Calculator._count", cancellationToken: Cancellation);

        Assert.That(result.Kind, Is.EqualTo("field"));
        Assert.That((result.StartLine, result.EndLine), Is.EqualTo((7, 9)));
        Assert.That(
            result.Text,
            Is.EqualTo("    /// <summary>A count.</summary>\n    [NonSerialized]\n    private int _count = 1;"));
    }

    /// <summary>
    /// Roslyn's ranges are measured against the text it holds, so a document a client has open is
    /// read from that text rather than from the disk (D112's question, asked the same way).
    /// </summary>
    [Test]
    public async Task TheTextAClientHoldsOpenIsTheTextRead()
    {
        using var workspace = TempWorkspace.Create("source-open");
        var (context, engine, file) = Calculator(workspace);
        engine.ClientTexts[WorkspacePathGuard.ToUri(file)] = CalculatorSource.Replace("doubled * 21", "doubled * 20", StringComparison.Ordinal);

        var result = await SymbolTools.GetSymbolSourceAsync(context, "Calculator.Compute", cancellationToken: Cancellation);

        Assert.That(result.Text, Contains.Substring("return doubled * 20;").Using(StringComparison.Ordinal));
    }

    /// <summary>
    /// A declaration over the result budget is cut at a whole line, says so with the offset to read on
    /// from, and the pages read that way put the whole declaration back together (D116).
    /// </summary>
    [Test]
    public async Task ALongDeclarationIsCutAtWholeLinesAndOffsetReadsOn()
    {
        using var workspace = TempWorkspace.Create("source-long");

        var lines = new List<string> { "namespace Core;", "", "public static class Table", "{", "    public static int[] Values() =>", "    [" };

        for (var index = 0; index < 3000; index++)
        {
            lines.Add($"        {index:D6}, // a row of the table, long enough to matter");
        }

        lines.Add("    ];");
        lines.Add("}");

        var file = workspace.File_("Core/Table.cs", string.Join("\n", lines) + "\n");
        var (context, engine) = ToolTestHost.CreateContext(workspace);

        engine.Symbols.Add(Symbol("Values", 6, file, 4, 24, "in Table (project Core (net10.0))"));
        engine.DocumentSymbols[WorkspacePathGuard.ToUri(file)] =
        [
            Node("Table", 5, (2, 0), (lines.Count - 1, 1), (2, 20), (2, 25),
                Node("Values() : int[]", 6, (4, 4), (lines.Count - 2, 6), (4, 24), (4, 30))),
        ];

        var pages = new List<SymbolSourceResult>();
        var offset = 0;

        do
        {
            var page = await SymbolTools.GetSymbolSourceAsync(context, "Table.Values", offset: offset, cancellationToken: Cancellation);
            pages.Add(page);

            Assert.That(ResultBudget.Measure(page), Is.LessThanOrEqualTo(ResultBudget.MaxCharacters));

            if (!page.HasMore)
            {
                break;
            }

            Assert.That(page.Note, Contains.Substring("call again with offset:").Using(StringComparison.Ordinal));
            offset += page.Text!.Split('\n').Length;
        }
        while (pages.Count < 10);

        Assert.That(pages, Has.Count.GreaterThan(1), "a 3,000-line declaration should not fit in one answer");
        Assert.That(pages.Select(page => page.Offset), Is.Ordered.Ascending);
        Assert.That(
            string.Join("\n", pages.Select(page => page.Text)),
            Is.EqualTo(string.Join("\n", lines.Skip(4).Take(lines.Count - 5))));
    }

    /// <summary>An offset past the declaration's end answers no text, and says how long it is.</summary>
    [Test]
    public async Task AnOffsetPastTheEndSaysHowLongTheDeclarationIs()
    {
        using var workspace = TempWorkspace.Create("source-past");
        var (context, _, _) = Calculator(workspace);

        var result = await SymbolTools.GetSymbolSourceAsync(context, "Calculator.Compute", offset: 50, cancellationToken: Cancellation);

        Assert.That(result.Text, Is.Empty);
        Assert.That(result.HasMore, Is.False);
        Assert.That(result.Note, Contains.Substring("past the end").Using(StringComparison.Ordinal));
    }

    /// <summary>
    /// A local has no declaration of its own in the outline: the error says so, names the tools that
    /// answer about it, and gives the position of the declaration it is in.
    /// </summary>
    [Test]
    public async Task ALocalHasNoDeclarationOfItsOwn()
    {
        using var workspace = TempWorkspace.Create("source-local");
        var (context, engine, file) = Calculator(workspace);

        // The local `doubled`, used on line 16 and declared on line 15.
        engine.Definition = (_, position) => position is { Line: 15, Character: >= 15 and <= 22 }
            ? [new LspLocation { Uri = WorkspacePathGuard.ToUri(file), Range = Range(14, 12, 14, 19) }]
            : null;

        var exception = await Assert.ThrowsAsync<McpException>(
            () => SymbolTools.GetSymbolSourceAsync(context, "Core/Calculator.cs:16:17", cancellationToken: Cancellation));

        Assert.That(exception!.Message, Contains.Substring("no declaration of its own for 'doubled'").Using(StringComparison.Ordinal));
        Assert.That(exception.Message, Contains.Substring("resolveSymbol").Using(StringComparison.Ordinal));
        Assert.That(exception.Message, Contains.Substring("Core/Calculator.cs:13:16").Using(StringComparison.Ordinal));
    }

    /// <summary>
    /// A member a source generator wrote has no file in the workspace: the answer says where it is —
    /// the generated document by its hint name — and invents no path (C69).
    /// </summary>
    [Test]
    public async Task AGeneratedDeclarationSaysWhereItIs()
    {
        using var workspace = TempWorkspace.Create("source-generated");
        var (context, engine, _) = Calculator(workspace);

        engine.Definition = (_, position) => position is { Line: 14, Character: >= 8 and <= 11 }
            ? [new LspLocation
            {
                Uri = "roslyn-source-generated://4a1c/RegexGenerator.g.cs?documentId=9f2e",
                Range = Range(30, 20, 30, 26),
            }]
            : null;

        var exception = await Assert.ThrowsAsync<McpException>(
            () => SymbolTools.GetSymbolSourceAsync(context, "Core/Calculator.cs:15:9", cancellationToken: Cancellation));

        Assert.That(exception!.Message, Contains.Substring("generated during the build (RegexGenerator.g.cs)").Using(StringComparison.Ordinal));
        Assert.That(exception.Message, Does.Not.Contain("roslyn-source-generated:"));
    }

    /// <summary>The parts of a partial class are each a candidate, and the answer is the usual ambiguity.</summary>
    [Test]
    public async Task EachPartOfAPartialTypeIsACandidate()
    {
        using var workspace = TempWorkspace.Create("source-partial");
        var first = workspace.File_("Core/Widget.cs", "namespace Core;\n\npublic partial class Widget\n{\n}\n");
        var second = workspace.File_("Core/Widget.Parts.cs", "namespace Core;\n\npublic partial class Widget\n{\n}\n");

        var (context, engine) = ToolTestHost.CreateContext(workspace);
        engine.Symbols.Add(Symbol("Widget", 5, first, 2, 21, "project Core (net10.0)"));
        engine.Symbols.Add(Symbol("Widget", 5, second, 2, 21, "Widget.Parts.cs - project Core (net10.0)"));

        var exception = await Assert.ThrowsAsync<McpException>(
            () => SymbolTools.GetSymbolSourceAsync(context, "Widget", cancellationToken: Cancellation));

        Assert.That(exception!.Message, Contains.Substring("Core/Widget.cs:3:22").Using(StringComparison.Ordinal));
        Assert.That(exception.Message, Contains.Substring("Core/Widget.Parts.cs:3:22").Using(StringComparison.Ordinal));
    }

    /// <summary>The extent rule on its own: doc comment and attribute lines above, nothing past a blank line.</summary>
    [Test]
    public void TheExtentStopsAtTheFirstLineThatIsNotWrittenAboveTheDeclaration()
    {
        var text = new StringBuilder()
            .Append("    [Fact]\n")
            .Append('\n')
            .Append("    /// <summary>One.</summary>\n")
            .Append("    /// <remarks>Two.</remarks>\n")
            .Append("    [Category(\"Live\")] // a trailing comment is not an attribute line\n")
            .Append("    [Test]\n")
            .Append("    public void Run() { }\n")
            .ToString();

        var (first, last) = DeclarationSource.Extent(new TextOffsets(text), Range(5, 4, 6, 25));

        Assert.That((first, last), Is.EqualTo((5, 6)), "the commented attribute line is where the walk stops");

        var (plain, _) = DeclarationSource.Extent(new TextOffsets(text.Replace(" // a trailing comment is not an attribute line", string.Empty, StringComparison.Ordinal)), Range(5, 4, 6, 25));

        Assert.That(plain, Is.EqualTo(2), "the doc comment and both attributes, and not the [Fact] past the blank line");
    }

    /// <summary>The calculator file, its outline as Roslyn sends it, and its two members by name.</summary>
    /// <param name="workspace">The workspace to write <c>Core/Calculator.cs</c> into.</param>
    private static (RoslynToolContext Context, FakeRoslynEngine Engine, string File) Calculator(TempWorkspace workspace)
    {
        var file = workspace.File_("Core/Calculator.cs", CalculatorSource);
        var (context, engine) = ToolTestHost.CreateContext(workspace);

        engine.Symbols.Add(Symbol("Compute", 6, file, 12, 15, "in Calculator (project Core (net10.0))"));
        engine.Symbols.Add(Symbol("_count", 8, file, 8, 16, "in Calculator (project Core (net10.0))"));

        engine.DocumentSymbols[WorkspacePathGuard.ToUri(file)] =
        [
            Node("Core", 3, (2, 0), (17, 1), (2, 10), (2, 14),
                Node("Calculator", 5, (4, 0), (17, 1), (4, 20), (4, 30),
                    Node("_count : int", 8, (8, 16), (8, 26), (8, 16), (8, 22)),
                    Node("Compute() : int", 6, (11, 4), (16, 5), (12, 15), (12, 22)))),
        ];

        return (context, engine, file);
    }

    private static LspRange Range(int line, int character, int endLine, int endCharacter) => new()
    {
        Start = new LspPosition { Line = line, Character = character },
        End = new LspPosition { Line = endLine, Character = endCharacter },
    };

    private static DocumentSymbolNode Node(
        string name,
        int kind,
        (int Line, int Character) start,
        (int Line, int Character) end,
        (int Line, int Character) selectionStart,
        (int Line, int Character) selectionEnd,
        params DocumentSymbolNode[] children) =>
        new()
        {
            Name = name,
            Kind = kind,
            Range = Range(start.Line, start.Character, end.Line, end.Character),
            SelectionRange = Range(selectionStart.Line, selectionStart.Character, selectionEnd.Line, selectionEnd.Character),
            Children = children.Length > 0 ? children : null,
        };

    private static SymbolInformation Symbol(string name, int kind, string path, int line, int character, string container) => new()
    {
        Name = name,
        Kind = kind,
        ContainerName = container,
        Location = new LspLocation { Uri = WorkspacePathGuard.ToUri(path), Range = Range(line, character, line, character + name.Length) },
    };
}
