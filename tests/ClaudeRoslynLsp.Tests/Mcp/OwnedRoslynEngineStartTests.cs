using ClaudeRoslynLsp.Adapter;
using ClaudeRoslynLsp.Configuration;
using ClaudeRoslynLsp.Edits;
using ClaudeRoslynLsp.Mcp.Engine;
using ClaudeRoslynLsp.Mcp.Models;
using ClaudeRoslynLsp.Mcp.Tools;
using ClaudeRoslynLsp.Tests.Adapter;

using Microsoft.Extensions.Logging.Abstractions;

using NUnit.Framework;

namespace ClaudeRoslynLsp.Tests.Mcp;

/// <summary>
/// A start of the MCP half's own Roslyn that fails is reported as a failure with its reason, and one
/// the caller gives up on is not (D51, D66, C71).
/// </summary>
/// <remarks>
/// The start runs in a task nobody awaits — the eager start (D76), a crash's relaunch (D57), a wake
/// (D96) — so a failure that escapes it is not an error anywhere: it is a gate that stays
/// <c>Starting</c> and tools that answer <c>loading</c> until the readiness budget runs out. That is
/// what a timed-out download used to do, because it arrives as a cancellation.
/// </remarks>
public class OwnedRoslynEngineStartTests
{
    private static CancellationToken Cancellation => TestContext.CurrentContext.CancellationToken;

    /// <summary>
    /// A download that outlives HttpClient's timeout fails the engine at once, and every tool says
    /// so with the reason — <c>getWorkspaceStatus</c> included — rather than answering
    /// <c>loading</c> for the whole readiness budget.
    /// </summary>
    [Test]
    public async Task AStartThatTimesOutFailsWithTheReasonInsteadOfLoading()
    {
        using var workspace = TempWorkspace.Create("engine-start-timeout");
        var factory = new TimingOutRoslynFactory();

        await using var engine = CreateEngine(workspace, factory);

        // Ten seconds is the most a build that swallows the timeout can make this wait, and it then
        // answers Loading; with the failure recorded the wait ends as soon as the start has thrown.
        var state = await engine
            .EnsureReadyAsync(TimeSpan.FromSeconds(10), Cancellation)
            .WaitAsync(TimeSpan.FromSeconds(30), Cancellation);

        Assert.That(factory.Attempts, Is.EqualTo(1));
        Assert.That(engine.Gate.State, Is.EqualTo(ReadinessState.Failed));
        Assert.That(state.Status, Is.EqualTo(WorkspaceLoadStatus.Failed));
        Assert.That(state.Message!, Contains.Substring("timed out").Using(StringComparison.Ordinal));
        Assert.That(state.Message!, Contains.Substring("HttpClient.Timeout").Using(StringComparison.Ordinal));
        Assert.That(state.Message!, Contains.Substring("doctor").Using(StringComparison.Ordinal));

        var context = Context(workspace, engine);

        var status = await WorkspaceTools.GetWorkspaceStatusAsync(context, cancellationToken: Cancellation);
        Assert.That(status.Status, Is.EqualTo(ToolStatus.Failed));
        Assert.That(status.Note!, Contains.Substring("timed out").Using(StringComparison.Ordinal));

        // A gated tool asks Roslyn nothing and says the same thing (D66).
        var resolved = await SymbolTools.ResolveSymbolAsync(context, "A", cancellationToken: Cancellation);
        Assert.That(resolved.Status, Is.EqualTo(ToolStatus.Failed));
        Assert.That(resolved.Note!, Contains.Substring("timed out").Using(StringComparison.Ordinal));
    }

    /// <summary>
    /// A caller that gives up waiting gets a cancellation, exactly as before, and the start it was
    /// waiting for goes on: nobody cancelled <em>that</em>, so nothing has failed.
    /// </summary>
    [Test]
    public async Task ACallerThatGivesUpIsCancelledAndTheStartGoesOn()
    {
        using var workspace = TempWorkspace.Create("engine-start-caller-cancels");
        var factory = new NeverStartingRoslynFactory();

        await using var engine = CreateEngine(workspace, factory);
        using var caller = new CancellationTokenSource();

        var call = engine.EnsureReadyAsync(TimeSpan.FromMinutes(5), caller.Token);

        await factory.Called.WaitAsync(TimeSpan.FromSeconds(30), Cancellation);
        await caller.CancelAsync();

        Assert.That(async () => await call.ConfigureAwait(false), Throws.InstanceOf<OperationCanceledException>());
        Assert.That(engine.Gate.State, Is.EqualTo(ReadinessState.Starting));

        var status = await WorkspaceTools.GetWorkspaceStatusAsync(
            Context(workspace, engine),
            cancellationToken: Cancellation);

        Assert.That(status.Status, Is.EqualTo(ToolStatus.Loading));
    }

    /// <summary>An engine over <paramref name="factory"/>, on the real clock, with a solution to open.</summary>
    private static OwnedRoslynEngine CreateEngine(TempWorkspace workspace, IRoslynConnectionFactory factory)
    {
        var solution = workspace.File_("Fixture.slnx", "<Solution />");

        return new OwnedRoslynEngine(
            factory,
            ClaudeRoslynLspOptions.FromEnvironment(static _ => null),
            () => WorkspaceSelection.FromPath(solution),
            workspace.Root,
            TimeProvider.System,
            NullLogger.Instance);
    }

    /// <summary>The tools' context over the real engine, as the server builds it.</summary>
    private static RoslynToolContext Context(TempWorkspace workspace, OwnedRoslynEngine engine)
    {
        var guard = new WorkspacePathGuard(workspace.Root);

        // A short readiness wait, so a call on an engine that is still starting answers loading
        // promptly rather than spending the default two minutes of the test's time.
        return new RoslynToolContext(
            engine,
            ClaudeRoslynLspOptions.FromEnvironment(static name => name == "CLAUDE_ROSLYN_LSP_READY_TIMEOUT_SECONDS" ? "1" : null),
            guard,
            new WorkspaceEditApplier(guard),
            new EditCache());
    }
}
