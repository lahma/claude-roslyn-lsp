using System.Collections.Concurrent;

using ClaudeRoslynLsp.Edits;
using ClaudeRoslynLsp.Mcp.Engine;
using ClaudeRoslynLsp.Mcp.Models;
using ClaudeRoslynLsp.Mcp.Tools;
using ClaudeRoslynLsp.Tests.Mcp;

using ModelContextProtocol;

using NUnit.Framework;

namespace ClaudeRoslynLsp.Tests.Tools;

/// <summary>
/// <c>runTests</c> above the engine (D132): what it is asked to run, what it refuses, the gate, and the
/// progress a client sees while it waits.
/// </summary>
public class RunTestsToolTests
{
    private const string ShapeTestsSource =
        "using Xunit;\n"
        + "\n"
        + "namespace Hello.Tests;\n"
        + "\n"
        + "public class ShapeTests\n"
        + "{\n"
        + "    [Fact]\n"
        + "    public void SquareHasAnArea()\n"
        + "    {\n"
        + "        Assert.Equal(4.0, 2.0 * 2.0);\n"
        + "    }\n"
        + "}\n";

    private static CancellationToken Cancellation => TestContext.CurrentContext.CancellationToken;

    /// <summary>
    /// A test method by name runs the range of its outline node — attributes in, so the whole method — in
    /// its own document, and waits the run budget.
    /// </summary>
    [Test]
    public async Task AMethodRunsItsOwnDeclarationsRange()
    {
        using var workspace = TempWorkspace.Create("run-method");
        var (context, engine, file) = Fixture(workspace);

        var result = await TestTools.RunTestsAsync(context, "ShapeTests.SquareHasAnArea", cancellationToken: Cancellation);

        Assert.That(result.Status, Is.EqualTo(ToolStatus.Ok));
        Assert.That(result.Target, Is.EqualTo("ShapeTests.SquareHasAnArea"));
        Assert.That(result.Project, Is.EqualTo("Hello.Tests"));

        var (uri, range, budget) = engine.TestRunAsked!.Value;
        Assert.That(uri, Is.EqualTo(WorkspacePathGuard.ToUri(file)));
        Assert.That((range.Start.Line, range.Start.Character, range.End.Line, range.End.Character), Is.EqualTo((6, 4, 10, 5)));
        Assert.That(budget, Is.EqualTo(TestTools.RunBudget));
    }

    /// <summary>A class runs the range of its whole declaration.</summary>
    [Test]
    public async Task AClassRunsItsWholeDeclaration()
    {
        using var workspace = TempWorkspace.Create("run-class");
        var (context, engine, _) = Fixture(workspace);

        await TestTools.RunTestsAsync(context, "ShapeTests", cancellationToken: Cancellation);

        var range = engine.TestRunAsked!.Value.Range;
        Assert.That((range.Start.Line, range.End.Line), Is.EqualTo((4, 11)));
    }

    /// <summary>A path runs every test in the file: a range from its first character to its last.</summary>
    [Test]
    public async Task APathRunsTheWholeFile()
    {
        using var workspace = TempWorkspace.Create("run-path");
        var (context, engine, file) = Fixture(workspace);

        var result = await TestTools.RunTestsAsync(context, path: "Hello.Tests/ShapeTests.cs", cancellationToken: Cancellation);

        var (uri, range, _) = engine.TestRunAsked!.Value;
        Assert.That(uri, Is.EqualTo(WorkspacePathGuard.ToUri(file)));
        Assert.That((range.Start.Line, range.Start.Character), Is.EqualTo((0, 0)));
        Assert.That((range.End.Line, range.End.Character), Is.EqualTo((12, 0)));
        Assert.That(result.Target, Is.EqualTo("Hello.Tests/ShapeTests.cs"));
    }

    /// <summary>Exactly one of <c>symbol</c> and <c>path</c>, or the tool says which to give.</summary>
    [TestCase(null, null, "give symbol")]
    [TestCase("ShapeTests", "Hello.Tests/ShapeTests.cs", "not both")]
    public async Task ExactlyOneOfSymbolAndPath(string? symbol, string? path, string expected)
    {
        using var workspace = TempWorkspace.Create("run-arguments");
        var (context, engine, _) = Fixture(workspace);

        var refused = await Assert.ThrowsAsync<McpException>(() =>
            TestTools.RunTestsAsync(context, symbol, path, cancellationToken: Cancellation));

        Assert.That(refused!.Message, Contains.Substring(expected).Using(StringComparison.Ordinal));
        Assert.That(engine.Calls, Has.No.Member(nameof(IRoslynEngine.RunTestsAsync)));
    }

    /// <summary>A file that does not exist is refused before anything is run.</summary>
    [Test]
    public async Task AMissingFileIsRefused()
    {
        using var workspace = TempWorkspace.Create("run-missing");
        var (context, engine, _) = Fixture(workspace);

        var refused = await Assert.ThrowsAsync<McpException>(() =>
            TestTools.RunTestsAsync(context, path: "Hello.Tests/Nope.cs", cancellationToken: Cancellation));

        Assert.That(refused!.Message, Contains.Substring("Nope.cs").Using(StringComparison.Ordinal));
        Assert.That(engine.Calls, Has.No.Member(nameof(IRoslynEngine.RunTestsAsync)));
    }

    /// <summary>
    /// A path outside the workspace is refused with words about the path, not the edit applier's "refused
    /// to write the edit", which would tell a model it had asked for a write.
    /// </summary>
    [Test]
    public async Task APathOutsideTheWorkspaceIsRefusedAsAPath()
    {
        using var workspace = TempWorkspace.Create("run-outside-path");
        var (context, engine, _) = Fixture(workspace);

        var refused = await Assert.ThrowsAsync<McpException>(() =>
            TestTools.RunTestsAsync(context, path: "../Elsewhere/ShapeTests.cs", cancellationToken: Cancellation));

        Assert.That(refused!.Message, Contains.Substring("'../Elsewhere/ShapeTests.cs' is outside it").Using(StringComparison.Ordinal));
        Assert.That(refused.Message.Contains("write", StringComparison.Ordinal), Is.False, refused.Message);
        Assert.That(engine.Calls, Has.No.Member(nameof(IRoslynEngine.RunTestsAsync)));
    }

    /// <summary>
    /// The gate comes first (D66): a loading workspace answers <c>loading</c>, and nothing is built or run
    /// against a workspace Roslyn would describe as empty (C27).
    /// </summary>
    [Test]
    public async Task ALoadingWorkspaceRunsNothing()
    {
        using var workspace = TempWorkspace.Create("run-loading");
        var (context, engine, _) = Fixture(workspace);
        engine.State = new WorkspaceState(WorkspaceLoadStatus.Loading, ProjectsLoaded: 1, ProjectsTotal: 3);

        var result = await TestTools.RunTestsAsync(context, "ShapeTests", cancellationToken: Cancellation);

        Assert.That(result.Status, Is.EqualTo(ToolStatus.Loading));
        Assert.That(result.Outcome, Is.Null);
        Assert.That(engine.Calls, Has.No.Member(nameof(IRoslynEngine.RunTestsAsync)));
    }

    /// <summary>
    /// The engine's updates become MCP progress: one per stage, per change in the counts and per
    /// heartbeat, never one per build line, with a progress number that only goes up (D132).
    /// </summary>
    [Test]
    public async Task UpdatesBecomeProgressPerStageCountAndHeartbeat()
    {
        using var workspace = TempWorkspace.Create("run-progress");
        var (context, engine, _) = Fixture(workspace);
        var counts = new TestRunCounts { TestsPassed = 1, TotalTests = 1 };

        engine.TestRunUpdates.AddRange(
        [
            Update("Building project...", null, 1),
            Update("Building project...", null, 2),
            Update("Building project...", null, 30),
            Update("Building project...", null, 30, heartbeat: true),
            Update("Discovering tests...", null, 31),
            Update("Running tests...", new TestRunCounts { TotalTests = 1 }, 33),
            Update("Running tests...", counts, 34),
            Update("Running tests...", counts, 35),
        ]);

        var progress = new Collecting();
        await TestTools.RunTestsAsync(context, "ShapeTests", progress: progress, cancellationToken: Cancellation);

        Assert.That(progress.Values.Select(static value => value.Progress), Is.EqualTo([1f, 2f, 3f, 4f, 5f]));
        Assert.That(progress.Values[0].Message, Does.StartWith("Building project...").Using(StringComparison.Ordinal));
        Assert.That(progress.Values[4].Message, Does.StartWith("Running tests... 1 of 1 run, 0 failed").Using(StringComparison.Ordinal));
    }

    /// <summary>
    /// Through a real MCP client: the SDK binds the tool's progress parameter to the request's progress
    /// token, the notifications arrive under it, and the parameter is nowhere in the schema (D132).
    /// <c>SmokeTest</c> proves the same on the published Native AOT binary.
    /// </summary>
    [Test]
    public async Task AClientWithAProgressTokenReceivesTheRunsProgress()
    {
        using var workspace = TempWorkspace.Create("run-client");
        var engine = new FakeRoslynEngine();
        Script(workspace, engine);

        engine.TestRunUpdates.Add(Update("Building project...", null, 1));
        engine.TestRunUpdates.Add(Update("Running tests...", new TestRunCounts { TestsPassed = 1, TotalTests = 1 }, 5));
        engine.TestRun = new TestRunSnapshot(
            TestRunState.Completed,
            [
                new TestRunPartial { Stage = "Building project...", Message = "Build succeeded." },
                new TestRunPartial
                {
                    Stage = "Running tests...",
                    Message = "[Passed] Hello.Tests.ShapeTests.SquareHasAnArea\r\n",
                    Progress = new TestRunCounts { TestsPassed = 1, TotalTests = 1 },
                },
            ],
            TimeSpan.FromSeconds(2));

        // The run answers only once the client has its updates. The SDK sends progress without waiting for
        // it, handles each message on a task of its own and drops progress for a call that has ended, so an
        // update the answer overtakes never arrives, however long the test waits for it.
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.TestRunHold = hold.Task;

        await using var server = await InMemoryServer.StartAsync(engine, workspace.Root, cancellationToken: Cancellation);

        var received = new ConcurrentQueue<ProgressNotificationValue>();
        var reporter = new SynchronousProgress(received.Enqueue);

        var calling = server.Client.CallToolAsync(
            "runTests",
            new Dictionary<string, object?> { ["symbol"] = "ShapeTests" },
            reporter,
            cancellationToken: Cancellation).AsTask();

        // A call that ended while its run was held was refused before it ran, and its text says why.
        await SpinUntilAsync(() => received.Count >= 2 || calling.IsCompleted);
        hold.SetResult();

        var call = await calling;

        Assert.That(call.IsError, Is.Not.True, InMemoryServer.Text(call));

        var structured = call.StructuredContent!.Value;
        Assert.That(structured.GetProperty("outcome").GetString(), Is.EqualTo("passed"));
        Assert.That(structured.GetProperty("passed").GetInt32(), Is.EqualTo(1));

        Assert.That(received.Select(static value => value.Message), Has.Some.StartsWith("Running tests...").Using(StringComparison.Ordinal));
    }

    /// <summary>A symbol in metadata has no tests to run, and says where it is.</summary>
    [Test]
    public async Task ASymbolOutsideTheWorkspaceIsRefused()
    {
        using var workspace = TempWorkspace.Create("run-outside");
        var (context, engine, _) = Fixture(workspace);
        engine.Symbols.Clear();
        engine.Symbols.Add(new SymbolInformation
        {
            Name = "Assert",
            Kind = 5,
            ContainerName = "project Hello.Tests (net10.0)",
            Location = new LspLocation
            {
                Uri = new Uri(Path.Combine(Path.GetTempPath(), "metadata", "Assert.cs")).AbsoluteUri,
                Range = Range(3, 13, 3, 19),
            },
        });

        var refused = await Assert.ThrowsAsync<McpException>(() =>
            TestTools.RunTestsAsync(context, "Assert", cancellationToken: Cancellation));

        Assert.That(refused!.Message, Contains.Substring("Assert").Using(StringComparison.Ordinal));
        Assert.That(engine.Calls, Has.No.Member(nameof(IRoslynEngine.RunTestsAsync)));
    }

    private static (RoslynToolContext Context, FakeRoslynEngine Engine, string File) Fixture(TempWorkspace workspace)
    {
        var (context, engine) = ToolTestHost.CreateContext(workspace);
        var file = Script(workspace, engine);
        return (context, engine, file);
    }

    private static string Script(TempWorkspace workspace, FakeRoslynEngine engine)
    {
        var file = workspace.File_("Hello.Tests/ShapeTests.cs", ShapeTestsSource);
        var project = workspace.File_("Hello.Tests/Hello.Tests.csproj", "<Project />");
        var uri = WorkspacePathGuard.ToUri(file);

        engine.State = new WorkspaceState(
            WorkspaceLoadStatus.Ready,
            Projects: [new WorkspaceProject("Hello.Tests", project, ["net10.0"])]);

        engine.Symbols.Add(Symbol("ShapeTests", 5, file, 4, 13, "project Hello.Tests (net10.0)"));
        engine.Symbols.Add(Symbol("SquareHasAnArea", 6, file, 7, 16, "in ShapeTests (project Hello.Tests (net10.0))"));

        engine.DocumentSymbols[uri] =
        [
            Node("Hello.Tests", 3, (2, 0), (11, 1), (2, 10), (2, 21),
                Node("ShapeTests", 5, (4, 0), (11, 1), (4, 13), (4, 23),
                    Node("SquareHasAnArea()", 6, (6, 4), (10, 5), (7, 16), (7, 31)))),
        ];

        return file;
    }

    private static TestRunUpdate Update(string stage, TestRunCounts? counts, int received, bool heartbeat = false) =>
        new(TestRunState.Running, stage, counts, received, TimeSpan.FromSeconds(received), heartbeat);

    private static async Task SpinUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);

        while (!condition())
        {
            Assert.That(DateTime.UtcNow, Is.LessThan(deadline), "the condition never held");
            await Task.Delay(10, Cancellation);
        }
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

    /// <summary>What a tool reported, in order.</summary>
    private sealed class Collecting : IProgress<ProgressNotificationValue>
    {
        internal List<ProgressNotificationValue> Values { get; } = [];

        public void Report(ProgressNotificationValue value) => Values.Add(value);
    }

    /// <summary>Unlike <see cref="Progress{T}"/>, reports on the caller's thread, with no context to post to.</summary>
    private sealed class SynchronousProgress(Action<ProgressNotificationValue> report) : IProgress<ProgressNotificationValue>
    {
        public void Report(ProgressNotificationValue value) => report(value);
    }
}
