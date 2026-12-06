using ClaudeRoslynLsp.Adapter;
using ClaudeRoslynLsp.Adapter.Sharing;
using ClaudeRoslynLsp.Configuration;
using ClaudeRoslynLsp.Mcp.Engine;
using ClaudeRoslynLsp.Testing;
using ClaudeRoslynLsp.Tests.Testing;

using Microsoft.Extensions.Logging.Abstractions;

using NUnit.Framework;

namespace ClaudeRoslynLsp.Tests.Adapter.Sharing;

/// <summary>
/// A test run asked by an engine attached to another process's Roslyn (D132): forwarded with its token,
/// and every message streamed under it routed back to that engine alone (D88) — whichever verb hosts.
/// </summary>
/// <remarks>
/// The <c>mcp</c> host is the case that needed a change: an <see cref="OwnedRoslynEngine"/> consumed every
/// <c>$/progress</c> under its own token prefixes before its host could route it, and an attached engine's
/// tokens carry the same prefixes, so its stream never left the host. That also dropped an attached
/// engine's workspace pass (D126), which the last test holds.
/// </remarks>
public class SharedTestRunTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    private static CancellationToken Cancellation => TestContext.CurrentContext.CancellationToken;

    /// <summary>An <c>lsp</c> session hosts; the attached engine's run streams back to it whole.</summary>
    [Test]
    public async Task AnAttachedEnginesRunStreamsThroughAnLspHost()
    {
        using var home = TempWorkspace.Create("shared-run-lsp");
        var shared = Shared.In(home);
        var inner = new RestartableFakeRoslynFactory(shared.Script);
        var factory = new SharingRoslynFactory(inner, shared.Registry, () => shared.Solution, TimeProvider.System, NullLogger.Instance);
        var session = new SessionHarness(factory, TimeProvider.System, solution: shared.Solution);

        try
        {
            factory.Own(session.Session);
            await session.HandshakeAsync(Cancellation);
            await LoadAsync(factory, inner);

            await using var attached = await AttachAsync(shared, home);
            var answer = await attached.RunTestsAsync(shared.Uri, shared.Range, Patience, null, Cancellation);

            AssertWholeRun(answer, shared);
        }
        finally
        {
            await session.DisposeAsync();
        }
    }

    /// <summary>An <c>mcp</c> engine hosts; the attached engine's run streams back to it whole.</summary>
    [Test]
    public async Task AnAttachedEnginesRunStreamsThroughAnMcpHost()
    {
        using var home = TempWorkspace.Create("shared-run-mcp");
        var shared = Shared.In(home);

        await using var host = await HostAsync(shared, home);
        await using var attached = await AttachAsync(shared, home);

        var answer = await attached.RunTestsAsync(shared.Uri, shared.Range, Patience, null, Cancellation);

        AssertWholeRun(answer, shared);
        Assert.That(host.Engine.TestRunRequests, Is.Zero, "the host ran nothing of its own");
    }

    /// <summary>
    /// An attached engine's workspace pass through an <c>mcp</c> host: every report reaches it (D126). Before
    /// D132 the host consumed them, and the attached engine was answered a pass that reported nothing.
    /// </summary>
    [Test]
    public async Task AnAttachedEnginesWorkspacePassStreamsThroughAnMcpHost()
    {
        using var home = TempWorkspace.Create("shared-pass-mcp");
        var shared = Shared.In(home);

        await using var host = await HostAsync(shared, home);
        await using var attached = await AttachAsync(shared, home);

        var answer = await attached.WorkspaceDiagnosticAsync(null, Patience, Cancellation);

        Assert.That(
            answer.Items.SelectMany(static report => report.Items).Select(static diagnostic => diagnostic.CodeText),
            Is.EqualTo(["CS0168"]));
        Assert.That(answer.Coverage.ProjectsAnalysed, Is.EqualTo(1));
    }

    private static void AssertWholeRun(TestRunSnapshot answer, Shared shared)
    {
        Assert.That(answer.State, Is.EqualTo(TestRunState.Completed));
        Assert.That(answer.Partials, Has.Count.EqualTo(FakeRoslynScript.OnePassingTest.Count));
        Assert.That(answer.Partials[^1].Progress!.TestsPassed, Is.EqualTo(1));
        Assert.That(shared.Runs.Runs.Single().Token, Does.StartWith(TestRunHub.TokenPrefix).Using(StringComparison.Ordinal));
    }

    private static async Task LoadAsync(SharingRoslynFactory factory, RestartableFakeRoslynFactory inner)
    {
        await SessionHarness.WaitAsync(() => factory.Host is not null && inner.Latest is not null, Cancellation);
        await SessionHarness.WaitAsync(() => inner.Latest!.ReceivedMethods.Contains("solution/open"), Cancellation);
        inner.Latest!.CompleteProjectInitialization();
    }

    private static async Task<HostedEngine> HostAsync(Shared shared, TempWorkspace home)
    {
        var inner = new RestartableFakeRoslynFactory(shared.Script);
        var factory = new SharingRoslynFactory(inner, shared.Registry, () => shared.Solution, TimeProvider.System, NullLogger.Instance);

        var engine = new OwnedRoslynEngine(
            factory,
            ClaudeRoslynLspOptions.FromEnvironment(static _ => null),
            () => WorkspaceSelection.FromPath(shared.Solution),
            home.Root,
            TimeProvider.System,
            NullLogger.Instance);

        factory.Own(engine);
        engine.Start();
        await LoadAsync(factory, inner);

        var ready = await engine.EnsureReadyAsync(Patience, Cancellation);
        Assert.That(ready.Engine, Is.EqualTo(OwnedRoslynEngine.Engine));

        return new HostedEngine(engine);
    }

    private static async Task<OwnedRoslynEngine> AttachAsync(Shared shared, TempWorkspace home)
    {
        var attaching = new SharingRoslynFactory(
            new InProcessFakeRoslynFactory(NullLogger.Instance),
            shared.Registry,
            () => shared.Solution,
            TimeProvider.System,
            NullLogger.Instance);

        var engine = new OwnedRoslynEngine(
            attaching,
            ClaudeRoslynLspOptions.FromEnvironment(static _ => null),
            () => WorkspaceSelection.FromPath(shared.Solution),
            home.Root,
            TimeProvider.System,
            NullLogger.Instance);

        attaching.Own(engine);

        var ready = await engine.EnsureReadyAsync(Patience, Cancellation);
        Assert.That(ready.Engine, Is.EqualTo(OwnedRoslynEngine.AttachedEngine));

        return engine;
    }

    /// <summary>A hosting engine, disposed within the test's patience.</summary>
    private sealed class HostedEngine(OwnedRoslynEngine engine) : IAsyncDisposable
    {
        internal OwnedRoslynEngine Engine { get; } = engine;

        public async ValueTask DisposeAsync() =>
            await Engine.DisposeAsync().AsTask().WaitAsync(Patience, CancellationToken.None);
    }

    /// <summary>One solution on disk, its session directory, and the backend's scripted answers.</summary>
    private sealed class Shared
    {
        private Shared(TempWorkspace home)
        {
            Registry = SessionRegistry.ForHome(home.Directory_("adapter-home"), NullLogger.Instance);
            Solution = home.File_("Fixture.slnx", """<Solution><Project Path="Core/Core.csproj" /></Solution>""");

            var project = home.File_("Core/Core.csproj", "<Project><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");
            var calculator = home.File_("Core/Calculator.cs", "class Calculator { }\n");
            Uri = new Uri(home.File_("Core/CalculatorTests.cs", "public class CalculatorTests { }\n")).AbsoluteUri;

            Runs.Plan = static _ => (FakeRoslynScript.OnePassingTest, ScriptedTestRun.End.Answer);
            Pass.Plan = _ =>
            (
                [
                    ScriptedWorkspacePass.Report(calculator, ScriptedWorkspacePass.Diagnostic("CS0168", 0, "unused")),
                    ScriptedWorkspacePass.Report(project),
                ],
                true
            );
        }

        internal SessionRegistry Registry { get; }

        internal string Solution { get; }

        internal string Uri { get; }

        internal LspRange Range { get; } = LspRange.FromOneBased(1, 1, 1, 34);

        internal ScriptedTestRun Runs { get; } = new();

        internal ScriptedWorkspacePass Pass { get; } = new();

        internal static Shared In(TempWorkspace home) => new(home);

        /// <summary>The 5.12 startup, with the run and the pass the tests ask about.</summary>
        internal FakeRoslynScript Script()
        {
            var script = FakeRoslynScript.Roslyn512Startup(projectLoadDelay: null);

            return new FakeRoslynScript
            {
                InitializeResult = script.InitializeResult,
                Steps = script.Steps,
                ProjectLoadDelay = script.ProjectLoadDelay,
                Responders = new Dictionary<string, FakeRoslynResponder>(script.Responders, StringComparer.Ordinal)
                {
                    ["textDocument/runTests"] = Runs.Respond,
                    ["workspace/diagnostic"] = Pass.Respond,
                },
            };
        }
    }
}
