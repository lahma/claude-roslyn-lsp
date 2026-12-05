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
/// The C# in Razor files through the MCP tools against a <b>real</b> Roslyn: a component's error found
/// by a solution-scoped <c>getDiagnostics</c> (C78, D126), and a C# method's references and rename
/// reaching the component that calls it (C79, D127).
/// </summary>
/// <remarks>
/// <para>
/// Opt-in through <c>CLAUDE_ROSLYN_LSP_LIVE_TESTS=1</c>, over a private copy of
/// <c>tests/fixtures/RazorSolution</c> and an engine of its own, because the properties under test are
/// the pinned server's. The workspace pull says nothing about a broken component; the 1.1.0 binary
/// answered "0 errors" for this very shape. A document pull of the <c>.razor</c> file answers at the
/// Razor position. And Roslyn's own Razor support maps references and rename edits back into the
/// component, which is all the plugin's <c>.razor</c> mapping relies on. A scripted backend can only
/// restate those beliefs.
/// </para>
/// <para>
/// One method, for D59's reason: loading the solution is what costs, and the phases are one sequence.
/// </para>
/// </remarks>
[Category("Live")]
public class RazorLiveTests
{
    /// <summary>What renaming <c>Greeter.SayHello</c> edits: the declaration and the component calling it.</summary>
    private static readonly string[] RenamedFiles = ["Razor.Web/Greeter.cs", "Razor.Web/Components/Hello.razor"];

    private readonly TextWriter _output = TestContext.Out;

    private static CancellationToken Cancellation => TestContext.CurrentContext.CancellationToken;

    /// <summary>
    /// The broken component is reported at its own position by every scope that covers it, and the
    /// method a component calls is found and renamed inside it.
    /// </summary>
    [Test]
    public async Task RazorComponentsAnswerThroughTheMcpTools()
    {
        if (Environment.GetEnvironmentVariable(AdapterLiveFixture.EnableVariable) is not ("1" or "true" or "TRUE"))
        {
            Assert.Ignore($"Set {AdapterLiveFixture.EnableVariable}=1 to run the Razor live test (it starts a real Roslyn).");
        }

        using var workspace = TempWorkspace.Create("live-razor");
        CopyTree(RepositoryLayout.Path_("tests", "fixtures", "RazorSolution"), workspace.Root);

        foreach (var name in new[] { "Directory.Build.props", "Directory.Packages.props" })
        {
            File.Copy(RepositoryLayout.Path_("tests", "fixtures", name), Path.Combine(workspace.Root, name), true);
        }

        var configuredHome = Environment.GetEnvironmentVariable("CLAUDE_ROSLYN_LSP_HOME");
        using var temporaryHome = string.IsNullOrWhiteSpace(configuredHome) ? TempWorkspace.Create("live-razor-home") : null;
        var solution = Path.Combine(workspace.Root, "RazorSolution.slnx");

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
            () => new WorkspaceSelection(solution, [], "the Razor live test's own copy"),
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
        _output.WriteLine($"workspace load                  {loading.Elapsed.TotalSeconds:F1} s");

        var timer = Stopwatch.StartNew();
        var whole = await DiagnosticTools.GetDiagnosticsAsync(
            context,
            scope: "solution",
            minSeverity: "error",
            cancellationToken: Cancellation);

        _output.WriteLine($"getDiagnostics(solution)        {timer.Elapsed.TotalSeconds:F1} s, {whole.TotalCount} error(s)");

        foreach (var entry in whole.Diagnostics ?? [])
        {
            _output.WriteLine($"  {entry.Path}:{entry.Line}:{entry.Column}  {entry.Id}  {entry.Message}");
        }

        // The error is in the component, at the component's own position, and the component that is
        // right has none: a pull that reported every Razor file as broken would fail here too.
        Assert.That(whole.Status, Is.EqualTo(ToolStatus.Ok));
        Assert.That(whole.Incomplete, Is.False);
        Assert.That(whole.Diagnostics!, Has.Exactly(1).Items);

        var cs1061 = whole.Diagnostics![0];

        Assert.That(cs1061.Id, Is.EqualTo("CS1061"));
        Assert.That(cs1061.Path, Is.EqualTo("Razor.Web/Components/Broken.razor"));
        Assert.That(cs1061.Line, Is.EqualTo(1));
        Assert.That(cs1061.Column, Is.EqualTo(13));

        // The project scope reads the same pass and the same Razor pulls.
        var project = await DiagnosticTools.GetDiagnosticsAsync(
            context,
            scope: "project",
            project: "Razor.Web",
            minSeverity: "error",
            cancellationToken: Cancellation);

        Assert.That(project.Diagnostics!.Select(static entry => entry.Id), Is.EqualTo(["CS1061"]));

        // And the file scope, which has always answered for a Razor file, agrees.
        var file = await DiagnosticTools.GetDiagnosticsAsync(
            context,
            scope: "file",
            path: "Razor.Web/Components/Broken.razor",
            minSeverity: "error",
            cancellationToken: Cancellation);

        Assert.That(file.Diagnostics!.Select(static entry => $"{entry.Id}@{entry.Line}:{entry.Column}"), Is.EqualTo(["CS1061@1:13"]));
        Assert.That(engine.IsDocumentOpen(WorkspacePathGuard.ToUri(Path.Combine(workspace.Root, "Razor.Web", "Components", "Broken.razor"))), Is.False);

        // D127: the C# method Hello.razor calls in its markup is found there, at the Razor position
        // (`<p class="greeting">@greeter.SayHello(Name)</p>`, column 30), by Roslyn's own Razor support.
        timer.Restart();
        var references = await SymbolTools.FindReferencesAsync(context, "Greeter.SayHello", cancellationToken: Cancellation);
        _output.WriteLine($"findReferences(SayHello)        {timer.Elapsed.TotalSeconds:F1} s, {references.TotalCount} reference(s)");

        Assert.That(references.Status, Is.EqualTo(ToolStatus.Ok));
        Assert.That(
            references.References!.Select(static hit => $"{hit.Path}:{hit.Line}:{hit.Column}"),
            Has.Member("Razor.Web/Components/Hello.razor:1:30"));

        // And a rename previewed from the C# side edits the component, without writing anything.
        var rename = await EditTools.RenameSymbolAsync(context, "Greeter.SayHello", "Greet", preview: true, cancellationToken: Cancellation);

        Assert.That(rename.Applied, Is.False);
        Assert.That(
            rename.Files!.Select(static edited => edited.Path),
            Is.EquivalentTo(RenamedFiles));
        Assert.That(rename.Diff, Contains.Substring("+<p class=\"greeting\">@greeter.Greet(Name)</p>").Using(StringComparison.Ordinal));

        // D128: applied, the component's own pull straight after the answer sees the renamed method.
        // Through the watcher alone it reported CS1061 for 0.2-0.3 s (C80), as the C# callers did.
        var applied = await EditTools.RenameSymbolAsync(context, "Greeter.SayHello", "Greet", cancellationToken: Cancellation);

        Assert.That(applied.Applied, Is.True);

        var component = await DiagnosticTools.GetDiagnosticsAsync(
            context,
            scope: "file",
            path: "Razor.Web/Components/Hello.razor",
            minSeverity: "error",
            cancellationToken: Cancellation);

        Assert.That(component.Status, Is.EqualTo(ToolStatus.Ok));
        Assert.That(
            (component.Diagnostics ?? []).Select(static entry => $"{entry.Id} {entry.Message}"),
            Is.Empty,
            "Hello.razor was compiled against Greeter from before the rename");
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