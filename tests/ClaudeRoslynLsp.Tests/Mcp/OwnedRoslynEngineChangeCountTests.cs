using System.Text;

using ClaudeRoslynLsp.Adapter;
using ClaudeRoslynLsp.Configuration;
using ClaudeRoslynLsp.Mcp.Engine;
using ClaudeRoslynLsp.Testing;
using ClaudeRoslynLsp.Tests.Adapter;

using Microsoft.Extensions.Logging.Abstractions;

using NUnit.Framework;

namespace ClaudeRoslynLsp.Tests.Mcp;

/// <summary>
/// An engine with a Roslyn of its own — <c>CLAUDE_ROSLYN_LSP_SHARE=off</c>, or nothing to share with — counts
/// an edit an LSP client made in another process through its own watcher (D133).
/// </summary>
/// <remarks>
/// With sharing off each verb has a private Roslyn, so the editor's documents are in the <c>lsp</c> process's
/// mirror and never in this one's: nothing here is open, the watcher's exclusion of open documents (D56)
/// excludes nothing, and the disk write the editor's save or Claude Code's <c>Edit</c> made arrives as a
/// watched-file batch like any other. This holds the path that already counted, which D133 relies on.
/// </remarks>
public class OwnedRoslynEngineChangeCountTests
{
    private static CancellationToken Cancellation => TestContext.CurrentContext.CancellationToken;

    /// <summary>A file written on disk moves a private engine's count, through its own watcher.</summary>
    [Test]
    public async Task APrivateEnginesWatcherCountsAWriteOnDisk()
    {
        using var workspace = TempWorkspace.Create("engine-change-private");

        var solution = workspace.File_("Fixture.slnx", """<Solution><Project Path="Core/Core.csproj" /></Solution>""");
        workspace.File_("Core/Core.csproj", "<Project><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");
        var calculator = workspace.File_("Core/Calculator.cs", "class Calculator { }\n");

        var factory = new RestartableFakeRoslynFactory(() => WatchingScript(workspace.Root));

        var engine = new OwnedRoslynEngine(
            factory,
            ClaudeRoslynLspOptions.FromEnvironment(static _ => null),
            () => WorkspaceSelection.FromPath(solution),
            workspace.Root,
            TimeProvider.System,
            NullLogger.Instance);

        try
        {
            engine.Start();
            await SessionHarness.WaitAsync(() => factory.Latest is not null, Cancellation);
            await SessionHarness.WaitAsync(() => factory.Latest!.ReceivedMethods.Contains("solution/open"), Cancellation);
            factory.Latest!.CompleteProjectInitialization();

            var ready = await engine.EnsureReadyAsync(TimeSpan.FromMinutes(1), Cancellation);
            Assert.That(ready.Status, Is.EqualTo(WorkspaceLoadStatus.Ready));

            await SessionHarness.WaitAsync(() => engine.Watching.WatcherCount > 0, Cancellation);

            var before = engine.ChangeCount;

            await File.WriteAllTextAsync(calculator, "class Calculator { int saved; }\n", Cancellation);

            await SessionHarness.WaitAsync(() => engine.ChangeCount > before, Cancellation);
            Assert.That(
                factory.Latest.ReceivedMethods,
                Has.Some.EqualTo("workspace/didChangeWatchedFiles"),
                "the count moved for the batch that told Roslyn");
        }
        finally
        {
            await engine.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30), Cancellation);
        }
    }

    /// <summary>
    /// The 5.12 startup, plus one watcher registration on this workspace: the scripted one watches the WP0
    /// machine's paths, which the bridge drops as outside the root.
    /// </summary>
    private static FakeRoslynScript WatchingScript(string root)
    {
        var script = FakeRoslynScript.Roslyn512Startup(projectLoadDelay: null);
        var baseUri = new Uri(root + Path.DirectorySeparatorChar).AbsoluteUri.TrimEnd('/');

        script.Steps.Add(new FakeRoslynStep(
            "solution/open",
            TimeSpan.Zero,
            Encoding.UTF8.GetBytes(
                $$$"""
                {"jsonrpc":"2.0","id":991,"method":"client/registerCapability","params":{"registrations":[{"id":"d133-watcher","method":"workspace/didChangeWatchedFiles","registerOptions":{"watchers":[{"globPattern":{"baseUri":"{{{baseUri}}}","pattern":"**/*.cs"}}]}}]}}
                """)));

        return script;
    }
}
