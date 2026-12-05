using ClaudeRoslynLsp.Edits;
using ClaudeRoslynLsp.Mcp.Engine;
using ClaudeRoslynLsp.Mcp.Models;
using ClaudeRoslynLsp.Mcp.Tools;
using ClaudeRoslynLsp.Tests.Mcp;

using ModelContextProtocol;

using NUnit.Framework;

namespace ClaudeRoslynLsp.Tests.Tools;

/// <summary>
/// A <c>path:line:col</c> address names the symbol at that position — on a usage, the symbol used
/// there, not the declaration the usage sits in (D123).
/// </summary>
/// <remarks>
/// <para>
/// Until D123 every position was snapped to the innermost <c>documentSymbol</c> node around it, and
/// that node's name was what every tool then asked Roslyn about. A position on the call to
/// <c>Compute()</c> inside <c>CallOnce()</c> therefore meant <c>CallOnce</c>: <c>findReferences</c>
/// listed the wrong symbol's references, and <c>renameSymbol</c> renamed the wrong method and wrote it
/// to disk. Nothing tested a position on a usage.
/// </para>
/// <para>
/// The answers are shaped as Roslyn's: <c>documentSymbol</c> nodes whose <c>range</c> is the whole
/// declaration and whose <c>selectionRange</c> is its name, a method named with its parameter list,
/// and <c>textDocument/definition</c> answering a <c>Location[]</c> (D14 declares no link support) at
/// a name and nothing at all on whitespace, a keyword or a modifier.
/// </para>
/// </remarks>
public class PositionAddressTests
{
    private const string CalculatorSource =
        "namespace Core;\n"
        + "\n"
        + "public sealed class Calculator\n"
        + "{\n"
        + "    public int Compute()\n"
        + "    {\n"
        + "        return 21 * 2;\n"
        + "    }\n"
        + "}\n";

    private const string CallerSource =
        "namespace Core;\n"
        + "\n"
        + "public sealed class Caller\n"
        + "{\n"
        + "    public int CallOnce()\n"
        + "    {\n"
        + "        var calculator = new Calculator();\n"
        + "        return calculator.Compute();\n"
        + "    }\n"
        + "}\n";

    private const string PrinterSource =
        "using System;\n"
        + "\n"
        + "namespace Core;\n"
        + "\n"
        + "public static class Printer\n"
        + "{\n"
        + "    public static void Print()\n"
        + "    {\n"
        + "        Console.WriteLine(42);\n"
        + "    }\n"
        + "}\n";

    private const string ShapeSource =
        "namespace Core;\n"
        + "\n"
        + "public interface IShape\n"
        + "{\n"
        + "    double Area();\n"
        + "}\n";

    /// <summary>The call to <c>Compute()</c> inside <c>CallOnce()</c>: <c>Core/Caller.cs:8:27</c>.</summary>
    private const string CallSite = "Core/Caller.cs:8:27";

    /// <summary>A decompiled metadata file (C25): a real path, outside the workspace.</summary>
    private const string ConsoleMetadataUri =
        "file:///C:/Users/someone/AppData/Local/Temp/MetadataAsSource/5f0e/DecompilationMetadataAsSourceFileProvider/9a1b/Console.cs";

    private static CancellationToken Cancellation => TestContext.CurrentContext.CancellationToken;

    /// <summary>
    /// The bug: <c>findReferences</c> at a call site listed the references of the method the call is
    /// in. It asks Roslyn at the caller's own position now, which is where Roslyn resolves the symbol
    /// under the caret.
    /// </summary>
    [Test]
    public async Task FindReferencesAtACallSiteAsksAboutTheMethodCalled()
    {
        using var workspace = TempWorkspace.Create("position-references");
        var (context, engine, files) = Solution(workspace);

        var result = await SymbolTools.FindReferencesAsync(context, CallSite, cancellationToken: Cancellation);

        Assert.That(result.Status, Is.EqualTo(ToolStatus.Ok));
        Assert.That(engine.ReferencesAt!.Uri, Is.EqualTo(Uri(files.Caller)));
        Assert.That(engine.ReferencesAt.Range.Start, Is.EqualTo(Zero(7, 26)), "asked at CallOnce's name, not at the call");
    }

    /// <summary>
    /// The worse half of the bug: a rename at a call site renamed the method the call is in, and wrote
    /// it to disk.
    /// </summary>
    [Test]
    public async Task RenameAtACallSiteRenamesTheMethodCalled()
    {
        using var workspace = TempWorkspace.Create("position-rename");
        var (context, engine, files) = Solution(workspace);

        await EditTools.RenameSymbolAsync(context, CallSite, "Evaluate", preview: true, cancellationToken: Cancellation);

        Assert.That(engine.PrepareRenameAt!.Range.Start, Is.EqualTo(Zero(7, 26)));
        Assert.That(engine.RenameAt!.Uri, Is.EqualTo(Uri(files.Caller)));
        Assert.That(engine.RenameAt.Range.Start, Is.EqualTo(Zero(7, 26)), "renamed CallOnce, not Compute");
        Assert.That(engine.RequestedNewName, Is.EqualTo("Evaluate"));
    }

    /// <summary>
    /// <c>resolveSymbol</c> at a call site describes the method called — its own file, its kind, its
    /// declaration line — and its signature is Roslyn's hover where the caller pointed.
    /// </summary>
    [Test]
    public async Task ResolveSymbolAtACallSiteReportsTheDeclarationCalled()
    {
        using var workspace = TempWorkspace.Create("position-resolve");
        var (context, engine, files) = Solution(workspace);
        engine.Hover = "int Calculator.Compute()";

        var result = await SymbolTools.ResolveSymbolAsync(context, CallSite, cancellationToken: Cancellation);

        Assert.That(result.Matches, Has.Count.EqualTo(1));
        var match = result.Matches![0];

        Assert.That(match.Name, Is.EqualTo("Compute()"));
        Assert.That(match.Kind, Is.EqualTo("method"));
        Assert.That(match.Path, Is.EqualTo("Core/Calculator.cs"));
        Assert.That((match.Line, match.Column, match.EndLine, match.EndColumn), Is.EqualTo((5, 16, 5, 23)));
        Assert.That(match.Signature, Is.EqualTo("int Calculator.Compute()"));
        Assert.That(result.Note, Is.Null);

        Assert.That(engine.HoverAt!.Uri, Is.EqualTo(Uri(files.Caller)));
        Assert.That(engine.HoverAt.Range.Start, Is.EqualTo(Zero(7, 26)));
    }

    /// <summary>
    /// A local has no <c>documentSymbol</c> node of its own, so the address used to mean the method it
    /// is declared in. It means the local now — its declaration, named off its line — and the hover
    /// where the caller pointed is what says its type, which is the question for a <c>var</c>.
    /// </summary>
    [Test]
    public async Task ALocalIsReportedAtItsOwnDeclarationWithItsType()
    {
        using var workspace = TempWorkspace.Create("position-local");
        var (context, engine, files) = Solution(workspace);
        engine.Hover = "(local variable) Calculator calculator";

        var result = await SymbolTools.ResolveSymbolAsync(context, "Core/Caller.cs:8:16", cancellationToken: Cancellation);

        var match = result.Matches!.Single();

        Assert.That(match.Name, Is.EqualTo("calculator"));
        Assert.That(match.Path, Is.EqualTo("Core/Caller.cs"));
        Assert.That((match.Line, match.Column, match.EndColumn), Is.EqualTo((7, 13, 23)));
        Assert.That(match.Signature, Is.EqualTo("(local variable) Calculator calculator"));
        Assert.That(engine.HoverAt!.Range.Start, Is.EqualTo(Zero(7, 15)));

        // And findReferences on it asks about the local, not about CallOnce.
        await SymbolTools.FindReferencesAsync(context, "Core/Caller.cs:8:16", cancellationToken: Cancellation);
        Assert.That(engine.ReferencesAt!.Range.Start, Is.EqualTo(Zero(7, 15)));
        Assert.That(engine.ReferencesAt.Uri, Is.EqualTo(Uri(files.Caller)));
    }

    /// <summary>
    /// A keyword, whitespace or a modifier inside a declaration names nothing of its own — Roslyn
    /// finds no definition there — so the address still means the declaration around it.
    /// </summary>
    [TestCase("Core/Caller.cs:8:9")]
    [TestCase("Core/Caller.cs:8:2")]
    [TestCase("Core/Caller.cs:5:6")]
    public async Task NothingDefinedThereMeansTheEnclosingDeclaration(string address)
    {
        using var workspace = TempWorkspace.Create("position-keyword");
        var (context, engine, files) = Solution(workspace);

        await SymbolTools.FindReferencesAsync(context, address, cancellationToken: Cancellation);

        Assert.That(engine.Calls, Does.Contain(nameof(FakeRoslynEngine.DefinitionAsync)));
        Assert.That(engine.ReferencesAt!.Uri, Is.EqualTo(Uri(files.Caller)));
        Assert.That(engine.ReferencesAt.Range.Start, Is.EqualTo(Zero(4, 15)), "CallOnce's name");
    }

    /// <summary>
    /// On a declaration's own name there is nothing to ask: the address is that declaration, as it
    /// always was, and Roslyn is not asked for a definition it would only answer with itself.
    /// </summary>
    [Test]
    public async Task ADeclarationsNameIsThatDeclarationWithoutAskingForADefinition()
    {
        using var workspace = TempWorkspace.Create("position-declaration");
        var (context, engine, _) = Solution(workspace);

        await SymbolTools.FindReferencesAsync(context, "Core/Calculator.cs:5:18", cancellationToken: Cancellation);

        Assert.That(engine.ReferencesAt!.Range.Start, Is.EqualTo(Zero(4, 15)));
        Assert.That(engine.Calls, Does.Not.Contain(nameof(FakeRoslynEngine.DefinitionAsync)));
    }

    /// <summary>
    /// The start of a declaration's range is where the <c>LSP</c> tool's <c>documentSymbol</c> points,
    /// and on an interface member with no modifier that is its return type — which Roslyn defines, in
    /// a referenced assembly. The address still means the declaration that starts there, or every
    /// position the <c>LSP</c> tool reports for such a member would mean <c>System.Double</c>.
    /// </summary>
    [Test]
    public async Task TheStartOfADeclarationMeansThatDeclaration()
    {
        using var workspace = TempWorkspace.Create("position-range-start");
        var (context, engine, files) = Solution(workspace);

        await SymbolTools.FindReferencesAsync(context, "Core/IShape.cs:5:5", cancellationToken: Cancellation);

        Assert.That(engine.ReferencesAt!.Uri, Is.EqualTo(Uri(files.Shape)));
        Assert.That(engine.ReferencesAt.Range.Start, Is.EqualTo(Zero(4, 11)), "Area's name, not System.Double");
        Assert.That(engine.Calls, Does.Not.Contain(nameof(FakeRoslynEngine.DefinitionAsync)));
    }

    /// <summary>
    /// A symbol declared in a referenced assembly has no declaration here to describe: the name is
    /// read off the caller's line, the position stays the caller's, and the note says where the symbol
    /// lives — while <c>findReferences</c> still asks Roslyn about it, which is what the caller wanted.
    /// </summary>
    [Test]
    public async Task ASymbolDeclaredOutsideTheWorkspaceIsNamedFromTheLine()
    {
        using var workspace = TempWorkspace.Create("position-outside");
        var (context, engine, files) = Solution(workspace);
        engine.Hover = "void Console.WriteLine(int value)";

        var resolved = await SymbolTools.ResolveSymbolAsync(context, "Core/Printer.cs:9:18", cancellationToken: Cancellation);
        var match = resolved.Matches!.Single();

        Assert.That(match.Name, Is.EqualTo("WriteLine"));
        Assert.That(match.Path, Is.EqualTo("Core/Printer.cs"));
        Assert.That((match.Line, match.Column), Is.EqualTo((9, 18)));
        Assert.That(match.Signature, Is.EqualTo("void Console.WriteLine(int value)"));
        Assert.That(resolved.Note, Contains.Substring("outside the workspace").Using(StringComparison.Ordinal));

        await SymbolTools.FindReferencesAsync(context, "Core/Printer.cs:9:18", cancellationToken: Cancellation);
        Assert.That(engine.ReferencesAt!.Uri, Is.EqualTo(Uri(files.Printer)));
        Assert.That(engine.ReferencesAt.Range.Start, Is.EqualTo(Zero(8, 17)));

        var exception = await Assert.ThrowsAsync<McpException>(
            () => SymbolTools.GetTypeMembersAsync(context, "Core/Printer.cs:9:10", cancellationToken: Cancellation));

        Assert.That(exception!.Message, Contains.Substring("outside the workspace").Using(StringComparison.Ordinal));
    }

    /// <summary>
    /// <c>getTypeMembers</c> on a usage of a type lists that type — the one the caller pointed at — and
    /// not whatever declaration the usage happens to sit in.
    /// </summary>
    [Test]
    public async Task GetTypeMembersOnAUsageOfATypeListsThatType()
    {
        using var workspace = TempWorkspace.Create("position-type-usage");
        var (context, _, _) = Solution(workspace);

        var result = await SymbolTools.GetTypeMembersAsync(context, "Core/Caller.cs:7:35", cancellationToken: Cancellation);

        Assert.That(result.Type!.Path, Is.EqualTo("Core/Calculator.cs"));
        Assert.That(result.Type.Kind, Is.EqualTo("class"));
        Assert.That(result.Members!.Select(member => member.Name), Is.EqualTo(["Compute()"]));
    }

    /// <summary>
    /// Four files and the answers Roslyn gives about them: a calculator, a caller with a local and a
    /// call, a printer calling into the base class library, and an interface member with no modifier.
    /// </summary>
    /// <param name="workspace">The workspace to write the files into.</param>
    private static (RoslynToolContext Context, FakeRoslynEngine Engine, Files Files) Solution(TempWorkspace workspace)
    {
        var files = new Files(
            workspace.File_("Core/Calculator.cs", CalculatorSource),
            workspace.File_("Core/Caller.cs", CallerSource),
            workspace.File_("Core/Printer.cs", PrinterSource),
            workspace.File_("Core/IShape.cs", ShapeSource));

        var (context, engine) = ToolTestHost.CreateContext(workspace);

        engine.DocumentSymbols[Uri(files.Calculator)] =
        [
            Node("Core", 3, (0, 0), (8, 1), (0, 10), (0, 14),
                Node("Calculator", 5, (2, 0), (8, 1), (2, 20), (2, 30),
                    Node("Compute()", 6, (4, 4), (7, 5), (4, 15), (4, 22)))),
        ];

        engine.DocumentSymbols[Uri(files.Caller)] =
        [
            Node("Core", 3, (0, 0), (9, 1), (0, 10), (0, 14),
                Node("Caller", 5, (2, 0), (9, 1), (2, 20), (2, 26),
                    Node("CallOnce()", 6, (4, 4), (8, 5), (4, 15), (4, 23)))),
        ];

        engine.DocumentSymbols[Uri(files.Printer)] =
        [
            Node("Core", 3, (2, 0), (10, 1), (2, 10), (2, 14),
                Node("Printer", 5, (4, 0), (10, 1), (4, 20), (4, 27),
                    Node("Print()", 6, (6, 4), (9, 5), (6, 23), (6, 28)))),
        ];

        engine.DocumentSymbols[Uri(files.Shape)] =
        [
            Node("Core", 3, (0, 0), (5, 1), (0, 10), (0, 14),
                Node("IShape", 11, (2, 0), (5, 1), (2, 17), (2, 23),
                    Node("Area()", 6, (4, 4), (4, 18), (4, 11), (4, 15)))),
        ];

        // What Roslyn's definition handler answers: the name of the declaration a name refers to, and
        // nothing on whitespace, a keyword or a modifier.
        engine.Definition = (uri, position) =>
        {
            if (uri == Uri(files.Caller))
            {
                return (position.Line, position.Character) switch
                {
                    (6, >= 29 and <= 39) => [Location(files.Calculator, 2, 20, 2, 30)],
                    (7, >= 15 and <= 25) => [Location(files.Caller, 6, 12, 6, 22)],
                    (7, >= 26 and <= 33) => [Location(files.Calculator, 4, 15, 4, 22)],
                    _ => null,
                };
            }

            if (uri == Uri(files.Printer))
            {
                return (position.Line, position.Character) switch
                {
                    (8, >= 8 and <= 15) => [new LspLocation { Uri = ConsoleMetadataUri, Range = Range(14, 20, 14, 27) }],
                    (8, >= 16 and <= 25) => [new LspLocation { Uri = ConsoleMetadataUri, Range = Range(220, 23, 220, 32) }],
                    _ => null,
                };
            }

            // The interface member's return type, which is where its range starts.
            return uri == Uri(files.Shape) && position.Line == 4 && position.Character is >= 4 and <= 10
                ? [new LspLocation { Uri = ConsoleMetadataUri.Replace("Console.cs", "Double.cs", StringComparison.Ordinal), Range = Range(9, 20, 9, 26) }]
                : null;
        };

        return (context, engine, files);
    }

    private static string Uri(string path) => WorkspacePathGuard.ToUri(path);

    private static LspPosition Zero(int line, int character) => new() { Line = line, Character = character };

    private static LspRange Range(int line, int character, int endLine, int endCharacter) =>
        new() { Start = Zero(line, character), End = Zero(endLine, endCharacter) };

    private static LspLocation Location(string path, int line, int character, int endLine, int endCharacter) =>
        new() { Uri = Uri(path), Range = Range(line, character, endLine, endCharacter) };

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

    /// <summary>The four files' absolute paths.</summary>
    private sealed record Files(string Calculator, string Caller, string Printer, string Shape);
}
