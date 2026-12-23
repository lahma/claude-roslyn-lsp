using ClaudeRoslynLsp.Adapter;
using ClaudeRoslynLsp.Configuration;
using ClaudeRoslynLsp.Mcp.Engine;
using ClaudeRoslynLsp.Testing;
using ClaudeRoslynLsp.Tests.Adapter;
using ClaudeRoslynLsp.Tests.Testing;

using Microsoft.Extensions.Logging.Abstractions;

using NUnit.Framework;

namespace ClaudeRoslynLsp.Tests.Mcp;

/// <summary>
/// An engine with a Roslyn of its own — <c>CLAUDE_ROSLYN_LSP_SHARE=off</c>, or nothing to share with — counts
/// an edit an LSP client made in another process through its own watcher (D133).
/// </summary>
/// <remarks>
/// <para>
/// With sharing off each verb has a private Roslyn, so the editor's documents are in the <c>lsp</c> process's
/// mirror and never in this one's: nothing here is open, the watcher's exclusion of open documents (D56)
/// excludes nothing, and the disk write the editor's save or Claude Code's <c>Edit</c> made arrives as a
/// watched-file batch like any other. This holds the path that already counted, which D133 relies on.
/// </para>
/// <para>
/// A document this engine holds open itself is the other case: its watcher does not post the write, as for
/// a shared host's editor, and moves the build count alone (amended 2026-12-06).
/// </para>
/// </remarks>
public class OwnedRoslynEngineChangeCountTests
{
    private static CancellationToken Cancellation => TestContext.CurrentContext.CancellationToken;

    /// <summary>
    /// A file written on disk moves a private engine's count, through its own watcher, and the build count
    /// with it.
    /// </summary>
    [Test]
    public async Task APrivateEnginesWatcherCountsAWriteOnDisk()
    {
        using var workspace = TempWorkspace.Create("engine-change-private");
        var calculator = Workspace(workspace, out var solution);

        var factory = new RestartableFakeRoslynFactory(() => WatchingScript(workspace.Root));
        var engine = CreateEngine(factory, solution, workspace);

        try
        {
            await LoadAsync(engine, factory);

            var before = engine.ChangeCount;
            var builds = engine.BuildInputCount;

            await File.WriteAllTextAsync(calculator, "class Calculator { int saved; }\n", Cancellation);

            // The batch tells Roslyn by handing the document over (D129), which leaves it out of the
            // watched-file notification (C93). Wait for its arrival, not for a count: the counts move before
            // it is queued, so an arrival finds them moved, and a moved count can be ahead of the arrival.
            await SessionHarness.WaitAsync(
                () => factory.Latest!.ReceivedMethods.Contains("textDocument/didOpen"),
                Cancellation);

            Assert.That(engine.ChangeCount, Is.GreaterThan(before), "the count did not move for the batch that told Roslyn");
            Assert.That(engine.BuildInputCount, Is.GreaterThan(builds), "the build count did not move with the change count");
        }
        finally
        {
            await engine.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30), Cancellation);
        }
    }

    /// <summary>
    /// A document the engine holds open, rewritten on disk behind it, is not reported to Roslyn — which answers
    /// from the engine's text (D56) — and moves the build count, which a test run is checked against, and not
    /// the count a workspace pass and the Razor answers are (D133).
    /// </summary>
    [Test]
    public async Task APrivateEnginesWatcherCountsAWriteToADocumentItHasOpenForTheBuildOnly()
    {
        using var workspace = TempWorkspace.Create("engine-change-private-open");
        var calculator = Workspace(workspace, out var solution);
        var uri = new Uri(calculator).AbsoluteUri;

        var factory = new RestartableFakeRoslynFactory(() => WatchingScript(workspace.Root));
        var engine = CreateEngine(factory, solution, workspace);

        try
        {
            await LoadAsync(engine, factory);
            await engine.OpenDocumentAsync(uri, "class Calculator { }\n", Cancellation);

            var before = engine.ChangeCount;
            var builds = engine.BuildInputCount;

            await File.WriteAllTextAsync(calculator, "class Calculator { int rewritten; }\n", Cancellation);

            await SessionHarness.WaitAsync(() => engine.BuildInputCount > builds, Cancellation);
            Assert.That(engine.ChangeCount, Is.EqualTo(before), "a write Roslyn was never told of moved the count of its text");
            Assert.That(
                factory.Latest!.ReceivedMethods,
                Has.None.EqualTo("workspace/didChangeWatchedFiles"),
                "the write to an open document reached Roslyn, which would re-read it over the text it holds");
        }
        finally
        {
            await engine.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30), Cancellation);
        }
    }

    /// <summary>A one-project solution on disk; returns the path of its one source file.</summary>
    private static string Workspace(TempWorkspace workspace, out string solution)
    {
        solution = workspace.File_("Fixture.slnx", """<Solution><Project Path="Core/Core.csproj" /></Solution>""");
        workspace.File_("Core/Core.csproj", "<Project><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");
        return workspace.File_("Core/Calculator.cs", "class Calculator { }\n");
    }

    private static OwnedRoslynEngine CreateEngine(RestartableFakeRoslynFactory factory, string solution, TempWorkspace workspace) =>
        new(
            factory,
            ClaudeRoslynLspOptions.FromEnvironment(static _ => null),
            () => WorkspaceSelection.FromPath(solution),
            workspace.Root,
            TimeProvider.System,
            NullLogger.Instance);

    /// <summary>Starts the engine, finishes the scripted load, and waits for its watcher to be up.</summary>
    private static async Task LoadAsync(OwnedRoslynEngine engine, RestartableFakeRoslynFactory factory)
    {
        engine.Start();
        await SessionHarness.WaitAsync(() => factory.Latest is not null, Cancellation);
        await SessionHarness.WaitAsync(() => factory.Latest!.ReceivedMethods.Contains("solution/open"), Cancellation);
        factory.Latest!.CompleteProjectInitialization();

        var ready = await engine.EnsureReadyAsync(TimeSpan.FromMinutes(1), Cancellation);
        Assert.That(ready.Status, Is.EqualTo(WorkspaceLoadStatus.Ready));

        await SessionHarness.WaitAsync(() => engine.Watching.WatcherCount > 0, Cancellation);
    }

    /// <summary>The 5.12 startup, plus one watcher registration on this workspace (<see cref="ScriptedWatcher"/>).</summary>
    private static FakeRoslynScript WatchingScript(string root)
    {
        var script = FakeRoslynScript.Roslyn512Startup(projectLoadDelay: null);
        script.Steps.Add(ScriptedWatcher.Registration(root));
        return script;
    }
}
