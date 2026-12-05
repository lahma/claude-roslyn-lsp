using System.Text.Json;

using ClaudeRoslynLsp.Edits;
using ClaudeRoslynLsp.Mcp.Engine;
using ClaudeRoslynLsp.Mcp.Models;
using ClaudeRoslynLsp.Mcp.Tools;
using ClaudeRoslynLsp.Tests.Mcp;

using ModelContextProtocol;

using NUnit.Framework;

namespace ClaudeRoslynLsp.Tests.Tools;

/// <summary>
/// <c>getCallHierarchy</c> (D125): one level of callers or callees, grouped by member, with the lines
/// the calls are on.
/// </summary>
/// <remarks>
/// The items are shaped as the pinned server sends them: a <c>data</c> payload the next request must
/// hand back verbatim, a display name with its parameter list, the containing type as <c>detail</c>,
/// and one copy per target framework of a multi-targeted project (C24) — the item and each call.
/// </remarks>
public class CallHierarchyTests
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

    private const string ProgramSource =
        "using System;\n"
        + "\n"
        + "namespace App;\n"
        + "\n"
        + "public static class Program\n"
        + "{\n"
        + "    public static void Main()\n"
        + "    {\n"
        + "        var calculator = new Core.Calculator();\n"
        + "        Console.WriteLine(calculator.Compute());\n"
        + "        Console.WriteLine(calculator.Compute() + calculator.Compute());\n"
        + "    }\n"
        + "}\n";

    /// <summary>A generated document (C69): nothing a model can open, and nothing this server lists as a caller.</summary>
    private const string GeneratedUri = "roslyn-source-generated://4a1c/Calls.g.cs?documentId=9f2e";

    /// <summary>A decompiled metadata file (C25).</summary>
    private const string ConsoleMetadataUri =
        "file:///C:/Users/someone/AppData/Local/Temp/MetadataAsSource/5f0e/DecompilationMetadataAsSourceFileProvider/9a1b/Console.cs";

    /// <summary>The paging test's callers, in an order that is not the one they are listed in.</summary>
    private static readonly string[] CallerNames = ["E", "C", "A", "D", "B"];

    private static CancellationToken Cancellation => TestContext.CurrentContext.CancellationToken;

    /// <summary>
    /// Callers come one entry per calling member, in file order, each with its name's position and the
    /// lines its calls are on — the duplicates a multi-targeted project sends folded away, a caller in
    /// generated source dropped and counted, and the item asked about handed back exactly as it came.
    /// </summary>
    [Test]
    public async Task CallersAreGroupedByCallingMemberWithTheirCallLines()
    {
        using var workspace = TempWorkspace.Create("calls-incoming");
        var (context, engine, files) = Solution(workspace);

        var compute = Item("Calculator.Compute()", files.Calculator, 4, 15, 22, "Core.Calculator", "net10.0");
        engine.CallHierarchyItems.Add(compute);
        engine.CallHierarchyItems.Add(compute with { Data = Data("netstandard2.0") });

        var callOnce = Item("Caller.CallOnce()", files.Caller, 4, 15, 23, "Core.Caller", "net10.0");
        var main = Item("Program.Main()", files.Program, 6, 23, 27, "App.Program", "net10.0");

        engine.IncomingCalls["Calculator.Compute()"] =
        [
            Incoming(callOnce, (7, 26)),
            Incoming(main, (9, 37), (10, 37), (10, 60)),
            Incoming(callOnce with { Data = Data("netstandard2.0") }, (7, 26)),
            new CallHierarchyIncomingCall
            {
                From = new CallHierarchyItem { Name = "Generated.Run()", Kind = 6, Uri = GeneratedUri, SelectionRange = Range(3, 20, 3, 23) },
                FromRanges = [Range(5, 8, 5, 15)],
            },
        ];

        var result = await SymbolTools.GetCallHierarchyAsync(context, "Calculator.Compute", cancellationToken: Cancellation);

        Assert.That(result.Status, Is.EqualTo(ToolStatus.Ok));
        Assert.That(result.Direction, Is.EqualTo("callers"));
        Assert.That(result.Symbol!.FullName, Is.EqualTo("Calculator.Compute"));
        Assert.That(result.TotalCount, Is.EqualTo(2));
        Assert.That(result.HasMore, Is.False);

        Assert.That(result.Calls!.Select(call => call.Path), Is.EqualTo(["App/Program.cs", "Core/Caller.cs"]));

        var first = result.Calls![0];
        Assert.That(first.Name, Is.EqualTo("Program.Main()"));
        Assert.That(first.Kind, Is.EqualTo("method"));
        Assert.That(first.Container, Is.EqualTo("App.Program"));
        Assert.That((first.Line, first.Column), Is.EqualTo((7, 24)));
        Assert.That(first.External, Is.Null);
        Assert.That(
            first.Sites,
            Is.EqualTo(new[]
            {
                new CallSite(10, "Console.WriteLine(calculator.Compute());"),
                new CallSite(11, "Console.WriteLine(calculator.Compute() + calculator.Compute());"),
            }));

        Assert.That(result.Calls[1].Sites, Is.EqualTo(new[] { new CallSite(8, "return calculator.Compute();") }));
        Assert.That(result.Note, Contains.Substring("1 caller outside the workspace").Using(StringComparison.Ordinal));

        // One request for the two framework copies of the item, made with Roslyn's data as it came.
        Assert.That(engine.Calls.Count(call => call == nameof(FakeRoslynEngine.IncomingCallsAsync)), Is.EqualTo(1));
        Assert.That(engine.CallHierarchyRequests[0].Data!.Value.GetRawText(), Is.EqualTo(compute.Data!.Value.GetRawText()));
    }

    /// <summary>
    /// Callees are kept when they are outside the workspace — what a member calls in the base class
    /// library is part of what it does — marked external and without a path, and their call lines are
    /// read from the symbol's own file, in the order the body makes them.
    /// </summary>
    [Test]
    public async Task CalleesKeepTheExternalOnesAndQuoteTheSymbolsOwnLines()
    {
        using var workspace = TempWorkspace.Create("calls-outgoing");
        var (context, engine, files) = Solution(workspace);

        var main = Item("Program.Main()", files.Program, 6, 23, 27, "App.Program", "net10.0");
        engine.Symbols.Add(Symbol("Main", 6, files.Program, 6, 23, "in Program (project App (net10.0))"));
        engine.CallHierarchyItems.Add(main);

        engine.OutgoingCalls["Program.Main()"] =
        [
            new CallHierarchyOutgoingCall
            {
                To = new CallHierarchyItem
                {
                    Name = "Console.WriteLine(int)",
                    Kind = 6,
                    Detail = "System.Console",
                    Uri = ConsoleMetadataUri,
                    SelectionRange = Range(220, 23, 220, 32),
                },
                FromRanges = [Range(10, 16, 10, 25), Range(9, 16, 9, 25)],
            },
            new CallHierarchyOutgoingCall
            {
                To = Item("Calculator.Compute()", files.Calculator, 4, 15, 22, "Core.Calculator", "net10.0"),
                FromRanges = [Range(9, 37, 9, 44), Range(10, 37, 10, 44), Range(10, 60, 10, 67)],
            },
            new CallHierarchyOutgoingCall
            {
                To = Item("Calculator.Calculator()", files.Calculator, 2, 20, 30, "Core.Calculator", "net10.0"),
                FromRanges = [Range(8, 25, 8, 46)],
            },
        ];

        var result = await SymbolTools.GetCallHierarchyAsync(context, "Program.Main", direction: "callees", cancellationToken: Cancellation);

        Assert.That(result.Direction, Is.EqualTo("callees"));
        Assert.That(result.TotalCount, Is.EqualTo(3));
        Assert.That(
            result.Calls!.Select(call => call.Name),
            Is.EqualTo(["Calculator.Calculator()", "Console.WriteLine(int)", "Calculator.Compute()"]));

        var console = result.Calls![1];
        Assert.That(console.External, Is.True);
        Assert.That(console.Path, Is.Null);
        Assert.That(console.Line, Is.Null);
        Assert.That(console.Container, Is.EqualTo("System.Console"));
        Assert.That(console.Sites!.Select(site => site.Line), Is.EqualTo([10, 11]));
        Assert.That(console.Sites![0].LineText, Is.EqualTo("Console.WriteLine(calculator.Compute());"));

        var compute = result.Calls[2];
        Assert.That(compute.Path, Is.EqualTo("Core/Calculator.cs"));
        Assert.That((compute.Line, compute.Column), Is.EqualTo((5, 16)));
        Assert.That(compute.Sites!.Select(site => site.Line), Is.EqualTo([10, 11]), "two calls on one line are one line");
    }

    /// <summary>
    /// A position on a call names the method called (D123), and the hierarchy is prepared at that
    /// method's declaration, because Roslyn prepares one only at a declaration's name and answers null
    /// at a call (C75).
    /// </summary>
    [Test]
    public async Task APositionOnACallIsPreparedAtTheDeclarationCalled()
    {
        using var workspace = TempWorkspace.Create("calls-position");
        var (context, engine, files) = Solution(workspace);

        engine.DocumentSymbols[WorkspacePathGuard.ToUri(files.Calculator)] =
        [
            new DocumentSymbolNode { Name = "Compute() : int", Kind = 6, Range = Range(4, 4, 7, 5), SelectionRange = Range(4, 15, 4, 22) },
        ];

        engine.Definition = (uri, position) => uri == WorkspacePathGuard.ToUri(files.Caller) && position is { Line: 7, Character: >= 26 and <= 33 }
            ? [new LspLocation { Uri = WorkspacePathGuard.ToUri(files.Calculator), Range = Range(4, 15, 4, 22) }]
            : null;

        var result = await SymbolTools.GetCallHierarchyAsync(context, "Core/Caller.cs:8:27", cancellationToken: Cancellation);

        Assert.That(result.Symbol!.Path, Is.EqualTo("Core/Calculator.cs"));
        Assert.That(engine.CallHierarchyAt!.Uri, Is.EqualTo(WorkspacePathGuard.ToUri(files.Calculator)));
        Assert.That(engine.CallHierarchyAt.Range.Start, Is.EqualTo(new LspPosition { Line = 4, Character = 15 }));
    }

    /// <summary>An empty list of callers says so, because on its own it reads as "this is unused".</summary>
    [Test]
    public async Task NothingCallingItSaysSo()
    {
        using var workspace = TempWorkspace.Create("calls-none");
        var (context, engine, files) = Solution(workspace);
        engine.CallHierarchyItems.Add(Item("Calculator.Compute()", files.Calculator, 4, 15, 22, "Core.Calculator", "net10.0"));

        var result = await SymbolTools.GetCallHierarchyAsync(context, "Calculator.Compute", cancellationToken: Cancellation);

        Assert.That(result.TotalCount, Is.Zero);
        Assert.That(result.Calls, Is.Empty);
        Assert.That(result.Note, Contains.Substring("Nothing in the workspace calls it").Using(StringComparison.Ordinal));
    }

    /// <summary>A symbol Roslyn has no hierarchy for — a type, a local — is an answer that says so, not an empty list.</summary>
    [Test]
    public async Task NoHierarchyAtThePositionSaysSo()
    {
        using var workspace = TempWorkspace.Create("calls-no-item");
        var (context, engine, _) = Solution(workspace);

        var result = await SymbolTools.GetCallHierarchyAsync(context, "Calculator.Compute", cancellationToken: Cancellation);

        Assert.That(result.Status, Is.EqualTo(ToolStatus.Ok));
        Assert.That(result.Note, Contains.Substring("no call hierarchy").Using(StringComparison.Ordinal));
        Assert.That(engine.Calls, Does.Not.Contain(nameof(FakeRoslynEngine.IncomingCallsAsync)));
    }

    /// <summary>Paged with the same words and meaning as <c>findReferences</c>.</summary>
    [Test]
    public async Task CallersArePagedLikeReferences()
    {
        using var workspace = TempWorkspace.Create("calls-paging");
        var (context, engine, files) = Solution(workspace);
        engine.CallHierarchyItems.Add(Item("Calculator.Compute()", files.Calculator, 4, 15, 22, "Core.Calculator", "net10.0"));

        engine.IncomingCalls["Calculator.Compute()"] = [.. CallerNames.Select(name =>
        {
            var file = workspace.File_($"Core/{name}.cs", $"namespace Core;\n\npublic static class {name}\n{{\n    public static int Run() => new Calculator().Compute();\n}}\n");
            return Incoming(Item($"{name}.Run()", file, 4, 22, 25, $"Core.{name}", "net10.0"), (4, 47));
        })];

        var page = await SymbolTools.GetCallHierarchyAsync(context, "Calculator.Compute", maxResults: 2, offset: 2, cancellationToken: Cancellation);

        Assert.That(page.TotalCount, Is.EqualTo(5));
        Assert.That(page.Offset, Is.EqualTo(2));
        Assert.That(page.HasMore, Is.True);
        Assert.That(page.Calls!.Select(call => call.Path), Is.EqualTo(["Core/C.cs", "Core/D.cs"]));
    }

    /// <summary>
    /// A page over the result budget is cut like any other page (D116): under the limit, marked as
    /// having more, and naming the offset the next page starts at.
    /// </summary>
    [Test]
    public async Task APageOverTheBudgetIsCutAndNamesTheNextOffset()
    {
        using var workspace = TempWorkspace.Create("calls-budget");
        var (context, engine, files) = Solution(workspace);
        engine.CallHierarchyItems.Add(Item("Calculator.Compute()", files.Calculator, 4, 15, 22, "Core.Calculator", "net10.0"));

        engine.IncomingCalls["Calculator.Compute()"] = [.. Enumerable.Range(0, 1000).Select(index =>
            Incoming(
                Item($"Generated{index:D4}.SomeRatherLongMemberNameThatCallsCompute()", Path.Combine(workspace.Root, "Core", $"Caller{index:D4}.cs"), 4, 22, 25, $"Core.Generated{index:D4}", "net10.0"),
                (6, 8),
                (7, 8)))];

        var page = await SymbolTools.GetCallHierarchyAsync(context, "Calculator.Compute", maxResults: 1000, cancellationToken: Cancellation);

        Assert.That(ResultBudget.Measure(page), Is.LessThanOrEqualTo(ResultBudget.MaxCharacters));
        Assert.That(page.TotalCount, Is.EqualTo(1000));
        Assert.That(page.HasMore, Is.True);
        Assert.That(page.Calls!.Count, Is.GreaterThan(0).And.LessThan(1000));
        Assert.That(
            page.Note,
            Contains.Substring($"call again with offset: {page.Calls.Count} for the next page").Using(StringComparison.Ordinal));
    }

    /// <summary>A direction that is neither is refused with the two that are.</summary>
    [Test]
    public async Task AnUnknownDirectionIsRefused()
    {
        using var workspace = TempWorkspace.Create("calls-direction");
        var (context, _, _) = Solution(workspace);

        var exception = await Assert.ThrowsAsync<McpException>(
            () => SymbolTools.GetCallHierarchyAsync(context, "Calculator.Compute", direction: "up", cancellationToken: Cancellation));

        Assert.That(exception!.Message, Contains.Substring("callers or callees").Using(StringComparison.Ordinal));
    }

    private static (RoslynToolContext Context, FakeRoslynEngine Engine, Files Files) Solution(TempWorkspace workspace)
    {
        var files = new Files(
            workspace.File_("Core/Calculator.cs", CalculatorSource),
            workspace.File_("Core/Caller.cs", CallerSource),
            workspace.File_("App/Program.cs", ProgramSource));

        var (context, engine) = ToolTestHost.CreateContext(workspace);
        engine.Symbols.Add(Symbol("Compute", 6, files.Calculator, 4, 15, "in Calculator (project Core (net10.0, netstandard2.0))"));

        return (context, engine, files);
    }

    private static CallHierarchyItem Item(string name, string path, int line, int character, int endCharacter, string detail, string framework) => new()
    {
        Name = name,
        Kind = 6,
        Detail = detail,
        Uri = WorkspacePathGuard.ToUri(path),
        Range = Range(line, 4, line + 3, 5),
        SelectionRange = Range(line, character, line, endCharacter),
        Data = Data(framework),
    };

    /// <summary>A <c>data</c> payload shaped as Roslyn's, differing per target framework only in its project id.</summary>
    private static JsonElement Data(string framework) =>
        JsonDocument.Parse($$$"""{"SymbolKeyData":"7 \"C#\" (M \"Compute\" 0)","ProjectGuid":"{{{framework}}}-049edba0","TextDocument":{"uri":"file:///w"}}""").RootElement.Clone();

    private static CallHierarchyIncomingCall Incoming(CallHierarchyItem from, params (int Line, int Character)[] calls) => new()
    {
        From = from,
        FromRanges = [.. calls.Select(call => Range(call.Line, call.Character, call.Line, call.Character + 7))],
    };

    private static LspRange Range(int line, int character, int endLine, int endCharacter) => new()
    {
        Start = new LspPosition { Line = line, Character = character },
        End = new LspPosition { Line = endLine, Character = endCharacter },
    };

    private static SymbolInformation Symbol(string name, int kind, string path, int line, int character, string container) => new()
    {
        Name = name,
        Kind = kind,
        ContainerName = container,
        Location = new LspLocation { Uri = WorkspacePathGuard.ToUri(path), Range = Range(line, character, line, character + name.Length) },
    };

    private sealed record Files(string Calculator, string Caller, string Program);
}
