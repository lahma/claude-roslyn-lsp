using System.Globalization;
using System.Text.Json;

using ClaudeRoslynLsp.Edits;
using ClaudeRoslynLsp.Mcp.Engine;
using ClaudeRoslynLsp.Mcp.Models;
using ClaudeRoslynLsp.Mcp.Tools;
using ClaudeRoslynLsp.Tests.Mcp;

using ModelContextProtocol.Protocol;

using NUnit.Framework;

namespace ClaudeRoslynLsp.Tests.Tools;

/// <summary>
/// What a tool result costs the model that reads it: the text block spells every character the way
/// the result does (D115), and no list a tool returns makes the result larger than a client will put
/// in front of a model whole (D116).
/// </summary>
/// <remarks>
/// <para>
/// Every list here is made far larger than the budget on purpose, through an explicit
/// <c>maxResults</c> where the tool takes one, because that is the shape of the failure: the defaults
/// stay under the limit, and a caller asking for more, long analyzer messages or a large solution do
/// not. Claude Code saves a result past 50,000 characters to a file and hands the model a path, and a
/// result written as one line of JSON has no lines to page through.
/// </para>
/// <para>
/// The size is measured by <see cref="ResultBudget.Measure{T}"/>, which serializes with the shipped
/// options and is therefore the text block a client receives; one test drives the same cut through a
/// real client to prove the two agree.
/// </para>
/// </remarks>
public class ToolResultSizeTests
{
    /// <summary>
    /// The characters the default encoder writes as six-character escapes: every one a C# signature, a
    /// diff or an analyzer message is full of.
    /// </summary>
    private const string Awkward = "Task<IReadOnlyList<int>> + a & b — 'single' and \"double\" …";

    /// <summary>The text the helper tests cut: a match's hover signature, as resolveSymbol names it.</summary>
    private static readonly ItemText<SymbolMatch> Signature =
        new("signature", match => match.Signature, (match, text) => match with { Signature = text });

    private static CancellationToken Cancellation => TestContext.CurrentContext.CancellationToken;

    // ------------------------------------------------------------------ D115, over the protocol

    /// <summary>
    /// The text block is the result as a model reads it, so <c>&lt;</c> must arrive as itself rather
    /// than as the six characters of its escape. The double quote is the one character here JSON
    /// itself requires escaping, and it is escaped the short way.
    /// </summary>
    [Test]
    public async Task TheTextBlockCarriesEveryCharacterVerbatim()
    {
        var engine = new FakeRoslynEngine();
        engine.State = engine.State with { LoadErrors = [Awkward] };

        await using var server = await InMemoryServer.StartAsync(engine, cancellationToken: Cancellation);

        var result = await server.Client.CallToolAsync(
            new CallToolRequestParams { Name = "getWorkspaceStatus" },
            Cancellation);

        var text = InMemoryServer.Text(result);

        Assert.That(
            text,
            Contains.Substring("Task<IReadOnlyList<int>> + a & b — 'single' and \\\"double\\\" …")
                .Using(StringComparison.Ordinal));
        Assert.That(text, !Contains.Substring("\\u").Using(StringComparison.Ordinal));

        // The same data as the structured content, which the transport escapes as it always did.
        using var parsed = JsonDocument.Parse(text);
        Assert.That(JsonElement.DeepEquals(parsed.RootElement, result.StructuredContent!.Value), Is.True);
    }

    // ------------------------------------------------------------------ getTypeMembers' duplicate detail

    /// <summary>
    /// Roslyn's <c>detail</c> for a member is its name, byte for byte, so writing both doubled every
    /// member. A detail that says something else is kept.
    /// </summary>
    [Test]
    public async Task AMemberDetailEqualToItsNameIsNotWritten()
    {
        using var workspace = TempWorkspace.Create("size-detail");
        var file = workspace.File_("Core/Calculator.cs", "class Calculator\n{\n}\n");
        var (context, engine) = ToolTestHost.CreateContext(workspace);

        DeclareType(engine, file, [
            Member("Compute(int) : int", "Compute(int) : int", line: 1),
            Member("Value", "int Calculator.Value", line: 2),
        ]);

        var result = await SymbolTools.GetTypeMembersAsync(context, "Calculator", cancellationToken: Cancellation);

        Assert.That(result.Members!.Select(member => member.Detail), Is.EqualTo(new string?[] { null, "int Calculator.Value" }));

        var json = JsonSerializer.Serialize(result, ToolTestHost.SerializerOptions);

        Assert.That(json, Contains.Substring("""{"name":"Compute(int) : int","kind":"method","line":2,""").Using(StringComparison.Ordinal));
        Assert.That(json, Contains.Substring("\"detail\":\"int Calculator.Value\"").Using(StringComparison.Ordinal));
    }

    // ------------------------------------------------------------------ D116, one tool at a time

    /// <summary>
    /// <c>findReferences</c> pages, so a cut page is a page like any other: <c>hasMore</c> is set, the
    /// note names the offset of the next one, and asking for it continues exactly where this one ended.
    /// </summary>
    [Test]
    public async Task APageOfReferencesIsCutToTheBudgetAndNamesTheNextOffset()
    {
        using var workspace = TempWorkspace.Create("size-references");
        var file = workspace.File_("Core/Calculator.cs", Lines(1000, index => $"        var total{index} = Compute(left, right) + Compute(right, left) * {index};"));
        var (context, engine) = ToolTestHost.CreateContext(workspace);

        engine.Symbols.Add(Symbol("Compute", 6, file, line: 0, character: 20));

        for (var index = 0; index < 1000; index++)
        {
            engine.References.Add(Location(file, index, 28 + Digits(index)));
        }

        var page = await SymbolTools.FindReferencesAsync(context, "Compute", maxResults: 1000, cancellationToken: Cancellation);

        AssertWithinBudget(page);
        Assert.That(page.TotalCount, Is.EqualTo(1000));
        Assert.That(page.References!, Has.Count.InRange(50, 999));
        Assert.That(page.HasMore, Is.True);

        var shown = page.References!.Count;
        Assert.That(page.Note, Contains.Substring($"offset: {shown}").Using(StringComparison.Ordinal));

        var next = await SymbolTools.FindReferencesAsync(
            context, "Compute", maxResults: 1000, offset: shown, cancellationToken: Cancellation);

        Assert.That(next.Offset, Is.EqualTo(shown));
        Assert.That(next.References![0].Line, Is.EqualTo(shown + 1));
    }

    /// <summary>
    /// <c>findImplementations</c> pages the same way (D119): a cut page names the offset of the next
    /// one, and asking for it continues exactly where this one ended.
    /// </summary>
    [Test]
    public async Task APageOfImplementationsIsCutToTheBudgetAndNamesTheNextOffset()
    {
        using var workspace = TempWorkspace.Create("size-implementations");
        var shape = workspace.File_("Core/IShape.cs", "public interface IShape { }\n");
        var file = workspace.File_(
            "Core/Shapes.cs",
            Lines(1000, index => $"public sealed class Shape{index} : IShape, IComparable<Shape{index}>, IEquatable<Shape{index}>, IFormattable {{ }}"));
        var (context, engine) = ToolTestHost.CreateContext(workspace);

        engine.Symbols.Add(Symbol("IShape", 11, shape, line: 0, character: 17, "project Core (net10.0)"));

        // As Roslyn sends an implementation: a zero-length range at the start of the name (C69).
        for (var index = 0; index < 1000; index++)
        {
            engine.Implementations.Add(new LspLocation { Uri = WorkspacePathGuard.ToUri(file), Range = Range(index, 20, index, 20) });
        }

        var page = await SymbolTools.FindImplementationsAsync(context, "IShape", maxResults: 1000, cancellationToken: Cancellation);

        AssertWithinBudget(page);
        Assert.That(page.TotalCount, Is.EqualTo(1000));
        Assert.That(page.Implementations!, Has.Count.InRange(50, 999));
        Assert.That(page.HasMore, Is.True);

        var shown = page.Implementations!.Count;
        Assert.That(page.Note, Contains.Substring($"cut to {shown} implementations").Using(StringComparison.Ordinal));
        Assert.That(page.Note, Contains.Substring($"offset: {shown}").Using(StringComparison.Ordinal));

        var next = await SymbolTools.FindImplementationsAsync(
            context, "IShape", maxResults: 1000, offset: shown, cancellationToken: Cancellation);

        Assert.That(next.Offset, Is.EqualTo(shown));
        Assert.That(next.Implementations![0].Line, Is.EqualTo(shown + 1));
    }

    /// <summary>
    /// <c>byFile</c> covers the whole result and cannot be paged, so it is bounded on its own, to half
    /// the budget: were it allowed all of it, a page would have no room for a single reference and the
    /// next page none either.
    /// </summary>
    [Test]
    public async Task TheFileSummaryIsBoundedSoThatAPageStillHasRoomForReferences()
    {
        using var workspace = TempWorkspace.Create("size-byfile");
        var declaration = workspace.File_("Core/Calculator.cs", "class C { int Compute() => 1; }\n");
        var (context, engine) = ToolTestHost.CreateContext(workspace);

        engine.Symbols.Add(Symbol("Compute", 6, declaration, line: 0, character: 14));

        // One reference in each of 3000 files that do not exist: the path guard resolves a URI without
        // touching the disk, and a line that cannot be read is simply left out (lineText is a convenience).
        for (var index = 0; index < 3000; index++)
        {
            engine.References.Add(Location(
                workspace.Path_("src", "Quartz.Impl.AdoJobStore", $"StdAdoDelegateExtensions{index:D4}.cs"),
                line: 10,
                character: 12));
        }

        var page = await SymbolTools.FindReferencesAsync(context, "Compute", cancellationToken: Cancellation);

        AssertWithinBudget(page);
        Assert.That(page.TotalCount, Is.EqualTo(3000));
        Assert.That(page.ByFile!, Has.Count.InRange(1, 2999));
        Assert.That(ResultBudget.Measure(page.ByFile!), Is.LessThanOrEqualTo(ResultBudget.MaxCharacters / 2));
        Assert.That(page.References!, Has.Count.EqualTo(100), "the default page fits once byFile is bounded");
        Assert.That(page.Note, Contains.Substring($"byFile lists {page.ByFile!.Count} of the 3000 files").Using(StringComparison.Ordinal));
    }

    /// <summary>
    /// The design-time caveat stays where it is, and the cut is said after it, with what to narrow.
    /// </summary>
    [Test]
    public async Task DiagnosticsAreCutToTheBudgetAndSayHowToNarrowThem()
    {
        using var workspace = TempWorkspace.Create("size-diagnostics");
        var file = workspace.File_("a.cs", "class A;\n");
        var (context, engine) = ToolTestHost.CreateContext(workspace);

        engine.DocumentDiagnostics[WorkspacePathGuard.ToUri(file)] = new DocumentDiagnosticReport
        {
            Items =
            [
                .. Enumerable.Range(0, 1000).Select(index => Diagnostic(
                    "CS0618",
                    severity: 2,
                    $"'Quartz.Impl.AdoJobStore.StdAdoDelegate.SelectTriggersForCalendar(ConnectionAndTransactionHolder, string, CancellationToken)' "
                        + $"is obsolete: 'Use the overload taking a TriggerKey and the job store's own cancellation token instead; this one goes in 4.0' ({index})",
                    line: index)),
            ],
        };

        var result = await DiagnosticTools.GetDiagnosticsAsync(context, "file", "a.cs", maxResults: 1000, cancellationToken: Cancellation);

        AssertWithinBudget(result);
        Assert.That(result.TotalCount, Is.EqualTo(1000));
        Assert.That(result.Counts!.Warning, Is.EqualTo(1000));
        Assert.That(result.Diagnostics!, Has.Count.InRange(1, 999));
        Assert.That(result.HasMore, Is.True);
        Assert.That(result.Note, Does.StartWith(DiagnosticQuery.DesignTimeNote).Using(StringComparison.Ordinal));
        Assert.That(
            result.Note,
            Contains.Substring($"Cut to {result.Diagnostics!.Count} of 1000 diagnostics, to fit").Using(StringComparison.Ordinal));
        Assert.That(result.Note, Contains.Substring("ids").Using(StringComparison.Ordinal));
    }

    [Test]
    public async Task SymbolMatchesAreCutToTheBudget()
    {
        using var workspace = TempWorkspace.Create("size-resolve");
        var file = workspace.File_("Core/Jobs.cs", Lines(500, index => $"class Job{index} {{ void Execute() {{ }} }}"));
        var (context, engine) = ToolTestHost.CreateContext(workspace);

        engine.Hover = "Task IJob.Execute(IJobExecutionContext context, CancellationToken cancellationToken = default(CancellationToken))";

        for (var index = 0; index < 500; index++)
        {
            engine.Symbols.Add(Symbol(
                "Execute",
                6,
                file,
                line: index,
                character: 16 + Digits(index),
                container: $"in Job{index} (project Quartz.Examples.Scheduling (net10.0, net8.0, netstandard2.0))"));
        }

        var result = await SymbolTools.ResolveSymbolAsync(context, "Execute", maxResults: 500, cancellationToken: Cancellation);

        AssertWithinBudget(result);
        Assert.That(result.TotalCount, Is.EqualTo(500));
        Assert.That(result.Matches!, Has.Count.InRange(1, 499));
        Assert.That(result.HasMore, Is.True);
        Assert.That(
            result.Note,
            Contains.Substring($"Cut to {result.Matches!.Count} of 500 matches, to fit").Using(StringComparison.Ordinal));
    }

    /// <summary>
    /// Members come in declaration order and <c>getTypeMembers</c> has no offset, so the note says where
    /// the ones that were cut begin.
    /// </summary>
    [Test]
    public async Task TypeMembersAreCutToTheBudgetAndSayWhereTheRestAre()
    {
        using var workspace = TempWorkspace.Create("size-members");
        var file = workspace.File_("Core/Calculator.cs", "class Calculator\n{\n}\n");
        var (context, engine) = ToolTestHost.CreateContext(workspace);

        DeclareType(engine, file, [
            .. Enumerable.Range(0, 1000).Select(index => Member(
                $"Compute{index}(IReadOnlyList<WorkspaceProject>, CancellationToken) : Task<IReadOnlyList<SymbolMatch>>",
                $"public Task<IReadOnlyList<SymbolMatch>> Compute{index}(IReadOnlyList<WorkspaceProject> projects, CancellationToken cancellationToken)",
                line: index + 1)),
        ]);

        var result = await SymbolTools.GetTypeMembersAsync(context, "Calculator", maxResults: 1000, cancellationToken: Cancellation);

        AssertWithinBudget(result);
        Assert.That(result.TotalCount, Is.EqualTo(1000));
        Assert.That(result.Members!, Has.Count.InRange(1, 999));
        Assert.That(result.HasMore, Is.True);

        var last = result.Members![^1].Line;
        Assert.That(
            result.Note,
            Contains.Substring($"the rest are declared after line {last} of Core/Calculator.cs").Using(StringComparison.Ordinal));
    }

    [Test]
    public async Task CodeActionsAreCutToTheBudget()
    {
        using var workspace = TempWorkspace.Create("size-actions");
        workspace.File_("a.cs", "class A;\n");
        var (context, engine) = ToolTestHost.CreateContext(workspace);

        for (var index = 0; index < 600; index++)
        {
            var title = $"Introduce parameter for 'Quartz.Impl.AdoJobStore.StdAdoDelegate.SelectTriggersForCalendar' and update call sites ({index})";

            engine.CodeActions.Add(new RawCodeAction
            {
                Title = title,
                Kind = "refactor.extract",
                Data = JsonDocument.Parse(
                    $$"""{"UniqueIdentifier":"IntroduceParameter{{index}}","CodeActionPath":["{{title.Replace("'", string.Empty, StringComparison.Ordinal)}}"]}""")
                    .RootElement.Clone(),
            });
        }

        var result = await CodeActionTools.GetCodeActionsAsync(context, "a.cs", 1, 1, cancellationToken: Cancellation);

        AssertWithinBudget(result);
        Assert.That(result.Actions!, Has.Count.InRange(1, 599));
        Assert.That(
            result.Note,
            Contains.Substring($"Cut to {result.Actions!.Count} of 600 actions, to fit").Using(StringComparison.Ordinal));
        Assert.That(result.Note, Contains.Substring("kind").Using(StringComparison.Ordinal));
    }

    /// <summary>
    /// <c>projectsTotal</c> already counts every project, so a cut list only has to say it was cut. Load
    /// errors are kept ahead of projects, because they are why the other answers are missing things.
    /// </summary>
    [Test]
    public async Task TheWorkspaceStatusIsCutToTheBudgetWithItsLoadErrorsFirst()
    {
        using var workspace = TempWorkspace.Create("size-status");
        var (context, engine) = ToolTestHost.CreateContext(workspace);

        engine.State = engine.State with
        {
            ProjectsLoaded = 500,
            ProjectsTotal = 500,
            Projects =
            [
                .. Enumerable.Range(0, 500).Select(index => new WorkspaceProject(
                    $"Quartz.Examples.Scheduling.Project{index}",
                    workspace.Path_("src", "examples", "scheduling", $"Quartz.Examples.Scheduling.Project{index}", $"Quartz.Examples.Scheduling.Project{index}.csproj"),
                    ["net10.0", "net8.0", "netstandard2.0"])),
            ],
            LoadErrors =
            [
                .. Enumerable.Range(0, 400).Select(index =>
                    $"Msbuild failed when processing the file 'src/examples/Project{index}.csproj' with message: The SDK 'Microsoft.NET.Sdk.Web' specified could not be found ({index})."),
            ],
        };

        var result = await WorkspaceTools.GetWorkspaceStatusAsync(context, Cancellation);

        AssertWithinBudget(result);
        Assert.That(result.ProjectsTotal, Is.EqualTo(500));
        Assert.That(result.Projects!, Has.Count.InRange(1, 499));
        Assert.That(result.LoadErrors!, Has.Count.InRange(1, 399));
        Assert.That(ResultBudget.Measure(result.LoadErrors!), Is.LessThanOrEqualTo(ResultBudget.MaxCharacters / 2));
        Assert.That(result.Note, Does.StartWith("Some projects did not load.").Using(StringComparison.Ordinal));
        Assert.That(
            result.Note,
            Contains.Substring($"Cut to {result.LoadErrors!.Count} of 400 load errors").Using(StringComparison.Ordinal));
        Assert.That(
            result.Note,
            Contains.Substring($"Cut to {result.Projects!.Count} of 500 projects").Using(StringComparison.Ordinal));
    }

    /// <summary>
    /// The mutating tools: a rename across a large solution lists every file it touched, and the
    /// fixed sentence D62 promises still opens the note.
    /// </summary>
    [TestCase(true)]
    [TestCase(false)]
    public async Task AnEditTouchingManyFilesIsCutToTheBudgetAndCountsThemAll(bool preview)
    {
        using var workspace = TempWorkspace.Create("size-edit");
        var (context, engine) = ToolTestHost.CreateContext(workspace);

        var files = Enumerable.Range(0, 800)
            .Select(index => workspace.File_(
                $"src/Quartz.Impl.AdoJobStore.Delegates/Generated/StdAdoDelegateExtensions{index:D4}.cs",
                "class C { int Compute() => 1; }\n"))
            .ToArray();

        engine.Symbols.Add(Symbol("Compute", 6, files[0], line: 0, character: 14));
        engine.RenameEdit = new WorkspaceEdit
        {
            DocumentChanges = [.. files.Select(file => Change(file, 0, 14, 0, 21, "Calculate"))],
        };

        var result = await EditTools.RenameSymbolAsync(context, "Compute", "Calculate", preview, Cancellation);

        AssertWithinBudget(result);
        Assert.That(result.FilesChanged, Is.EqualTo(800));
        Assert.That(result.Edits, Is.EqualTo(800));
        Assert.That(result.Files!, Has.Count.InRange(1, 799));
        Assert.That(result.Diff, Contains.Substring("more files changed").Using(StringComparison.Ordinal));
        Assert.That(
            result.Note,
            Does.StartWith(preview ? EditResult.PreviewNote : EditResult.AppliedNote).Using(StringComparison.Ordinal));
        Assert.That(
            result.Note,
            Contains.Substring($"files lists {result.Files!.Count} of the 800 files changed").Using(StringComparison.Ordinal));
    }

    // ------------------------------------------------------------------ D116, over the protocol

    /// <summary>
    /// The text block a real client receives is the size <see cref="ResultBudget"/> measured: the
    /// serializer options are the shipped ones, so the measure and the wire cannot disagree.
    /// </summary>
    [Test]
    public async Task OverTheProtocolACutResultsTextBlockIsWithinTheBudget()
    {
        using var workspace = TempWorkspace.Create("size-protocol");
        var file = workspace.File_("Core/Calculator.cs", Lines(1000, index => $"        var total{index} = Compute(left, right) + Compute(right, left) * {index};"));

        var engine = new FakeRoslynEngine();
        engine.Symbols.Add(Symbol("Compute", 6, file, line: 0, character: 20));

        for (var index = 0; index < 1000; index++)
        {
            engine.References.Add(Location(file, index, 28 + Digits(index)));
        }

        await using var server = await InMemoryServer.StartAsync(engine, workspace.Root, cancellationToken: Cancellation);

        var result = await server.Client.CallToolAsync(
            new CallToolRequestParams
            {
                Name = "findReferences",
                Arguments = new Dictionary<string, JsonElement>
                {
                    ["symbol"] = JsonSerializer.SerializeToElement("Compute", ToolTestHost.SerializerOptions),
                    ["maxResults"] = JsonSerializer.SerializeToElement(1000, ToolTestHost.SerializerOptions),
                },
            },
            Cancellation);

        var text = InMemoryServer.Text(result);

        Assert.That(result.IsError, Is.Not.True, text);
        Assert.That(text.Length, Is.InRange(ResultBudget.MaxCharacters * 9 / 10, ResultBudget.MaxCharacters));
        Assert.That(result.StructuredContent!.Value.GetProperty("hasMore").GetBoolean(), Is.True);
    }

    // ------------------------------------------------------------------ D116, never empty for want of room

    /// <summary>
    /// One analyzer message longer than the whole budget used to leave an empty list, which reads as
    /// "nothing is wrong". The diagnostic is kept, its message cut, and the note says by how much.
    /// </summary>
    [Test]
    public async Task ADiagnosticLongerThanTheBudgetIsKeptWithItsMessageCut()
    {
        using var workspace = TempWorkspace.Create("size-one-diagnostic");
        var file = workspace.File_("a.cs", "class A;\n");
        var (context, engine) = ToolTestHost.CreateContext(workspace);

        var message = "Source generator 'Quartz.Generators' produced: " + string.Concat(Enumerable.Repeat("x <T> & 'y' ", 10_000));

        engine.DocumentDiagnostics[WorkspacePathGuard.ToUri(file)] = new DocumentDiagnosticReport
        {
            Items =
            [
                Diagnostic("CS8785", severity: 1, message, line: 0),
                .. Enumerable.Range(1, 10).Select(index => Diagnostic("CS0168", severity: 2, "The variable 'x' is declared but never used", index)),
            ],
        };

        var result = await DiagnosticTools.GetDiagnosticsAsync(context, "file", "a.cs", cancellationToken: Cancellation);

        AssertWithinBudget(result);
        Assert.That(result.TotalCount, Is.EqualTo(11));
        Assert.That(result.Diagnostics!, Has.Count.EqualTo(1));

        var kept = result.Diagnostics![0];
        Assert.That(kept.Id, Is.EqualTo("CS8785"));
        Assert.That(kept.Message.Length, Is.InRange(ResultBudget.MaxCharacters / 2, message.Length - 1));
        Assert.That(message, Does.StartWith(kept.Message[..^1]).Using(StringComparison.Ordinal));
        Assert.That(kept.Message, Does.EndWith("…").Using(StringComparison.Ordinal));
        Assert.That(
            result.Note,
            Contains.Substring(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Cut to 1 of 11 diagnostics, its message cut to {kept.Message.Length - 1:N0} of {message.Length:N0} characters, to fit"))
                .Using(StringComparison.Ordinal));
    }

    /// <summary>
    /// A reference's source line stops at 500 characters, so that one long generated line cannot
    /// crowd a page down to a single reference.
    /// </summary>
    [Test]
    public async Task AReferencesSourceLineStopsAtFiveHundredCharacters()
    {
        using var workspace = TempWorkspace.Create("size-line-text");
        var file = workspace.File_("Core/Generated.cs", "static readonly int[] Table = [" + string.Join(", ", Enumerable.Range(0, 5_000)) + "];\n");
        var (context, engine) = ToolTestHost.CreateContext(workspace);

        engine.Symbols.Add(Symbol("Table", 8, file, line: 0, character: 22));
        engine.References.Add(Location(file, 0, 22));

        var result = await SymbolTools.FindReferencesAsync(context, "Table", cancellationToken: Cancellation);

        var line = result.References!.Single().LineText!;
        Assert.That(line, Has.Length.EqualTo(501));
        Assert.That(line, Does.StartWith("static readonly int[] Table = [0, 1, 2").Using(StringComparison.Ordinal));
        Assert.That(line, Does.EndWith("…").Using(StringComparison.Ordinal));
    }

    /// <summary>The same rule for every list, through the one helper: each names the text that is cut.</summary>
    [Test]
    public async Task EveryListKeepsAnItemLongerThanTheBudget()
    {
        using var workspace = TempWorkspace.Create("size-one-item");
        var file = workspace.File_("Core/Calculator.cs", "class Calculator\n{\n}\n");
        var huge = string.Concat(Enumerable.Repeat("IReadOnlyList<KeyValuePair<string, Task<int>>> ", 2_000));

        var (context, engine) = ToolTestHost.CreateContext(workspace);

        // resolveSymbol: the hover signature.
        engine.Symbols.Add(Symbol("Compute", 6, file, line: 1, character: 8));
        engine.Hover = huge;

        var resolved = await SymbolTools.ResolveSymbolAsync(context, "Compute", cancellationToken: Cancellation);

        AssertWithinBudget(resolved);
        Assert.That(resolved.Matches!, Has.Count.EqualTo(1));
        Assert.That(resolved.Matches![0].Signature, Does.EndWith("…").Using(StringComparison.Ordinal));
        Assert.That(resolved.Note, Contains.Substring("Cut to 1 of 1 matches, its signature cut to").Using(StringComparison.Ordinal));

        // getTypeMembers: the member's signature, which Roslyn reports as its name.
        engine.Symbols.Clear();
        DeclareType(engine, file, [Member(huge, huge, line: 1)]);

        var members = await SymbolTools.GetTypeMembersAsync(context, "Calculator", cancellationToken: Cancellation);

        AssertWithinBudget(members);
        Assert.That(members.Members!, Has.Count.EqualTo(1));
        Assert.That(members.Members![0].Name, Does.EndWith("…").Using(StringComparison.Ordinal));
        Assert.That(members.Note, Contains.Substring("Cut to 1 of 1 members, its signature cut to").Using(StringComparison.Ordinal));

        // getCodeActions: the title.
        engine.CodeActions.Add(new RawCodeAction
        {
            Title = huge,
            Kind = "refactor",
            Data = JsonDocument.Parse("""{"UniqueIdentifier":"Huge","CodeActionPath":["Huge"]}""").RootElement.Clone(),
        });

        var actions = await CodeActionTools.GetCodeActionsAsync(context, "Core/Calculator.cs", 1, 1, cancellationToken: Cancellation);

        AssertWithinBudget(actions);
        Assert.That(actions.Actions!, Has.Count.EqualTo(1));
        Assert.That(actions.Actions![0].Title, Does.EndWith("…").Using(StringComparison.Ordinal));
        Assert.That(actions.Note, Contains.Substring("Cut to 1 of 1 actions, its title cut to").Using(StringComparison.Ordinal));

        // getWorkspaceStatus: a load error longer than its half of the budget.
        engine.State = engine.State with { LoadErrors = [huge] };

        var status = await WorkspaceTools.GetWorkspaceStatusAsync(context, Cancellation);

        AssertWithinBudget(status);
        Assert.That(status.LoadErrors!, Has.Count.EqualTo(1));
        Assert.That(ResultBudget.Measure(status.LoadErrors!), Is.LessThanOrEqualTo(ResultBudget.MaxCharacters / 2));
        Assert.That(status.Note, Contains.Substring("Cut to 1 of 1 load errors, its text cut to").Using(StringComparison.Ordinal));
    }

    /// <summary>
    /// A text is cut between characters, never inside a surrogate pair. Whether the longest prefix
    /// that fits would end inside one depends on how much room is left, modulo what a pair costs once
    /// escaped, so the cut is made against two dozen budgets in a row: every remainder comes up.
    /// </summary>
    [Test]
    public void ACutNeverSplitsASurrogatePair()
    {
        IReadOnlyList<SymbolMatch> items = [Match(0) with { Signature = string.Concat(Enumerable.Repeat("😀", 30_000)) }];
        var result = new SymbolResolveResult(ToolStatus.Ok, "Run0", 1, items);

        for (var budget = 30_000; budget < 30_024; budget++)
        {
            var bounded = ResultBudget.Fit(
                result,
                result.Matches,
                Signature,
                (cut, kept) => cut with { Matches = kept.Items },
                budget);

            var signature = bounded.Matches![0].Signature!;
            Assert.That(signature, Does.EndWith("…").Using(StringComparison.Ordinal), $"budget {budget}");
            Assert.That(signature.Length % 2, Is.EqualTo(1), $"budget {budget}: whole pairs, then the ellipsis");
            Assert.That(char.IsHighSurrogate(signature[^2]), Is.False, $"budget {budget}");
            Assert.That(ResultBudget.Measure(bounded), Is.LessThanOrEqualTo(budget), $"budget {budget}");
        }
    }

    /// <summary>
    /// When the rest of the result fills the budget on its own, cutting the item would lose it for
    /// nothing, so it is kept whole.
    /// </summary>
    [Test]
    public void AnItemIsNotCutForNothingWhenTheRestOfTheResultIsOver()
    {
        IReadOnlyList<SymbolMatch> items = [Match(0) with { Signature = new string('s', 100) }, Match(1)];
        var result = new SymbolResolveResult(ToolStatus.Ok, new string('q', ResultBudget.MaxCharacters), 2, items);

        var bounded = ResultBudget.Fit(result, result.Matches, Signature, (cut, kept) => cut with { Matches = kept.Items });

        Assert.That(bounded.Matches!, Has.Count.EqualTo(1));
        Assert.That(bounded.Matches![0], Is.EqualTo(items[0]));
    }

    // ------------------------------------------------------------------ the helper itself

    /// <summary>A result that already fits is returned as it is — the same instance, no note added.</summary>
    [Test]
    public void AResultThatFitsIsLeftAlone()
    {
        var result = new SymbolResolveResult(ToolStatus.Ok, "A", 1, [Match(0)]);

        var bounded = ResultBudget.Fit(
            result,
            result.Matches,
            Signature,
            (cut, kept) => cut with { Matches = kept.Items, Note = "cut" });

        Assert.That(bounded, Is.SameAs(result));
    }

    /// <summary>
    /// The count is exact: an array of <c>n</c> items is its items, <c>n - 1</c> commas and two
    /// brackets, with nothing between them under the shipped options.
    /// </summary>
    [Test]
    public void CountThatFitsIsExactAtTheBoundary()
    {
        // Typed as the result records type their lists: that is the shape the serializer context knows.
        IReadOnlyList<SymbolMatch> items = [Match(0), Match(1), Match(2)];
        var all = ResultBudget.Measure(items);
        var two = ResultBudget.Measure<IReadOnlyList<SymbolMatch>>([items[0], items[1]]);

        Assert.That(ResultBudget.CountThatFits(items, all), Is.EqualTo(3));
        Assert.That(ResultBudget.CountThatFits(items, all - 1), Is.EqualTo(2));
        Assert.That(ResultBudget.CountThatFits(items, two), Is.EqualTo(2));
        Assert.That(ResultBudget.CountThatFits(items, two - 1), Is.EqualTo(1));
        Assert.That(ResultBudget.CountThatFits(items, 2), Is.EqualTo(0));
    }

    private static void AssertWithinBudget<T>(T result) =>
        Assert.That(ResultBudget.Measure(result), Is.LessThanOrEqualTo(ResultBudget.MaxCharacters));

    private static SymbolMatch Match(int index) =>
        new($"Run{index}", $"Job.Run{index}", "method", "Core/Job.cs", index + 1, 5, index + 1, 8, "in Job (project Core (net10.0))");

    private static string Lines(int count, Func<int, string> line) =>
        string.Join('\n', Enumerable.Range(0, count).Select(line)) + "\n";

    private static int Digits(int value) => value.ToString(CultureInfo.InvariantCulture).Length;

    private static void DeclareType(FakeRoslynEngine engine, string file, DocumentSymbolNode[] members)
    {
        engine.Symbols.Add(Symbol("Calculator", 5, file, line: 0, character: 6));

        engine.DocumentSymbols[WorkspacePathGuard.ToUri(file)] =
        [
            new DocumentSymbolNode
            {
                Name = "Calculator",
                Kind = 5,
                Range = Range(0, 0, members.Length + 2, 1),
                SelectionRange = Range(0, 6, 0, 16),
                Children = members,
            },
        ];
    }

    private static DocumentSymbolNode Member(string name, string detail, int line) => new()
    {
        Name = name,
        Detail = detail,
        Kind = 6,
        Range = Range(line, 4, line, 40),
        SelectionRange = Range(line, 8, line, 15),
    };

    private static SymbolInformation Symbol(
        string name,
        int kind,
        string path,
        int line,
        int character,
        string container = "in C (project Core (net10.0))") =>
        new()
        {
            Name = name,
            Kind = kind,
            ContainerName = container,
            Location = Location(path, line, character),
        };

    private static LspLocation Location(string path, int line, int character) => new()
    {
        Uri = WorkspacePathGuard.ToUri(path),
        Range = Range(line, character, line, character + 7),
    };

    private static LspRange Range(int line, int character, int endLine, int endCharacter) => new()
    {
        Start = new LspPosition { Line = line, Character = character },
        End = new LspPosition { Line = endLine, Character = endCharacter },
    };

    private static RawDiagnostic Diagnostic(string id, int severity, string message, int line) => new()
    {
        Range = Range(line, 0, line, 10),
        Severity = severity,
        Code = JsonDocument.Parse("\"" + id + "\"").RootElement.Clone(),
        Message = message,
    };

    private static DocumentChange Change(
        string path,
        int line,
        int character,
        int endLine,
        int endCharacter,
        string newText) =>
        new()
        {
            TextDocument = new OptionalVersionedTextDocumentIdentifier { Uri = WorkspacePathGuard.ToUri(path) },
            Edits = [new LspTextEdit { Range = Range(line, character, endLine, endCharacter), NewText = newText }],
        };
}
