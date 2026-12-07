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
/// <para>
/// A file a client holds open, rewritten on disk behind it — <c>sed -i</c>, a script, a <c>git checkout</c> —
/// is the second kind of change (amended 2026-12-06): Roslyn is not told, because it answers from the
/// client's text (D56), but a test run builds from the disk (C87). It moves the build count a run is checked
/// against, and not the count a workspace pass is, in each engine, through either host.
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
    /// <c>mcp</c> hosts: an attached engine's write whose every document it handed over (D128) still moves the
    /// hosting engine's count. The engine names no document to Roslyn (C93), and the host counts the write by the
    /// notification, which goes out with nothing in it (D133).
    /// </summary>
    [Test]
    public async Task AnAttachedEnginesWriteItHandedOverStillMovesTheHostsCount()
    {
        using var home = TempWorkspace.Create("change-handed-mcp");
        var shared = Shared.In(home);

        await using var host = await HostEngineAsync(shared, home);
        await using var attached = await AttachEngineAsync(shared, home);

        var before = host.Engine.ChangeCount;

        await attached.NotifyFilesChangedAsync(
            [new FileChange(shared.CalculatorUri, FileChangeType.Changed, HandedOver: true)],
            Cancellation);

        await SessionHarness.WaitAsync(() => host.Engine.ChangeCount > before, Cancellation);

        var notifications = host.Backend.Latest!.ReceivedMessages
            .Where(message => message.Contains("workspace/didChangeWatchedFiles", StringComparison.Ordinal))
            .ToArray();

        Assert.That(
            notifications,
            Has.Some.Matches<string>(message => message != null && message.Contains("\"changes\":[]", StringComparison.Ordinal)),
            "the write's notification did not reach Roslyn, empty");
        Assert.That(
            notifications,
            Has.None.Matches<string>(message => message != null && message.Contains(shared.CalculatorUri, StringComparison.Ordinal)),
            "the handed-over document was named to Roslyn, which reloads a single-target project for it");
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

    /// <summary>
    /// <c>mcp</c> hosts: a file the attached editor has open, rewritten on disk behind it, is not reported to
    /// Roslyn (D56), and still makes the host engine's next run build again — a build reads the disk (C87), so
    /// the write is in no build the finished run made.
    /// </summary>
    [Test]
    public async Task AWriteToAFileTheAttachedEditorHasOpenMakesTheHostsNextRunBuildAgain()
    {
        using var home = TempWorkspace.Create("disk-run-mcp");
        var shared = Shared.In(home, watched: true);

        await using var host = await HostEngineAsync(shared, home);
        await using var editor = await AttachEditorAsync(shared);
        await SessionHarness.WaitAsync(() => host.Engine.Watching.WatcherCount > 0, Cancellation);

        await EndARunUnwatchedAsync(host.Engine, shared);

        await editor.OpenAsync(shared.Uri, shared.TestsText);
        await editor.FenceAsync();

        var builds = host.Engine.BuildInputCount;

        await RewriteBehindTheClientAsync(shared, "public class CalculatorTests { int x; }\n");
        await SessionHarness.WaitAsync(() => host.Engine.BuildInputCount > builds, Cancellation);

        var next = await host.Engine
            .RunTestsAsync(shared.Uri, shared.Range, Patience, null, Cancellation)
            .WaitAsync(Patience, Cancellation);

        Assert.That(next.Joined, Is.False, "the run from before the write was delivered as current");
        Assert.That(shared.Runs.Runs, Has.Count.EqualTo(2));
        Assert.That(
            host.Backend.Latest!.ReceivedMethods,
            Has.None.EqualTo("workspace/didChangeWatchedFiles"),
            "the write to an open document reached Roslyn, which would re-read it over the editor's text");
    }

    /// <summary>
    /// <c>mcp</c> hosts: the same write leaves the host engine's workspace pass joined rather than replaced, and
    /// the count its Razor answers are kept against where it was — Roslyn answers both from the editor's text,
    /// which a write behind the editor's back does not touch.
    /// </summary>
    [Test]
    public async Task AWriteToAFileTheAttachedEditorHasOpenLeavesTheHostsPassJoined()
    {
        using var home = TempWorkspace.Create("disk-pass-mcp");
        var shared = Shared.In(home, watched: true);

        shared.Pass.Plan = index => index == 0 ? ([shared.CalculatorReport], false) : ([shared.CalculatorReport, shared.ProjectReport], true);

        await using var host = await HostEngineAsync(shared, home);
        await using var editor = await AttachEditorAsync(shared);
        await SessionHarness.WaitAsync(() => host.Engine.Watching.WatcherCount > 0, Cancellation);

        var first = await host.Engine.WorkspaceDiagnosticAsync(null, Brief, Cancellation).WaitAsync(Patience, Cancellation);
        Assert.That(first.Coverage.Complete, Is.False, "the first pass is still going");

        await editor.OpenAsync(shared.Uri, shared.TestsText);
        await editor.FenceAsync();

        var changes = host.Engine.ChangeCount;
        var builds = host.Engine.BuildInputCount;

        await RewriteBehindTheClientAsync(shared, "public class CalculatorTests { int x; }\n");
        await SessionHarness.WaitAsync(() => host.Engine.BuildInputCount > builds, Cancellation);

        await host.Engine.WorkspaceDiagnosticAsync(null, Brief, Cancellation).WaitAsync(Patience, Cancellation);

        Assert.That(shared.Pass.Pulls, Has.Count.EqualTo(1), "a write Roslyn was never told of replaced the pass");
        Assert.That(host.Engine.ChangeCount, Is.EqualTo(changes), "a write Roslyn was never told of moved the count of its text");
    }

    /// <summary>
    /// <c>mcp</c> hosts: an engine attached beside the editor hears of the write from the host, whose watcher is
    /// the only one (D88), as a write only a build reads — its build count moves, and its other count does not.
    /// </summary>
    [Test]
    public async Task AnEngineAttachedBesideTheEditorMovesOnlyItsBuildCountForAWriteToAnOpenFile()
    {
        using var home = TempWorkspace.Create("disk-second-mcp");
        var shared = Shared.In(home, watched: true);

        await using var host = await HostEngineAsync(shared, home);
        await using var editor = await AttachEditorAsync(shared);
        await using var second = await AttachEngineAsync(shared, home);
        await SessionHarness.WaitAsync(() => host.Engine.Watching.WatcherCount > 0, Cancellation);

        await editor.OpenAsync(shared.Uri, shared.TestsText);
        await editor.FenceAsync();
        await FenceAsync(second);

        var changes = second.ChangeCount;
        var builds = second.BuildInputCount;
        var hostChanges = host.Engine.ChangeCount;

        await RewriteBehindTheClientAsync(shared, "public class CalculatorTests { int x; }\n");
        await SessionHarness.WaitAsync(() => second.BuildInputCount > builds, Cancellation);
        await FenceAsync(second);

        Assert.That(second.ChangeCount, Is.EqualTo(changes), "a write only a build reads was announced as a change to the text");
        Assert.That(host.Engine.ChangeCount, Is.EqualTo(hostChanges), "the host engine counted it as a change to the text");
    }

    /// <summary>
    /// <c>lsp</c> hosts: a file its own client has open, rewritten on disk behind it, reaches the attached engine
    /// as the host's disk-only announcement — its build count moves, so its finished run is built again, and its
    /// other count does not.
    /// </summary>
    [Test]
    public async Task AWriteToAFileTheHostEditorHasOpenMakesAnAttachedEnginesNextRunBuildAgain()
    {
        using var home = TempWorkspace.Create("disk-run-lsp");
        var shared = Shared.In(home, watched: true);

        await using var host = await HostEditorAsync(shared);
        await using var attached = await AttachEngineAsync(shared, home);
        await SessionHarness.WaitAsync(() => host.Session.Watching is { WatcherCount: > 0 }, Cancellation);

        await EndARunUnwatchedAsync(attached, shared);

        await host.OpenAsync(shared.Uri, shared.TestsText);
        await host.FenceAsync();
        await FenceAsync(attached);

        var changes = attached.ChangeCount;
        var builds = attached.BuildInputCount;

        await RewriteBehindTheClientAsync(shared, "public class CalculatorTests { int x; }\n");
        await SessionHarness.WaitAsync(() => attached.BuildInputCount > builds, Cancellation);
        await FenceAsync(attached);

        Assert.That(attached.ChangeCount, Is.EqualTo(changes), "a write only a build reads was announced as a change to the text");
        Assert.That(
            host.Backend!.Latest!.ReceivedMethods,
            Has.None.EqualTo("workspace/didChangeWatchedFiles"),
            "the write to an open document reached Roslyn, which would re-read it over the editor's text");

        var next = await attached
            .RunTestsAsync(shared.Uri, shared.Range, Patience, null, Cancellation)
            .WaitAsync(Patience, Cancellation);

        Assert.That(next.Joined, Is.False, "the run from before the write was delivered as current");
        Assert.That(shared.Runs.Runs, Has.Count.EqualTo(2));
    }

    /// <summary>
    /// <c>mcp</c> hosts, the window on a hand-moved clock: a write to an open file that the window holds back is
    /// announced as a disk-only change when it closes, and as a change to the text when an edit joined it inside
    /// the window — D133's coalescing keeps the kind of what it gathered.
    /// </summary>
    [Test]
    public async Task AWriteToAnOpenFileHeldInTheWindowKeepsItsKindUnlessAnEditJoinsIt()
    {
        using var home = TempWorkspace.Create("disk-window-mcp");
        var shared = Shared.In(home, watched: true);
        var time = new TestTimeProvider();

        await using var host = await HostEngineAsync(shared, home, time);
        await using var editor = await AttachEditorAsync(shared);
        await using var second = await AttachEngineAsync(shared, home);
        await SessionHarness.WaitAsync(() => host.Engine.Watching.WatcherCount > 0, Cancellation);

        await editor.OpenAsync(shared.Uri, shared.TestsText);

        // An edit, told at once as the first change after a quiet window. The clock stands still from here, so
        // what follows is inside that window until the test moves it.
        var changes = second.ChangeCount;
        await editor.ChangeAsync(shared.Uri, 2, "public class CalculatorTests { int x; }\n");
        await SessionHarness.WaitAsync(() => second.ChangeCount > changes, Cancellation);

        // A write behind the editor's back, held until the window closes, and then told as what it is.
        changes = second.ChangeCount;
        var builds = second.BuildInputCount;

        await RewriteAndWaitForTheHostAsync(host, shared, "public class CalculatorTests { int y; }\n");
        await time.WaitForTimerAsync(SharedRoslynHost.AnnouncementWindow, Cancellation);
        time.Advance(SharedRoslynHost.AnnouncementWindow);

        await SessionHarness.WaitAsync(() => second.BuildInputCount > builds, Cancellation);
        await FenceAsync(second);
        Assert.That(second.ChangeCount, Is.EqualTo(changes), "a held write only a build reads was announced as a change to the text");

        // Another such write and an edit inside one window: one announcement, of a change to the text.
        await RewriteAndWaitForTheHostAsync(host, shared, "public class CalculatorTests { int z; }\n");
        await editor.ChangeAsync(shared.Uri, 3, "public class CalculatorTests { int w; }\n");
        await editor.FenceAsync();

        await time.WaitForTimerAsync(SharedRoslynHost.AnnouncementWindow, Cancellation);
        time.Advance(SharedRoslynHost.AnnouncementWindow);
        await SessionHarness.WaitAsync(() => second.ChangeCount > changes, Cancellation);
    }

    /// <summary>Rewrites the test file on disk, as a shell would, behind every client that has it open.</summary>
    private static Task RewriteBehindTheClientAsync(Shared shared, string text) =>
        File.WriteAllTextAsync(shared.TestsPath, text, Cancellation);

    /// <summary>Rewrites the test file and waits until the hosting engine's watcher has counted it.</summary>
    private static async Task RewriteAndWaitForTheHostAsync(HostedEngine host, Shared shared, string text)
    {
        var builds = host.Engine.BuildInputCount;

        await RewriteBehindTheClientAsync(shared, text);
        await SessionHarness.WaitAsync(() => host.Engine.BuildInputCount > builds, Cancellation);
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
    /// <param name="shared">The solution and its scripted backend.</param>
    /// <param name="home">The workspace.</param>
    /// <param name="hostTime">The clock the host's announcement window runs on; the system's when null.</param>
    private static async Task<HostedEngine> HostEngineAsync(Shared shared, TempWorkspace home, TimeProvider? hostTime = null)
    {
        var inner = new RestartableFakeRoslynFactory(shared.Script);
        var factory = new SharingRoslynFactory(
            inner,
            shared.Registry,
            () => shared.Solution,
            hostTime ?? TimeProvider.System,
            NullLogger.Instance);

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

        return new HostedEngine(engine, inner);
    }

    /// <summary>An <c>lsp</c> session hosting the scripted Roslyn, loaded, with its client driven by the test.</summary>
    private static async Task<Editor> HostEditorAsync(Shared shared)
    {
        var inner = new RestartableFakeRoslynFactory(shared.Script);
        var factory = new SharingRoslynFactory(inner, shared.Registry, () => shared.Solution, TimeProvider.System, NullLogger.Instance);
        var session = new SessionHarness(factory, TimeProvider.System, solution: shared.Solution);

        factory.Own(session.Session);

        // A real root only when the session must watch it: the watcher drops every base outside the root.
        await session.HandshakeAsync(Cancellation, shared.Watched ? shared.RootUri : "file:///w");
        await LoadAsync(factory, inner);

        var editor = new Editor(session, inner);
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
    private sealed class HostedEngine(OwnedRoslynEngine engine, RestartableFakeRoslynFactory backend) : IAsyncDisposable
    {
        internal OwnedRoslynEngine Engine { get; } = engine;

        /// <summary>The scripted Roslyn it launched.</summary>
        internal RestartableFakeRoslynFactory Backend { get; } = backend;

        public async ValueTask DisposeAsync() =>
            await Engine.DisposeAsync().AsTask().WaitAsync(Patience, CancellationToken.None);
    }

    /// <summary>An <c>lsp</c> session's client, as an editor drives it: opens, edits, closes, and a round trip.</summary>
    private sealed class Editor(SessionHarness session, RestartableFakeRoslynFactory? backend = null) : IAsyncDisposable
    {
        private int _nextId = 100;

        /// <summary>The session the editor is the client of.</summary>
        internal AdapterSession Session => session.Session;

        /// <summary>The scripted Roslyn the session launched, when it hosts; null when it attached.</summary>
        internal RestartableFakeRoslynFactory? Backend { get; } = backend;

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
        private Shared(TempWorkspace home, bool watched)
        {
            Watched = watched;
            Root = home.Root;
            Registry = SessionRegistry.ForHome(home.Directory_("adapter-home"), NullLogger.Instance);
            Solution = home.File_("Fixture.slnx", """<Solution><Project Path="Core/Core.csproj" /></Solution>""");

            var project = home.File_("Core/Core.csproj", "<Project><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");
            var calculator = home.File_("Core/Calculator.cs", "class Calculator { }\n");

            CalculatorUri = new Uri(calculator).AbsoluteUri;
            TestsPath = home.File_("Core/CalculatorTests.cs", TestsText);
            Uri = new Uri(TestsPath).AbsoluteUri;
            CalculatorReport = ScriptedWorkspacePass.Report(calculator, ScriptedWorkspacePass.Diagnostic("CS0168", 0, "unused"));
            ProjectReport = ScriptedWorkspacePass.Report(project);

            Runs.Plan = static index => index == 0 ? ([], End.Hold) : (FakeRoslynScript.OnePassingTest, End.Answer);
            Pass.Plan = _ => ([CalculatorReport, ProjectReport], true);
        }

        internal string TestsText { get; } = "public class CalculatorTests { }\n";

        /// <summary>Whether the backend registers a watcher on the workspace, so its owner watches real files.</summary>
        internal bool Watched { get; }

        internal string Root { get; }

        internal string RootUri => new Uri(Root + Path.DirectorySeparatorChar).AbsoluteUri;

        internal string TestsPath { get; }

        internal SessionRegistry Registry { get; }

        internal string Solution { get; }

        internal string Uri { get; }

        internal string CalculatorUri { get; }

        internal string CalculatorReport { get; }

        internal string ProjectReport { get; }

        internal LspRange Range { get; } = LspRange.FromOneBased(1, 1, 1, 34);

        internal ScriptedTestRun Runs { get; } = new();

        internal ScriptedWorkspacePass Pass { get; } = new();

        /// <summary>The solution in a workspace.</summary>
        /// <param name="home">The workspace.</param>
        /// <param name="watched">Whether the backend registers a watcher on it (<see cref="ScriptedWatcher"/>).</param>
        internal static Shared In(TempWorkspace home, bool watched = false) => new(home, watched);

        /// <summary>The 5.12 startup, with the runs and the passes the tests ask about.</summary>
        internal FakeRoslynScript Script()
        {
            var script = FakeRoslynScript.Roslyn512Startup(projectLoadDelay: null);

            if (Watched)
            {
                script.Steps.Add(ScriptedWatcher.Registration(Root));
            }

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
