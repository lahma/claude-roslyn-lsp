using System.Diagnostics;

using ClaudeRoslynLsp.Adapter;
using ClaudeRoslynLsp.Configuration;
using ClaudeRoslynLsp.Edits;
using ClaudeRoslynLsp.Mcp.Engine;
using ClaudeRoslynLsp.Mcp.Models;
using ClaudeRoslynLsp.Mcp.Tools;
using ClaudeRoslynLsp.Roslyn;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

using NUnit.Framework;

namespace ClaudeRoslynLsp.Tests.Live;

/// <summary>
/// <c>runTests</c> against a <b>real</b> Roslyn (D132): the fixture's deliberate CS0029 answered as a failed
/// build naming it, then the build fixed and <c>ShapeTests</c> run with exact counts, then one assertion
/// broken and the failing test named with its message and stack (C87, C88).
/// </summary>
/// <remarks>
/// <para>
/// Opt-in through <c>CLAUDE_ROSLYN_LSP_LIVE_TESTS=1</c>, over a private copy of
/// <c>tests/fixtures/HelloSolution</c> — the phases rewrite <c>Program.cs</c> and <c>ShapeTests.cs</c>, which
/// the repository's own copy must never have (D59) — and an engine of its own. What is under test is the
/// pinned server's: that it builds, discovers through VSTest and streams what this repository parses, on
/// Windows and on CI's Linux alike. A scripted backend can only restate those beliefs.
/// </para>
/// <para>
/// One method, for D59's reason: the phases are one sequence over one copy, each depending on the edit
/// before it.
/// </para>
/// </remarks>
[Category("Live")]
public class RunTestsLiveTests
{
    /// <summary>How many times one phase calls again while the run answers <c>running</c>.</summary>
    /// <remarks>Forty seconds a call (<see cref="TestTools.RunBudget"/>); a cold restore and build of the fixture on a busy runner is well inside five.</remarks>
    private const int MaxCalls = 5;

    private readonly TextWriter _output = TestContext.Out;

    private static CancellationToken Cancellation => TestContext.CurrentContext.CancellationToken;

    /// <summary>
    /// A failed build names its error; a fixed build runs the class's four tests; a broken assertion is
    /// reported by name, message and stack; a file runs whole; a class with no test runs nothing.
    /// </summary>
    [Test]
    public async Task TestsRunThroughRoslynAndAnswerWithWhatHappened()
    {
        if (Environment.GetEnvironmentVariable(AdapterLiveFixture.EnableVariable) is not ("1" or "true" or "TRUE"))
        {
            Assert.Ignore($"Set {AdapterLiveFixture.EnableVariable}=1 to run the test-run live test (it starts a real Roslyn and builds).");
        }

        using var workspace = TempWorkspace.Create("live-run-tests");
        CopyTree(RepositoryLayout.Path_("tests", "fixtures", "HelloSolution"), workspace.Root);

        foreach (var name in new[] { "Directory.Build.props", "Directory.Packages.props" })
        {
            File.Copy(RepositoryLayout.Path_("tests", "fixtures", name), Path.Combine(workspace.Root, name), true);
        }

        var configuredHome = Environment.GetEnvironmentVariable("CLAUDE_ROSLYN_LSP_HOME");
        using var temporaryHome = string.IsNullOrWhiteSpace(configuredHome) ? TempWorkspace.Create("live-run-tests-home") : null;
        var solution = Path.Combine(workspace.Root, "HelloSolution.slnx");

        var options = new ClaudeRoslynLspOptions
        {
            Home = temporaryHome?.Root ?? configuredHome!,
            Solution = solution,
            SolutionVariable = "CLAUDE_ROSLYN_LSP_SOLUTION",
            RoslynLogLevel = LogLevel.Information,
        };

        var paths = AdapterPaths.Resolve(options, static _ => null);

        using (var client = NuGetPayloadDownloader.CreateHttpClient())
        {
            var locator = new RoslynServerLocator(
                options,
                paths,
                NullLogger.Instance,
                downloaderFactory: () => new NuGetPayloadDownloader(client, paths, NullLogger.Instance));

            var resolution = await locator.ResolveAsync(allowDownload: true);
            Assert.That(resolution.IsResolved, Is.True, resolution.Failure);
        }

        var logger = new TestOutputLogger(_output, LogLevel.Warning);
        var factory = new LaunchedRoslynFactory(options, paths, logger);

        await using var engine = new OwnedRoslynEngine(
            factory,
            options,
            () => new WorkspaceSelection(solution, [], "the test-run live test's own copy"),
            workspace.Root,
            TimeProvider.System,
            logger,
            () => new RoslynBackendIdentity(RoslynServerManifest.Version, factory.ProcessId));

        var guard = new WorkspacePathGuard(workspace.Root);
        var context = new RoslynToolContext(engine, options, guard, new WorkspaceEditApplier(guard), new EditCache());

        var loading = Stopwatch.StartNew();
        engine.Start();

        var ready = await engine.EnsureReadyAsync(TimeSpan.FromSeconds(options.ReadyTimeoutSeconds), Cancellation);
        Assert.That(ready.Status, Is.EqualTo(WorkspaceLoadStatus.Ready));
        _output.WriteLine($"workspace load                      {loading.Elapsed.TotalSeconds:F1} s");

        // Phase 1: the fixture as it is. Hello.Tests references Hello.App, whose Program.cs holds the
        // deliberate CS0029, so the build fails and the answer is the compiler's error, not "failed to run
        // build" (C88).
        var broken = await RunAsync(context, "ShapeTests", null, "ShapeTests, the build broken");

        Assert.That(broken.Outcome, Is.EqualTo("buildFailed"), broken.Note);
        Assert.That(broken.Total, Is.Zero);
        Assert.That(broken.BuildErrors, Is.Not.Null.And.Not.Empty);
        Assert.That(
            broken.BuildErrors!.Select(static error => $"{error.Id} {error.Path}:{error.Line}:{error.Column}"),
            Is.EqualTo(["CS0029 Hello.App/Program.cs:22:17"]));

        // Phase 2: the build fixed in the copy, and the whole class run: its four tests, all passing.
        var program = Path.Combine(workspace.Root, "Hello.App", "Program.cs");
        File.WriteAllText(program, File.ReadAllText(program).Replace("int x = \"s\";", "int x = 1;", StringComparison.Ordinal));

        var passed = await RunAsync(context, "ShapeTests", null, "ShapeTests, the build fixed");

        Assert.That(passed.Outcome, Is.EqualTo("passed"), passed.Note);
        Assert.That((passed.Passed, passed.Failed, passed.Skipped, passed.Total), Is.EqualTo((4, 0, 0, 4)));
        Assert.That(passed.Project, Is.EqualTo("Hello.Tests"));
        Assert.That(passed.Failures, Is.Null);

        // Phase 3: one assertion broken, and only its method run: one test, failed, named, with the
        // framework's message and a stack whose frame in the test file is workspace-relative (C87).
        var tests = Path.Combine(workspace.Root, "Hello.Tests", "ShapeTests.cs");
        File.WriteAllText(
            tests,
            File.ReadAllText(tests).Replace(
                "Assert.Equal(4.0, new Square(2.0).Area());",
                "Assert.Equal(5.0, new Square(2.0).Area());",
                StringComparison.Ordinal));

        var failed = await RunAsync(context, "ShapeTests.SquareHasAnArea", null, "SquareHasAnArea, broken");

        Assert.That(failed.Outcome, Is.EqualTo("failed"), failed.Note);
        Assert.That((failed.Passed, failed.Failed, failed.Total), Is.EqualTo((0, 1, 1)));
        Assert.That(failed.Failures, Has.Count.EqualTo(1));

        var failure = failed.Failures![0];
        Assert.That(failure.Name, Is.EqualTo("Hello.Tests.ShapeTests.SquareHasAnArea"));
        Assert.That(failure.Message, Contains.Substring("Expected: 5").Using(StringComparison.Ordinal));
        Assert.That(failure.Message, Contains.Substring("Actual:   4").Using(StringComparison.Ordinal));
        Assert.That(failure.Stack, Contains.Substring("Hello.Tests/ShapeTests.cs:").Using(StringComparison.Ordinal));
        Assert.That(failure.Stack, Does.Not.Contain(workspace.Root));

        // Phase 4: the file, whole: the class's four tests, the broken one among them.
        var file = await RunAsync(context, null, "Hello.Tests/ShapeTests.cs", "ShapeTests.cs, whole");

        Assert.That(file.Outcome, Is.EqualTo("failed"), file.Note);
        Assert.That((file.Passed, file.Failed, file.Total), Is.EqualTo((3, 1, 4)));
        Assert.That(file.Failures!.Select(static entry => entry.Name), Is.EqualTo(["Hello.Tests.ShapeTests.SquareHasAnArea"]));

        // Phase 5: a class with no test in it still builds, then runs nothing, and says why (C91).
        var none = await RunAsync(context, "Calculator", null, "Calculator, no tests");

        Assert.That(none.Outcome, Is.EqualTo("noTests"), none.Note);
        Assert.That(none.Note, Contains.Substring("found no test method").Using(StringComparison.Ordinal));
    }

    /// <summary>Runs, and calls again while the run answers <c>running</c>, as an agent is told to.</summary>
    private async Task<TestRunResult> RunAsync(RoslynToolContext context, string? symbol, string? path, string label)
    {
        var timer = Stopwatch.StartNew();
        TestRunResult result;
        var calls = 0;

        do
        {
            calls++;
            result = await TestTools.RunTestsAsync(context, symbol, path, cancellationToken: Cancellation);
        }
        while (result.Outcome == "running" && calls < MaxCalls);

        _output.WriteLine(
            $"runTests({label,-30}) {timer.Elapsed.TotalSeconds,5:F1} s, {calls} call(s): {result.Outcome} "
            + $"{result.Passed}/{result.Failed}/{result.Skipped} of {result.Total}");

        Assert.That(result.Status, Is.EqualTo(ToolStatus.Ok), result.Note);
        return result;
    }

    /// <summary>Copies a directory tree, skipping build output.</summary>
    private static void CopyTree(string source, string destination)
    {
        Directory.CreateDirectory(destination);

        foreach (var file in Directory.GetFiles(source))
        {
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)), overwrite: true);
        }

        foreach (var directory in Directory.GetDirectories(source))
        {
            if (Path.GetFileName(directory) is "bin" or "obj" or ".vs")
            {
                continue;
            }

            CopyTree(directory, Path.Combine(destination, Path.GetFileName(directory)));
        }
    }
}
