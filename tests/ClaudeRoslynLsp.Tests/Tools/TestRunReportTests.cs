using ClaudeRoslynLsp.Edits;
using ClaudeRoslynLsp.Mcp.Engine;
using ClaudeRoslynLsp.Mcp.Models;
using ClaudeRoslynLsp.Mcp.Tools;

using ModelContextProtocol;

using NUnit.Framework;

namespace ClaudeRoslynLsp.Tests.Tools;

/// <summary>
/// What <c>runTests</c> makes of a run's stream (D132): the messages are the pinned server's, as the
/// probes of 2026-12-06 received them (C87, C88), with the probe's directory replaced by this test's
/// workspace so the paths in them are inside it.
/// </summary>
public class TestRunReportTests
{
    private const string Building = "Building project...";
    private const string Discovering = "Discovering tests...";
    private const string Running = "Running tests...";

    /// <summary>
    /// A failed build answers with the compiler's errors, each once although the build prints them twice,
    /// at a workspace-relative path with the line, the column and the id (C88).
    /// </summary>
    [Test]
    public void AFailedBuildAnswersWithItsCompilerErrorsOnce()
    {
        using var workspace = TempWorkspace.Create("report-build");
        var guard = new WorkspacePathGuard(workspace.Root);
        var program = Path.Combine(workspace.Root, "Hello.App", "Program.cs");
        var project = Path.Combine(workspace.Root, "Hello.App", "Hello.App.csproj");
        var error = $"{program}(22,17): error CS0029: Cannot implicitly convert type 'string' to 'int' [{project}]";

        var snapshot = new TestRunSnapshot(
            TestRunState.Failed,
            [
                Build("  Determining projects to restore..."),
                Build("  All projects are up-to-date for restore."),
                Build($"  Hello.Core -> {Path.Combine(workspace.Root, "Hello.Core", "bin", "Hello.Core.dll")}"),
                Build(error),
                Build(string.Empty),
                Build("Build FAILED."),
                Build(string.Empty),
                Build(error),
                Build("    0 Warning(s)"),
                Build("    1 Error(s)"),
            ],
            TimeSpan.FromSeconds(1.4),
            ErrorCode: -32000,
            ErrorMessage: "Failed to run build, see test output for details");

        var result = TestRunReport.Build(snapshot, "Hello.Tests.ShapeTests", "Hello.Tests", guard);

        Assert.That(result.Status, Is.EqualTo(ToolStatus.Ok));
        Assert.That(result.Outcome, Is.EqualTo("buildFailed"));
        Assert.That(result.Failures, Is.Null);
        Assert.That(result.BuildErrors, Has.Count.EqualTo(1));

        var only = result.BuildErrors![0];
        Assert.That(only.Id, Is.EqualTo("CS0029"));
        Assert.That(only.Path, Is.EqualTo("Hello.App/Program.cs"));
        Assert.That((only.Line, only.Column), Is.EqualTo((22, 17)));
        Assert.That(only.Message, Is.EqualTo("Cannot implicitly convert type 'string' to 'int'"));
        Assert.That(result.Note, Does.StartWith("The build failed").Using(StringComparison.Ordinal));
    }

    /// <summary>
    /// A build that failed without one canonical error still says something to act on: its last lines.
    /// </summary>
    [Test]
    public void AFailedBuildWithNoCanonicalErrorAnswersWithItsLastLines()
    {
        using var workspace = TempWorkspace.Create("report-build-tail");
        var guard = new WorkspacePathGuard(workspace.Root);

        var snapshot = new TestRunSnapshot(
            TestRunState.Failed,
            [Build("  Determining projects to restore..."), Build("Something went wrong in a task."), Build("Build FAILED.")],
            TimeSpan.FromSeconds(1),
            ErrorCode: -32000,
            ErrorMessage: "Failed to run build, see test output for details");

        var result = TestRunReport.Build(snapshot, "t", null, guard);

        Assert.That(result.Outcome, Is.EqualTo("buildFailed"));
        Assert.That(
            result.BuildErrors!.Select(static error => error.Message),
            Is.EqualTo(["Determining projects to restore...", "Something went wrong in a task.", "Build FAILED."]));
    }

    /// <summary>
    /// MSBuild's own errors have a project file or a tool as their origin and no position; a tool's name
    /// is not reported as a path.
    /// </summary>
    [Test]
    public void AProjectOrToolErrorHasNoPosition()
    {
        using var workspace = TempWorkspace.Create("report-msbuild");
        var guard = new WorkspacePathGuard(workspace.Root);
        var project = Path.Combine(workspace.Root, "App", "App.csproj");

        var errors = TestRunReport.BuildErrorsOf(
            [
                $"{project} : error NU1101: Unable to find package Nope. No packages exist with this id in source(s): nuget.org",
                "CSC : error CS5001: Program does not contain a static 'Main' method suitable for an entry point [x.csproj]",
            ],
            guard);

        Assert.That(errors, Has.Count.EqualTo(2));
        Assert.That((errors[0].Id, errors[0].Path, errors[0].Line), Is.EqualTo(("NU1101", "App/App.csproj", (int?) null)));
        Assert.That((errors[1].Id, errors[1].Path), Is.EqualTo(("CS5001", (string?) null)));
        Assert.That(errors[1].Message, Does.StartWith("Program does not contain").Using(StringComparison.Ordinal));
    }

    /// <summary>
    /// A failed test is reported with its name, its message de-indented, and its stack cut to the frames in
    /// workspace files, workspace-relative — the shape C87 records.
    /// </summary>
    [Test]
    public void AFailedTestComesWithItsMessageAndAStackOfWorkspaceFrames()
    {
        using var workspace = TempWorkspace.Create("report-failed");
        var guard = new WorkspacePathGuard(workspace.Root);
        var tests = Path.Combine(workspace.Root, "Hello.Tests", "ShapeTests.cs");

        var result = TestRunReport.Build(Completed(FailingRun(tests, "\r\n")), "Hello.Tests.ShapeTests", "Hello.Tests", guard);

        Assert.That(result.Outcome, Is.EqualTo("failed"));
        Assert.That((result.Passed, result.Failed, result.Skipped, result.Total), Is.EqualTo((3, 1, 0, 4)));
        Assert.That(result.Failures, Has.Count.EqualTo(1));

        var failure = result.Failures![0];
        Assert.That(failure.Name, Is.EqualTo("Hello.Tests.ShapeTests.SquareHasAnArea"));
        Assert.That(failure.Message, Is.EqualTo("Assert.Equal() Failure: Values differ\nExpected: 5\nActual:   4"));
        Assert.That(
            failure.Stack,
            Is.EqualTo("at Hello.Tests.ShapeTests.SquareHasAnArea() in Hello.Tests/ShapeTests.cs:line 30"));
        Assert.That(result.Note, Does.StartWith("1 of 4 tests failed").Using(StringComparison.Ordinal));
    }

    /// <summary>A server on Linux writes <c>\n</c> where Windows writes <c>\r\n</c>; the answer is the same.</summary>
    [Test]
    public void LineFeedsAloneReadTheSame()
    {
        using var workspace = TempWorkspace.Create("report-lf");
        var guard = new WorkspacePathGuard(workspace.Root);
        var tests = Path.Combine(workspace.Root, "Hello.Tests", "ShapeTests.cs");

        var crlf = TestRunReport.Build(Completed(FailingRun(tests, "\r\n")), "t", null, guard);
        var lf = TestRunReport.Build(Completed(FailingRun(tests, "\n")), "t", null, guard);

        Assert.That(lf.Failures, Is.EqualTo(crlf.Failures));
    }

    /// <summary>
    /// Stage names and section labels are Roslyn's localized resources; the answer is read from their order
    /// and the indentation, so another language's words give the same failure.
    /// </summary>
    [Test]
    public void LocalizedStagesAndLabelsReadTheSame()
    {
        using var workspace = TempWorkspace.Create("report-localized");
        var guard = new WorkspacePathGuard(workspace.Root);
        var tests = Path.Combine(workspace.Root, "Hello.Tests", "ShapeTests.cs");

        var localized = FailingRun(tests, "\r\n")
            .Select(static partial => partial with
            {
                Stage = partial.Stage switch
                {
                    Building => "Projekt wird erstellt...",
                    Discovering => "Tests werden ermittelt...",
                    _ => "Tests werden ausgeführt...",
                },
                Message = partial.Message
                    .Replace("    Message:", "    Meldung:", StringComparison.Ordinal)
                    .Replace("    Stack Trace:", "    Stapelüberwachung:", StringComparison.Ordinal),
            })
            .ToList();

        var english = TestRunReport.Build(Completed(FailingRun(tests, "\r\n")), "t", null, guard);
        var german = TestRunReport.Build(Completed(localized), "t", null, guard);

        Assert.That(german.Outcome, Is.EqualTo("failed"));
        Assert.That(german.Failures, Is.EqualTo(english.Failures));
    }

    /// <summary>A run that passed says so with its counts, and lists no failure.</summary>
    [Test]
    public void APassingRunReportsItsCounts()
    {
        using var workspace = TempWorkspace.Create("report-passed");
        var guard = new WorkspacePathGuard(workspace.Root);

        var partials = new List<TestRunPartial>
        {
            Build("Build succeeded."),
            Discover("\r\nStarting test discovery"),
            Discover("Found 4 tests in 1s"),
            Run("\r\nStarting test run", 0, 0, 4),
            Run("[Passed] A\r\n[Passed] B\r\n[Skipped] C\r\n[Passed] D\r\n", 3, 0, 4, skipped: 1),
            Run("==== Summary ====\r\nPassed!  - Failed:    0, Passed:    3, Skipped:    1, Total:    4\r\n", 3, 0, 4, skipped: 1),
        };

        var result = TestRunReport.Build(Completed(partials), "Hello.Tests.ShapeTests", "Hello.Tests", guard);

        Assert.That(result.Outcome, Is.EqualTo("passed"));
        Assert.That((result.Passed, result.Failed, result.Skipped, result.Total), Is.EqualTo((3, 0, 1, 4)));
        Assert.That(result.Failures, Is.Null);
        Assert.That(result.Target, Is.EqualTo("Hello.Tests.ShapeTests"));
        Assert.That(result.Project, Is.EqualTo("Hello.Tests"));
        Assert.That(result.Note, Does.StartWith("All 4 tests passed (1 skipped)").Using(StringComparison.Ordinal));
    }

    /// <summary>
    /// A run whose results stop short of its total ended early, and is not reported as passed.
    /// </summary>
    [Test]
    public void ARunThatEndedEarlyIsNotAPass()
    {
        using var workspace = TempWorkspace.Create("report-early");
        var guard = new WorkspacePathGuard(workspace.Root);

        var result = TestRunReport.Build(
            Completed(
            [
                Build("Build succeeded."),
                Run("\r\nStarting test run", 0, 0, 4),
                Run("[Passed] A\r\n", 1, 0, 4),
                Run("Test run error: the test host crashed", 1, 0, 4),
            ]),
            "t",
            null,
            guard);

        Assert.That(result.Outcome, Is.EqualTo("failed"));
        Assert.That(result.Note, Contains.Substring("3 of the 4 tests reported no result").Using(StringComparison.Ordinal));
        Assert.That(result.Note, Contains.Substring("the test host crashed").Using(StringComparison.Ordinal));
    }

    /// <summary>
    /// No test method in the range, and no test VSTest discovered, are two different reasons, and the note
    /// says which (C91).
    /// </summary>
    [TestCase("No test methods found in requested range", "found no test method")]
    [TestCase("Found 0 tests in 812ms", "VSTest discovered none")]
    [TestCase("Keine Testmethoden gefunden", "No test ran.")]
    public void AnEmptyDiscoverySaysWhy(string message, string expected)
    {
        using var workspace = TempWorkspace.Create("report-empty");
        var guard = new WorkspacePathGuard(workspace.Root);

        var result = TestRunReport.Build(
            Completed([Build("Build succeeded."), Discover("\r\nStarting test discovery"), Discover(message)]),
            "Hello.Core.Calculator",
            "Hello.Core",
            guard);

        Assert.That(result.Outcome, Is.EqualTo("noTests"));
        Assert.That(result.Total, Is.Zero);
        Assert.That(result.Note, Contains.Substring(expected).Using(StringComparison.Ordinal));
    }

    /// <summary>
    /// A run that has not ended answers <c>running</c> with what it has so far, and says to call again rather
    /// than presenting a part as the whole (D132).
    /// </summary>
    [Test]
    public void ARunThatGoesOnSaysSoAndHowToWaitForIt()
    {
        using var workspace = TempWorkspace.Create("report-running");
        var guard = new WorkspacePathGuard(workspace.Root);
        var tests = Path.Combine(workspace.Root, "Hello.Tests", "ShapeTests.cs");
        var partials = FailingRun(tests, "\r\n").Take(9).ToList();

        var result = TestRunReport.Build(
            new TestRunSnapshot(TestRunState.Running, partials, TimeSpan.FromSeconds(40)),
            "t",
            null,
            guard);

        Assert.That(result.Status, Is.EqualTo(ToolStatus.Ok));
        Assert.That(result.Outcome, Is.EqualTo("running"));
        Assert.That(result.Note, Does.StartWith("The run continues after 40 s, 0 of 4 tests have run").Using(StringComparison.Ordinal));
        Assert.That(result.Note, Contains.Substring("same arguments").Using(StringComparison.Ordinal));
    }

    /// <summary>A run still building says it is building.</summary>
    [Test]
    public void ARunStillBuildingSaysSo()
    {
        using var workspace = TempWorkspace.Create("report-building");
        var guard = new WorkspacePathGuard(workspace.Root);

        var result = TestRunReport.Build(
            new TestRunSnapshot(TestRunState.Running, [Build("  Determining projects to restore...")], TimeSpan.FromSeconds(40)),
            "t",
            null,
            guard);

        Assert.That(result.Note, Contains.Substring("building").Using(StringComparison.Ordinal));
    }

    /// <summary>A run waiting its turn says why: runs go one at a time (C90).</summary>
    [Test]
    public void AQueuedRunSaysItIsWaitingForAnother()
    {
        using var workspace = TempWorkspace.Create("report-queued");

        var result = TestRunReport.Build(
            new TestRunSnapshot(TestRunState.Queued, [], TimeSpan.FromSeconds(40)),
            "t",
            null,
            new WorkspacePathGuard(workspace.Root));

        Assert.That(result.Outcome, Is.EqualTo("running"));
        Assert.That(result.Note, Does.StartWith("Waiting for another test run").Using(StringComparison.Ordinal));
    }

    /// <summary>A run whose files changed after it was asked for says it may not include the edit.</summary>
    [Test]
    public void ARunOvertakenByAnEditSaysSo()
    {
        using var workspace = TempWorkspace.Create("report-changed");

        var result = TestRunReport.Build(
            new TestRunSnapshot(TestRunState.Completed, [Build("Build succeeded.")], TimeSpan.FromSeconds(5), ChangedSinceStart: true),
            "t",
            null,
            new WorkspacePathGuard(workspace.Root));

        Assert.That(result.Note, Does.StartWith("Files changed after this run was asked for").Using(StringComparison.Ordinal));
    }

    /// <summary>
    /// A run that stopped, or that Roslyn refused for anything but the build, is an error with the
    /// stream's last lines, never an answer that reads as a result.
    /// </summary>
    [Test]
    public void AStoppedOrRefusedRunIsAnError()
    {
        using var workspace = TempWorkspace.Create("report-errors");
        var guard = new WorkspacePathGuard(workspace.Root);

        var stopped = Assert.Throws<McpException>(() => TestRunReport.Build(
            new TestRunSnapshot(
                TestRunState.Stopped,
                [Build("Build succeeded.")],
                TimeSpan.FromSeconds(3),
                StopReason: "the language server was relaunched"),
            "t",
            null,
            guard));

        Assert.That(stopped!.Message, Contains.Substring("the language server was relaunched").Using(StringComparison.Ordinal));
        Assert.That(stopped.Message, Contains.Substring("Build succeeded.").Using(StringComparison.Ordinal));

        var refused = Assert.Throws<McpException>(() => TestRunReport.Build(
            new TestRunSnapshot(
                TestRunState.Failed,
                [Build("Build succeeded."), Discover("\r\nStarting test discovery")],
                TimeSpan.FromSeconds(3),
                ErrorCode: -32000,
                ErrorMessage: "Output path x.dll is missing"),
            "t",
            null,
            guard));

        Assert.That(refused!.Message, Contains.Substring("Output path x.dll is missing").Using(StringComparison.Ordinal));
    }

    /// <summary>
    /// Many failures with long messages are cut to D116's budget, with a note saying how many were kept
    /// and how to see the rest.
    /// </summary>
    [Test]
    public void ManyFailuresAreCutToTheResultBudget()
    {
        using var workspace = TempWorkspace.Create("report-budget");
        var guard = new WorkspacePathGuard(workspace.Root);
        var message = new string('x', 1500);

        var results = string.Concat(Enumerable.Range(0, 60).Select(index =>
            $"[Failed] T{index}\r\n    Message:\r\n        {message}\r\n"));

        var result = TestRunReport.Build(
            Completed([Build("Build succeeded."), Run("\r\nStarting test run", 0, 0, 60), Run(results, 0, 60, 60)]),
            "t",
            null,
            guard);

        Assert.That(result.Failures!.Count, Is.LessThan(60));
        Assert.That(result.HasMore, Is.True);
        Assert.That(ResultBudget.Measure(result), Is.LessThanOrEqualTo(ResultBudget.MaxCharacters));
        Assert.That(result.Note, Contains.Substring($"Cut to {result.Failures.Count} of 60 failures").Using(StringComparison.Ordinal));
    }

    /// <summary>
    /// A run that is still going is cut to D116's budget as a finished one is: forty seconds into a class
    /// with dozens of long failures, the answer so far is no larger than the answer at the end.
    /// </summary>
    [Test]
    public void ARunningAnswerIsCutToTheResultBudget()
    {
        using var workspace = TempWorkspace.Create("report-running-budget");
        var guard = new WorkspacePathGuard(workspace.Root);
        var message = new string('x', 1500);

        var results = string.Concat(Enumerable.Range(0, 60).Select(index =>
            $"[Failed] T{index}\r\n    Message:\r\n        {message}\r\n"));

        var result = TestRunReport.Build(
            new TestRunSnapshot(
                TestRunState.Running,
                [Build("Build succeeded."), Run("\r\nStarting test run", 0, 0, 100), Run(results, 0, 60, 100)],
                TimeSpan.FromSeconds(40)),
            "t",
            null,
            guard);

        Assert.That(result.Outcome, Is.EqualTo("running"));
        Assert.That(result.Failures!.Count, Is.LessThan(60));
        Assert.That(result.HasMore, Is.True);
        Assert.That(ResultBudget.Measure(result), Is.LessThanOrEqualTo(ResultBudget.MaxCharacters));
    }

    /// <summary>
    /// The summary that closes a run is not part of the last failure: a failure with a message and no stack
    /// keeps its message alone, whether the summary comes in a message of its own, as the pinned server
    /// sends it, or after it in the same one.
    /// </summary>
    [TestCase(true)]
    [TestCase(false)]
    public void TheSummaryIsNotPartOfALastFailureWithoutAStack(bool separateMessage)
    {
        using var workspace = TempWorkspace.Create("report-summary-message");
        var guard = new WorkspacePathGuard(workspace.Root);

        const string Failure = "[Failed] Hello.Tests.ShapeTests.Broken\r\n    Message:\r\n        It broke.\r\n";
        const string Summary = "==== Summary ====\r\nFailed!  - Failed:    1, Passed:    0, Skipped:    0, Total:    1, Duration: 4ms\r\n";

        List<TestRunPartial> partials = separateMessage
            ? [Build("Build succeeded."), Run("\r\nStarting test run", 0, 0, 1), Run(Failure, 0, 1, 1), Run(string.Empty, 0, 1, 1), Run(Summary, 0, 1, 1)]
            : [Build("Build succeeded."), Run("\r\nStarting test run", 0, 0, 1), Run(Failure + "\r\n" + Summary, 0, 1, 1)];

        var failure = TestRunReport.Build(Completed(partials), "t", null, guard).Failures!.Single();

        Assert.That(failure.Message, Is.EqualTo("It broke."));
        Assert.That(failure.Stack, Is.Null);
    }

    /// <summary>
    /// A stack with no frame in the workspace keeps its own first frames, and the summary after it is not
    /// taken for frames.
    /// </summary>
    [Test]
    public void TheSummaryIsNotTakenForTheFramesOfAStackWithNoWorkspaceFrame()
    {
        using var workspace = TempWorkspace.Create("report-summary-stack");
        var guard = new WorkspacePathGuard(workspace.Root);

        var failure = string.Join(
            "\r\n",
            "[Failed] Hello.Tests.ShapeTests.Broken",
            "    Message:",
            "        It broke.",
            "    Stack Trace:",
            "           at Xunit.Assert.Fail(String message)",
            string.Empty);

        var result = TestRunReport.Build(
            Completed(
            [
                Build("Build succeeded."),
                Run("\r\nStarting test run", 0, 0, 1),
                Run(failure, 0, 1, 1),
                Run("==== Summary ====\r\nFailed!  - Failed:    1, Passed:    0, Skipped:    0, Total:    1\r\n", 0, 1, 1),
            ]),
            "t",
            null,
            guard);

        Assert.That(result.Failures!.Single().Stack, Is.EqualTo("at Xunit.Assert.Fail(String message)"));
    }

    /// <summary>The failing run of C87, its lines joined with <paramref name="newline"/> as the server's platform writes them.</summary>
    private static List<TestRunPartial> FailingRun(string testFile, string newline) =>
    [
        Build("  Determining projects to restore..."),
        Build("  All projects are up-to-date for restore."),
        Build("Build succeeded."),
        Build("    0 Warning(s)"),
        Discover(newline + "Starting test discovery"),
        Discover("[xUnit.net 00:00:00.00] xUnit.net VSTest Adapter v3.1.5+1b188a7b0a (64-bit .NET 10.0.15)"),
        Discover("[xUnit.net 00:00:00.71]   Discovering: Hello.Tests"),
        Discover("Found 4 tests in 1s"),
        Run(newline + "Starting test run", 0, 0, 4),
        Run(
            string.Join(
                newline,
                "[Passed] Hello.Tests.ShapeTests.CircleHasAnArea",
                "[Passed] Hello.Tests.ShapeTests.TheCallerCallsOnce",
                "[Passed] Hello.Tests.ShapeTests.TheCalculatorComputes",
                "[Failed] Hello.Tests.ShapeTests.SquareHasAnArea",
                "    Message:",
                "        Assert.Equal() Failure: Values differ",
                "        Expected: 5",
                "        Actual:   4",
                "    Stack Trace:",
                $"           at Hello.Tests.ShapeTests.SquareHasAnArea() in {testFile}:line 30",
                "           at System.Reflection.MethodBaseInvoker.InterpretedInvoke_Method(Object obj, IntPtr* args)",
                "           at System.Reflection.MethodBaseInvoker.InvokeWithNoArgs(Object obj, BindingFlags invokeAttr)",
                string.Empty),
            3,
            1,
            4),
        Run(string.Empty, 3, 1, 4),
        Run("==== Summary ====" + newline + "Failed!  - Failed:    1, Passed:    3, Skipped:    0, Total:    4, Duration: 562ms" + newline, 3, 1, 4),
    ];

    private static TestRunSnapshot Completed(IReadOnlyList<TestRunPartial> partials) =>
        new(TestRunState.Completed, partials, TimeSpan.FromSeconds(4.2));

    private static TestRunPartial Build(string message) => new() { Stage = Building, Message = message };

    private static TestRunPartial Discover(string message) => new() { Stage = Discovering, Message = message };

    private static TestRunPartial Run(string message, int passed, int failed, int total, int skipped = 0) => new()
    {
        Stage = Running,
        Message = message,
        Progress = new TestRunCounts
        {
            TestsPassed = passed,
            TestsFailed = failed,
            TestsSkipped = skipped,
            TotalTests = total,
        },
    };
}
