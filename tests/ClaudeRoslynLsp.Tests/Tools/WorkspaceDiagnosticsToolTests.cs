using ClaudeRoslynLsp.Edits;
using ClaudeRoslynLsp.Mcp.Engine;
using ClaudeRoslynLsp.Mcp.Models;
using ClaudeRoslynLsp.Mcp.Tools;

using ModelContextProtocol;

using NUnit.Framework;

namespace ClaudeRoslynLsp.Tests.Tools;

/// <summary>
/// What <c>getDiagnostics</c> says about a project or the solution when the analysis pass behind it has
/// not covered the scope (D126), and the Razor files it pulls beside it (C78).
/// </summary>
public class WorkspaceDiagnosticsToolTests
{
    private static CancellationToken Cancellation => TestContext.CurrentContext.CancellationToken;

    /// <summary>
    /// A partial answer leads with what it covers, sets <c>hasMore</c>, and never reads as the whole
    /// one; the call hands the engine its budget.
    /// </summary>
    [Test]
    public async Task APartialAnswerLeadsWithItsCoverage()
    {
        using var workspace = TempWorkspace.Create("tool-partial-diagnostics");
        var (context, engine) = ToolTestHost.CreateContext(workspace);
        var caller = workspace.Path_("Core", "Caller.cs");

        engine.WorkspaceDiagnostics = Report(caller, "CS0168");
        engine.WorkspaceCoverage = Running(analysed: 4, total: 30, seconds: 40);

        var result = await DiagnosticTools.GetDiagnosticsAsync(context, "solution", minSeverity: "hint", cancellationToken: Cancellation);

        Assert.That(result.Status, Is.EqualTo(ToolStatus.Ok));
        Assert.That(result.HasMore, Is.True);
        Assert.That(result.Incomplete, Is.True);
        Assert.That(result.Diagnostics!.Single().Path, Is.EqualTo("Core/Caller.cs"));
        Assert.That(result.Note, Does.StartWith("Partial answer for the solution").Using(StringComparison.Ordinal));
        Assert.That(result.Note, Contains.Substring("4 of 30 projects analysed after 40 s").Using(StringComparison.Ordinal));
        Assert.That(result.Note, Contains.Substring(DiagnosticQuery.DesignTimeNote).Using(StringComparison.Ordinal));
        Assert.That(engine.WorkspaceDiagnosticBudget, Is.EqualTo(DiagnosticQuery.WorkspaceBudget));
    }

    /// <summary>
    /// Nothing yet is <c>loading</c>, not an <c>ok</c> with nothing in it, and it does not send the
    /// caller to project scope, which reads the same pass and is no faster (C61's old advice).
    /// </summary>
    [Test]
    public async Task NothingYetIsLoadingAndPointsOnlyAtAFasterScope()
    {
        using var workspace = TempWorkspace.Create("tool-nothing-yet");
        var (context, engine) = ToolTestHost.CreateContext(workspace);

        engine.WorkspaceCoverage = Running(analysed: 0, total: 239, seconds: 40);

        var result = await DiagnosticTools.GetDiagnosticsAsync(context, "solution", cancellationToken: Cancellation);

        Assert.That(result.Status, Is.EqualTo(ToolStatus.Loading));
        Assert.That(result.TotalCount, Is.Zero);
        Assert.That(result.HasMore, Is.True);
        Assert.That(result.Note, Does.StartWith("No answer yet for the solution").Using(StringComparison.Ordinal));
        Assert.That(result.Note, Contains.Substring("This is not a clean result").Using(StringComparison.Ordinal));
        Assert.That(result.Note, Contains.Substring("scope: \"file\"").Using(StringComparison.Ordinal));
        Assert.That(result.Note, Does.Not.Contain("scope: \"project\""));
    }

    /// <summary>
    /// Nothing found among the projects analysed so far is still not a clean solution: <c>loading</c>,
    /// with what has been covered — the first answer OrchardCore gets (C76).
    /// </summary>
    [Test]
    public async Task NothingFoundSoFarIsNotACleanResult()
    {
        using var workspace = TempWorkspace.Create("tool-nothing-found-yet");
        var (context, engine) = ToolTestHost.CreateContext(workspace);

        engine.WorkspaceCoverage = Running(analysed: 21, total: 239, seconds: 38);

        var result = await DiagnosticTools.GetDiagnosticsAsync(context, "solution", minSeverity: "error", cancellationToken: Cancellation);

        Assert.That(result.Status, Is.EqualTo(ToolStatus.Loading));
        Assert.That(result.Note, Does.StartWith("Nothing found so far for the solution").Using(StringComparison.Ordinal));
        Assert.That(result.Note, Contains.Substring("21 of 239 projects analysed after 38 s").Using(StringComparison.Ordinal));
        Assert.That(result.Note, Contains.Substring("not a clean result").Using(StringComparison.Ordinal));
    }

    /// <summary>A stopped pass says so and why, and that calling again starts another.</summary>
    [Test]
    public async Task AStoppedPassSaysWhyAndThatTheNextCallCarriesOn()
    {
        using var workspace = TempWorkspace.Create("tool-stopped-pass");
        var (context, engine) = ToolTestHost.CreateContext(workspace);

        engine.WorkspaceDiagnostics = Report(workspace.Path_("Core", "Caller.cs"), "CS0168");
        engine.WorkspaceCoverage = Running(analysed: 2, total: 3, seconds: 12) with
        {
            State = WorkspacePassState.Stopped,
            StopReason = "Roslyn reported nothing for 10 s",
        };

        var result = await DiagnosticTools.GetDiagnosticsAsync(context, "solution", cancellationToken: Cancellation);

        Assert.That(result.Note, Contains.Substring("That pass stopped (Roslyn reported nothing for 10 s)").Using(StringComparison.Ordinal));
        Assert.That(result.Note, Contains.Substring("calling again starts another").Using(StringComparison.Ordinal));
    }

    /// <summary>
    /// Project scope hands the engine the project file, so its answer can come on that project's own
    /// completion; and a complete pass that never reported the project is refused rather than answered
    /// with an empty list, because a project that failed to load is not reported at all (C77).
    /// </summary>
    [Test]
    public async Task ProjectScopeNamesTheProjectAndRefusesOneThePassNeverReported()
    {
        using var workspace = TempWorkspace.Create("tool-project-pass");
        var project = workspace.File_("Core/Core.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        var (context, engine) = ToolTestHost.CreateContext(workspace);

        engine.State = engine.State with { Projects = [new WorkspaceProject("Core", project, ["net10.0"])] };
        engine.WorkspaceCoverage = WorkspaceDiagnosticCoverage.Whole;

        await DiagnosticTools.GetDiagnosticsAsync(context, "project", project: "Core", cancellationToken: Cancellation);
        Assert.That(engine.WorkspaceDiagnosticProject, Is.EqualTo(project));

        engine.WorkspaceCoverage = WorkspaceDiagnosticCoverage.Whole with { ProjectReported = false };

        var refused = await Assert.ThrowsAsync<McpException>(
            () => DiagnosticTools.GetDiagnosticsAsync(context, "project", project: "Core", cancellationToken: Cancellation));

        Assert.That(refused!.Message, Contains.Substring("without reporting Core").Using(StringComparison.Ordinal));
    }

    /// <summary>
    /// The Razor files of a project that builds Razor are pulled as documents and reported at their own
    /// positions (C78); a <c>.cshtml</c> in a project that does not build Razor is content and is not
    /// opened, and a Razor compiler id counts as a compiler diagnostic.
    /// </summary>
    [Test]
    public async Task RazorFilesOfARazorProjectArePulledAsDocuments()
    {
        using var workspace = TempWorkspace.Create("tool-razor-pulls");
        var web = workspace.File_("Web/Web.csproj", "<Project Sdk=\"Microsoft.NET.Sdk.Web\" />");
        var broken = workspace.File_("Web/Components/Broken.razor", "@code { void M() => Missing(); }\n");
        var view = workspace.File_("Web/Views/Index.cshtml", "<p>@Model</p>\n");
        workspace.File_("Web/obj/Debug/Stale.razor", "@code { }\n");
        var library = workspace.File_("Lib/Lib.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        var content = workspace.File_("Lib/Templates/Mail.cshtml", "<p>@Model</p>\n");

        var (context, engine) = ToolTestHost.CreateContext(workspace);

        engine.State = engine.State with
        {
            Projects =
            [
                new WorkspaceProject("Lib", library, ["net10.0"]),
                new WorkspaceProject("Web", web, ["net10.0"]),
            ],
        };

        engine.DocumentDiagnostics[WorkspacePathGuard.ToUri(broken)] = new DocumentDiagnosticReport
        {
            Items = [Diagnostic("CS0103", "The name 'Missing' does not exist in the current context", 0, 20)],
        };
        engine.DocumentDiagnostics[WorkspacePathGuard.ToUri(view)] = new DocumentDiagnosticReport
        {
            Items = [Diagnostic("RZ10012", "Found markup element with unexpected name", 0, 0)],
        };

        var result = await DiagnosticTools.GetDiagnosticsAsync(context, "solution", cancellationToken: Cancellation);

        Assert.That(result.Status, Is.EqualTo(ToolStatus.Ok));
        Assert.That(
            result.Diagnostics!.Select(static entry => $"{entry.Path}:{entry.Line}:{entry.Id}"),
            Is.EquivalentTo(["Web/Components/Broken.razor:1:CS0103", "Web/Views/Index.cshtml:1:RZ10012"]));

        // Opened for the call and put back, and nothing else was opened: not the build output's copy, and
        // not the content file of a project that does not build Razor.
        Assert.That(engine.OpenDocuments, Is.Empty);
        Assert.That(engine.Calls.Count(static call => call == nameof(IRoslynEngine.OpenDocumentAsync)), Is.EqualTo(2));
        Assert.That(
            RazorDocuments.Find(context, engine.State.Projects!, only: null),
            Is.EqualTo([Path.GetFullPath(broken), Path.GetFullPath(view)]));
        Assert.That(RazorDocuments.Find(context, engine.State.Projects!, only: null), Does.Not.Contain(Path.GetFullPath(content)));
    }

    /// <summary>
    /// What a Razor file answered is kept for the next call while nothing has changed, so calls that a
    /// budget cuts short make progress across a large set rather than starting again from the first file;
    /// a change the engine reports, or an edit to the file itself, makes the next call pull it again. A write
    /// only a build reads — a file a client holds open, rewritten behind it — does not (D133).
    /// </summary>
    [Test]
    public async Task RazorAnswersCarryOverUntilSomethingChanges()
    {
        using var workspace = TempWorkspace.Create("tool-razor-carry-over");
        var web = workspace.File_("Web/Web.csproj", "<Project Sdk=\"Microsoft.NET.Sdk.Web\" />");
        var broken = workspace.File_("Web/Components/Broken.razor", "@code { void M() => Missing(); }\n");

        var (context, engine) = ToolTestHost.CreateContext(workspace);

        engine.State = engine.State with { Projects = [new WorkspaceProject("Web", web, ["net10.0"])] };
        engine.DocumentDiagnostics[WorkspacePathGuard.ToUri(broken)] = new DocumentDiagnosticReport
        {
            Items = [Diagnostic("CS0103", "The name 'Missing' does not exist in the current context", 0, 20)],
        };

        int Opens() => engine.Calls.Count(static call => call == nameof(IRoslynEngine.OpenDocumentAsync));

        var first = await DiagnosticTools.GetDiagnosticsAsync(context, "solution", cancellationToken: Cancellation);
        var second = await DiagnosticTools.GetDiagnosticsAsync(context, "solution", cancellationToken: Cancellation);

        Assert.That(first.Diagnostics!.Single().Id, Is.EqualTo("CS0103"));
        Assert.That(second.Diagnostics!.Single().Id, Is.EqualTo("CS0103"));
        Assert.That(second.Incomplete, Is.False);
        Assert.That(Opens(), Is.EqualTo(1), "the second call pulled a file nothing had changed");

        // Roslyn still answers from the client's text, so what the file answered still stands.
        engine.BuildInputCount++;
        await DiagnosticTools.GetDiagnosticsAsync(context, "solution", cancellationToken: Cancellation);
        Assert.That(Opens(), Is.EqualTo(1), "a write only a build reads made the file be pulled again");

        engine.ChangeCount++;
        engine.BuildInputCount++;
        await DiagnosticTools.GetDiagnosticsAsync(context, "solution", cancellationToken: Cancellation);
        Assert.That(Opens(), Is.EqualTo(2), "a change the engine reported did not make the file be pulled again");

        File.AppendAllText(broken, "<p>edited</p>\n");
        File.SetLastWriteTimeUtc(broken, DateTime.UtcNow.AddMinutes(1));
        await DiagnosticTools.GetDiagnosticsAsync(context, "solution", cancellationToken: Cancellation);
        Assert.That(Opens(), Is.EqualTo(3), "an edit to the file itself did not make it be pulled again");
    }

    /// <summary>
    /// <c>fixDiagnostics</c> without a path looks for its site in a project or solution pull; while that
    /// pass is incomplete, "not found yet" must not come back as "there is no occurrence".
    /// </summary>
    [Test]
    public async Task FixDiagnosticsDoesNotMistakeNotYetForNotThere()
    {
        using var workspace = TempWorkspace.Create("tool-fix-not-yet");
        var (context, engine) = ToolTestHost.CreateContext(workspace);

        engine.WorkspaceCoverage = Running(analysed: 1, total: 3, seconds: 40);

        var refused = await Assert.ThrowsAsync<McpException>(
            () => CodeActionTools.FixDiagnosticsAsync(context, "IDE0005", scope: "solution", cancellationToken: Cancellation));

        Assert.That(refused!.Message, Contains.Substring("has not found IDE0005 yet").Using(StringComparison.Ordinal));
        Assert.That(refused.Message, Does.Not.Contain("no occurrence"));
    }

    private static WorkspaceDiagnosticCoverage Running(int analysed, int total, int seconds) =>
        new(WorkspacePassState.Running, Complete: false, analysed, total, TimeSpan.FromSeconds(seconds));

    private static WorkspaceDiagnosticReport Report(string path, string id) => new()
    {
        Items =
        [
            new WorkspaceDocumentDiagnosticReport
            {
                Uri = WorkspacePathGuard.ToUri(path),
                Items = [Diagnostic(id, "unused", 4, 15)],
            },
        ],
    };

    private static RawDiagnostic Diagnostic(string id, string message, int line, int character) => new()
    {
        Range = new LspRange
        {
            Start = new LspPosition { Line = line, Character = character },
            End = new LspPosition { Line = line, Character = character + 1 },
        },
        Severity = id.StartsWith("CS", StringComparison.Ordinal) ? 2 : 1,
        Code = System.Text.Json.JsonDocument.Parse("\"" + id + "\"").RootElement.Clone(),
        Message = message,
    };
}