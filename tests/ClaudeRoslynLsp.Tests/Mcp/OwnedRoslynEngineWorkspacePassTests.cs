using ClaudeRoslynLsp.Adapter;
using ClaudeRoslynLsp.Configuration;
using ClaudeRoslynLsp.Mcp.Engine;
using ClaudeRoslynLsp.Testing;
using ClaudeRoslynLsp.Tests.Adapter;
using ClaudeRoslynLsp.Tests.Testing;

using Microsoft.Extensions.Logging.Abstractions;

using NUnit.Framework;

using static ClaudeRoslynLsp.Tests.Testing.ScriptedWorkspacePass;

namespace ClaudeRoslynLsp.Tests.Mcp;

/// <summary>
/// The streamed workspace pass behind <c>getDiagnostics scope: "project"</c> and <c>"solution"</c>
/// (D126), over the restartable fake streaming as the pinned server does (C76) on the hand-moved clock.
/// </summary>
public class OwnedRoslynEngineWorkspacePassTests
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(5);

    private static CancellationToken Cancellation => TestContext.CurrentContext.CancellationToken;

    /// <summary>
    /// Every report arrives through <c>$/progress</c> and the response carries none of them (C76); the
    /// pass Roslyn answered is complete.
    /// </summary>
    [Test]
    public async Task ASolutionPullIsStreamedAndCompleteWhenRoslynAnswers()
    {
        await using var harness = await PassHarness.StartAsync(static (pass, paths) =>
            pass.Plan = _ => (paths.Everything(), true));

        var answer = await harness.Engine.WorkspaceDiagnosticAsync(null, Budget, Cancellation);

        Assert.That(answer.Coverage.State, Is.EqualTo(WorkspacePassState.Complete));
        Assert.That(answer.Coverage.Complete, Is.True);
        Assert.That(answer.Coverage.ProjectsAnalysed, Is.EqualTo(2));
        Assert.That(answer.Coverage.ProjectsTotal, Is.EqualTo(2));
        Assert.That(harness.Engine.StreamedWorkspaceReports, Is.EqualTo(harness.Paths.Everything().Count));
        // Core's file once per framework (C15): the engine keeps both, and the tool folds them.
        Assert.That(
            answer.Items.SelectMany(static report => report.Items).Select(static diagnostic => diagnostic.CodeText),
            Is.EquivalentTo(["CS0168", "CS0168", "CS0029"]));

        var pull = harness.Pass.Pulls.Single();
        Assert.That(pull.Token, Does.StartWith(OwnedRoslynEngine.PassTokenPrefix).Using(StringComparison.Ordinal));
    }

    /// <summary>
    /// A project-scoped call answers as soon as that project's file has reported for every framework,
    /// while the pass is still running; a solution call then answers at its budget with what has
    /// arrived and how much that is, joins the same pass rather than starting another, and the next
    /// call has the rest.
    /// </summary>
    [Test]
    public async Task AProjectAnswersOnItsOwnCompletionAndThePassCarriesOnInTheBackground()
    {
        await using var harness = await PassHarness.StartAsync(static (pass, paths) =>
            pass.Plan = index => index == 0 ? (paths.CoreOnly(), false) : (paths.Everything(), true));

        var core = await harness.Engine.WorkspaceDiagnosticAsync(harness.Paths.CoreProject, Budget, Cancellation);

        Assert.That(core.Coverage.Complete, Is.True);
        Assert.That(core.Coverage.State, Is.EqualTo(WorkspacePassState.Running));

        var solution = harness.Engine.WorkspaceDiagnosticAsync(null, Budget, Cancellation);
        await harness.Time.WaitForTimerAsync(Budget, Cancellation);
        harness.Time.Advance(Budget);

        var partial = await solution.WaitAsync(TimeSpan.FromSeconds(30), Cancellation);

        Assert.That(partial.Coverage.Complete, Is.False);
        Assert.That(partial.Coverage.State, Is.EqualTo(WorkspacePassState.Running));
        Assert.That(partial.Coverage.ProjectsAnalysed, Is.EqualTo(1));
        Assert.That(partial.Coverage.ProjectsTotal, Is.EqualTo(2));
        Assert.That(harness.Pass.Pulls, Has.Count.EqualTo(1), "the second call joined the running pass");

        harness.Pass.Continue(0, harness.Paths.AppOnly(), answer: true);

        var whole = await harness.Engine
            .WorkspaceDiagnosticAsync(null, TimeSpan.FromMinutes(5), Cancellation)
            .WaitAsync(TimeSpan.FromSeconds(30), Cancellation);

        Assert.That(whole.Coverage.Complete, Is.True);
        Assert.That(
            whole.Items.SelectMany(static report => report.Items).Select(static diagnostic => diagnostic.CodeText),
            Does.Contain("CS0029"));
    }

    /// <summary>Nothing by the budget is reported as nothing so far, with the pass still running.</summary>
    [Test]
    public async Task NothingArrivedByTheBudgetIsSaidToBeNothingSoFar()
    {
        await using var harness = await PassHarness.StartAsync(static (pass, _) => pass.Plan = _ => ([], false));

        var waiting = harness.Engine.WorkspaceDiagnosticAsync(null, Budget, Cancellation);
        await harness.Time.WaitForTimerAsync(Budget, Cancellation);
        harness.Time.Advance(Budget);

        var answer = await waiting.WaitAsync(TimeSpan.FromSeconds(30), Cancellation);

        Assert.That(answer.Items, Is.Empty);
        Assert.That(answer.Coverage.Complete, Is.False);
        Assert.That(answer.Coverage.State, Is.EqualTo(WorkspacePassState.Running));
        Assert.That(answer.Coverage.ProjectsAnalysed, Is.Zero);
        Assert.That(answer.Coverage.Elapsed, Is.EqualTo(Budget));
    }

    /// <summary>
    /// A warm pass is complete the moment it has streamed what the answered one did, which is when the
    /// real server starts holding it (C77) — so the call answers without waiting out the hold, and the
    /// request is let go.
    /// </summary>
    [Test]
    public async Task AWarmPassIsLetGoTheMomentItMatchesTheLastAnsweredOne()
    {
        await using var harness = await PassHarness.StartAsync(static (pass, paths) =>
            pass.Plan = index => (paths.Everything(), index == 0));

        await harness.Engine.WorkspaceDiagnosticAsync(null, Budget, Cancellation);
        Assert.That(harness.Engine.HasCachedWorkspaceReport, Is.True);

        var warm = await harness.Engine
            .WorkspaceDiagnosticAsync(null, Budget, Cancellation)
            .WaitAsync(TimeSpan.FromSeconds(30), Cancellation);

        Assert.That(warm.Coverage.State, Is.EqualTo(WorkspacePassState.Complete));
        Assert.That(harness.Pass.Pulls, Has.Count.EqualTo(2));

        await SessionHarness.WaitAsync(
            () => harness.Factory.Latest!.ReceivedMethods.Contains("$/cancelRequest"),
            Cancellation);
    }

    /// <summary>
    /// A warm pass whose stream stops short of the answered one and then goes silent is let go after
    /// <see cref="OwnedRoslynEngine.StalledPass"/>, and the answer says it stopped and why.
    /// </summary>
    [Test]
    public async Task AWarmPassThatGoesQuietIsLetGoAndSaysSo()
    {
        await using var harness = await PassHarness.StartAsync(static (pass, paths) =>
            pass.Plan = index => index == 0 ? (paths.Everything(), true) : (paths.CoreOnly(), false));

        await harness.Engine.WorkspaceDiagnosticAsync(null, Budget, Cancellation);
        var streamed = harness.Engine.StreamedWorkspaceReports;

        var waiting = harness.Engine.WorkspaceDiagnosticAsync(null, TimeSpan.FromMinutes(5), Cancellation);

        await SessionHarness.WaitAsync(
            () => harness.Engine.StreamedWorkspaceReports == streamed + harness.Paths.CoreOnly().Count,
            Cancellation);
        await harness.Time.WaitForTimerAsync(OwnedRoslynEngine.StalledPass, Cancellation);
        harness.Time.Advance(OwnedRoslynEngine.StalledPass);

        var answer = await waiting.WaitAsync(TimeSpan.FromSeconds(30), Cancellation);

        Assert.That(answer.Coverage.State, Is.EqualTo(WorkspacePassState.Stopped));
        Assert.That(answer.Coverage.Complete, Is.False);
        Assert.That(answer.Coverage.StopReason, Contains.Substring("sent nothing more").Using(StringComparison.Ordinal));

        await SessionHarness.WaitAsync(
            () => harness.Factory.Latest!.ReceivedMethods.Contains("$/cancelRequest"),
            Cancellation);
    }

    /// <summary>
    /// A warm pass that says nothing at first is computing, not held (C77): OrchardCore's recomputing
    /// second pass was silent for longer than ten seconds, and stopping it answered "0 of 239
    /// analysed". It runs on, and completes when its stream does.
    /// </summary>
    [Test]
    public async Task AWarmPassThatHasNotStartedStreamingIsNotTakenForHeld()
    {
        await using var harness = await PassHarness.StartAsync(static (pass, paths) =>
            pass.Plan = index => index == 0 ? (paths.Everything(), true) : ([], false));

        await harness.Engine.WorkspaceDiagnosticAsync(null, Budget, Cancellation);

        var waiting = harness.Engine.WorkspaceDiagnosticAsync(null, TimeSpan.FromMinutes(5), Cancellation);

        await SessionHarness.WaitAsync(() => harness.Pass.Pulls.Count == 2, Cancellation);
        harness.Time.Advance(OwnedRoslynEngine.StalledPass + OwnedRoslynEngine.StalledPass);

        Assert.That(waiting.IsCompleted, Is.False, "a silent warm pass was let go before it streamed anything");

        harness.Pass.Continue(1, harness.Paths.Everything(), answer: false);

        var answer = await waiting.WaitAsync(TimeSpan.FromSeconds(30), Cancellation);

        Assert.That(answer.Coverage.State, Is.EqualTo(WorkspacePassState.Complete));
        Assert.That(answer.Coverage.ProjectsAnalysed, Is.EqualTo(2));
    }

    /// <summary>
    /// A pass that started before a tool told Roslyn a file changed has already reported that file as it
    /// was, so the next call replaces it rather than joining it, and what the old pass says afterwards is
    /// dropped (D126).
    /// </summary>
    [Test]
    public async Task AFileChangeReplacesAPassThatStartedBeforeIt()
    {
        await using var harness = await PassHarness.StartAsync(static (pass, paths) =>
            pass.Plan = index => index == 0 ? (paths.CoreOnly(), false) : (paths.Everything("CS0029"), true));

        var before = await harness.Engine.WorkspaceDiagnosticAsync(harness.Paths.CoreProject, Budget, Cancellation);
        Assert.That(Codes(before), Does.Contain("CS0168"));

        await harness.Engine.NotifyFilesChangedAsync(
            [new FileChange(new Uri(harness.Paths.Calculator).AbsoluteUri, FileChangeType.Changed)],
            Cancellation);

        var after = await harness.Engine
            .WorkspaceDiagnosticAsync(harness.Paths.CoreProject, Budget, Cancellation)
            .WaitAsync(TimeSpan.FromSeconds(30), Cancellation);

        Assert.That(harness.Pass.Pulls, Has.Count.EqualTo(2));
        Assert.That(Codes(after), Does.Not.Contain("CS0168"));

        await SessionHarness.WaitAsync(
            () => harness.Factory.Latest!.ReceivedMethods.Contains("$/cancelRequest"),
            Cancellation);

        // The replaced pass says something late; nobody is listening for its token any more.
        harness.Pass.Continue(0, [Report(harness.Paths.Calculator, Diagnostic("CS0168", 3, "late"))], answer: false);

        var latest = await harness.Engine.WorkspaceDiagnosticAsync(harness.Paths.CoreProject, Budget, Cancellation);
        Assert.That(Codes(latest), Does.Not.Contain("CS0168"));
    }

    /// <summary>
    /// A relaunched backend is a different Roslyn: the pass and every report it streamed describe the
    /// one that went, and are forgotten (D98).
    /// </summary>
    [Test]
    public async Task ARelaunchedBackendForgetsThePassAndWhatItReported()
    {
        await using var harness = await PassHarness.StartAsync(static (pass, paths) =>
            pass.Plan = _ => (paths.Everything(), true));

        await harness.Engine.WorkspaceDiagnosticAsync(null, Budget, Cancellation);
        Assert.That(harness.Engine.HasCachedWorkspaceReport, Is.True);

        harness.Factory.Kill();

        await SessionHarness.WaitAsync(() => harness.Factory.ConnectCount == 2, Cancellation);
        await SessionHarness.WaitAsync(() => !harness.Engine.HasCachedWorkspaceReport, Cancellation);
    }

    private static IReadOnlyList<string> Codes(WorkspaceDiagnosticAnswer answer) =>
        [.. answer.Items.SelectMany(static report => report.Items).Select(static diagnostic => diagnostic.CodeText)];

    /// <summary>The two-project workspace the passes report on: Core multi-targeted, App not.</summary>
    internal sealed class Paths(string root)
    {
        internal string CoreProject { get; } = Path.Combine(root, "Core", "Core.csproj");

        internal string AppProject { get; } = Path.Combine(root, "App", "App.csproj");

        internal string Calculator { get; } = Path.Combine(root, "Core", "Calculator.cs");

        internal string Program { get; } = Path.Combine(root, "App", "Program.cs");

        /// <summary>Core's reports, once per framework, project file last (C76).</summary>
        internal IReadOnlyList<string> CoreOnly(string code = "CS0168") =>
        [
            Report(Calculator, Diagnostic(code, 3, "unused")),
            Report(CoreProject),
            Report(Calculator, Diagnostic(code, 3, "unused")),
            Report(CoreProject),
        ];

        /// <summary>App's reports.</summary>
        internal IReadOnlyList<string> AppOnly() =>
        [
            Report(Program, Diagnostic("CS0029", 5, "cannot convert")),
            Report(AppProject),
        ];

        /// <summary>A whole pass.</summary>
        internal IReadOnlyList<string> Everything(string code = "CS0168") => [.. CoreOnly(code), .. AppOnly()];
    }

    /// <summary>One engine over the restartable fake, on the hand-moved clock, with its workspace loaded.</summary>
    private sealed class PassHarness : IAsyncDisposable
    {
        private readonly TempWorkspace _workspace;

        private PassHarness(Action<ScriptedWorkspacePass, Paths> plan)
        {
            _workspace = TempWorkspace.Create("engine-workspace-pass");

            var solution = _workspace.File_(
                "Fixture.slnx",
                """<Solution><Project Path="App/App.csproj" /><Project Path="Core/Core.csproj" /></Solution>""");

            _workspace.File_("Core/Core.csproj", "<Project><PropertyGroup><TargetFrameworks>net10.0;netstandard2.0</TargetFrameworks></PropertyGroup></Project>");
            _workspace.File_("App/App.csproj", "<Project><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");
            _workspace.File_("Core/Calculator.cs", "class Calculator { }\n");
            _workspace.File_("App/Program.cs", "int x = \"s\";\n");

            Paths = new Paths(_workspace.Root);
            plan(Pass, Paths);

            Factory = new RestartableFakeRoslynFactory(() =>
            {
                var script = FakeRoslynScript.Roslyn512Startup(projectLoadDelay: null);

                return new FakeRoslynScript
                {
                    InitializeResult = script.InitializeResult,
                    Steps = script.Steps,
                    ProjectLoadDelay = script.ProjectLoadDelay,
                    Responders = new Dictionary<string, FakeRoslynResponder>(script.Responders, StringComparer.Ordinal)
                    {
                        ["workspace/diagnostic"] = Pass.Respond,
                    },
                };
            });

            Engine = new OwnedRoslynEngine(
                Factory,
                ClaudeRoslynLspOptions.FromEnvironment(static _ => null),
                () => WorkspaceSelection.FromPath(solution),
                _workspace.Root,
                Time,
                NullLogger.Instance);
        }

        internal TestTimeProvider Time { get; } = new();

        internal ScriptedWorkspacePass Pass { get; } = new();

        internal Paths Paths { get; }

        internal RestartableFakeRoslynFactory Factory { get; }

        internal OwnedRoslynEngine Engine { get; }

        internal static async Task<PassHarness> StartAsync(Action<ScriptedWorkspacePass, Paths> plan)
        {
            var harness = new PassHarness(plan);

            harness.Engine.Start();
            await SessionHarness.WaitAsync(() => harness.Factory.Latest is not null, Cancellation);
            await SessionHarness.WaitAsync(
                () => harness.Factory.Latest!.ReceivedMethods.Contains("solution/open"),
                Cancellation);

            harness.Factory.Latest!.CompleteProjectInitialization();

            var ready = await harness.Engine.EnsureReadyAsync(TimeSpan.FromMinutes(5), Cancellation);
            Assert.That(ready.Status, Is.EqualTo(WorkspaceLoadStatus.Ready));

            return harness;
        }

        public async ValueTask DisposeAsync()
        {
            await Engine.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30), Cancellation);
            _workspace.Dispose();
        }
    }
}