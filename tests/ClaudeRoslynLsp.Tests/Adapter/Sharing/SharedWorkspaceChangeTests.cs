using ClaudeRoslynLsp.Adapter;
using ClaudeRoslynLsp.Adapter.Sharing;
using ClaudeRoslynLsp.Configuration;
using ClaudeRoslynLsp.Mcp.Engine;
using ClaudeRoslynLsp.Testing;
using ClaudeRoslynLsp.Tests.Testing;

using Microsoft.Extensions.Logging.Abstractions;

using NUnit.Framework;

using static ClaudeRoslynLsp.Tests.Testing.ScriptedTestRun;

namespace ClaudeRoslynLsp.Tests.Adapter.Sharing;

/// <summary>
/// An LSP client's edits to the documents it has open move an MCP engine's change count, whichever verb
/// hosts the shared Roslyn (D133): a test run that ended while nobody waited is built again (D132), and a
/// workspace pass from before the edit is replaced rather than joined (D126).
/// </summary>
/// <remarks>
/// <para>
/// Both shapes, over the real pipe and session directory. <c>mcp</c> hosts and <c>lsp</c> attaches is the
/// plugin's, because the MCP verb starts eagerly (D76): the editor's notifications reach the hosting engine
/// through <see cref="SharedRoslynHost"/>. <c>lsp</c> hosts and <c>mcp</c> attaches is the other: the
/// editor's notifications go straight to Roslyn, and the attached engine hears of them only as the host's
/// <c>claude-roslyn-lsp/workspaceChanged</c>.
/// </para>
/// <para>
/// A count that must <em>not</em> move is asserted after a round trip that was dispatched behind the
/// notification on every hop it crossed, so the assertion cannot pass by asking too early.
/// </para>
/// </remarks>
public class SharedWorkspaceChangeTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    /// <summary>Short enough that a run or a pass is still going when the call answers.</summary>
    private static readonly TimeSpan Brief = TimeSpan.FromMilliseconds(300);

    private static CancellationToken Cancellation => TestContext.CurrentContext.CancellationToken;

    /// <summary>
    /// <c>mcp</c> hosts: a run the engine finished with nobody waiting is not delivered after the attached
    /// editor changed a document it has open — that edit is in no build the run made.
    /// </summary>
    [Test]
    public async Task AnAttachedEditorsEditMakesTheHostsNextRunBuildAgain()
    {
        using var home = TempWorkspace.Create("change-run-mcp");
        var shared = Shared.In(home);

        await using var host = await HostEngineAsync(shared, home);
        await using var editor = await AttachEditorAsync(shared);

        await EndARunUnwatchedAsync(host.Engine, shared);

        await editor.OpenAsync(shared.Uri, shared.TestsText);
        await editor.ChangeAsync(shared.Uri, 2, "public class CalculatorTests { int x; }\n");
        await editor.FenceAsync();

        var next = await host.Engine
            .RunTestsAsync(shared.Uri, shared.Range, Patience, null, Cancellation)
            .WaitAsync(Patience, Cancellation);

        Assert.That(next.Joined, Is.False, "the run from before the edit was delivered as current");
        Assert.That(shared.Runs.Runs, Has.Count.EqualTo(2));
    }

    /// <summary>
    /// <c>mcp</c> hosts: a solution pass that started before the attached editor's edit is replaced by the
    /// next call rather than joined, because it has already reported the document as it was.
    /// </summary>
    [Test]
    public async Task AnAttachedEditorsEditReplacesTheHostsWorkspacePass()
    {
        using var home = TempWorkspace.Create("change-pass-mcp");
        var shared = Shared.In(home);

        shared.Pass.Plan = index => index == 0 ? ([shared.CalculatorReport], false) : ([shared.CalculatorReport, shared.ProjectReport], true);

        await using var host = await HostEngineAsync(shared, home);
        await using var editor = await AttachEditorAsync(shared);

        var first = await host.Engine.WorkspaceDiagnosticAsync(null, Brief, Cancellation).WaitAsync(Patience, Cancellation);
        Assert.That(first.Coverage.Complete, Is.False, "the first pass is still going");

        await editor.OpenAsync(shared.Uri, shared.TestsText);
        await editor.ChangeAsync(shared.Uri, 2, "public class CalculatorTests { int x; }\n");
        await editor.FenceAsync();

        await host.Engine.WorkspaceDiagnosticAsync(null, TimeSpan.FromSeconds(5), Cancellation).WaitAsync(Patience, Cancellation);

        Assert.That(shared.Pass.Pulls, Has.Count.EqualTo(2), "the pass from before the edit was joined");
    }

    /// <summary>
    /// <c>mcp</c> hosts: opening a document as it is on disk, and closing it again, moves nothing — Claude
    /// Code opens every file it reads — while opening one with unsaved text, and closing that, each move the
    /// count once.
    /// </summary>
    [Test]
    public async Task AnAttachedEditorsOpenAndCloseCountOnlyWhenTheTextIsNotTheDisks()
    {
        using var home = TempWorkspace.Create("change-open-mcp");
        var shared = Shared.In(home);

        await using var host = await HostEngineAsync(shared, home);
        await using var editor = await AttachEditorAsync(shared);
        await editor.FenceAsync();

        var before = host.Engine.ChangeCount;

        await editor.OpenAsync(shared.Uri, shared.TestsText);
        await editor.FenceAsync();
        Assert.That(host.Engine.ChangeCount, Is.EqualTo(before), "opening the disk's text counted");

        await editor.OpenAsync(shared.CalculatorUri, "class Calculator { int unsaved; }\n");
        await editor.FenceAsync();
        Assert.That(host.Engine.ChangeCount, Is.EqualTo(before + 1), "opening unsaved text did not count");

        await editor.CloseAsync(shared.Uri);
        await editor.FenceAsync();
        Assert.That(host.Engine.ChangeCount, Is.EqualTo(before + 1), "closing the disk's text counted");

        await editor.CloseAsync(shared.CalculatorUri);
        await editor.FenceAsync();
        Assert.That(host.Engine.ChangeCount, Is.EqualTo(before + 2), "closing unsaved text, which reverts Roslyn to the disk, did not count");
    }

    /// <summary>
    /// <c>mcp</c> hosts: another engine attached beside the editor is told of the editor's edit as well, and
    /// of the host engine's own writes.
    /// </summary>
    [Test]
    public async Task EveryOtherAttachedEngineIsToldOfAnEdit()
    {
        using var home = TempWorkspace.Create("change-second-mcp");
        var shared = Shared.In(home);

        await using var host = await HostEngineAsync(shared, home);
        await using var editor = await AttachEditorAsync(shared);
        await using var second = await AttachEngineAsync(shared, home);

        var before = second.ChangeCount;

        await editor.OpenAsync(shared.Uri, shared.TestsText);
        await editor.ChangeAsync(shared.Uri, 2, "public class CalculatorTests { int x; }\n");
        await SessionHarness.WaitAsync(() => second.ChangeCount > before, Cancellation);

        var afterEdit = second.ChangeCount;

        await host.Engine.NotifyFilesChangedAsync([new FileChange(shared.CalculatorUri, FileChangeType.Changed)], Cancellation);
        await SessionHarness.WaitAsync(() => second.ChangeCount > afterEdit, Cancellation);
    }

    /// <summary>
    /// <c>lsp</c> hosts: its own client's edit goes straight to Roslyn, and reaches the attached engine as the
    /// host's announcement — the only word of it the engine gets — so the engine's finished run is built again.
    /// </summary>
    [Test]
    public async Task TheHostEditorsEditMakesAnAttachedEnginesNextRunBuildAgain()
    {
        using var home = TempWorkspace.Create("change-run-lsp");
        var shared = Shared.In(home);

        await using var host = await HostEditorAsync(shared);
        await using var attached = await AttachEngineAsync(shared, home);

        await EndARunUnwatchedAsync(attached, shared);

        var before = attached.ChangeCount;

        await host.OpenAsync(shared.Uri, shared.TestsText);
        await host.ChangeAsync(shared.Uri, 2, "public class CalculatorTests { int x; }\n");
        await SessionHarness.WaitAsync(() => attached.ChangeCount > before, Cancellation);

        var next = await attached
            .RunTestsAsync(shared.Uri, shared.Range, Patience, null, Cancellation)
            .WaitAsync(Patience, Cancellation);

        Assert.That(next.Joined, Is.False, "the run from before the edit was delivered as current");
        Assert.That(shared.Runs.Runs, Has.Count.EqualTo(2));
    }

    /// <summary>
    /// <c>lsp</c> hosts: its client opening a file as it is on disk is not announced, and opening one with
    /// unsaved text is.
    /// </summary>
    [Test]
    public async Task TheHostEditorsOpenReachesAnAttachedEngineOnlyWhenTheTextIsNotTheDisks()
    {
        using var home = TempWorkspace.Create("change-open-lsp");
        var shared = Shared.In(home);

        await using var host = await HostEditorAsync(shared);
        await using var attached = await AttachEngineAsync(shared, home);

        var before = attached.ChangeCount;

        await host.OpenAsync(shared.Uri, shared.TestsText);
        await host.FenceAsync();
        await FenceAsync(attached);
        Assert.That(attached.ChangeCount, Is.EqualTo(before), "opening the disk's text was announced");

        await host.OpenAsync(shared.CalculatorUri, "class Calculator { int unsaved; }\n");
        await SessionHarness.WaitAsync(() => attached.ChangeCount > before, Cancellation);
    }

    /// <summary>Asks for a run with a short wait, then lets it end while nobody is waiting for it.</summary>
    private static async Task EndARunUnwatchedAsync(OwnedRoslynEngine engine, Shared shared)
    {
        var first = await engine
            .RunTestsAsync(shared.Uri, shared.Range, Brief, null, Cancellation)
            .WaitAsync(Patience, Cancellation);

        Assert.That(first.State, Is.EqualTo(TestRunState.Running));

        shared.Runs.Continue(0, FakeRoslynScript.OnePassingTest, End.Answer);
        await SessionHarness.WaitAsync(() => engine.TestRunsInFlight == 0, Cancellation);
    }

    /// <summary>
    /// A round trip from an attached engine through its host, after its flush: whatever the host announced
    /// before it was handled by the engine before its answer arrived.
    /// </summary>
    private static async Task FenceAsync(OwnedRoslynEngine engine)
    {
        await engine.EnsureReadyAsync(Patience, Cancellation);
        await engine.WorkspaceSymbolAsync("Calculator", Cancellation).WaitAsync(Patience, Cancellation);
    }

    private static async Task LoadAsync(SharingRoslynFactory factory, RestartableFakeRoslynFactory inner)
    {
        await SessionHarness.WaitAsync(() => factory.Host is not null && inner.Latest is not null, Cancellation);
        await SessionHarness.WaitAsync(() => inner.Latest!.ReceivedMethods.Contains("solution/open"), Cancellation);
        inner.Latest!.CompleteProjectInitialization();
    }

    /// <summary>An <c>mcp</c> engine hosting the scripted Roslyn, loaded.</summary>
    private static async Task<HostedEngine> HostEngineAsync(Shared shared, TempWorkspace home)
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

    /// <summary>An <c>lsp</c> session hosting the scripted Roslyn, loaded, with its client driven by the test.</summary>
    private static async Task<Editor> HostEditorAsync(Shared shared)
    {
        var inner = new RestartableFakeRoslynFactory(shared.Script);
        var factory = new SharingRoslynFactory(inner, shared.Registry, () => shared.Solution, TimeProvider.System, NullLogger.Instance);
        var session = new SessionHarness(factory, TimeProvider.System, solution: shared.Solution);

        factory.Own(session.Session);
        await session.HandshakeAsync(Cancellation);
        await LoadAsync(factory, inner);

        var editor = new Editor(session);
        await editor.FenceAsync();

        return editor;
    }

    /// <summary>An <c>lsp</c> session attached to the host, with its client driven by the test.</summary>
    private static async Task<Editor> AttachEditorAsync(Shared shared)
    {
        var factory = new SharingRoslynFactory(
            new InProcessFakeRoslynFactory(NullLogger.Instance),
            shared.Registry,
            () => shared.Solution,
            TimeProvider.System,
            NullLogger.Instance);

        var session = new SessionHarness(factory, TimeProvider.System, solution: shared.Solution);

        factory.Own(session.Session);
        await session.HandshakeAsync(Cancellation);

        var editor = new Editor(session);

        // The first round trip is held until the host replays readiness: from then on the session forwards
        // its client's notifications to the host rather than keeping them for a backend that is not up.
        await editor.FenceAsync();

        return editor;
    }

    /// <summary>An <c>mcp</c> engine attached to the host.</summary>
    private static async Task<OwnedRoslynEngine> AttachEngineAsync(Shared shared, TempWorkspace home)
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

    /// <summary>An <c>lsp</c> session's client, as an editor drives it: opens, edits, closes, and a round trip.</summary>
    private sealed class Editor(SessionHarness session) : IAsyncDisposable
    {
        private int _nextId = 100;

        internal Task OpenAsync(string uri, string text) => session.SendAsync(
            $$$$"""{"jsonrpc":"2.0","method":"textDocument/didOpen","params":{"textDocument":{"uri":"{{{{uri}}}}","languageId":"csharp","version":1,"text":{{{{Json(text)}}}}}}}""",
            Cancellation);

        internal Task ChangeAsync(string uri, int version, string text) => session.SendAsync(
            $$$$"""{"jsonrpc":"2.0","method":"textDocument/didChange","params":{"textDocument":{"uri":"{{{{uri}}}}","version":{{{{version}}}}},"contentChanges":[{"text":{{{{Json(text)}}}}}]}}""",
            Cancellation);

        internal Task CloseAsync(string uri) => session.SendAsync(
            $$$$"""{"jsonrpc":"2.0","method":"textDocument/didClose","params":{"textDocument":{"uri":"{{{{uri}}}}"}}}""",
            Cancellation);

        /// <summary>
        /// A request answered by Roslyn, so everything this client sent before it has been handled by the
        /// session and — attached — by the host, whose one reader per client dispatches in order.
        /// </summary>
        internal async Task FenceAsync()
        {
            var id = Interlocked.Increment(ref _nextId);

            await session.SendAsync(
                $$$"""{"jsonrpc":"2.0","id":{{{id}}},"method":"workspace/symbol","params":{"query":"Calculator"}}""",
                Cancellation);

            await session.AwaitResponseAsync(id, Cancellation).WaitAsync(Patience, Cancellation);
        }

        public async ValueTask DisposeAsync() => await session.DisposeAsync();

        private static string Json(string text) => "\"" + System.Text.Json.JsonEncodedText.Encode(text) + "\"";
    }

    /// <summary>One solution on disk, its session directory, and the backend's scripted runs and passes.</summary>
    private sealed class Shared
    {
        private Shared(TempWorkspace home)
        {
            Registry = SessionRegistry.ForHome(home.Directory_("adapter-home"), NullLogger.Instance);
            Solution = home.File_("Fixture.slnx", """<Solution><Project Path="Core/Core.csproj" /></Solution>""");

            var project = home.File_("Core/Core.csproj", "<Project><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");
            var calculator = home.File_("Core/Calculator.cs", "class Calculator { }\n");

            CalculatorUri = new Uri(calculator).AbsoluteUri;
            Uri = new Uri(home.File_("Core/CalculatorTests.cs", TestsText)).AbsoluteUri;
            CalculatorReport = ScriptedWorkspacePass.Report(calculator, ScriptedWorkspacePass.Diagnostic("CS0168", 0, "unused"));
            ProjectReport = ScriptedWorkspacePass.Report(project);

            Runs.Plan = static index => index == 0 ? ([], End.Hold) : (FakeRoslynScript.OnePassingTest, End.Answer);
            Pass.Plan = _ => ([CalculatorReport, ProjectReport], true);
        }

        internal string TestsText { get; } = "public class CalculatorTests { }\n";

        internal SessionRegistry Registry { get; }

        internal string Solution { get; }

        internal string Uri { get; }

        internal string CalculatorUri { get; }

        internal string CalculatorReport { get; }

        internal string ProjectReport { get; }

        internal LspRange Range { get; } = LspRange.FromOneBased(1, 1, 1, 34);

        internal ScriptedTestRun Runs { get; } = new();

        internal ScriptedWorkspacePass Pass { get; } = new();

        internal static Shared In(TempWorkspace home) => new(home);

        /// <summary>The 5.12 startup, with the runs and the passes the tests ask about.</summary>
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
