using System.Text;
using System.Text.Json;

using ClaudeRoslynLsp.Adapter;
using ClaudeRoslynLsp.Testing;

using Microsoft.Extensions.Logging.Abstractions;

using NUnit.Framework;

namespace ClaudeRoslynLsp.Tests.Adapter;

/// <summary>
/// D120 through a whole session: what the client is answered, what Roslyn is asked, and what it is
/// never told.
/// </summary>
/// <remarks>
/// The backend is the scripted one with three answers added: an implementation that is half a real
/// file and half a generated document — the shape observed on 2026-11-28 for a partial class one of
/// whose halves a source generator wrote — a definition whose only answer is generated, and
/// <c>workspace/textDocumentContent</c> serving the generated text (C69).
/// </remarks>
public class GeneratedDocumentSessionTests
{
    private const string PatternsUri = "file:///w/Fixture/Hello.App/Patterns.cs";

    private TempWorkspace _home = null!;

    private static CancellationToken Cancellation => TestContext.CurrentContext.CancellationToken;

    private string Root => _home.Path_("generated");

    [SetUp]
    public void CreateHome() => _home = TempWorkspace.Create("generated-session");

    [TearDown]
    public void DeleteHome()
    {
        if (Directory.Exists(_home.Root))
        {
            foreach (var file in Directory.EnumerateFiles(_home.Root, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }
        }

        _home.Dispose();
    }

    /// <summary>
    /// The bug as it was observed: the client got a <c>roslyn-source-generated:</c> URI it could not
    /// open. Now it gets a <c>file:</c> URI whose file holds the text the range points into.
    /// </summary>
    [Test]
    public async Task AGeneratedLocationReachesTheClientAsAFileItCanRead()
    {
        var (harness, backend) = await StartAsync(GeneratingScript(serveText: true));
        await using var _ = harness;

        await harness.SendAsync(Request(10, "textDocument/implementation", Position(PatternsUri)), Cancellation);

        var result = (await harness.AwaitResponseAsync(10, Cancellation)).GetProperty("result");

        Assert.That(result.GetArrayLength(), Is.EqualTo(2));
        Assert.That(result[0].GetProperty("uri").GetString(), Is.EqualTo(PatternsUri));

        var generated = new Uri(result[1].GetProperty("uri").GetString()!);

        Assert.That(generated.IsFile, Is.True, $"the client was handed {generated}");
        Assert.That(generated.LocalPath, Does.StartWith(Root).Using(StringComparison.OrdinalIgnoreCase));
        Assert.That(File.ReadAllText(generated.LocalPath), Is.EqualTo(GeneratedDocumentsTests.GeneratedText));
        Assert.That(result[1].GetProperty("range").GetRawText(), Is.EqualTo(GeneratedRange));

        Assert.That(
            backend.ReceivedMethods,
            Has.Exactly(1).EqualTo("workspace/textDocumentContent"));
    }

    /// <summary>
    /// The way back: a hover on the file the client was given reaches Roslyn as the generated document,
    /// so the answer is about generated code in its project rather than a misc file (C28).
    /// </summary>
    [Test]
    public async Task ARequestOnThatFileReachesRoslynAsTheGeneratedDocument()
    {
        var (harness, backend) = await StartAsync(GeneratingScript(serveText: true));
        await using var _ = harness;

        var fileUri = await MaterializeAsync(harness);

        await harness.SendAsync(Request(20, "textDocument/hover", Position(fileUri)), Cancellation);
        await harness.AwaitResponseAsync(20, Cancellation);

        var hover = backend.ReceivedMessages.Single(x => x.Contains("\"textDocument/hover\"", StringComparison.Ordinal));
        var uri = JsonDocument.Parse(hover).RootElement.GetProperty("params").GetProperty("textDocument").GetProperty("uri").GetString();

        Assert.That(uri, Is.EqualTo(GeneratedDocumentsTests.GeneratedUri));
    }

    /// <summary>
    /// Roslyn owns that text. A <c>didOpen</c> for the file would add a misc-files document beside the
    /// generated one, and a <c>didChange</c> would ask Roslyn to believe an edit to a read-only copy.
    /// </summary>
    [Test]
    public async Task DocumentNotificationsForThatFileNeverReachRoslyn()
    {
        var (harness, backend) = await StartAsync(GeneratingScript(serveText: true));
        await using var _ = harness;

        var fileUri = await MaterializeAsync(harness);

        await harness.SendAsync(DidOpen(fileUri), Cancellation);
        await harness.SendAsync(DidChange(fileUri), Cancellation);
        await harness.SendAsync(Notification("textDocument/didSave", $$"""{"textDocument":{"uri":"{{fileUri}}"} }"""), Cancellation);
        await harness.SendAsync(Notification("textDocument/didClose", $$"""{"textDocument":{"uri":"{{fileUri}}"} }"""), Cancellation);

        // A request after them, on a document that is not generated, so "has the session handled the
        // notifications yet" has an answer: the session reads its client in order.
        await harness.SendAsync(DidOpen(PatternsUri), Cancellation);
        await SessionHarness.WaitAsync(
            () => backend.ReceivedMessages.Any(x => x.Contains("didOpen", StringComparison.Ordinal)
                                                    && x.Contains(PatternsUri, StringComparison.Ordinal)),
            Cancellation);

        Assert.That(backend.ReceivedMessages, Has.None.Matches<string>(x => x!.Contains(fileUri, StringComparison.Ordinal)));

        Assert.That(harness.Session.Documents.Count, Is.EqualTo(1));
    }

    /// <summary>
    /// A server that cannot serve the text costs only what it has to: the location is dropped where
    /// the answer has others, and kept as it was where it is the whole answer.
    /// </summary>
    [Test]
    public async Task WithoutTheTextTheOnlyLocationIsKeptAndTheOthersAreDropped()
    {
        var (harness, _) = await StartAsync(GeneratingScript(serveText: false));
        await using var __ = harness;

        await harness.SendAsync(Request(30, "textDocument/implementation", Position(PatternsUri)), Cancellation);
        await harness.SendAsync(Request(31, "textDocument/definition", Position(PatternsUri)), Cancellation);

        var implementation = (await harness.AwaitResponseAsync(30, Cancellation)).GetProperty("result");
        var definition = (await harness.AwaitResponseAsync(31, Cancellation)).GetProperty("result");

        Assert.That(implementation.GetArrayLength(), Is.EqualTo(1));
        Assert.That(implementation[0].GetProperty("uri").GetString(), Is.EqualTo(PatternsUri));

        Assert.That(definition.GetArrayLength(), Is.EqualTo(1));
        Assert.That(definition[0].GetProperty("uri").GetString(), Is.EqualTo(GeneratedDocumentsTests.GeneratedUri));
        Assert.That(Directory.Exists(Root), Is.False);
    }

    /// <summary>
    /// Every other answer still crosses as Roslyn's bytes (D47), and costs Roslyn no extra question.
    /// </summary>
    [Test]
    public async Task AnAnswerWithNothingGeneratedKeepsRoslynsBytes()
    {
        // Spelled so that a reserialisation would show: Roslyn's own escaped angle brackets, and a literal "é" that a
        // writer with the default encoder would turn into an escape.
        const string Plain = """[{"uri":"file:///w/Fixture/Hello.App/Patterns.cs","range":{"start":{"line":14,"character":28},"end":{"line":14,"character":28}}},{"uri":"file:///w/Fixture/Hello.App/Program.cs","range":{"start":{"line":3,"character":4},"end":{"line":3,"character":4}},"containerName":"in \u003CProgram\u003E, Café"}]""";

        var script = FakeRoslynScript.Roslyn512Startup(projectLoadDelay: TimeSpan.Zero);
        script.Responders["textDocument/implementation"] = (_, _) => Encoding.UTF8.GetBytes(Plain);

        var (harness, backend) = await StartAsync(script);
        await using var _ = harness;

        await harness.SendAsync(Request(40, "textDocument/implementation", Position(PatternsUri)), Cancellation);

        var result = (await harness.AwaitResponseAsync(40, Cancellation)).GetProperty("result");

        Assert.That(result.GetRawText(), Is.EqualTo(Plain));
        Assert.That(backend.ReceivedMethods, Has.None.EqualTo("workspace/textDocumentContent"));
    }

    /// <summary>
    /// Call hierarchy goes through both rewrites: one item per framework (C24) becomes one item, and
    /// that item names a readable file while its <c>data</c> still names what Roslyn needs back.
    /// </summary>
    [Test]
    public async Task ACallHierarchyItemIsDeduplicatedAndMaterialised()
    {
        var (harness, _) = await StartAsync(GeneratingScript(serveText: true));
        await using var __ = harness;

        await harness.SendAsync(Request(50, "textDocument/prepareCallHierarchy", Position(PatternsUri)), Cancellation);

        var result = (await harness.AwaitResponseAsync(50, Cancellation)).GetProperty("result");

        Assert.That(result.GetArrayLength(), Is.EqualTo(1));
        Assert.That(new Uri(result[0].GetProperty("uri").GetString()!).IsFile, Is.True);
        Assert.That(
            result[0].GetProperty("data").GetProperty("TextDocument").GetProperty("uri").GetString(),
            Is.EqualTo(GeneratedDocumentsTests.GeneratedUri));
    }

    /// <summary>
    /// Never fail the response: a materialiser that breaks in a way nobody planned for — here a writer
    /// with a bug in it — still lets Roslyn's own answer through under the client's id, instead of
    /// leaving the request unanswered for ever, which a client reports as a hang rather than an error.
    /// </summary>
    [Test]
    public async Task AMaterialiserThatThrowsStillDeliversRoslynsAnswer()
    {
        var broken = new GeneratedDocuments(
            Root,
            TimeProvider.System,
            NullLogger.Instance,
            write: static (_, _) => throw new InvalidOperationException("a writer with a bug in it"));

        var (harness, backend) = await StartAsync(GeneratingScript(serveText: true), broken);
        await using var __ = harness;

        await harness.SendAsync(Request(70, "textDocument/implementation", Position(PatternsUri)), Cancellation);

        var response = await harness.AwaitResponseAsync(70, Cancellation);
        var result = response.GetProperty("result");

        Assert.That(response.TryGetProperty("error", out _), Is.False);
        Assert.That(result.GetArrayLength(), Is.EqualTo(2));
        Assert.That(result[0].GetProperty("uri").GetString(), Is.EqualTo(PatternsUri));
        Assert.That(result[1].GetProperty("uri").GetString(), Is.EqualTo(GeneratedDocumentsTests.GeneratedUri));

        // It got as far as the write, so what was caught is the bug and not an earlier refusal.
        Assert.That(backend.ReceivedMethods, Has.Exactly(1).EqualTo("workspace/textDocumentContent"));
    }

    /// <summary>A session with nowhere to write passes the answer on exactly as before D120.</summary>
    [Test]
    public async Task ASessionWithNowhereToWriteForwardsTheAnswerAsItWas()
    {
        var factory = new InProcessFakeRoslynFactory(NullLogger.Instance, GeneratingScript(serveText: true));
        await using var harness = new SessionHarness(factory, solution: "/w/Fixture/Fixture.slnx");

        await harness.HandshakeAsync(Cancellation);
        await SessionHarness.WaitAsync(() => harness.Session.Gate.State == ReadinessState.ProjectsLoaded, Cancellation);

        await harness.SendAsync(Request(60, "textDocument/definition", Position(PatternsUri)), Cancellation);

        var result = (await harness.AwaitResponseAsync(60, Cancellation)).GetProperty("result");

        Assert.That(result[0].GetProperty("uri").GetString(), Is.EqualTo(GeneratedDocumentsTests.GeneratedUri));
        Assert.That(factory.Server!.ReceivedMethods, Has.None.EqualTo("workspace/textDocumentContent"));
    }

    // -----------------------------------------------------------------------------------------

    private const string GeneratedRange = """{"start":{"line":19,"character":75},"end":{"line":19,"character":81}}""";

    private async Task<(SessionHarness Harness, FakeRoslynServer Backend)> StartAsync(
        FakeRoslynScript script,
        GeneratedDocuments? documents = null)
    {
        var factory = new InProcessFakeRoslynFactory(NullLogger.Instance, script);
        var harness = new SessionHarness(
            factory,
            solution: "/w/Fixture/Fixture.slnx",
            generatedDocuments: documents ?? new GeneratedDocuments(Root, TimeProvider.System, NullLogger.Instance));

        await harness.HandshakeAsync(Cancellation);
        await SessionHarness.WaitAsync(() => harness.Session.Gate.State == ReadinessState.ProjectsLoaded, Cancellation);

        return (harness, factory.Server!);
    }

    private static async Task<string> MaterializeAsync(SessionHarness harness)
    {
        await harness.SendAsync(Request(1000, "textDocument/definition", Position(PatternsUri)), Cancellation);

        var result = (await harness.AwaitResponseAsync(1000, Cancellation)).GetProperty("result");
        var uri = result[0].GetProperty("uri").GetString()!;

        Assert.That(uri, Does.StartWith("file:").Using(StringComparison.Ordinal));
        return uri;
    }

    /// <summary>The standard script plus the answers that name a generated document.</summary>
    /// <param name="serveText">Whether <c>workspace/textDocumentContent</c> is answered with text.</param>
    private static FakeRoslynScript GeneratingScript(bool serveText)
    {
        var script = FakeRoslynScript.Roslyn512Startup(projectLoadDelay: TimeSpan.Zero);
        var generated = $$"""{"uri":"{{GeneratedDocumentsTests.WireUri}}","range":{{GeneratedRange}}}""";
        var item = $$$"""
            {"name":"Patterns.Digits()","kind":6,"detail":"Hello.App.Patterns","uri":"{{{GeneratedDocumentsTests.WireUri}}}",
             "range":{"start":{"line":18,"character":8},"end":{"line":19,"character":154}},"selectionRange":{{{GeneratedRange}}},
             "data":{"SymbolKeyData":"opaque","ProjectGuid":"#GUID#","TextDocument":{"uri":"{{{GeneratedDocumentsTests.WireUri}}}"} } }
            """;

        var responders = new Dictionary<string, FakeRoslynResponder>(script.Responders, StringComparer.Ordinal)
        {
            ["textDocument/implementation"] = (_, _) => Encoding.UTF8.GetBytes(
                $$"""[{"uri":"{{PatternsUri}}","range":{"start":{"line":14,"character":28},"end":{"line":14,"character":28} } },{{generated}}]"""),

            ["textDocument/definition"] = (_, _) => Encoding.UTF8.GetBytes("[" + generated + "]"),

            // Two per-framework copies, differing only in the opaque project id (C24).
            ["textDocument/prepareCallHierarchy"] = (_, _) => Encoding.UTF8.GetBytes(
                "[" + item.Replace("#GUID#", "aaaa", StringComparison.Ordinal) + ","
                + item.Replace("#GUID#", "bbbb", StringComparison.Ordinal) + "]"),
        };

        if (serveText)
        {
            responders["workspace/textDocumentContent"] = (_, _) => Encoding.UTF8.GetBytes(
                "{\"text\":\"" + JsonEncodedText.Encode(GeneratedDocumentsTests.GeneratedText) + "\"}");
        }

        return new FakeRoslynScript
        {
            InitializeResult = script.InitializeResult,
            Steps = script.Steps,
            ProjectLoadDelay = script.ProjectLoadDelay,
            Responders = responders,
        };
    }

    private static string Position(string uri) =>
        $$"""{"textDocument":{"uri":"{{uri}}"},"position":{"line":19,"character":77} }""";

    private static string Request(int id, string method, string parameters) =>
        $$"""{"jsonrpc":"2.0","id":{{id}},"method":"{{method}}","params":{{parameters}}}""";

    private static string Notification(string method, string parameters) =>
        $$"""{"jsonrpc":"2.0","method":"{{method}}","params":{{parameters}}}""";

    private static string DidOpen(string uri) => Notification(
        "textDocument/didOpen",
        $$"""{"textDocument":{"uri":"{{uri}}","languageId":"csharp","version":1,"text":"partial class Patterns { }"} }""");

    private static string DidChange(string uri) => Notification(
        "textDocument/didChange",
        $$"""{"textDocument":{"uri":"{{uri}}","version":2},"contentChanges":[{"text":"partial class Patterns { int x; }"}]}""");
}
