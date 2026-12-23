using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;

using ClaudeRoslynLsp.Mcp.Engine;
using ClaudeRoslynLsp.Mcp.Models;
using ClaudeRoslynLsp.Mcp.Tools;

using NUnit.Framework;

namespace ClaudeRoslynLsp.Tests.Live;

/// <summary>
/// The MCP tools, against a <b>real</b> Roslyn and a real solution, through
/// <see cref="OwnedRoslynEngine"/>.
/// </summary>
/// <remarks>
/// <para>
/// Opt-in through <c>CLAUDE_ROSLYN_LSP_LIVE_TESTS=1</c>. What this adds over
/// <c>Tools/ToolBehaviourTests</c> is the half those cannot reach: those prove the judgement above
/// the engine seam against payloads transcribed from the WP0 spikes, and this proves the payloads
/// still describe the pinned server — that <c>workspace/diagnostic</c> really does report a closed
/// file once the compiler scope is raised (C14), that <c>codeAction/resolveFixAll</c> really accepts
/// the plain action's data (C20), that <c>Move type to X.cs</c> really resolves to a create followed
/// by edits into a file that does not exist yet (C21), and that a file written back after a rename
/// keeps its CRLF endings and its byte-order mark.
/// </para>
/// <para>
/// <b>One test method, run in phases (D59, D81).</b> Loading the solution is the expensive part and
/// several phases destroy what the others need — the fix-all deletes the using that the code-action
/// phase asks about, the rename changes the symbol the navigation phases resolve. NUnit promises no
/// order for tests within a class, so a sequence that must be a sequence is written as one.
/// </para>
/// <para>
/// Every phase prints its timing, and the run ends with the Roslyn process's working set. Those
/// numbers are the answer to "what does this cost", and they are the reason the phases report even
/// when they pass.
/// </para>
/// </remarks>
[Category("Live")]
public class McpToolsLiveTests : IDisposable
{
    /// <summary>
    /// The one MCP engine, over the class's own copy of the fixture, built once and loaded once.
    /// </summary>
    private static McpToolsLiveFixture _fixture = null!;

    private readonly TextWriter _output = TestContext.Out;

    public McpToolsLiveTests()
    {
        if (_fixture.Enabled)
        {
            _fixture.Relay.PointAt(new TestOutputLogger(_output, Microsoft.Extensions.Logging.LogLevel.Information));
        }
    }

    [OneTimeSetUp]
    public static async Task LoadWorkspaceAsync()
    {
        _fixture = new McpToolsLiveFixture();
        await _fixture.InitializeAsync();
    }

    [OneTimeTearDown]
    public static async Task ReleaseWorkspaceAsync() => await _fixture.DisposeAsync();

    private static CancellationToken Cancellation => TestContext.CurrentContext.CancellationToken;

    private static RoslynToolContext Context => _fixture.Context;

    /// <inheritdoc />
    public void Dispose()
    {
        _fixture.Relay.Detach();
        GC.SuppressFinalize(this);
    }

    /// <summary>Every tool, in the one order that lets them all run against one workspace.</summary>
    [Test]
    public async Task TheToolsAnswerFromARealRoslynAgainstARealSolution()
    {
        _fixture.SkipIfDisabled();

        _output.WriteLine($"acquisition                     {_fixture.AcquisitionElapsed.TotalSeconds:F1} s");
        _output.WriteLine($"workspace load                  {_fixture.LoadElapsed.TotalSeconds:F1} s");

        await StatusPhaseAsync();
        await NavigationPhaseAsync();
        await TypeByNamePhaseAsync();
        await ImplementationsPhaseAsync();
        await UsagePositionPhaseAsync();
        await SymbolSourcePhaseAsync();
        await CallHierarchyPhaseAsync();
        await DiagnosticsPhaseAsync();
        await CodeActionPhaseAsync();
        await RenamePhaseAsync();
        await OutsideEditPhaseAsync();
        await FixAllPhaseAsync();
        await MoveTypePhaseAsync();
        await FormatPhaseAsync();

        ReportWorkingSet();
    }

    /// <summary>The tool every "loading" note points at, once the workspace is loaded.</summary>
    private async Task StatusPhaseAsync()
    {
        var status = await TimedAsync(
            "getWorkspaceStatus",
            () => WorkspaceTools.GetWorkspaceStatusAsync(Context, Cancellation));

        Assert.That(status.Status, Is.EqualTo(ToolStatus.Ok));
        Assert.That(status.Engine, Is.EqualTo(OwnedRoslynEngine.Engine));
        Assert.That(status.Solution, Is.EqualTo("HelloSolution.slnx"));

        // Three projects in the solution file, and Roslyn's own progress stream says how many it is
        // loading — the two numbers agree or the load did not cover the solution (D78).
        Assert.That(status.ProjectsTotal, Is.EqualTo(3));
        Assert.That(status.ProjectsLoaded, Is.EqualTo(status.ProjectsTotal));
        Assert.That(status.Projects, Is.Not.Null);
        Assert.That(status.Projects!, Has.Some.Matches<ProjectSummary>(project => project!.Name == "Hello.Core"));

        // Hello.Core is multi-targeted on purpose; that is what produces C15's and C24's duplicates.
        var core = status.Projects!.Single(project => project.Name == "Hello.Core");
        Assert.That(core.TargetFrameworks, Is.EqualTo(["net10.0", "netstandard2.0"]));

        Assert.That(status.ProcessId, Is.Not.Null);
        Assert.That(status.RoslynVersion, Is.Not.Null);

        _output.WriteLine($"  solution                      {status.Solution}");
        _output.WriteLine($"  projects                      {status.ProjectsLoaded}/{status.ProjectsTotal}");
        _output.WriteLine($"  roslyn pid                    {status.ProcessId}");
        _output.WriteLine($"  roslyn working set            {status.MemoryMegabytes} MB");
    }

    /// <summary>Name-addressed lookup, and the cross-project references that prove the solution loaded.</summary>
    private async Task NavigationPhaseAsync()
    {
        var resolved = await TimedAsync(
            "resolveSymbol(Calculator.Compute)",
            () => SymbolTools.ResolveSymbolAsync(Context, "Calculator.Compute", cancellationToken: Cancellation));

        Assert.That(resolved.Status, Is.EqualTo(ToolStatus.Ok));
        Assert.That(resolved.Matches, Is.Not.Null);

        Assert.That(resolved.Matches!, Has.Exactly(1).Matches<SymbolMatch>(match => match!.Path == "Hello.Core/Calculator.cs"));
        var compute = resolved.Matches!.Single(match => match.Path == "Hello.Core/Calculator.cs");

        Assert.That(compute.Name, Is.EqualTo("Compute"));
        Assert.That(compute.Kind, Is.EqualTo("method"));
        Assert.That(compute.Line, Is.EqualTo(Line("Hello.Core/Calculator.cs", "public int Compute()")));
        Assert.That(compute.Signature ?? string.Empty, Contains.Substring("Compute").Using(StringComparison.Ordinal));

        _output.WriteLine($"  {compute.Path}:{compute.Line}:{compute.Column}   {compute.Signature}");

        var references = await TimedAsync(
            "findReferences(Calculator.Compute)",
            () => SymbolTools.FindReferencesAsync(Context, "Calculator.Compute", cancellationToken: Cancellation));

        Assert.That(references.Status, Is.EqualTo(ToolStatus.Ok));
        Assert.That(references.ByFile, Is.Not.Null);

        var files = references.ByFile!.Select(file => file.Path).ToArray();

        _output.WriteLine("  byFile                        " + string.Join(", ", files));

        // The three call sites live in three different projects, which is how "loaded the solution"
        // is told apart from "loaded the two projects the app references".
        Assert.That(files, Does.Contain("Hello.Core/Caller.cs"));
        Assert.That(files, Does.Contain("Hello.App/Program.cs"));
        Assert.That(files, Does.Contain("Hello.Tests/ShapeTests.cs"));
    }

    /// <summary>
    /// A class addressed by its name when it declares a constructor, which <c>Circle</c> does (D63).
    /// </summary>
    /// <remarks>
    /// <c>workspace/symbol</c> answers <c>Circle</c> with the class and its constructor, the
    /// constructor as <c>SymbolKind.Method</c>. The 1.0.0 binary refused every name-addressed tool on
    /// such a class as ambiguous; this is the pinned server still sending what the lookup expects.
    /// </remarks>
    private async Task TypeByNamePhaseAsync()
    {
        var members = await TimedAsync(
            "getTypeMembers(Circle)",
            () => SymbolTools.GetTypeMembersAsync(Context, "Circle", cancellationToken: Cancellation));

        Assert.That(members.Status, Is.EqualTo(ToolStatus.Ok));
        Assert.That(members.Type!.Kind, Is.EqualTo("class"));
        Assert.That(members.Type.Path, Is.EqualTo("Hello.Core/Circle.cs"));
        Assert.That(members.Type.Line, Is.EqualTo(Line("Hello.Core/Circle.cs", "public sealed class Circle")));

        _output.WriteLine("  members                       " + string.Join(", ", members.Members!.Select(member => $"{member.Name} ({member.Kind})")));

        Assert.That(members.Members!, Has.Some.Matches<TypeMember>(member => member!.Name.StartsWith("Area", StringComparison.Ordinal)));

        // The constructor is still there to be had, and it is still a method on the wire: if this
        // starts saying "constructor", Roslyn has begun sending SymbolKind.Constructor (9) and the
        // lookup's constructor test can be simplified.
        var constructor = await TimedAsync(
            "resolveSymbol(Circle, kind: constructor)",
            () => SymbolTools.ResolveSymbolAsync(Context, "Circle", kind: "constructor", cancellationToken: Cancellation));

        Assert.That(constructor.Status, Is.EqualTo(ToolStatus.Ok));
        Assert.That(constructor.Matches!, Has.Exactly(1).Items);
        Assert.That(constructor.Matches![0].FullName, Is.EqualTo("Circle.Circle"));
        Assert.That(constructor.Matches[0].Kind, Is.EqualTo("method"));
        Assert.That(constructor.Matches[0].Line, Is.EqualTo(Line("Hello.Core/Circle.cs", "public Circle(double radius)")));

        var references = await TimedAsync(
            "findReferences(Circle)",
            () => SymbolTools.FindReferencesAsync(Context, "Circle", cancellationToken: Cancellation));

        Assert.That(references.Status, Is.EqualTo(ToolStatus.Ok));

        var files = references.ByFile!.Select(file => file.Path).ToArray();

        _output.WriteLine("  byFile                        " + string.Join(", ", files));

        Assert.That(files, Does.Contain("Hello.App/Program.cs"));
        Assert.That(files, Does.Contain("Hello.Tests/ShapeTests.cs"));

        var rename = await TimedAsync(
            "renameSymbol(Circle, preview: true)",
            () => EditTools.RenameSymbolAsync(Context, "Circle", "Disc", preview: true, cancellationToken: Cancellation));

        Assert.That(rename.Status, Is.EqualTo(ToolStatus.Ok));
        Assert.That(rename.Applied, Is.False);
        Assert.That(rename.Files!.Select(file => file.Path), Does.Contain("Hello.Core/Circle.cs"));
    }

    /// <summary>
    /// <c>findImplementations</c> against the fixture's interface with two implementations (D119).
    /// </summary>
    /// <remarks>
    /// Exactly two answers, once each although <c>Hello.Core</c> is multi-targeted (C24), each with the
    /// base list on its line and a range that covers the name Roslyn sent as an empty one (C70); the
    /// interface member's two implementations the same way; and a sealed class nothing derives from,
    /// which Roslyn answers with the class itself.
    /// </remarks>
    private async Task ImplementationsPhaseAsync()
    {
        var shape = await TimedAsync(
            "findImplementations(IShape)",
            () => SymbolTools.FindImplementationsAsync(Context, "IShape", cancellationToken: Cancellation));

        foreach (var implementation in shape.Implementations ?? [])
        {
            _output.WriteLine(
                $"  {implementation.Path}:{implementation.Line}:{implementation.Column}-{implementation.EndColumn}   {implementation.LineText}");
        }

        Assert.That(shape.Status, Is.EqualTo(ToolStatus.Ok));
        Assert.That(shape.Symbol!.Kind, Is.EqualTo("interface"));
        Assert.That(shape.TotalCount, Is.EqualTo(2));
        Assert.That(shape.Note, Is.Null);
        Assert.That(
            shape.Implementations!.Select(implementation => implementation.Path),
            Is.EqualTo(["Hello.Core/Circle.cs", "Hello.Core/Square.cs"]));

        var circle = shape.Implementations![0];
        Assert.That(circle.LineText, Is.EqualTo("public sealed class Circle : IShape"));
        Assert.That(circle.Line, Is.EqualTo(Line("Hello.Core/Circle.cs", "public sealed class Circle")));
        Assert.That(circle.EndLine, Is.EqualTo(circle.Line));
        Assert.That(circle.EndColumn - circle.Column, Is.EqualTo("Circle".Length));

        var area = await TimedAsync(
            "findImplementations(IShape.Area)",
            () => SymbolTools.FindImplementationsAsync(Context, "IShape.Area", cancellationToken: Cancellation));

        Assert.That(area.Symbol!.FullName, Is.EqualTo("IShape.Area"));
        Assert.That(
            area.Implementations!.Select(implementation => implementation.Path),
            Is.EqualTo(["Hello.Core/Circle.cs", "Hello.Core/Square.cs"]));
        Assert.That(
            area.Implementations!.Select(implementation => implementation.LineText),
            Has.All.StartWith("public double Area()").Using(StringComparison.Ordinal));

        var sealedClass = await TimedAsync(
            "findImplementations(Circle)",
            () => SymbolTools.FindImplementationsAsync(Context, "Circle", cancellationToken: Cancellation));

        Assert.That(sealedClass.TotalCount, Is.EqualTo(1));
        Assert.That(sealedClass.Implementations![0].Path, Is.EqualTo("Hello.Core/Circle.cs"));
        Assert.That(sealedClass.Note, Contains.Substring("own declaration").Using(StringComparison.Ordinal));
    }

    /// <summary>
    /// A position on a usage names the symbol used there, not the declaration around it (D123, C73).
    /// </summary>
    /// <remarks>
    /// The call to <c>Compute()</c> inside <c>Caller.CallOnce()</c> is the address 1.1.0 got wrong: it
    /// meant <c>CallOnce</c>, so a rename there renamed <c>CallOnce</c> and wrote it. Every question here
    /// is asked at the caller's own position, so what is asserted is that Roslyn answers it about the
    /// symbol under that position — the C73 fact the fix rests on.
    /// </remarks>
    private async Task UsagePositionPhaseAsync()
    {
        var (line, column) = Position(McpToolsLiveFixture.CrlfBomFile, "return calculator.Compute();", "Compute");
        var callSite = $"{McpToolsLiveFixture.CrlfBomFile}:{line}:{column}";

        await ProbeDefinitionAsync(McpToolsLiveFixture.CrlfBomFile, line, column);

        var resolved = await TimedAsync(
            $"resolveSymbol({callSite})",
            () => SymbolTools.ResolveSymbolAsync(Context, callSite, cancellationToken: Cancellation));

        var compute = resolved.Matches!.Single();
        _output.WriteLine($"  {compute.Name} ({compute.Kind}) at {compute.Path}:{compute.Line}:{compute.Column}   {compute.Signature}");

        Assert.That(compute.Name, Does.StartWith("Compute").Using(StringComparison.Ordinal));
        Assert.That(compute.Kind, Is.EqualTo("method"));
        Assert.That(compute.Path, Is.EqualTo("Hello.Core/Calculator.cs"));
        Assert.That(compute.Line, Is.EqualTo(Line("Hello.Core/Calculator.cs", "public int Compute()")));
        Assert.That(compute.Signature ?? string.Empty, Contains.Substring("Calculator.Compute()").Using(StringComparison.Ordinal));

        // The same references as asking by name, and not CallOnce's one.
        var byName = await SymbolTools.FindReferencesAsync(Context, "Calculator.Compute", cancellationToken: Cancellation);
        var atCall = await TimedAsync(
            $"findReferences({callSite})",
            () => SymbolTools.FindReferencesAsync(Context, callSite, cancellationToken: Cancellation));

        _output.WriteLine("  byFile                        " + string.Join(", ", atCall.ByFile!.Select(file => $"{file.Path} ({file.Count})")));

        Assert.That(atCall.TotalCount, Is.EqualTo(byName.TotalCount));
        Assert.That(atCall.References, Is.EqualTo(byName.References));

        // A preview, which writes nothing: CallOnce is not in Calculator.cs or Program.cs, Compute is.
        var rename = await TimedAsync(
            $"renameSymbol({callSite}, preview: true)",
            () => EditTools.RenameSymbolAsync(Context, callSite, "Evaluate", preview: true, cancellationToken: Cancellation));

        var renamed = rename.Files!.Select(file => file.Path).ToArray();
        _output.WriteLine("  files                         " + string.Join(", ", renamed));

        Assert.That(rename.Applied, Is.False);
        Assert.That(renamed, Does.Contain("Hello.Core/Calculator.cs"));
        Assert.That(renamed, Does.Contain("Hello.App/Program.cs"));
        Assert.That(
            rename.Diff!.Split('\n').Any(diffLine => diffLine.StartsWith('-') && diffLine.Contains("CallOnce", StringComparison.Ordinal)),
            Is.False,
            "the preview changes a line that declares or calls CallOnce");

        // Implementations at a usage: the interface member called through IShape in Program.Main.
        var (shapeLine, shapeColumn) = Position("Hello.App/Program.cs", "Console.WriteLine(shape.Area());", "Area");
        var area = await TimedAsync(
            "findImplementations(at shape.Area())",
            () => SymbolTools.FindImplementationsAsync(Context, $"Hello.App/Program.cs:{shapeLine}:{shapeColumn}", cancellationToken: Cancellation));

        Assert.That(area.Symbol!.Path, Is.EqualTo("Hello.Core/IShape.cs"));
        Assert.That(
            area.Implementations!.Select(implementation => implementation.Path),
            Is.EqualTo(["Hello.Core/Circle.cs", "Hello.Core/Square.cs"]));

        // A local, and the var that declares it: the hover where the caller pointed says the type.
        var (localLine, localColumn) = Position(McpToolsLiveFixture.CrlfBomFile, "return calculator.Compute();", "calculator");
        var local = await TimedAsync(
            "resolveSymbol(the local calculator)",
            () => SymbolTools.ResolveSymbolAsync(Context, $"{McpToolsLiveFixture.CrlfBomFile}:{localLine}:{localColumn}", cancellationToken: Cancellation));

        var variable = local.Matches!.Single();
        _output.WriteLine($"  {variable.Name} ({variable.Kind}) at {variable.Path}:{variable.Line}:{variable.Column}   {variable.Signature}");

        Assert.That(variable.Name, Is.EqualTo("calculator"));
        Assert.That(variable.Line, Is.EqualTo(Line(McpToolsLiveFixture.CrlfBomFile, "var calculator = new Calculator();")));
        Assert.That(variable.Signature ?? string.Empty, Contains.Substring("Calculator").Using(StringComparison.Ordinal));

        var (varLine, varColumn) = Position(McpToolsLiveFixture.CrlfBomFile, "var calculator = new Calculator();", "var");
        var type = await SymbolTools.ResolveSymbolAsync(Context, $"{McpToolsLiveFixture.CrlfBomFile}:{varLine}:{varColumn}", cancellationToken: Cancellation);
        var named = type.Matches!.Single();
        _output.WriteLine($"  var -> {named.Name} ({named.Kind}) at {named.Path}:{named.Line}   {named.Signature}");

        Assert.That(named.Path, Is.EqualTo("Hello.Core/Calculator.cs"));
        Assert.That(named.Kind, Is.EqualTo("class"));

        // A symbol in a referenced assembly: the name off the line, and a note saying where it is.
        var (consoleLine, consoleColumn) = Position("Hello.App/Program.cs", "Console.WriteLine(x);", "WriteLine");
        var writeLine = await SymbolTools.ResolveSymbolAsync(Context, $"Hello.App/Program.cs:{consoleLine}:{consoleColumn}", cancellationToken: Cancellation);
        _output.WriteLine($"  WriteLine -> {writeLine.Matches!.Single().Signature} / {writeLine.Note}");

        Assert.That(writeLine.Matches!.Single().Name, Is.EqualTo("WriteLine"));
        Assert.That(writeLine.Note, Contains.Substring("outside the workspace").Using(StringComparison.Ordinal));
    }

    /// <summary>
    /// <c>getSymbolSource</c> against the outline ranges the pinned server draws (D124, C74).
    /// </summary>
    private async Task SymbolSourcePhaseAsync()
    {
        await ProbeOutlineAsync("Hello.App/Declarations.cs");

        var compute = await TimedAsync(
            "getSymbolSource(Calculator.Compute)",
            () => SymbolTools.GetSymbolSourceAsync(Context, "Calculator.Compute", cancellationToken: Cancellation));

        Assert.That(compute.Status, Is.EqualTo(ToolStatus.Ok));
        Assert.That(compute.Kind, Is.EqualTo("method"));
        Assert.That(compute.Path, Is.EqualTo("Hello.Core/Calculator.cs"));
        Assert.That(compute.StartLine, Is.EqualTo(Line("Hello.Core/Calculator.cs", "/// <summary>The answer.</summary>", skipDocComments: false)));
        Assert.That(compute.EndLine, Is.EqualTo(compute.StartLine + 4));
        Assert.That(
            compute.Text,
            Is.EqualTo("    /// <summary>The answer.</summary>\n    public int Compute()\n    {\n        return 21 * 2;\n    }"));

        var field = await Source("Declarations._count");
        Assert.That(field.Kind, Is.EqualTo("field"));
        Assert.That(
            field.Text,
            Is.EqualTo("    /// <summary>A field, whose outline range is its declarator alone.</summary>\n    [NonSerialized]\n    private int _count = 1;"));

        var property = await Source("Declarations.Total");
        Assert.That(property.Kind, Is.EqualTo("property"));
        Assert.That(property.Text, Is.EqualTo("    /// <summary>A property with an attribute.</summary>\n    [Obsolete(\"Read the field.\")]\n    public int Total => _count;"));

        var method = await Source("Declarations.Sum");
        Assert.That(method.Text, Does.StartWith("    /// <summary>A method with an attribute and a local function.</summary>\n").Using(StringComparison.Ordinal));
        Assert.That(method.Text, Contains.Substring("    [Obsolete(\"Add them yourself.\")]\n    public int Sum(int left, int right)").Using(StringComparison.Ordinal));
        Assert.That(method.Text, Does.EndWith("static int Add(int first, int second) => first + second;\n    }").Using(StringComparison.Ordinal));

        var type = await Source("Declarations");
        Assert.That(type.Kind, Is.EqualTo("class"));
        Assert.That(type.Text, Does.StartWith("/// <summary>").Using(StringComparison.Ordinal));
        Assert.That(type.Text, Contains.Substring("[Serializable]\npublic sealed class Declarations").Using(StringComparison.Ordinal));
        Assert.That(type.Text, Does.EndWith("}").Using(StringComparison.Ordinal));

        var member = await Source("Shade.Light");
        Assert.That(member.Text, Is.EqualTo("    /// <summary>The first.</summary>\n    Light = 1,"));

        var record = await Source("Point");
        Assert.That(record.Text, Does.EndWith("public sealed record Point(int X, int Y);").Using(StringComparison.Ordinal));
        Assert.That(record.Text, Does.StartWith("/// <summary>A record").Using(StringComparison.Ordinal));

        // A local function has no workspace/symbol entry; at its call it resolves through definition.
        var (addLine, addColumn) = Position("Hello.App/Declarations.cs", "return Add(left, right)", "Add");
        var local = await Source($"Hello.App/Declarations.cs:{addLine}:{addColumn}");
        Assert.That(local.Text, Contains.Substring("static int Add(int first, int second) => first + second;").Using(StringComparison.Ordinal));

        // A record's positional parameter, by name, if workspace/symbol has it.
        try
        {
            var x = await Source("Point.X");
            _output.WriteLine($"  Point.X -> {x.Kind} lines {x.StartLine}-{x.EndLine}");
        }
        catch (ModelContextProtocol.McpException exception)
        {
            _output.WriteLine("  Point.X -> " + exception.Message);
        }

        async Task<SymbolSourceResult> Source(string symbol)
        {
            var result = await TimedAsync(
                $"getSymbolSource({symbol})",
                () => SymbolTools.GetSymbolSourceAsync(Context, symbol, cancellationToken: Cancellation));

            _output.WriteLine($"  {result.Name} ({result.Kind}) {result.Path}:{result.StartLine}-{result.EndLine}");

            foreach (var text in (result.Text ?? string.Empty).Split('\n'))
            {
                _output.WriteLine("    | " + text);
            }

            Assert.That(result.Status, Is.EqualTo(ToolStatus.Ok));
            return result;
        }
    }

    /// <summary>
    /// <c>getCallHierarchy</c> against the fixture's three callers in three projects (D125, C75).
    /// </summary>
    private async Task CallHierarchyPhaseAsync()
    {
        await ProbeCallHierarchyAsync("Hello.Core/Calculator.cs", "public int Compute()", "Compute");
        await ProbeCallHierarchyAsync(McpToolsLiveFixture.CrlfBomFile, "return calculator.Compute();", "Compute");
        await ProbeCallHierarchyAsync("Hello.Core/Caller.cs", "return calculator.Compute();", "calculator");

        var callers = await TimedAsync(
            "getCallHierarchy(Calculator.Compute)",
            () => SymbolTools.GetCallHierarchyAsync(Context, "Calculator.Compute", cancellationToken: Cancellation));

        Report(callers);

        // Three callers in three projects, once each although Hello.Core is multi-targeted (C24).
        Assert.That(callers.Status, Is.EqualTo(ToolStatus.Ok));
        Assert.That(
            callers.Calls!.Select(call => call.Path),
            Is.EqualTo(["Hello.App/Program.cs", "Hello.Core/Caller.cs", "Hello.Tests/ShapeTests.cs"]));

        var callOnce = callers.Calls!.Single(call => call.Path == "Hello.Core/Caller.cs");
        Assert.That(callOnce.Line, Is.EqualTo(Line("Hello.Core/Caller.cs", "public int CallOnce()")));
        Assert.That(callOnce.Sites!.Select(site => site.LineText), Is.EqualTo(["return calculator.Compute();"]));

        // The position an entry reports is one the next call can start from.
        var next = await SymbolTools.GetCallHierarchyAsync(
            Context, $"{callOnce.Path}:{callOnce.Line}:{callOnce.Column}", cancellationToken: Cancellation);

        Report(next);
        Assert.That(next.Symbol!.Path, Is.EqualTo("Hello.Core/Caller.cs"));
        Assert.That(next.Calls!.Select(call => call.Path), Is.EqualTo(["Hello.Tests/ShapeTests.cs"]));

        // At a usage: the call site in CallOnce asks about Compute (D123).
        var (line, column) = Position(McpToolsLiveFixture.CrlfBomFile, "return calculator.Compute();", "Compute");
        var atCall = await SymbolTools.GetCallHierarchyAsync(Context, $"{McpToolsLiveFixture.CrlfBomFile}:{line}:{column}", cancellationToken: Cancellation);
        Report(atCall);

        var callees = await TimedAsync(
            "getCallHierarchy(Program.Main, callees)",
            () => SymbolTools.GetCallHierarchyAsync(Context, "Program.Main", direction: "callees", cancellationToken: Cancellation));

        Report(callees);

        // In the order the body calls them: the implicit constructor (reported at its class's name),
        // Compute, Circle's constructor, and Area through the interface. Console.WriteLine is not
        // there: outgoingCalls reports only callees declared in source (C75).
        Assert.That(
            callees.Calls!.Select(call => call.Path),
            Is.EqualTo(["Hello.Core/Calculator.cs", "Hello.Core/Calculator.cs", "Hello.Core/Circle.cs", "Hello.Core/IShape.cs"]));
        Assert.That(callees.Calls!.Select(call => call.External), Has.All.Null);

        // A call into generated code: the [GeneratedRegex] partial's implementing half (C69).
        Report(await SymbolTools.GetCallHierarchyAsync(Context, "Patterns.IsNumber", direction: "callees", cancellationToken: Cancellation));
        Report(await SymbolTools.GetCallHierarchyAsync(Context, "Patterns.Digits", cancellationToken: Cancellation));

        // Through an interface: Program.Main calls IShape.Area, ShapeTests calls Circle.Area directly.
        Report(await SymbolTools.GetCallHierarchyAsync(Context, "Circle.Area", cancellationToken: Cancellation));
        Report(await SymbolTools.GetCallHierarchyAsync(Context, "IShape.Area", cancellationToken: Cancellation));

        // What Roslyn has a hierarchy for: a class, a property, a field, a constructor.
        Report(await SymbolTools.GetCallHierarchyAsync(Context, "Rectangle", cancellationToken: Cancellation));
        Report(await SymbolTools.GetCallHierarchyAsync(Context, "Rectangle.Width", cancellationToken: Cancellation));
        Report(await SymbolTools.GetCallHierarchyAsync(Context, "Declarations._count", cancellationToken: Cancellation));
        Report(await SymbolTools.GetCallHierarchyAsync(
            Context, Constructor("Hello.Core/Circle.cs", "public Circle(double radius)", "Circle"), cancellationToken: Cancellation));

        Assert.That(atCall.Calls!.Select(call => call.Path), Is.EqualTo(callers.Calls!.Select(call => call.Path)));

        // Whether the pin answers type hierarchy at all, which D125 decides not to expose (C75).
        var (shapeLine, shapeColumn) = Position("Hello.Core/IShape.cs", "public interface IShape", "IShape");

        try
        {
            var types = await RawAsync(
                "textDocument/prepareTypeHierarchy",
                $$$"""{"textDocument":{"uri":"{{{Uri("Hello.Core/IShape.cs")}}}"},"position":{"line":{{{shapeLine - 1}}},"character":{{{shapeColumn - 1}}}}}""");

            _output.WriteLine($"  prepareTypeHierarchy(IShape) raw ({types.ValueKind}) {Shorten(types.GetRawText())}");
        }
        catch (ClaudeRoslynLsp.Adapter.RoslynRequestException exception)
        {
            _output.WriteLine($"  prepareTypeHierarchy(IShape) refused: {exception.Message}");
        }

        void Report(CallHierarchyResult result)
        {
            _output.WriteLine($"  {result.Direction} of {result.Symbol?.FullName} ({result.Symbol?.Kind}): {result.TotalCount}{(result.Note is null ? string.Empty : "  note: " + result.Note)}");

            foreach (var call in result.Calls ?? [])
            {
                _output.WriteLine(
                    $"    {call.Name} [{call.Kind}] {call.Container} {(call.External == true ? "external" : $"{call.Path}:{call.Line}:{call.Column}")} "
                    + string.Join("; ", (call.Sites ?? []).Select(site => $"{site.Line}: {site.LineText}")));
            }
        }
    }

    /// <summary>A constructor's address by position, since its name means its type (D63).</summary>
    private static string Constructor(string relativePath, string lineText, string token)
    {
        var (line, column) = Position(relativePath, lineText, token);
        return $"{relativePath}:{line}:{column}";
    }

    /// <summary>Prints what <c>textDocument/definition</c> answers at a position, raw (C73).</summary>
    private async Task ProbeDefinitionAsync(string relativePath, int line, int column)
    {
        var raw = await RawAsync(
            "textDocument/definition",
            $$$"""{"textDocument":{"uri":"{{{Uri(relativePath)}}}"},"position":{"line":{{{line - 1}}},"character":{{{column - 1}}}}}""");

        _output.WriteLine($"  definition raw ({raw.ValueKind}) {Shorten(raw.GetRawText())}");
    }

    /// <summary>Prints the outline Roslyn draws for a file, with every range (C74).</summary>
    private async Task ProbeOutlineAsync(string relativePath)
    {
        var lines = File.ReadAllLines(_fixture.Path_(relativePath));
        var symbols = await Context.Engine.DocumentSymbolAsync(Uri(relativePath), Cancellation);

        Print(symbols, 1);

        void Print(IReadOnlyList<DocumentSymbolNode> nodes, int depth)
        {
            foreach (var node in nodes)
            {
                var first = lines[node.Range.Start.Line];
                _output.WriteLine(
                    $"  {new string(' ', depth * 2)}{node.Name} kind={node.Kind} detail={node.Detail} "
                    + $"range={node.Range.Start.Line + 1}:{node.Range.Start.Character + 1}-{node.Range.End.Line + 1}:{node.Range.End.Character + 1} "
                    + $"selection={node.SelectionRange.Start.Line + 1}:{node.SelectionRange.Start.Character + 1} "
                    + $"starts \"{first[Math.Min(node.Range.Start.Character, first.Length)..].Trim()}\"");

                Print(node.Children ?? [], depth + 1);
            }
        }
    }

    /// <summary>Prints what the call-hierarchy requests answer, raw, before any de-duplication (C75).</summary>
    private async Task ProbeCallHierarchyAsync(string relativePath, string lineText, string token)
    {
        var (line, column) = Position(relativePath, lineText, token);

        var raw = await RawAsync(
            "textDocument/prepareCallHierarchy",
            $$$"""{"textDocument":{"uri":"{{{Uri(relativePath)}}}"},"position":{"line":{{{line - 1}}},"character":{{{column - 1}}}}}""");

        _output.WriteLine($"  prepareCallHierarchy at {relativePath}:{line}:{column} raw ({raw.ValueKind}) {Shorten(raw.GetRawText())}");

        var items = await Context.Engine.PrepareCallHierarchyAsync(
            Uri(relativePath), new LspPosition { Line = line - 1, Character = column - 1 }, Cancellation);

        _output.WriteLine($"  prepareCallHierarchy: {items.Count} item(s)");

        foreach (var item in items)
        {
            _output.WriteLine($"    name={item.Name} kind={item.Kind} detail={item.Detail} data={Shorten(item.Data?.GetRawText() ?? "null")}");
        }

        if (items.Count > 0)
        {
            var incoming = await Context.Engine.IncomingCallsAsync(items[0], Cancellation);
            _output.WriteLine($"  incomingCalls(first item): {incoming.Count} call(s): "
                              + string.Join(", ", incoming.Select(call => $"{call.From.Name}x{call.FromRanges.Length}")));
        }
    }

    /// <summary>One request straight to the engine's Roslyn, answered raw.</summary>
    private static Task<JsonElement> RawAsync(string method, string parameters) =>
        ((ClaudeRoslynLsp.Adapter.IAdapterChannel)_fixture.Engine).AskAsync(method, Encoding.UTF8.GetBytes(parameters), Cancellation);

    private static string Shorten(string text) => text.Length > 400 ? text[..400] + "…" : text;

    /// <summary>Both halves of <c>getDiagnostics</c>: the workspace pull and the file pull (D67).</summary>
    private async Task DiagnosticsPhaseAsync()
    {
        // C14: a closed file is reported only under a fullSolution compiler scope, which the engine
        // raises for the call and Roslyn keeps for the session.
        var solution = await TimedAsync(
            "getDiagnostics(scope: solution, minSeverity: error)",
            () => DiagnosticTools.GetDiagnosticsAsync(
                Context,
                scope: "solution",
                minSeverity: "error",
                cancellationToken: Cancellation));

        Assert.That(solution.Status, Is.EqualTo(ToolStatus.Ok));
        Assert.That(solution.Diagnostics, Is.Not.Null);

        Assert.That(solution.Diagnostics!, Has.Exactly(1).Matches<DiagnosticEntry>(entry => entry!.Id == "CS0029"));
        var cs0029 = solution.Diagnostics!.Single(entry => entry.Id == "CS0029");

        Assert.That(cs0029.Path, Is.EqualTo("Hello.App/Program.cs"));
        Assert.That(cs0029.Severity, Is.EqualTo("error"));
        Assert.That(cs0029.Line, Is.EqualTo(Line("Hello.App/Program.cs", "int x = \"s\";")));
        Assert.That(solution.Incomplete, Is.False);

        // D126: every report arrived through $/progress under the pass's token, not in the response (C76).
        var streamed = _fixture.Engine.StreamedWorkspaceReports;
        Assert.That(streamed, Is.GreaterThan(0), "the workspace pull did not stream");

        _output.WriteLine($"  {cs0029.Path}:{cs0029.Line}  {cs0029.Id}  {cs0029.Message}");
        _output.WriteLine($"  streamed reports              {streamed}");

        // A project-scoped call reads the same pass and answers on that project's completion. Warm, it
        // is complete as soon as the pass has re-streamed what the last answered one did (C77), rather
        // than after a held pull's ten seconds.
        var project = await TimedAsync(
            "getDiagnostics(scope: project, Hello.App)",
            () => DiagnosticTools.GetDiagnosticsAsync(
                Context,
                scope: "project",
                project: "Hello.App",
                minSeverity: "error",
                cancellationToken: Cancellation));

        Assert.That(project.Status, Is.EqualTo(ToolStatus.Ok));
        Assert.That(project.Incomplete, Is.False);
        Assert.That(project.Diagnostics!, Has.All.Matches<DiagnosticEntry>(entry => entry!.Path.StartsWith("Hello.App/", StringComparison.Ordinal)));
        Assert.That(project.Diagnostics!, Has.Exactly(1).Matches<DiagnosticEntry>(entry => entry!.Id == "CS0029"));
        Assert.That(_fixture.Engine.StreamedWorkspaceReports, Is.GreaterThan(streamed), "the project call did not stream a pass");

        // C13: the same file, asked about by name, is not open — so the tool has to open it, pull and
        // close it again, and a build where that stopped working answers zero items successfully.
        var file = await TimedAsync(
            "getDiagnostics(scope: file, closed file)",
            () => DiagnosticTools.GetDiagnosticsAsync(
                Context,
                scope: "file",
                path: "Hello.App/Program.cs",
                minSeverity: "error",
                cancellationToken: Cancellation));

        Assert.That(file.Status, Is.EqualTo(ToolStatus.Ok));
        Assert.That(file.Diagnostics ?? [], Has.Some.Matches<DiagnosticEntry>(entry => entry!.Id == "CS0029"));

        // Opened for the call and put back, so the workspace pull above keeps working (C15 skips
        // open documents).
        Assert.That(Context.Engine.IsDocumentOpen(Uri("Hello.App/Program.cs")), Is.False);
    }

    /// <summary>The lightbulb list at the IDE0005 site, with its fix-all scopes (D64).</summary>
    private async Task CodeActionPhaseAsync()
    {
        // C16: IDE0005 is reported at 0:0 for the whole using block, so 1:1 is where the fix is
        // offered.
        var actions = await TimedAsync(
            "getCodeActions(Calculator.cs:1:1)",
            () => CodeActionTools.GetCodeActionsAsync(
                Context,
                "Hello.Core/Calculator.cs",
                line: 1,
                col: 1,
                cancellationToken: Cancellation));

        Assert.That(actions.Status, Is.EqualTo(ToolStatus.Ok));
        Assert.That(actions.Actions, Is.Not.Null);

        foreach (var action in actions.Actions!)
        {
            _output.WriteLine(
                $"  {action.Id}  \"{action.Title}\""
                + (action.FixAllScopes is { Count: > 0 } scopes ? "  fixAll: " + string.Join(",", scopes) : string.Empty));
        }

        Assert.That(
            actions.Actions!,
            Has.Exactly(1).Matches<CodeActionEntry>(action => action!.Title.Contains("Remove unnecessary usings", StringComparison.Ordinal)));
        var remove = actions.Actions!.Single(action => action.Title.Contains("Remove unnecessary usings", StringComparison.Ordinal));

        // C18's Fix All entry is folded onto the plain action rather than offered as a sibling (D64).
        Assert.That(remove.FixAllScopes, Is.Not.Null);
        Assert.That(remove.FixAllScopes!, Is.EqualTo(["document", "project", "solution"]));
    }

    /// <summary>A solution-wide semantic rename, previewed and then applied (D62).</summary>
    private async Task RenamePhaseAsync()
    {
        var callerPath = _fixture.Path_(McpToolsLiveFixture.CrlfBomFile);
        var before = File.ReadAllBytes(callerPath);

        Assert.That(HasBom(before), Is.True, "the fixture copy should start with a UTF-8 BOM");
        Assert.That(IsCrlf(before), Is.True, "the fixture copy should use CRLF endings");

        var preview = await TimedAsync(
            "renameSymbol(preview: true)",
            () => EditTools.RenameSymbolAsync(
                Context,
                "Calculator.Compute",
                "Calculate",
                preview: true,
                cancellationToken: Cancellation));

        Assert.That(preview.Status, Is.EqualTo(ToolStatus.Ok));
        Assert.That(preview.Applied, Is.False);
        Assert.That(preview.Diff, Is.Not.Null);
        Assert.That(preview.Diff!, Contains.Substring("Calculate").Using(StringComparison.Ordinal));

        // A preview writes nothing at all, which is the property the whole preview/apply pair rests
        // on: the diff describes the operation that is about to happen, not a different one.
        Assert.That(File.ReadAllBytes(callerPath), Is.EqualTo(before));

        var applied = await TimedAsync(
            "renameSymbol(preview: false)",
            () => EditTools.RenameSymbolAsync(
                Context,
                "Calculator.Compute",
                "Calculate",
                cancellationToken: Cancellation));

        Assert.That(applied.Status, Is.EqualTo(ToolStatus.Ok));
        Assert.That(applied.Applied, Is.True);
        Assert.That(applied.Files, Is.Not.Null);

        // D128: a caller's file pull straight after the apply — no settle, no retry — sees the renamed
        // declaration. Through the watcher alone each of these reported CS1061 ("'Calculator' does not
        // contain a definition for 'Calculate'") for 0.2-0.4 s (C80), which is exactly when the skill
        // tells an agent to look.
        foreach (var caller in new[] { McpToolsLiveFixture.CrlfBomFile, "Hello.Tests/ShapeTests.cs", "Hello.App/Program.cs" })
        {
            var pull = await TimedAsync(
                $"getDiagnostics(file, {caller}) at once",
                () => DiagnosticTools.GetDiagnosticsAsync(
                    Context,
                    scope: "file",
                    path: caller,
                    minSeverity: "error",
                    cancellationToken: Cancellation));

            Assert.That(pull.Status, Is.EqualTo(ToolStatus.Ok));
            Assert.That(
                (pull.Diagnostics ?? []).Select(entry => $"{entry.Id} {entry.Message}"),
                Has.All.StartsWith("CS0029 ").Using(StringComparison.Ordinal),
                $"{caller} was compiled against the declaration from before the rename");
        }

        // Handed over and closed again: nothing the apply did is left open (C15, D100).
        Assert.That(Context.Engine.IsDocumentOpen(Uri("Hello.Core/Calculator.cs")), Is.False);

        var changed = applied.Files!.Select(file => file.Path).ToArray();

        _output.WriteLine("  files                         " + string.Join(", ", changed));

        Assert.That(changed, Does.Contain("Hello.Core/Calculator.cs"));
        Assert.That(changed, Does.Contain("Hello.Core/Caller.cs"));
        Assert.That(changed, Does.Contain("Hello.App/Program.cs"));
        Assert.That(changed.Length >= 3, Is.True, $"the rename touched {changed.Length} file(s)");

        // D61: the codec reports how a file was encoded and writes it back that way. Without it a
        // one-word refactoring produces a diff touching every line, invisibly, because the code
        // still compiles.
        var after = File.ReadAllBytes(callerPath);

        Assert.That(HasBom(after), Is.True, "the rename dropped the byte-order mark");
        Assert.That(IsCrlf(after), Is.True, "the rename rewrote CRLF endings as LF");
        Assert.That(File.ReadAllText(callerPath), Contains.Substring("Calculate()").Using(StringComparison.Ordinal));

        // And the solution still compiles exactly as badly as it did before: one CS0029, no more.
        var diagnostics = await TimedAsync(
            "getDiagnostics after the rename",
            () => DiagnosticTools.GetDiagnosticsAsync(
                Context,
                scope: "solution",
                minSeverity: "error",
                cancellationToken: Cancellation));

        Assert.That(diagnostics.Status, Is.EqualTo(ToolStatus.Ok));
        Assert.That((diagnostics.Diagnostics ?? []).Select(entry => entry.Id), Has.All.EqualTo("CS0029"));
    }

    /// <summary>
    /// D129: a rename written behind the server's back — an agent's own <c>Edit</c> tool, a shell — is
    /// in Roslyn's workspace before the next tool asks anything.
    /// </summary>
    /// <remarks>
    /// The declaration and one caller are rewritten in place, and the caller is pulled at file scope
    /// the moment the watcher has the operating system's events: no settle and no retry. Through the
    /// watcher alone that pull compiled the caller against the declaration from before the edit —
    /// CS1061, "'Calculator' does not contain a definition for 'Evaluate'" — because the event sat in
    /// the bridge's 200 ms batch and then 200 ms in Roslyn's (C80). Four rounds, ending where they
    /// started, so the phases after this one see the fixture the rename left.
    /// </remarks>
    private async Task OutsideEditPhaseAsync()
    {
        const string Caller = McpToolsLiveFixture.CrlfBomFile;

        string[] files = [_fixture.Path_("Hello.Core/Calculator.cs"), _fixture.Path_(Caller)];

        using var edit = new OutsideEdit(_fixture.Engine.Watching);

        var name = "Calculate";

        foreach (var next in new[] { "Evaluate", "Calculate", "Evaluate", "Calculate" })
        {
            var delivered = await edit.RenameAsync(files, name + "()", next + "()", Cancellation);

            var pull = await TimedAsync(
                $"getDiagnostics(file) after an outside {name} -> {next}",
                () => DiagnosticTools.GetDiagnosticsAsync(
                    Context,
                    scope: "file",
                    path: Caller,
                    minSeverity: "error",
                    cancellationToken: Cancellation));

            _output.WriteLine($"  the watcher had both events   {delivered.TotalMilliseconds:F1} ms after the last write");

            Assert.That(pull.Status, Is.EqualTo(ToolStatus.Ok));
            Assert.That(
                (pull.Diagnostics ?? []).Select(entry => $"{entry.Id} {entry.Message}"),
                Is.Empty,
                $"{Caller} was compiled against the declaration from before the outside edit to {next}");

            name = next;
        }

        // Handed over and closed again: the watcher left nothing open (C15, D100).
        Assert.That(Context.Engine.IsDocumentOpen(Uri("Hello.Core/Calculator.cs")), Is.False);
    }

    /// <summary>Roslyn's own fix-all across the solution (D65, C20).</summary>
    private async Task FixAllPhaseAsync()
    {
        var calculator = _fixture.Path_("Hello.Core/Calculator.cs");

        Assert.That(File.ReadAllText(calculator), Contains.Substring("using System.Text;").Using(StringComparison.Ordinal));

        // A document pull always sees analyzer diagnostics; a workspace one sees them only once the
        // analyzer scope is raised (C14) *and* the full-solution analyzer pass has finished, which on
        // a machine running the rest of this suite it may not have (C57). So the reliable assertion
        // is the file one, and it is also what a model does: it has just been shown the site.
        var analyzers = await TimedAsync(
            "getDiagnostics(scope: file, ids: [IDE0005])",
            () => DiagnosticTools.GetDiagnosticsAsync(
                Context,
                scope: "file",
                path: "Hello.Core/Calculator.cs",
                ids: ["IDE0005"],
                cancellationToken: Cancellation));

        _output.WriteLine("  IDE0005                       "
                          + string.Join(", ", (analyzers.Diagnostics ?? []).Select(entry => $"{entry.Path}:{entry.Line}")));

        Assert.That(analyzers.Diagnostics ?? [], Has.Some.Matches<DiagnosticEntry>(entry => entry!.Path == "Hello.Core/Calculator.cs"));

        // The same hint, asked for by no name, is under the default floor, and the note says so (D67, C16).
        var everyAnalyzer = await TimedAsync(
            "getDiagnostics(scope: file, includeAnalyzers)",
            () => DiagnosticTools.GetDiagnosticsAsync(
                Context,
                scope: "file",
                path: "Hello.Core/Calculator.cs",
                includeAnalyzers: true,
                cancellationToken: Cancellation));

        Assert.That(everyAnalyzer.Status, Is.EqualTo(ToolStatus.Ok));
        Assert.That(everyAnalyzer.Diagnostics ?? [], Has.None.Matches<DiagnosticEntry>(entry => entry!.Id == "IDE0005"));
        Assert.That(everyAnalyzer.Note, Contains.Substring("minSeverity: \"hint\"").Using(StringComparison.Ordinal));

        // C58: with nothing changed since the last solution pull, Roslyn holds the next one — after
        // streaming the whole set again (C77). It has to come back anyway, complete, rather than
        // hanging the tool call for ever, which is what an unbounded pull did (D83, D126).
        var repeated = await TimedAsync(
            "getDiagnostics(scope: solution) with nothing changed",
            () => DiagnosticTools.GetDiagnosticsAsync(
                Context,
                scope: "solution",
                minSeverity: "error",
                cancellationToken: Cancellation));

        Assert.That(repeated.Status, Is.EqualTo(ToolStatus.Ok));
        Assert.That(repeated.Incomplete, Is.False);
        Assert.That(repeated.Diagnostics ?? [], Has.Some.Matches<DiagnosticEntry>(entry => entry!.Id == "CS0029"));

        // The fix reaches the whole solution; the *site* is looked for in the file the caller named,
        // which is the cheap and reliable half of the same question.
        var fixAll = await TimedAsync(
            "fixDiagnostics(IDE0005, scope: solution)",
            () => CodeActionTools.FixDiagnosticsAsync(
                Context,
                "IDE0005",
                scope: "solution",
                path: "Hello.Core/Calculator.cs",
                cancellationToken: Cancellation));

        Assert.That(fixAll.Status, Is.EqualTo(ToolStatus.Ok));
        Assert.That(fixAll.Applied, Is.True);

        var changed = fixAll.Files!.Select(file => file.Path).ToArray();

        _output.WriteLine("  files                         " + string.Join(", ", changed));

        // The one unnecessary using in the solution is Calculator.cs's; a fix-all that rewrote
        // anything else would be removing a using something needs.
        Assert.That(changed, Is.EqualTo(["Hello.Core/Calculator.cs"]));
        Assert.That(File.ReadAllText(calculator), !Contains.Substring("using System.Text;").Using(StringComparison.Ordinal));
    }

    /// <summary>The refactoring that creates a file before it edits into it (C21).</summary>
    private async Task MoveTypePhaseAsync()
    {
        var rectangle = _fixture.Path_("Hello.Core/Rectangle.cs");

        Assert.That(File.Exists(rectangle), Is.False, "Rectangle.cs should not exist yet");

        // A user of the type in another project, written by hand here rather than in the fixture,
        // because the navigation phases count what the fixture holds. It is in the workspace once its
        // own pull is clean: until its project has been evaluated again it is a misc file that
        // cannot see Hello.Core (C28, C33).
        const string User = "Hello.App/RectangleUser.cs";

        File.WriteAllText(
            _fixture.Path_(User),
            "namespace Hello.App;\n\npublic static class RectangleUser\n{\n    public static double Area(Hello.Core.Rectangle rectangle) => rectangle.Width * rectangle.Height;\n}\n");

        await Context.Engine.NotifyFilesChangedAsync([new FileChange(Uri(User), FileChangeType.Created)], Cancellation);

        await WaitForAsync(
            async () => (await DiagnosticTools.GetDiagnosticsAsync(
                Context, scope: "file", path: User, minSeverity: "error", cancellationToken: Cancellation)).Diagnostics is { Count: 0 },
            TimeSpan.FromSeconds(20),
            $"{User} never compiled cleanly against Rectangle in Square.cs");

        var (line, column) = Position("Hello.Core/Square.cs", "public sealed class Rectangle", "Rectangle");

        var moved = await TimedAsync(
            "applyCodeAction(Move type to Rectangle.cs)",
            () => CodeActionTools.ApplyCodeActionAsync(
                Context,
                "Hello.Core/Square.cs",
                line,
                column,
                title: "Move type to Rectangle.cs",
                cancellationToken: Cancellation));

        Assert.That(moved.Status, Is.EqualTo(ToolStatus.Ok));
        Assert.That(moved.Applied, Is.True);
        Assert.That(File.Exists(rectangle), Is.True, "the create operation did not produce Rectangle.cs");
        Assert.That(File.ReadAllText(rectangle), Contains.Substring("class Rectangle").Using(StringComparison.Ordinal));

        _output.WriteLine("  files                         "
                          + string.Join(", ", moved.Files!.Select(file => file.Path)));

        // D128: the type left Square.cs the moment the apply answered, and the answer waited for
        // Rectangle.cs to be in both of Hello.Core's framework projects (C83) — so its user, compiled
        // against net10.0, never sees it missing. Handed over without the wait it reported CS0234
        // until the evaluation had added the file (C82); waiting only for the first framework, which
        // documentSymbol answers for, it still did on Linux CI whenever net10.0 came second.
        var watching = Stopwatch.StartNew();
        var pulls = 0;

        while (watching.Elapsed < TimeSpan.FromSeconds(2))
        {
            var pull = await DiagnosticTools.GetDiagnosticsAsync(
                Context, scope: "file", path: User, minSeverity: "error", cancellationToken: Cancellation);
            pulls++;

            Assert.That(
                (pull.Diagnostics ?? []).Select(entry => $"{entry.Id} {entry.Message}"),
                Is.Empty,
                $"{User} lost Rectangle {watching.Elapsed.TotalMilliseconds:F0} ms after the move answered");

            await Task.Delay(50, Cancellation);
        }

        _output.WriteLine($"  {User} clean in {pulls} pulls over 2 s");

        // C33 in the engine: a created .cs file is invisible to Roslyn until the owning project is
        // reported changed, so the new type has to become resolvable without a restart.
        await WaitForAsync(
            async () =>
            {
                var resolved = await SymbolTools.ResolveSymbolAsync(
                    Context, "Rectangle", cancellationToken: Cancellation);

                return resolved.Matches?.Any(match => match.Path == "Hello.Core/Rectangle.cs") == true;
            },
            TimeSpan.FromSeconds(20),
            "Rectangle was never found in its new file; the C33 project nudge did not reach Roslyn");

        _output.WriteLine("  Rectangle resolves from its new file");
    }

    /// <summary>Formatting, and the idempotence that makes it safe to run after anything.</summary>
    /// <remarks>
    /// Against a file written badly on purpose. Every file in the fixture is already formatted, so
    /// running this on one of them would assert that a second run changes nothing after a first run
    /// that also changed nothing — which passes whatever <c>textDocument/formatting</c> does, up to
    /// and including answering with an empty array every time.
    /// </remarks>
    private async Task FormatPhaseAsync()
    {
        const string Path = "Hello.Core/Messy.cs";

        File.WriteAllText(
            _fixture.Path_(Path),
            "namespace Hello.Core;\n\npublic sealed class Messy\n{\n        public int Value  =>   41   +  1 ;\n}\n");

        await Context.Engine.NotifyFilesChangedAsync(
            [new FileChange(Uri(Path), FileChangeType.Created)],
            Cancellation);

        var first = await TimedAsync(
            "formatCode(organizeUsings: true)",
            () => EditTools.FormatCodeAsync(
                Context,
                [Path],
                organizeUsings: true,
                cancellationToken: Cancellation));

        Assert.That(first.Status, Is.EqualTo(ToolStatus.Ok));
        _output.WriteLine($"  first run                     {first.FilesChanged} file(s), {first.Edits} edit(s)");

        Assert.That(first.Applied, Is.True, "formatting a badly formatted file changed nothing");
        Assert.That(first.FilesChanged, Is.EqualTo(1));

        var second = await TimedAsync(
            "formatCode(again)",
            () => EditTools.FormatCodeAsync(
                Context,
                [Path],
                organizeUsings: true,
                cancellationToken: Cancellation));

        Assert.That(second.Status, Is.EqualTo(ToolStatus.Ok));
        Assert.That(second.FilesChanged, Is.EqualTo(0));
        Assert.That(second.Edits, Is.EqualTo(0));
    }

    /// <summary>C38 re-measured, this time for the MCP half's own child.</summary>
    private void ReportWorkingSet()
    {
        var state = _fixture.Ready;

        if (state?.ProcessId is not { } pid)
        {
            return;
        }

        try
        {
            using var process = Process.GetProcessById(pid);
            process.Refresh();

            _output.WriteLine(
                "roslyn peak working set         "
                + (process.PeakWorkingSet64 / (1024 * 1024)).ToString(CultureInfo.InvariantCulture) + " MB");
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
        {
            _output.WriteLine("roslyn peak working set         (the process has gone)");
        }
    }

    // ---------------------------------------------------------------------------------------------
    // Helpers
    // ---------------------------------------------------------------------------------------------

    private async Task<T> TimedAsync<T>(string what, Func<Task<T>> operation)
    {
        var stopwatch = Stopwatch.StartNew();
        var result = await operation().ConfigureAwait(false);
        stopwatch.Stop();

        _output.WriteLine($"{what,-46} {stopwatch.Elapsed.TotalMilliseconds:F0} ms");

        return result;
    }

    /// <summary>Polls until a condition holds, because a watcher round trip is not observable.</summary>
    private static async Task WaitForAsync(Func<Task<bool>> condition, TimeSpan budget, string failure)
    {
        var deadline = DateTime.UtcNow + budget;

        while (DateTime.UtcNow < deadline)
        {
            if (await condition().ConfigureAwait(false))
            {
                return;
            }

            await Task.Delay(500, Cancellation).ConfigureAwait(false);
        }

        Assert.Fail(failure);
    }

    /// <summary>The <c>file:</c> URI of a workspace-relative path.</summary>
    private static string Uri(string relativePath) => new Uri(_fixture.Path_(relativePath)).AbsoluteUri;

    /// <summary>
    /// The 1-based line a piece of text sits on, found rather than hard-coded.
    /// </summary>
    /// <remarks>
    /// A doc-comment edit in the fixture would otherwise move every position in this file, and the
    /// failure would look like a Roslyn regression rather than a fixture change.
    /// </remarks>
    private static int Line(string relativePath, string text, bool skipDocComments = true) =>
        Position(relativePath, text, text, skipDocComments).Line;

    /// <summary>
    /// The 1-based line and column of a token on the line that holds some text.
    /// </summary>
    /// <remarks>
    /// Doc-comment lines are skipped, and that is not fussiness: the fixture's <c>Program.cs</c>
    /// explains its deliberate <c>int x = "s";</c> in a <c>&lt;remarks&gt;</c> block eleven lines
    /// above the statement itself, so a plain search finds the sentence about the bug rather than the
    /// bug.
    /// </remarks>
    /// <param name="relativePath">The file.</param>
    /// <param name="lineText">Text that identifies the line.</param>
    /// <param name="token">The token on it whose column is wanted.</param>
    /// <param name="skipDocComments">False to find a doc-comment line itself.</param>
    private static (int Line, int Column) Position(string relativePath, string lineText, string token, bool skipDocComments = true)
    {
        var lines = File.ReadAllLines(_fixture.Path_(relativePath));

        for (var index = 0; index < lines.Length; index++)
        {
            if (skipDocComments && lines[index].TrimStart().StartsWith("///", StringComparison.Ordinal))
            {
                continue;
            }

            var column = lines[index].IndexOf(lineText, StringComparison.Ordinal);

            if (column < 0)
            {
                continue;
            }

            var tokenColumn = lines[index].IndexOf(token, column, StringComparison.Ordinal);

            return (index + 1, tokenColumn + 1);
        }

        Assert.Fail($"'{lineText}' is not in {relativePath}");
        return default;
    }

    private static bool HasBom(byte[] bytes) =>
        bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;

    private static bool IsCrlf(byte[] bytes)
    {
        var text = Encoding.UTF8.GetString(bytes);
        var newlines = 0;

        for (var index = 0; index < text.Length; index++)
        {
            if (text[index] != '\n')
            {
                continue;
            }

            newlines++;

            if (index == 0 || text[index - 1] != '\r')
            {
                return false;
            }
        }

        return newlines > 0;
    }
}