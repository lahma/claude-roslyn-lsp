using System.Text.Json;

using ClaudeRoslynLsp.Adapter;

using Microsoft.Extensions.Logging.Abstractions;

using NUnit.Framework;

namespace ClaudeRoslynLsp.Tests.Adapter;

/// <summary>
/// The bridge that keeps Roslyn's view of the disk in step with the disk.
/// </summary>
/// <remarks>
/// <para>
/// Two kinds of test here, deliberately. The decisions — what is excluded, what needs the C33
/// project nudge, which project file is the nearest one — are pure and are tested as such against a
/// real temporary tree, because path handling is exactly what a fake filesystem gets subtly wrong.
/// The end-to-end case runs a genuine <see cref="FileSystemWatcher"/> on the system clock, because
/// what it proves is that the events arrive at all.
/// </para>
/// <para>
/// The end-to-end case is also the only one that can prove the rule that matters: a new
/// <c>.cs</c> file has to produce a <c>Changed</c> for its <c>.csproj</c>, or Roslyn does nothing
/// with it (C33).
/// </para>
/// </remarks>
public class FileWatchBridgeTests
{
    /// <summary>What a batch that hands nothing over sends.</summary>
    private static readonly string[] NotificationOnly = ["workspace/didChangeWatchedFiles"];

    /// <summary>
    /// What a batch of one changed document sends: its hand-over (D129), and no notification, which would
    /// name nothing else (C93).
    /// </summary>
    private static readonly string[] HandOverOnly = ["textDocument/didOpen", "textDocument/didClose"];

    /// <summary>What a batch of a changed document and another file sends: the hand-over, then the rest.</summary>
    private static readonly string[] HandOverThenNotification =
        ["textDocument/didOpen", "textDocument/didClose", "workspace/didChangeWatchedFiles"];

    /// <summary>
    /// Roslyn's answer to <c>textDocument/_vs_getProjectContexts</c> for a document of <c>Hello.Core</c>, in
    /// the shape C83 records.
    /// </summary>
    private const string HeldByHelloCore =
        """{"_vs_projectContexts":[{"_vs_label":"Hello.Core (net10.0)","_vs_id":"x|Hello.Core.csproj ($net10.0)","_vs_kind":2,"_vs_is_miscellaneous":false}],"_vs_defaultIndex":0}""";

    private static CancellationToken Cancellation => TestContext.CurrentContext.CancellationToken;

    /// <summary>Build output and machine state are never reported.</summary>
    [TestCase(@"C:\w\src\A.cs", false)]
    [TestCase("/w/src/A.cs", false)]
    [TestCase(@"C:\w\src\bin\Debug\A.dll", true)]
    [TestCase("/w/src/bin/Debug/A.dll", true)]
    [TestCase(@"C:\w\src\obj\Debug\A.g.cs", true)]
    [TestCase("/w/src/obj/Debug/A.g.cs", true)]
    [TestCase(@"C:\w\.git\HEAD", true)]
    [TestCase(@"C:\w\node_modules\x\index.js", true)]
    [TestCase(@"C:\w\artifacts\publish\A.exe", true)]
    [TestCase(@"C:\w\TestResults\log.trx", true)]
    [TestCase("/w/src/.vs/state.json", true)]
    public void BuildOutputAndMachineStateAreExcluded(string path, bool excluded) =>
        Assert.That(FileWatchBridge.IsExcluded(path), Is.EqualTo(excluded));

    /// <summary>
    /// The one exception: <c>project.assets.json</c> lives under <c>obj</c> and <em>is</em> the
    /// restore result, so Roslyn reloads a project's references when it changes.
    /// </summary>
    /// <remarks>
    /// <b>Both separators, on every host, and CI paid for the omission (C55).</b> This assertion used
    /// to be written with backslashes only, which passed on Windows and failed on Linux — where
    /// <c>Path.GetFileName</c> treats a backslash as an ordinary character and reported the file's
    /// name as <c>obj\project.assets.json</c>, so the exception never matched and the restore result
    /// was dropped. That is C48's failure exactly: a load that never finishes, with nothing to read.
    /// The paths reaching this predicate are not all the host's own — a watcher's <c>baseUri</c> and
    /// glob come from Roslyn — so the test cases drive both spellings on both platforms deliberately.
    /// </remarks>
    /// <param name="path">The path under test.</param>
    /// <param name="excluded">Whether it should be dropped.</param>
    [TestCase(@"C:\w\src\Hello.Core\obj\project.assets.json", false)]
    [TestCase("/w/src/Hello.Core/obj/project.assets.json", false)]
    [TestCase(@"C:\w\src\Hello.Core\obj\project.nuget.cache", true)]
    [TestCase("/w/src/Hello.Core/obj/project.nuget.cache", true)]
    public void TheRestoreResultSurvivesTheObjExclusion(string path, bool excluded) =>
        Assert.That(FileWatchBridge.IsExcluded(path), Is.EqualTo(excluded));

    /// <summary>The file name is the last segment whichever separator the path was written with.</summary>
    /// <param name="path">The path under test.</param>
    /// <param name="expected">Its last segment.</param>
    [TestCase(@"C:\w\src\obj\project.assets.json", "project.assets.json")]
    [TestCase("/w/src/obj/project.assets.json", "project.assets.json")]
    [TestCase(@"src/mixed\Calculator.cs", "Calculator.cs")]
    [TestCase("Calculator.cs", "Calculator.cs")]
    public void TheFileNameIsTheLastSegmentUnderEitherSeparator(string path, string expected) =>
        Assert.That(FileWatchBridge.FileNameOf(path), Is.EqualTo(expected));

    /// <summary>
    /// C33: only an appearance or a disappearance needs the synthetic project event. A plain edit of
    /// an existing file is something Roslyn already handles.
    /// </summary>
    [TestCase("A.cs", FileWatchBridge.Created, true)]
    [TestCase("A.cs", FileWatchBridge.Deleted, true)]
    [TestCase("A.cs", FileWatchBridge.Changed, false)]
    [TestCase("A.txt", FileWatchBridge.Created, false)]
    [TestCase("A.csproj", FileWatchBridge.Created, false)]
    public void OnlyAnAppearingOrVanishingSourceFileNeedsTheProjectNudge(
        string name,
        int changeType,
        bool expected) =>
        Assert.That(FileWatchBridge.NeedsProjectNudge(@"C:\w\src\" + name, changeType), Is.EqualTo(expected));

    /// <summary>The nudge names the nearest project above the file, not the first one anywhere.</summary>
    [Test]
    public void TheNearestProjectFileIsTheOneWalkingUpwards()
    {
        using var workspace = TempWorkspace.Create("watch-nearest");

        workspace.File_("Outer.csproj", "<Project />");
        workspace.File_("src/Hello.Core/Hello.Core.csproj", "<Project />");
        var deep = workspace.File_("src/Hello.Core/nested/deeper/New.cs", "class N { }");

        var found = FileWatchBridge.NearestProjectFile(deep, workspace.Root);

        Assert.That(found, Is.Not.Null);
        Assert.That(Path.GetFileName(found), Is.EqualTo("Hello.Core.csproj"));
    }

    /// <summary>The walk stops at the workspace root rather than climbing out of it.</summary>
    [Test]
    public void TheWalkNeverClimbsPastTheWorkspaceRoot()
    {
        using var workspace = TempWorkspace.Create("watch-root");

        var loose = workspace.File_("src/Loose.cs", "class L { }");

        Assert.That(FileWatchBridge.NearestProjectFile(loose, workspace.Root), Is.Null);
    }

    /// <summary>With no workspace root there is nothing to walk and nothing to watch.</summary>
    [Test]
    public void WithNoWorkspaceRootThereIsNothingToNudge() =>
        Assert.That(FileWatchBridge.NearestProjectFile(@"C:\w\src\A.cs", root: null), Is.Null);

    /// <summary>
    /// The lost-event recovery reports every build file in the workspace as changed, which is the
    /// only thing that makes Roslyn re-evaluate what it missed.
    /// </summary>
    [Test]
    public void AResynchronisationReportsEveryBuildFileUnderTheRoot()
    {
        using var workspace = TempWorkspace.Create("watch-resync");

        workspace.File_("Directory.Build.props", "<Project />");
        workspace.File_("src/Hello.Core/Hello.Core.csproj", "<Project />");
        workspace.File_("src/Hello.Core/obj/project.assets.json", "{}");
        workspace.File_("src/Hello.Core/obj/Hello.Core.csproj.nuget.g.props", "<Project />");
        workspace.File_("src/Hello.Core/Calculator.cs", "class C { }");
        workspace.File_("src/Hello.App/Hello.App.csproj", "<Project />");

        var channel = new StubAdapterChannel { WorkspaceRoot = workspace.Root };
        var time = new Testing.TestTimeProvider();
        var projectFilesChanged = 0;

        using var bridge = new FileWatchBridge(
            () => workspace.Root, new DocumentMirror(NullLogger.Instance), channel, time, NullLogger.Instance);

        bridge.ProjectFilesChanged += () => projectFilesChanged++;
        bridge.Resynchronise();
        time.Advance(FileWatchBridge.BatchWindow);

        Assert.That(channel.ToServer, Has.Exactly(1).Items);
        var changes = Changes(channel.ToServer.Single());
        var names = changes.Select(x => Path.GetFileName(new Uri(x.Uri).LocalPath)).Order(StringComparer.Ordinal);

        Assert.That(
            names,
            Is.EqualTo(["Directory.Build.props", "Hello.App.csproj", "Hello.Core.csproj", "project.assets.json"]));

        // Everything is Changed: C33's mechanism is a project re-evaluation, not a file event.
        Assert.That(changes.Select(x => x.Type), Has.All.EqualTo(FileWatchBridge.Changed));

        // The generated props under obj/ is build output and stays out, even though it matches.
        Assert.That(changes, Has.None.Matches<(string Uri, int Type)>(x => x.Uri.Contains("nuget.g.props", StringComparison.Ordinal)));

        Assert.That(projectFilesChanged, Is.EqualTo(1));
    }

    /// <summary>
    /// The end-to-end rule: a <c>.cs</c> file that appears is reported <em>and</em> its project is
    /// reported as changed, in one batch (C33).
    /// </summary>
    [Test]
    public async Task ANewSourceFileAlsoReportsItsProjectAsChanged()
    {
        using var workspace = TempWorkspace.Create("watch-c33");

        var project = workspace.File_("Hello.Core/Hello.Core.csproj", "<Project />");
        workspace.File_("Hello.Core/Existing.cs", "class E { }");

        var channel = NotLoadedChannel(workspace);

        // The system clock here, not a hand-driven one: what this case proves is that a real
        // FileSystemWatcher delivers, and a fake clock would only prove the batching again.
        using var bridge = new FileWatchBridge(
            () => workspace.Root,
            new DocumentMirror(NullLogger.Instance),
            channel,
            TimeProvider.System,
            NullLogger.Instance);

        bridge.Schedule([new CollapsedWatcher(
            new Uri(Path.Combine(workspace.Root, "Hello.Core") + Path.DirectorySeparatorChar).AbsoluteUri,
            ["**/*{.cs,.razor}", "Hello.Core.csproj"])]);

        await WaitAsync(() => bridge.WatcherCount > 0, Cancellation);

        File.WriteAllText(Path.Combine(workspace.Root, "Hello.Core", "Triangle.cs"), "class Triangle { }");

        await WaitAsync(() => channel.ToServer.Count > 0, Cancellation);
        await Task.Delay(300, Cancellation);

        var changes = channel.ToServer.SelectMany(Changes).ToArray();

        Assert.That(
            changes,
            Has.Some.Matches<(string Uri, int Type)>(x => x.Uri.EndsWith("Triangle.cs", StringComparison.Ordinal) && x.Type == FileWatchBridge.Created));

        Assert.That(
            changes,
            Has.Some.Matches<(string Uri, int Type)>(x => x.Uri.EndsWith("Hello.Core.csproj", StringComparison.Ordinal)
                 && x.Type == FileWatchBridge.Changed));

        // FileSystemWatcher reports a new file as Created and then Changed as the bytes land, so the
        // project nudge is asserted by name rather than by being the only Changed entry.
        var nudges = changes.Where(x => x.Type == FileWatchBridge.Changed && x.Uri.EndsWith(".csproj", StringComparison.Ordinal));

        Assert.That(nudges, Has.Exactly(1).Items);
        Assert.That(nudges.Single().Uri, Is.EqualTo(new Uri(project).AbsoluteUri));
    }

    /// <summary>
    /// A file the client has open is not reported: Roslyn already has the live buffer, and telling
    /// it to re-read the saved copy would discard the unsaved edits.
    /// </summary>
    [Test]
    public async Task AnOpenDocumentIsNotReportedAsAWatchedFileChange()
    {
        using var workspace = TempWorkspace.Create("watch-open");

        workspace.File_("Hello.Core/Hello.Core.csproj", "<Project />");
        var path = Path.Combine(workspace.Root, "Hello.Core", "Open.cs");

        var mirror = new DocumentMirror(NullLogger.Instance);
        mirror.Open(System.Text.Encoding.UTF8.GetBytes($$$"""
            {"jsonrpc":"2.0","method":"textDocument/didOpen","params":{"textDocument":
             {"uri":"{{{new Uri(path).AbsoluteUri}}}","languageId":"csharp","version":1,"text":"class O { }"}
            }}
            """));

        var channel = new StubAdapterChannel { WorkspaceRoot = workspace.Root };

        using var bridge = new FileWatchBridge(
            () => workspace.Root, mirror, channel, TimeProvider.System, NullLogger.Instance);

        bridge.Schedule([new CollapsedWatcher(
            new Uri(Path.Combine(workspace.Root, "Hello.Core") + Path.DirectorySeparatorChar).AbsoluteUri,
            ["**/*.cs"])]);

        await WaitAsync(() => bridge.WatcherCount > 0, Cancellation);

        File.WriteAllText(path, "class O { int x; }");
        await Task.Delay(700, Cancellation);

        Assert.That(
            channel.ToServer.SelectMany(Changes),
            Has.None.Matches<(string Uri, int Type)>(x => x.Uri.EndsWith("Open.cs", StringComparison.Ordinal)));
    }

    /// <summary>
    /// C32: 113 of Roslyn's watchers are rooted in the NuGet package cache. Standing up filesystem
    /// watchers there would be absurd, so a base outside the workspace root is dropped.
    /// </summary>
    [Test]
    public async Task WatchersRootedOutsideTheWorkspaceAreDropped()
    {
        using var workspace = TempWorkspace.Create("watch-outside");
        using var elsewhere = TempWorkspace.Create("watch-cache");

        workspace.File_("Hello.Core/Hello.Core.csproj", "<Project />");
        elsewhere.File_("system.text.json/9.0.0/lib/net10.0/System.Text.Json.dll", "not really");

        var channel = new StubAdapterChannel { WorkspaceRoot = workspace.Root };

        using var bridge = new FileWatchBridge(
            () => workspace.Root,
            new DocumentMirror(NullLogger.Instance),
            channel,
            TimeProvider.System,
            NullLogger.Instance);

        bridge.Schedule([
            new CollapsedWatcher(
                new Uri(Path.Combine(workspace.Root, "Hello.Core") + Path.DirectorySeparatorChar).AbsoluteUri,
                ["**/*.cs"]),
            new CollapsedWatcher(
                new Uri(Path.Combine(elsewhere.Root, "system.text.json", "9.0.0") + Path.DirectorySeparatorChar)
                    .AbsoluteUri,
                ["**/*.dll"]),
        ]);

        await WaitAsync(() => bridge.WatcherCount > 0, Cancellation);

        Assert.That(bridge.WatcherCount, Is.EqualTo(1));
    }

    /// <summary>Without a workspace root nothing can be watched, and nothing throws.</summary>
    [Test]
    public void WithNoWorkspaceRootNothingIsWatched()
    {
        var channel = new StubAdapterChannel();
        var time = new Testing.TestTimeProvider();

        using var bridge = new FileWatchBridge(
            static () => null, new DocumentMirror(NullLogger.Instance), channel, time, NullLogger.Instance);

        bridge.Schedule([new CollapsedWatcher("file:///nowhere/", ["**/*.cs"])]);
        time.Advance(FileWatchBridge.RebuildDelay);

        Assert.That(bridge.WatcherCount, Is.EqualTo(0));
        Assert.That(channel.ToServer, Is.Empty);
    }

    /// <summary>
    /// Past the threshold the per-directory scheme is abandoned for one recursive watcher on the
    /// root, and every pattern is re-based so it still matches from there (C49).
    /// </summary>
    [Test]
    public async Task ManyDirectoriesCollapseIntoOneRecursiveRootWatcher()
    {
        using var workspace = TempWorkspace.Create("watch-collapse");

        var watchers = new List<CollapsedWatcher>();

        for (var index = 0; index <= FileWatchBridge.MaxWatchers; index++)
        {
            var project = $"P{index}";
            workspace.File_($"{project}/{project}.csproj", "<Project />");

            watchers.Add(new CollapsedWatcher(
                new Uri(Path.Combine(workspace.Root, project) + Path.DirectorySeparatorChar).AbsoluteUri,
                ["**/*.cs", $"{project}.csproj"]));
        }

        var channel = NotLoadedChannel(workspace);

        using var bridge = new FileWatchBridge(
            () => workspace.Root,
            new DocumentMirror(NullLogger.Instance),
            channel,
            TimeProvider.System,
            NullLogger.Instance);

        bridge.Schedule(watchers);
        await WaitAsync(() => bridge.WatcherCount > 0, Cancellation);

        // One handle for all of them, rather than sixty-four of ninety-one and no word about the
        // twenty-seven that were dropped.
        Assert.That(bridge.WatcherCount, Is.EqualTo(1));

        // And a project file deep in the tree still reaches Roslyn, which a re-based bare pattern is
        // the only reason for.
        File.WriteAllText(Path.Combine(workspace.Root, "P3", "Late.cs"), "class Late { }");

        await WaitAsync(() => channel.ToServer.Count > 0, Cancellation);
        await Task.Delay(300, Cancellation);

        var changes = channel.ToServer.SelectMany(Changes).ToArray();

        Assert.That(changes, Has.Some.Matches<(string Uri, int Type)>(x => x.Uri.EndsWith("Late.cs", StringComparison.Ordinal)));
        Assert.That(changes, Has.Some.Matches<(string Uri, int Type)>(x => x.Uri.EndsWith("P3.csproj", StringComparison.Ordinal)));
    }

    // ------------------------------------------------------------------ the hand-over (D129)
    //
    // A real FileSystemWatcher, so the events are the operating system's, and a hand-moved clock, so
    // the batch goes out only when the test flushes it: two writes never land in two batches because
    // a busy machine took 200 ms between them, and nothing is sent before the test looks.

    /// <summary>
    /// D129: a changed document reaches Roslyn as text — an open with the text on disk, byte order mark
    /// decoded away, and a close at once — so Roslyn's queue puts it ahead of the next request instead of
    /// reloading the file 200 ms later (C80, C81). The notification leaves it out, because at the pin an
    /// entry for it would only reload its project (C93), so a batch of it alone sends none.
    /// </summary>
    [Test]
    public async Task AChangedDocumentIsHandedOverAsTextAndLeftOutOfTheNotification()
    {
        using var workspace = TempWorkspace.Create("watch-handover");

        workspace.File_("Hello.Core/Hello.Core.csproj", "<Project />");
        var path = workspace.File_("Hello.Core/Calculator.cs", "class Calculator { int Compute() => 42; }");
        var uri = new Uri(path).AbsoluteUri;

        var (bridge, channel, observed) = WatchOnHandMovedClock(workspace, ReadinessState.ProjectsLoaded);
        using var _ = bridge;

        File.WriteAllText(path, "class Calculator { int Calculate() => 42; }", new System.Text.UTF8Encoding(true));
        await WaitAsync(() => observed.ContainsKey(uri), Cancellation);

        bridge.Flush();

        var sent = channel.ToServer;

        Assert.That(sent.Select(Method), Is.EqualTo(HandOverOnly));

        var opened = sent[0].GetProperty("params").GetProperty("textDocument");

        Assert.That(opened.GetProperty("uri").GetString(), Is.EqualTo(uri));
        Assert.That(opened.GetProperty("text").GetString(), Is.EqualTo("class Calculator { int Calculate() => 42; }"));
        Assert.That(sent[1].GetProperty("params").GetProperty("textDocument").GetProperty("uri").GetString(), Is.EqualTo(uri));
    }

    /// <summary>
    /// A batch of a changed document and a changed project file hands the document over first, then
    /// sends the notification without it (C93): the project file still reaches Roslyn, as it must.
    /// </summary>
    [Test]
    public async Task TheNotificationAfterAHandOverNamesOnlyWhatWasNotHandedOver()
    {
        using var workspace = TempWorkspace.Create("watch-handover-mixed");

        var project = workspace.File_("Hello.Core/Hello.Core.csproj", "<Project />");
        var path = workspace.File_("Hello.Core/Calculator.cs", "class Calculator { }");

        var (bridge, channel, observed) = WatchOnHandMovedClock(workspace, ReadinessState.ProjectsLoaded);
        using var _ = bridge;

        File.WriteAllText(path, "class Calculator { int x; }");
        File.WriteAllText(project, "<Project></Project>");
        await WaitAsync(
            () => observed.ContainsKey(new Uri(path).AbsoluteUri) && observed.ContainsKey(new Uri(project).AbsoluteUri),
            Cancellation);

        bridge.Flush();

        Assert.That(channel.ToServer.Select(Method), Is.EqualTo(HandOverThenNotification));
        Assert.That(Changes(channel.ToServer[2]), Is.EqualTo(new[] { (new Uri(project).AbsoluteUri, FileWatchBridge.Changed) }));
    }

    /// <summary>
    /// A document a client opened after its change was queued is not handed over — its open must not be
    /// closed under it — so its entry stays in the notification, as it was before C93, while the batch's
    /// other document is handed over and left out.
    /// </summary>
    [Test]
    public async Task ADocumentNotHandedOverKeepsItsEntry()
    {
        using var workspace = TempWorkspace.Create("watch-handover-opened");

        workspace.File_("Hello.Core/Hello.Core.csproj", "<Project />");
        var opened = workspace.File_("Hello.Core/Calculator.cs", "class Calculator { }");
        var closed = workspace.File_("Hello.Core/Square.cs", "class Square { }");
        var openedUri = new Uri(opened).AbsoluteUri;
        var closedUri = new Uri(closed).AbsoluteUri;

        var mirror = new DocumentMirror(NullLogger.Instance);
        var (bridge, channel, observed) = WatchOnHandMovedClock(workspace, ReadinessState.ProjectsLoaded, mirror: mirror);
        using var _ = bridge;

        File.WriteAllText(opened, "class Calculator { int x; }");
        File.WriteAllText(closed, "class Square { int x; }");
        await WaitAsync(() => observed.ContainsKey(openedUri) && observed.ContainsKey(closedUri), Cancellation);

        mirror.Open(System.Text.Encoding.UTF8.GetBytes($$$"""
            {"jsonrpc":"2.0","method":"textDocument/didOpen","params":{"textDocument":
             {"uri":"{{{openedUri}}}","languageId":"csharp","version":1,"text":"class Calculator { int y; }"}
            }}
            """));

        bridge.Flush();

        var sent = channel.ToServer;

        Assert.That(sent.Select(Method), Is.EqualTo(HandOverThenNotification));
        Assert.That(sent[0].GetProperty("params").GetProperty("textDocument").GetProperty("uri").GetString(), Is.EqualTo(closedUri));
        Assert.That(Changes(sent[2]), Is.EqualTo(new[] { (openedUri, FileWatchBridge.Changed) }));
    }

    /// <summary>A flush takes the whole batch: a second one, with nothing pending, sends nothing.</summary>
    /// <remarks>
    /// Without a watcher, because a write in place reaches a Windows watcher as two events a moment
    /// apart, and the second can land between two flushes.
    /// </remarks>
    [Test]
    public void ASecondFlushWithNothingPendingSendsNothing()
    {
        using var workspace = TempWorkspace.Create("watch-flush-twice");

        workspace.File_("Hello.Core/Hello.Core.csproj", "<Project />");

        var channel = new StubAdapterChannel { WorkspaceRoot = workspace.Root };

        using var bridge = new FileWatchBridge(
            () => workspace.Root,
            new DocumentMirror(NullLogger.Instance),
            channel,
            new Testing.TestTimeProvider(),
            NullLogger.Instance);

        bridge.Resynchronise();
        bridge.Flush();
        bridge.Flush();

        Assert.That(channel.ToServer, Has.Count.EqualTo(1));
    }

    /// <summary>
    /// A workspace that has not loaded reads the disk itself, and a document opened ahead of its
    /// project would be a misc file (C28): the notification goes, the hand-over does not.
    /// </summary>
    [Test]
    public async Task NothingIsHandedOverBeforeTheWorkspaceHasLoaded()
    {
        using var workspace = TempWorkspace.Create("watch-handover-loading");

        workspace.File_("Hello.Core/Hello.Core.csproj", "<Project />");
        var path = workspace.File_("Hello.Core/Calculator.cs", "class Calculator { }");

        var (bridge, channel, observed) = WatchOnHandMovedClock(workspace, ReadinessState.RoslynInitialized);
        using var _ = bridge;

        File.WriteAllText(path, "class Calculator { int x; }");
        await WaitAsync(() => observed.ContainsKey(new Uri(path).AbsoluteUri), Cancellation);

        bridge.Flush();

        Assert.That(channel.ToServer.Select(Method), Is.EqualTo(NotificationOnly));
    }

    /// <summary>
    /// C82: a type moved into a new file is missing until the project evaluation C33's nudge starts
    /// adds that file, so handing over the file it left would make the type vanish in between. A
    /// batch that adds or removes a document hands nothing over, and Roslyn applies the rewrite behind
    /// the evaluation, as it did before D129.
    /// </summary>
    [Test]
    public async Task ABatchThatAddsADocumentHandsNothingOver()
    {
        using var workspace = TempWorkspace.Create("watch-handover-created");

        workspace.File_("Hello.Core/Hello.Core.csproj", "<Project />");
        var square = workspace.File_("Hello.Core/Square.cs", "class Square { } class Rectangle { }");
        var rectangle = Path.Combine(workspace.Root, "Hello.Core", "Rectangle.cs");

        var (bridge, channel, observed) = WatchOnHandMovedClock(workspace, ReadinessState.ProjectsLoaded);
        using var _ = bridge;

        File.WriteAllText(rectangle, "class Rectangle { }");
        File.WriteAllText(square, "class Square { }");

        await WaitAsync(
            () => observed.ContainsKey(new Uri(rectangle).AbsoluteUri) && observed.ContainsKey(new Uri(square).AbsoluteUri),
            Cancellation);

        bridge.Flush();

        Assert.That(channel.ToServer.Select(Method), Is.EqualTo(NotificationOnly));
        Assert.That(
            channel.ToServer.SelectMany(Changes),
            Has.Some.Matches<(string Uri, int Type)>(x => x.Uri.EndsWith("Hello.Core.csproj", StringComparison.Ordinal)));
    }

    /// <summary>
    /// A batch of more changed documents than <see cref="FileWatchBridge.MaxHandOver"/> is a checkout
    /// or a formatter, not an edit somebody is about to ask about: the notification alone carries it.
    /// </summary>
    [Test]
    public async Task ABatchOverTheCapHandsNothingOver()
    {
        using var workspace = TempWorkspace.Create("watch-handover-cap");

        workspace.File_("Hello.Core/Hello.Core.csproj", "<Project />");

        var paths = Enumerable.Range(0, FileWatchBridge.MaxHandOver + 1)
            .Select(index => workspace.File_($"Hello.Core/C{index}.cs", $"class C{index} {{ }}"))
            .ToArray();

        var (bridge, channel, observed) = WatchOnHandMovedClock(workspace, ReadinessState.ProjectsLoaded);
        using var _ = bridge;

        foreach (var path in paths)
        {
            File.WriteAllText(path, File.ReadAllText(path) + " // changed");
        }

        await WaitAsync(() => paths.All(path => observed.ContainsKey(new Uri(path).AbsoluteUri)), Cancellation);

        bridge.Flush();

        Assert.That(channel.ToServer.Select(Method), Is.EqualTo(NotificationOnly));
        Assert.That(channel.ToServer.SelectMany(Changes).Count(), Is.EqualTo(paths.Length));
    }

    // ------------------------------------------------------------------ a file replaced in place (C85)

    /// <summary>
    /// C85: a file deleted and created again under the same path — what <c>sed -i</c> and this
    /// product's own applier look like to a Windows watcher — is one <c>Changed</c>: no project nudge,
    /// so no project reload, and handed over like any other change (D129).
    /// </summary>
    /// <remarks>
    /// Written as a deletion and a creation, which every operating system reports as such, so the rule
    /// is proven on Linux too; the next case proves that a real move over the file is that on Windows.
    /// </remarks>
    [Test]
    public async Task AFileDeletedAndCreatedAgainIsReportedAsChangedAndHandedOver()
    {
        using var workspace = TempWorkspace.Create("watch-replaced");

        workspace.File_("Hello.Core/Hello.Core.csproj", "<Project />");
        var path = workspace.File_("Hello.Core/Calculator.cs", "class Calculator { int Compute() => 42; }");
        var uri = new Uri(path).AbsoluteUri;

        var (bridge, channel, observed) = WatchOnHandMovedClock(workspace, ReadinessState.ProjectsLoaded);
        using var _ = bridge;

        File.Delete(path);
        File.WriteAllText(path, "class Calculator { int Calculate() => 42; }");
        await WaitAsync(() => Delivered(observed, uri, FileWatchBridge.Deleted, FileWatchBridge.Created), Cancellation);

        bridge.Flush();

        AssertReplacedAndHandedOver(channel, uri, "class Calculator { int Calculate() => 42; }");
    }

    /// <summary>
    /// The write the applier makes (<c>WorkspaceEditApplier.WriteAtomically</c>), and <c>sed -i</c>'s: a
    /// temporary file moved over the target. A Windows watcher reports the target deleted and then
    /// renamed into place; a Linux one reports the move alone, and Roslyn is asked whether a project holds
    /// the target (C85, C92). Either way it is one change, handed over.
    /// </summary>
    [Test]
    public async Task AFileMovedOverItsTargetIsReportedAsChangedAndHandedOver()
    {
        using var workspace = TempWorkspace.Create("watch-moved-over");

        workspace.File_("Hello.Core/Hello.Core.csproj", "<Project />");
        var path = workspace.File_("Hello.Core/Calculator.cs", "class Calculator { int Compute() => 42; }");
        var uri = new Uri(path).AbsoluteUri;

        var (bridge, channel, observed) = WatchOnHandMovedClock(workspace, ReadinessState.ProjectsLoaded);
        using var _ = bridge;

        // Asked only where the watcher reports no deletion of the target, which is Linux.
        channel.Answer(HeldByHelloCore);

        MoveIntoPlace(path, "class Calculator { int Calculate() => 42; }");
        await WaitAsync(() => Delivered(observed, uri, FileWatchBridge.Created), Cancellation);

        bridge.Flush();

        AssertReplacedAndHandedOver(channel, uri, "class Calculator { int Calculate() => 42; }");
    }

    // ------------------------------------------------------------------ a document moved into place (C92)
    //
    // A temporary file moved onto a path that has no file is reported on every platform as the move
    // alone: no deletion, as a Linux watcher reports a move over a file. So these cases run everywhere,
    // with the stub's answer standing for what Roslyn's workspace holds.

    /// <summary>
    /// C92: a document moved into place with nothing reported deleted is a change when Roslyn says a
    /// project already holds it — no nudge, so no project reload, and handed over (D129).
    /// </summary>
    [Test]
    public async Task ADocumentMovedIntoPlaceThatAProjectHoldsIsReportedAsChanged()
    {
        using var workspace = TempWorkspace.Create("watch-moved-held");

        workspace.File_("Hello.Core/Hello.Core.csproj", "<Project />");
        var path = Path.Combine(workspace.Root, "Hello.Core", "Triangle.cs");
        var uri = new Uri(path).AbsoluteUri;

        var (bridge, channel, observed) = WatchOnHandMovedClock(workspace, ReadinessState.ProjectsLoaded);
        using var _ = bridge;

        channel.Answer(HeldByHelloCore);

        MoveIntoPlace(path, "class Triangle { }");
        await WaitAsync(() => Delivered(observed, uri, FileWatchBridge.Created), Cancellation);

        bridge.Flush();

        AssertReplacedAndHandedOver(channel, uri, "class Triangle { }");

        var asked = channel.Asked.Single();

        Assert.That(asked.Method, Is.EqualTo("textDocument/_vs_getProjectContexts"));
        Assert.That(asked.Params.GetProperty("_vs_textDocument").GetProperty("uri").GetString(), Is.EqualTo(uri));
    }

    /// <summary>
    /// A document moved into place that no project holds is new — Roslyn answers <c>null</c>, or names
    /// only its misc-files project (C28) — so it keeps its creation and the nudge that adds it (C33).
    /// </summary>
    /// <param name="answer">What Roslyn answers.</param>
    [TestCase("null")]
    [TestCase("""{"_vs_projectContexts":[{"_vs_label":"Miscellaneous Files","_vs_is_miscellaneous":true}],"_vs_defaultIndex":0}""")]
    public async Task ADocumentMovedIntoPlaceThatNoProjectHoldsStaysCreated(string answer)
    {
        using var workspace = TempWorkspace.Create("watch-moved-new");

        workspace.File_("Hello.Core/Hello.Core.csproj", "<Project />");
        var path = Path.Combine(workspace.Root, "Hello.Core", "Triangle.cs");
        var uri = new Uri(path).AbsoluteUri;

        var (bridge, channel, observed) = WatchOnHandMovedClock(workspace, ReadinessState.ProjectsLoaded);
        using var _ = bridge;

        channel.Answer(answer);

        MoveIntoPlace(path, "class Triangle { }");
        await WaitAsync(() => Delivered(observed, uri, FileWatchBridge.Created), Cancellation);

        bridge.Flush();

        AssertCreatedAndNudged(channel, uri);
    }

    /// <summary>
    /// A question still open when the batch goes out leaves the file created: what that costs is a
    /// project reload, never a new file left out of its project. The answer arriving later changes
    /// nothing.
    /// </summary>
    [Test]
    public async Task AQuestionStillOpenWhenTheBatchGoesOutLeavesTheFileCreated()
    {
        using var workspace = TempWorkspace.Create("watch-moved-open");

        workspace.File_("Hello.Core/Hello.Core.csproj", "<Project />");
        var path = Path.Combine(workspace.Root, "Hello.Core", "Triangle.cs");
        var uri = new Uri(path).AbsoluteUri;

        var (bridge, channel, observed) = WatchOnHandMovedClock(workspace, ReadinessState.ProjectsLoaded);
        using var _ = bridge;

        var answer = channel.HoldNextAnswer();

        MoveIntoPlace(path, "class Triangle { }");
        await WaitAsync(() => Delivered(observed, uri, FileWatchBridge.Created), Cancellation);

        bridge.Flush();

        AssertCreatedAndNudged(channel, uri);

        answer.SetResult(Parse(HeldByHelloCore));
        bridge.Flush();

        Assert.That(channel.ToServer, Has.Count.EqualTo(1));
    }

    /// <summary>
    /// A tool's flush (<see cref="FileWatchBridge.FlushAsync"/>) waits for an open question, posts
    /// nothing meanwhile, and the answer decides.
    /// </summary>
    [Test]
    public async Task AToolsFlushWaitsForAnOpenQuestion()
    {
        using var workspace = TempWorkspace.Create("watch-moved-wait");

        workspace.File_("Hello.Core/Hello.Core.csproj", "<Project />");
        var path = Path.Combine(workspace.Root, "Hello.Core", "Triangle.cs");
        var uri = new Uri(path).AbsoluteUri;

        var (bridge, channel, observed) = WatchOnHandMovedClock(workspace, ReadinessState.ProjectsLoaded);
        using var _ = bridge;

        var answer = channel.HoldNextAnswer();

        MoveIntoPlace(path, "class Triangle { }");
        await WaitAsync(() => Delivered(observed, uri, FileWatchBridge.Created), Cancellation);

        var flushing = bridge.FlushAsync(Cancellation);

        Assert.That(flushing.IsCompleted, Is.False);
        Assert.That(channel.ToServer, Is.Empty);

        answer.SetResult(Parse(HeldByHelloCore));
        await flushing;

        AssertReplacedAndHandedOver(channel, uri, "class Triangle { }");
    }

    /// <summary>
    /// A tool's flush waits no longer than <see cref="FileWatchBridge.MembershipBudget"/>: a Roslyn that
    /// does not answer leaves the file created, with the nudge.
    /// </summary>
    [Test]
    public async Task AToolsFlushGivesUpOnAQuestionAfterItsBudget()
    {
        using var workspace = TempWorkspace.Create("watch-moved-budget");

        workspace.File_("Hello.Core/Hello.Core.csproj", "<Project />");
        var path = Path.Combine(workspace.Root, "Hello.Core", "Triangle.cs");
        var uri = new Uri(path).AbsoluteUri;

        var time = new Testing.TestTimeProvider();
        var (bridge, channel, observed) = WatchOnHandMovedClock(workspace, ReadinessState.ProjectsLoaded, time);
        using var _ = bridge;

        channel.HoldNextAnswer();

        MoveIntoPlace(path, "class Triangle { }");
        await WaitAsync(() => Delivered(observed, uri, FileWatchBridge.Created), Cancellation);

        var flushing = bridge.FlushAsync(Cancellation);
        time.Advance(FileWatchBridge.MembershipBudget);
        await flushing;

        AssertCreatedAndNudged(channel, uri);
    }

    /// <summary>A workspace that has not loaded cannot say what its projects hold, so nothing is asked.</summary>
    [Test]
    public async Task NothingIsAskedBeforeTheWorkspaceHasLoaded()
    {
        using var workspace = TempWorkspace.Create("watch-moved-loading");

        workspace.File_("Hello.Core/Hello.Core.csproj", "<Project />");
        var path = Path.Combine(workspace.Root, "Hello.Core", "Triangle.cs");
        var uri = new Uri(path).AbsoluteUri;

        var (bridge, channel, observed) = WatchOnHandMovedClock(workspace, ReadinessState.RoslynInitialized);
        using var _ = bridge;

        MoveIntoPlace(path, "class Triangle { }");
        await WaitAsync(() => Delivered(observed, uri, FileWatchBridge.Created), Cancellation);

        bridge.Flush();

        Assert.That(channel.Asked, Is.Empty);
        Assert.That(Changes(channel.ToServer.Single()), Does.Contain((uri, FileWatchBridge.Created)));
    }

    /// <summary>
    /// What <c>textDocument/_vs_getProjectContexts</c> says (C83): a project holds the document when the
    /// answer names one that is not Roslyn's misc-files project.
    /// </summary>
    /// <param name="answer">Roslyn's <c>result</c>.</param>
    /// <param name="held">Whether a project holds the document.</param>
    [TestCase("null", false)]
    [TestCase("""{"kind":"full","items":[]}""", false)]
    [TestCase("""{"_vs_projectContexts":[],"_vs_defaultIndex":0}""", false)]
    [TestCase("""{"_vs_projectContexts":[{"_vs_label":"Miscellaneous Files","_vs_is_miscellaneous":true}]}""", false)]
    [TestCase(HeldByHelloCore, true)]
    [TestCase("""{"_vs_projectContexts":[{"_vs_is_miscellaneous":true},{"_vs_label":"Hello.Core (net10.0)"}]}""", true)]
    public void AProjectHoldsADocumentWhenRoslynNamesOneThatIsNotMiscFiles(string answer, bool held)
    {
        using var document = JsonDocument.Parse(answer);

        Assert.That(FileWatchBridge.HeldByAProject(document.RootElement), Is.EqualTo(held));
    }

    /// <summary>
    /// A file deleted, created and deleted again is gone when the batch goes out: Roslyn has to lose it,
    /// so it keeps its events and the project nudge, and nothing is handed over (C82).
    /// </summary>
    [Test]
    public async Task AFileGoneWhenTheBatchGoesOutStaysDeleted()
    {
        using var workspace = TempWorkspace.Create("watch-replaced-gone");

        workspace.File_("Hello.Core/Hello.Core.csproj", "<Project />");
        var path = workspace.File_("Hello.Core/Square.cs", "class Square { }");
        var uri = new Uri(path).AbsoluteUri;

        var (bridge, channel, observed) = WatchOnHandMovedClock(workspace, ReadinessState.ProjectsLoaded);
        using var _ = bridge;

        File.Delete(path);
        File.WriteAllText(path, "class Square { int x; }");
        File.Delete(path);
        await WaitAsync(
            () => Delivered(observed, uri, FileWatchBridge.Deleted, FileWatchBridge.Created, FileWatchBridge.Deleted),
            Cancellation);

        bridge.Flush();

        var changes = channel.ToServer.SelectMany(Changes).ToArray();

        Assert.That(channel.ToServer.Select(Method), Is.EqualTo(NotificationOnly));
        Assert.That(changes, Does.Contain((uri, FileWatchBridge.Deleted)));
        Assert.That(changes, Does.Contain((uri, FileWatchBridge.Created)));
        Assert.That(
            changes,
            Has.Some.Matches<(string Uri, int Type)>(x => x.Uri.EndsWith("Hello.Core.csproj", StringComparison.Ordinal)));
    }

    /// <summary>
    /// A file whose first event in the batch is its creation was not there before: whatever happened to
    /// it after, it is new to Roslyn and needs the project nudge to join (C33).
    /// </summary>
    [Test]
    public async Task ANewFileCreatedDeletedAndCreatedAgainStaysCreated()
    {
        using var workspace = TempWorkspace.Create("watch-new-twice");

        workspace.File_("Hello.Core/Hello.Core.csproj", "<Project />");
        var path = Path.Combine(workspace.Root, "Hello.Core", "Triangle.cs");
        var uri = new Uri(path).AbsoluteUri;

        var (bridge, channel, observed) = WatchOnHandMovedClock(workspace, ReadinessState.ProjectsLoaded);
        using var _ = bridge;

        File.WriteAllText(path, "class Triangle { }");
        File.Delete(path);
        File.WriteAllText(path, "class Triangle { int x; }");
        await WaitAsync(
            () => Delivered(observed, uri, FileWatchBridge.Created, FileWatchBridge.Deleted, FileWatchBridge.Created),
            Cancellation);

        bridge.Flush();

        var changes = channel.ToServer.SelectMany(Changes).ToArray();

        Assert.That(channel.ToServer.Select(Method), Is.EqualTo(NotificationOnly));
        Assert.That(changes, Does.Contain((uri, FileWatchBridge.Created)));
        Assert.That(
            changes,
            Has.Some.Matches<(string Uri, int Type)>(x => x.Uri.EndsWith("Hello.Core.csproj", StringComparison.Ordinal)
                 && x.Type == FileWatchBridge.Changed));
    }

    /// <summary>
    /// What a batch holding one replaced file sends: its hand-over with the text now on disk, and nothing
    /// else — no creation, no project nudge, and no entry for the handed-over file (C93).
    /// </summary>
    private static void AssertReplacedAndHandedOver(StubAdapterChannel channel, string uri, string text)
    {
        var sent = channel.ToServer;

        Assert.That(sent.Select(Method), Is.EqualTo(HandOverOnly));

        var opened = sent[0].GetProperty("params").GetProperty("textDocument");

        Assert.That(opened.GetProperty("uri").GetString(), Is.EqualTo(uri));
        Assert.That(opened.GetProperty("text").GetString(), Is.EqualTo(text));
    }

    /// <summary>
    /// What a batch holding one new document sends: its creation and the C33 nudge for its project, and
    /// no hand-over (C82).
    /// </summary>
    private static void AssertCreatedAndNudged(StubAdapterChannel channel, string uri)
    {
        Assert.That(channel.ToServer.Select(Method), Is.EqualTo(NotificationOnly));

        var changes = Changes(channel.ToServer[0]);

        Assert.That(changes, Does.Contain((uri, FileWatchBridge.Created)));
        Assert.That(
            changes,
            Has.Some.Matches<(string Uri, int Type)>(x => x.Uri.EndsWith("Hello.Core.csproj", StringComparison.Ordinal)
                 && x.Type == FileWatchBridge.Changed));
    }

    /// <summary>
    /// Writes a file the way <c>WorkspaceEditApplier.WriteAtomically</c> and <c>sed -i</c> do: a temporary
    /// file beside it, moved onto its name.
    /// </summary>
    private static void MoveIntoPlace(string path, string text)
    {
        var temporary = path + ".claude-roslyn-lsp-0123abcd.tmp";

        File.WriteAllText(temporary, text);
        File.Move(temporary, path, overwrite: true);
    }

    /// <summary>A JSON value, as the channel hands an answer over.</summary>
    private static JsonElement Parse(string json)
    {
        using var document = JsonDocument.Parse(json);

        return document.RootElement.Clone();
    }

    /// <summary>Whether the watcher delivered these change types for a file, in this order, others between.</summary>
    private static bool Delivered(
        System.Collections.Concurrent.ConcurrentDictionary<string, System.Collections.Concurrent.ConcurrentQueue<int>> observed,
        string uri,
        params ReadOnlySpan<int> sequence)
    {
        if (!observed.TryGetValue(uri, out var types))
        {
            return false;
        }

        var next = 0;

        foreach (var type in types)
        {
            if (next < sequence.Length && type == sequence[next])
            {
                next++;
            }
        }

        return next == sequence.Length;
    }

    /// <summary>
    /// Stands a bridge up over <c>Hello.Core</c> with a real watcher and a hand-moved clock, and records
    /// the change types the watcher delivers for each URI, in order.
    /// </summary>
    /// <param name="workspace">The workspace, with a <c>Hello.Core</c> directory.</param>
    /// <param name="readiness">What the channel says of the workspace.</param>
    /// <param name="time">The clock, for a test that moves it past a budget; a fresh one otherwise.</param>
    /// <param name="mirror">The open documents, for a test that opens one; an empty mirror otherwise.</param>
    private static (FileWatchBridge Bridge, StubAdapterChannel Channel, System.Collections.Concurrent.ConcurrentDictionary<string, System.Collections.Concurrent.ConcurrentQueue<int>> Observed)
        WatchOnHandMovedClock(
            TempWorkspace workspace,
            ReadinessState readiness,
            Testing.TestTimeProvider? time = null,
            DocumentMirror? mirror = null)
    {
        var channel = new StubAdapterChannel { WorkspaceRoot = workspace.Root, Readiness = readiness };
        time ??= new Testing.TestTimeProvider();
        mirror ??= new DocumentMirror(NullLogger.Instance);
        var observed = new System.Collections.Concurrent.ConcurrentDictionary<string, System.Collections.Concurrent.ConcurrentQueue<int>>(StringComparer.Ordinal);

        var bridge = new FileWatchBridge(
            () => workspace.Root,
            mirror,
            channel,
            time,
            NullLogger.Instance);

        bridge.ChangeObserved += (uri, type) => observed.GetOrAdd(uri, _ => new()).Enqueue(type);

        bridge.Schedule([new CollapsedWatcher(
            new Uri(Path.Combine(workspace.Root, "Hello.Core") + Path.DirectorySeparatorChar).AbsoluteUri,
            ["**/*{.cs,.razor,.cshtml}", "Hello.Core.csproj"])]);

        time.Advance(FileWatchBridge.RebuildDelay);

        Assert.That(bridge.WatcherCount, Is.EqualTo(1));

        return (bridge, channel, observed);
    }

    /// <summary>
    /// A channel to a Roslyn that has not loaded, for the cases on the system clock: a late event can
    /// make a second batch, and before the load no batch carries a hand-over, so every message is a
    /// <c>workspace/didChangeWatchedFiles</c>. The hand-over (D129) is proven on the hand-moved clock.
    /// </summary>
    private static StubAdapterChannel NotLoadedChannel(TempWorkspace workspace) =>
        new() { WorkspaceRoot = workspace.Root, Readiness = ReadinessState.RoslynInitialized };

    /// <summary>A sent message's method.</summary>
    private static string Method(JsonElement message) => message.GetProperty("method").GetString()!;

    /// <summary>Reads a <c>workspace/didChangeWatchedFiles</c> back into something assertable.</summary>
    private static (string Uri, int Type)[] Changes(JsonElement notification)
    {
        Assert.That(notification.GetProperty("method").GetString(), Is.EqualTo("workspace/didChangeWatchedFiles"));

        return notification.GetProperty("params").GetProperty("changes").EnumerateArray()
            .Select(x => (x.GetProperty("uri").GetString()!, x.GetProperty("type").GetInt32()))
            .ToArray();
    }

    /// <summary>Polls a condition on a short budget, for the cases driven by a real watcher.</summary>
    private static async Task WaitAsync(Func<bool> condition, CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);

        while (DateTime.UtcNow < deadline)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(25, cancellationToken).ConfigureAwait(false);
        }

        Assert.Fail("The filesystem watcher did not deliver within 15 s.");
    }
}
