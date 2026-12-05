using ClaudeRoslynLsp.Mcp.Engine;
using ClaudeRoslynLsp.Tests.Testing;

using NUnit.Framework;

namespace ClaudeRoslynLsp.Tests.Mcp;

/// <summary>
/// The merge and the coverage arithmetic behind a streamed workspace pull (D126), without an engine.
/// </summary>
public class WorkspaceDiagnosticCacheTests
{
    private static readonly string Root = OperatingSystem.IsWindows() ? @"C:\w" : "/w";

    private static readonly string CoreProject = Path.Combine(Root, "Core", "Core.csproj");
    private static readonly string AppProject = Path.Combine(Root, "App", "App.csproj");
    private static readonly string Calculator = Path.Combine(Root, "Core", "Calculator.cs");
    private static readonly string Program = Path.Combine(Root, "App", "Program.cs");

    /// <summary>Core is multi-targeted, as the fixture's is; App is not.</summary>
    private static readonly IReadOnlyList<WorkspaceProject> Projects =
    [
        new("App", AppProject, ["net10.0"]),
        new("Core", CoreProject, ["net10.0", "netstandard2.0"]),
    ];

    /// <summary>
    /// A later pass's first word about a document replaces every earlier pass's, and a second report in
    /// the same pass is another target framework, kept beside the first (C15).
    /// </summary>
    [Test]
    public void ALaterPassReplacesADocumentAndItsFrameworksAddUp()
    {
        var cache = new WorkspaceDiagnosticCache(new TestTimeProvider());

        cache.Begin("one");
        cache.Accept("one", Reports(Report(Calculator, "CS0168")));
        cache.Answer("one", []);

        cache.Begin("two");
        cache.Accept("two", Reports(Report(Calculator, "CS0029")));
        cache.Accept("two", Reports(Report(Calculator, "CS8618")));

        var items = cache.Snapshot(Projects, null).Items;

        Assert.That(items, Has.Count.EqualTo(2));
        Assert.That(items.Select(static report => report.Items.Single().CodeText), Is.EqualTo(["CS0029", "CS8618"]));
    }

    /// <summary>An <c>unchanged</c> report keeps what the cache had for the document.</summary>
    [Test]
    public void AnUnchangedReportKeepsWhatWasThere()
    {
        var cache = new WorkspaceDiagnosticCache(new TestTimeProvider());

        cache.Begin("one");
        cache.Accept("one", Reports(Report(Calculator, "CS0168")));
        cache.Answer("one", []);

        cache.Begin("two");
        cache.Accept("two", [new WorkspaceDocumentDiagnosticReport { Uri = Uri(Calculator), Kind = "unchanged" }]);
        cache.Answer("two", []);

        Assert.That(cache.Snapshot(Projects, null).Items.Single().Items.Single().CodeText, Is.EqualTo("CS0168"));
    }

    /// <summary>
    /// A pass that covers everything drops what it did not report: Roslyn says nothing about a deleted
    /// document unless the client named it in <c>previousResultIds</c>, and the engine names none.
    /// </summary>
    [Test]
    public void ACompletePassDropsTheDocumentsItNoLongerReports()
    {
        var cache = new WorkspaceDiagnosticCache(new TestTimeProvider());

        cache.Begin("one");
        cache.Accept("one", Reports(Report(Calculator, "CS0168"), Report(Program, "CS0029")));
        cache.Answer("one", []);

        cache.Begin("two");
        cache.Accept("two", Reports(Report(Program, "CS0029")));

        // Still running: the other document is kept, because this pass may not have reached it yet.
        Assert.That(cache.Snapshot(Projects, null).Items, Has.Count.EqualTo(2));

        cache.Answer("two", []);

        Assert.That(cache.Snapshot(Projects, null).Items.Select(static report => report.Uri), Is.EqualTo([Uri(Program)]));
    }

    /// <summary>
    /// A project is analysed once its project file has reported for every framework it states (C76):
    /// a multi-targeted one twice.
    /// </summary>
    [Test]
    public void AProjectIsAnalysedWhenItsFileHasReportedForEveryFramework()
    {
        var time = new TestTimeProvider();
        var cache = new WorkspaceDiagnosticCache(time);

        cache.Begin("one");
        time.Advance(TimeSpan.FromSeconds(3));
        var first = cache.Accept("one", Reports(Report(Calculator), Report(CoreProject)));

        Assert.That(first.ProjectArrived, Is.True);
        Assert.That(cache.IsAnswered(Projects, CoreProject), Is.False);

        cache.Accept("one", Reports(Report(Calculator), Report(CoreProject)));

        var core = cache.Snapshot(Projects, CoreProject).Coverage;

        Assert.That(core.Complete, Is.True);
        Assert.That(core.State, Is.EqualTo(WorkspacePassState.Running));
        Assert.That(core.ProjectReported, Is.True);
        Assert.That(core.Elapsed, Is.EqualTo(TimeSpan.FromSeconds(3)));

        var solution = cache.Snapshot(Projects, null).Coverage;

        Assert.That(solution.Complete, Is.False);
        Assert.That(solution.ProjectsAnalysed, Is.EqualTo(1));
        Assert.That(solution.ProjectsTotal, Is.EqualTo(2));
    }

    /// <summary>
    /// After a pass Roslyn answered, the next one is complete the moment it has reported every project
    /// file as often — which is when Roslyn starts holding it (C77) — and only then.
    /// </summary>
    [Test]
    public void AWarmPassIsCompleteOnceItMatchesTheLastAnsweredOne()
    {
        var cache = new WorkspaceDiagnosticCache(new TestTimeProvider());

        cache.Begin("one");
        cache.Accept("one", Reports(Report(CoreProject), Report(CoreProject), Report(AppProject)));
        cache.Answer("one", []);

        Assert.That(cache.HasReference, Is.True);

        cache.Begin("two");

        var partway = cache.Accept("two", Reports(Report(CoreProject), Report(AppProject)));
        Assert.That(partway.MatchesReference, Is.False);
        Assert.That(cache.CompleteHeld("two"), Is.False);

        var matched = cache.Accept("two", Reports(Report(CoreProject)));
        Assert.That(matched.MatchesReference, Is.True);
        Assert.That(cache.CompleteHeld("two"), Is.True);

        Assert.That(cache.Snapshot(Projects, null).Coverage.State, Is.EqualTo(WorkspacePassState.Complete));
    }

    /// <summary>
    /// Without an answered pass to measure by, a held pass is complete by the solution's own list (D78)
    /// only when the engine asks for it, which it does once the pass has gone quiet.
    /// </summary>
    [Test]
    public void AColdPassCompletesByTheProjectListOnlyWhenAskedTo()
    {
        var cache = new WorkspaceDiagnosticCache(new TestTimeProvider());

        cache.Begin("one");
        cache.Accept("one", Reports(Report(CoreProject), Report(CoreProject), Report(AppProject)));

        Assert.That(cache.CompleteHeld("one"), Is.False);
        Assert.That(cache.CompleteHeld("one", Projects), Is.True);
    }

    /// <summary>A report under a token the cache has moved on from describes the world before a change.</summary>
    [Test]
    public void ReportsForAReplacedPassAreDropped()
    {
        var cache = new WorkspaceDiagnosticCache(new TestTimeProvider());

        cache.Begin("one");
        cache.Begin("two");

        Assert.That(cache.Accept("one", Reports(Report(Calculator, "CS0168"))).Accepted, Is.False);
        Assert.That(cache.Snapshot(Projects, null).Items, Is.Empty);
    }

    /// <summary>
    /// A pass Roslyn answered without ever reporting a listed project names it: a project that failed
    /// to load is not reported at all (C77), and its silence must not read as "clean".
    /// </summary>
    [Test]
    public void AnAnsweredPassNamesTheProjectsItNeverReported()
    {
        var cache = new WorkspaceDiagnosticCache(new TestTimeProvider());

        cache.Begin("one");
        cache.Accept("one", Reports(Report(Program), Report(AppProject)));
        cache.Answer("one", []);

        var solution = cache.Snapshot(Projects, null).Coverage;

        Assert.That(solution.Complete, Is.True);
        Assert.That(solution.Unreported, Is.EqualTo(["Core"]));

        var core = cache.Snapshot(Projects, CoreProject).Coverage;

        Assert.That(core.Complete, Is.True);
        Assert.That(core.ProjectReported, Is.False);
    }

    /// <summary>A stopped pass says why, and a forgotten cache holds nothing and measures nothing.</summary>
    [Test]
    public void AStoppedPassSaysWhyAndForgettingClearsEverything()
    {
        var cache = new WorkspaceDiagnosticCache(new TestTimeProvider());

        Assert.That(cache.Snapshot(Projects, null).Coverage.State, Is.EqualTo(WorkspacePassState.NotStarted));

        cache.Begin("one");
        cache.Accept("one", Reports(Report(Calculator, "CS0168"), Report(AppProject)));
        cache.Stop("one", "it went quiet");

        var stopped = cache.Snapshot(Projects, null).Coverage;

        Assert.That(stopped.State, Is.EqualTo(WorkspacePassState.Stopped));
        Assert.That(stopped.Complete, Is.False);
        Assert.That(stopped.StopReason, Is.EqualTo("it went quiet"));
        Assert.That(cache.PassEnded, Is.True);

        cache.Forget();

        Assert.That(cache.Snapshot(Projects, null).Items, Is.Empty);
        Assert.That(cache.Snapshot(Projects, null).Coverage.State, Is.EqualTo(WorkspacePassState.NotStarted));
        Assert.That(cache.HasReference, Is.False);
    }

    private static WorkspaceDocumentDiagnosticReport[] Reports(params WorkspaceDocumentDiagnosticReport[] reports) => reports;

    private static WorkspaceDocumentDiagnosticReport Report(string path, params string[] codes) =>
        new()
        {
            Uri = Uri(path),
            Items = [.. codes.Select(static code => new RawDiagnostic
            {
                Code = System.Text.Json.JsonSerializer.SerializeToElement(code, TestJson.String),
                Message = code,
                Severity = 1,
            })],
        };

    private static string Uri(string path) => new Uri(path).AbsoluteUri;
}