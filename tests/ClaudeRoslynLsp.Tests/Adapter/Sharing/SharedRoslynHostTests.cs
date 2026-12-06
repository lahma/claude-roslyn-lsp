using System.Text;
using System.Text.Json;

using ClaudeRoslynLsp.Adapter;
using ClaudeRoslynLsp.Adapter.Sharing;
using ClaudeRoslynLsp.Configuration;
using ClaudeRoslynLsp.Protocol;
using ClaudeRoslynLsp.Testing;
using ClaudeRoslynLsp.Tests.Testing;

using Microsoft.Extensions.Logging.Abstractions;

using NUnit.Framework;

namespace ClaudeRoslynLsp.Tests.Adapter.Sharing;

/// <summary>
/// The multiplexing rules (D88), driven against a real <see cref="AdapterSession"/> hosting the
/// scripted Roslyn, with the attached clients on in-memory pipe pairs.
/// </summary>
/// <remarks>
/// <para>
/// A real session rather than a stub owner, because every rule under test is about something the
/// owner already does — the readiness gate holding a request (D46), the id map keeping two peers'
/// numbering apart (D47), the document mirror deciding what a relaunch replays (D57) — and a stub
/// would let each of those rules pass while being wired to nothing.
/// </para>
/// <para>
/// The transport is a pipe <em>pair</em> rather than a named pipe: what these tests are about is the
/// protocol between a host and an attached client, and a named pipe would add a platform's
/// permissions and naming rules to every one of them.
/// <c>SharingRoslynFactoryTests</c> is where the real pipe is exercised.
/// </para>
/// </remarks>
public class SharedRoslynHostTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    private static CancellationToken Cancellation => TestContext.CurrentContext.CancellationToken;

    /// <summary>
    /// Rule 1: the host answers the handshake itself. Roslyn has one client, and a second
    /// <c>initialize</c> on its connection is a protocol error.
    /// </summary>
    [Test]
    public async Task AnAttachedClientsInitializeIsAnsweredByTheHostAndNeverReachesRoslyn()
    {
        await using var harness = await HostHarness.StartAsync();
        await using var client = harness.Attach();

        var answered = await client.RequestAsync(1, "initialize", "{}");
        var result = answered.GetProperty("result");

        Assert.That(
            result.GetProperty("serverInfo").GetProperty("name").GetString(),
            Is.EqualTo($"{ServerVersion.Name} shared engine (host process {Environment.ProcessId})"));

        // Everything else is Roslyn's own document, verbatim: the capabilities it advertised and the
        // process that actually holds the workspace (C45).
        Assert.That(result.GetProperty("_roslyn_processId").GetInt32(), Is.EqualTo(4242));
        Assert.That(result.GetProperty("capabilities").GetProperty("definitionProvider").GetBoolean(), Is.True);

        // One initialize reached the backend, and it was the host's.
        Assert.That(harness.Backend.ReceivedMethods, Has.Exactly(1).Matches<string>(method => method == "initialize"));
    }

    /// <summary>Rules 2 and 3: held by the host's gate, then answered under the client's own id.</summary>
    [Test]
    public async Task ARequestIsHeldUntilTheWorkspaceLoadsAndThenAnsweredUnderTheClientsId()
    {
        await using var harness = await HostHarness.StartAsync();
        await using var client = harness.Attach();

        await client.HandshakeAsync(7);
        await client.SendAsync(Request(8, "textDocument/definition", Position()));

        await WaitUntilAsync(() => harness.Session.Gate.HeldCount >= 1);
        Assert.That(client.TryFind(8), Is.Null);

        harness.Backend.CompleteProjectInitialization();

        var answered = await client.AwaitResponseAsync(8);

        // Non-empty is the proof the gate held it: the scripted backend answers navigation with an
        // empty successful result until it reports the workspace loaded, exactly as the real one does
        // (C27).
        Assert.That(answered.GetProperty("result").EnumerateArray(), Is.Not.Empty);
    }

    /// <summary>
    /// Rule 2 again, with two clients that both count from one: the failure this prevents is a wrong
    /// answer rather than an error.
    /// </summary>
    [Test]
    public async Task TwoAttachedClientsUsingTheSameIdsGetTheirOwnAnswers()
    {
        await using var harness = await HostHarness.StartAsync();
        await using var first = harness.Attach();
        await using var second = harness.Attach();

        await first.HandshakeAsync(1);
        await second.HandshakeAsync(1);

        harness.Backend.CompleteProjectInitialization();
        await WaitUntilAsync(() => harness.Session.Gate.IsOpen);

        await first.SendAsync(Request(2, "textDocument/definition", Position()));
        await second.SendAsync(Request(2, "textDocument/references", Position()));

        var one = await first.AwaitResponseAsync(2);
        var two = await second.AwaitResponseAsync(2);

        Assert.That(one.GetProperty("result").EnumerateArray(), Has.Exactly(1).Items);
        Assert.That(two.GetProperty("result").GetArrayLength(), Is.EqualTo(3));
    }

    /// <summary>
    /// A <c>"params": null</c> from an attached client never reaches Roslyn, which dies on one (C86): a
    /// request is rebuilt from its params anyway, and a notification, forwarded as it arrived, has the
    /// member cut out first. The scripted backend dies on one too, so an answer is the proof.
    /// </summary>
    [Test]
    public async Task AnAttachedClientsNullParamsNeverReachRoslyn()
    {
        await using var harness = await HostHarness.StartAsync();
        await using var client = harness.Attach();

        await client.HandshakeAsync(1);

        harness.Backend.CompleteProjectInitialization();
        await WaitUntilAsync(() => harness.Session.Gate.IsOpen);

        await client.SendAsync("""{"jsonrpc":"2.0","method":"custom/notice","params":null}""");
        await client.SendAsync("""{"jsonrpc":"2.0","id":2,"method":"workspace/_roslyn_restorableProjects","params":null}""");

        var answered = await client.AwaitResponseAsync(2);

        Assert.That(answered.TryGetProperty("error", out _), Is.False);
        Assert.That(
            harness.Backend.ReceivedMessages.Single(x => x.Contains("custom/notice", StringComparison.Ordinal)),
            Is.EqualTo("""{"jsonrpc":"2.0","method":"custom/notice"}"""));
        Assert.That(
            harness.Backend.ReceivedMessages
                .Single(x => x.Contains("_roslyn_restorableProjects", StringComparison.Ordinal))
                .Contains("params", StringComparison.Ordinal),
            Is.False);
    }

    /// <summary>
    /// A string, number or boolean <c>params</c> from an attached client is refused at the host as it
    /// is where a direct client's bytes enter (C86): a request answered <c>-32600</c>, a notification
    /// dropped, and the backend — which dies on one — reached by neither.
    /// </summary>
    [Test]
    public async Task AnAttachedClientsUnstructuredParamsAreRefusedAtTheHost()
    {
        await using var harness = await HostHarness.StartAsync();
        await using var client = harness.Attach();

        await client.HandshakeAsync(1);

        harness.Backend.CompleteProjectInitialization();
        await WaitUntilAsync(() => harness.Session.Gate.IsOpen);

        await client.SendAsync("""{"jsonrpc":"2.0","method":"custom/notice","params":"x"}""");
        await client.SendAsync("""{"jsonrpc":"2.0","id":2,"method":"workspace/_roslyn_restorableProjects","params":5}""");

        var refused = await client.AwaitResponseAsync(2);

        Assert.That(refused.GetProperty("error").GetProperty("code").GetInt32(), Is.EqualTo(JsonRpcErrors.InvalidRequest));
        Assert.That(
            refused.GetProperty("error").GetProperty("message").GetString(),
            Is.EqualTo(AdapterSession.RefusedParamsMessage("workspace/_roslyn_restorableProjects")));

        var answered = await client.RequestAsync(3, "textDocument/definition", Position());

        Assert.That(answered.GetProperty("result").EnumerateArray(), Is.Not.Empty);
        Assert.That(
            harness.Backend.ReceivedMessages,
            Has.None.Matches<string>(x => x!.Contains("_roslyn_restorableProjects", StringComparison.Ordinal)
                                          || x.Contains("custom/notice", StringComparison.Ordinal)));
        Assert.That(harness.Factory.ConnectCount, Is.EqualTo(1));
    }

    /// <summary>
    /// The host asks again once when its backend died holding an attached client's request, and only
    /// once (D74, shared): a request that kills the relaunch too is answered with an error, and the next
    /// one is answered by the third backend.
    /// </summary>
    /// <remarks>
    /// The attached client's own session would re-hold the request only if the <em>pipe</em> ended,
    /// which a relaunch behind the host does not do; so this, with AdapterSession's own bound when the
    /// host process itself goes, is every way an attached request can be sent again.
    /// </remarks>
    [Test]
    public async Task AnAttachedRequestThatKillsTwoBackendsIsAskedAgainOnceAndThenRefused()
    {
        HostHarness harness = null!;
        harness = await HostHarness.StartAsync(
            RestartableFakeRoslynFactory.ScriptDyingOn("test/poison", () => harness.Factory.Kill()));

        try
        {
            await using var client = harness.Attach();

            await client.HandshakeAsync(1);
            harness.Backend.CompleteProjectInitialization();
            await WaitUntilAsync(() => harness.Session.Gate.IsOpen);

            await client.SendAsync(Request(5, "test/poison", "{}"));

            await WaitUntilAsync(() => harness.Factory.ConnectCount == 2);
            Assert.That(client.TryFind(5), Is.Null);

            harness.Backend.CompleteProjectInitialization();
            await WaitUntilAsync(() => harness.Factory.ConnectCount == 3);

            var refused = await client.AwaitResponseAsync(5);
            var error = refused.GetProperty("error");

            // The text a direct session gives, which in the plugin is the text Claude Code's model reads.
            Assert.That(error.GetProperty("code").GetInt32(), Is.EqualTo(JsonRpcErrors.InternalError));
            Assert.That(error.GetProperty("message").GetString(), Is.EqualTo(AdapterSession.ExitedTwiceMessage("test/poison")));

            var servers = harness.Factory.Servers;

            Assert.That(servers[0].ReceivedMethods.Count(x => x == "test/poison"), Is.EqualTo(1));
            Assert.That(servers[1].ReceivedMethods.Count(x => x == "test/poison"), Is.EqualTo(1));

            servers[2].CompleteProjectInitialization();
            await WaitUntilAsync(() => harness.Session.Gate.IsOpen);

            var answered = await client.RequestAsync(6, "textDocument/definition", Position());

            Assert.That(answered.GetProperty("result").EnumerateArray(), Is.Not.Empty);
            Assert.That(servers[2].ReceivedMethods, Has.None.EqualTo("test/poison"));
            Assert.That(harness.Session.Supervisor.RestartsInWindow, Is.EqualTo(RoslynSupervisor.MaxRestarts));
        }
        finally
        {
            await harness.DisposeAsync();
        }
    }

    /// <summary>
    /// Rule 5: a client that attached after the load is told so, or it would hold every request until
    /// its own budget ran out on a workspace that finished loading minutes ago.
    /// </summary>
    [Test]
    public async Task AClientThatAttachesAfterTheLoadIsToldTheWorkspaceIsReady()
    {
        await using var harness = await HostHarness.StartAsync();

        harness.Backend.CompleteProjectInitialization();
        await WaitUntilAsync(() => harness.Session.Gate.IsOpen);

        await using var late = harness.Attach();
        await late.HandshakeAsync(1);

        await late.AwaitFirstAsync(message =>
            message.TryGetProperty("method", out var method)
            && method.GetString() == "workspace/projectInitializationComplete");
    }

    /// <summary>Rule 5: the notifications an attached client needs, and none of the requests.</summary>
    [Test]
    public async Task LogsAndRefreshesAreFannedOutAndRegistrationsAreNot()
    {
        const string Uri = "file:///w/Fixture/Fixture.Core/Saved.cs";

        await using var harness = await HostHarness.StartAsync(SavingScript());
        await using var client = harness.Attach();

        await client.HandshakeAsync(1);
        harness.Backend.CompleteProjectInitialization();

        await client.AwaitFirstAsync(message =>
            message.TryGetProperty("method", out var method)
            && method.GetString() == "workspace/projectInitializationComplete");

        await client.SendAsync(Notification("textDocument/didSave", TextDocument(Uri)));

        // The log lines cross, because they are what a session that went quiet is diagnosed from.
        await client.AwaitFirstAsync(message =>
            message.TryGetProperty("method", out var method)
            && method.GetString() == "window/logMessage");

        var refresh = await client.AwaitFirstAsync(message =>
            message.TryGetProperty("method", out var method)
            && method.GetString() == "workspace/diagnostic/refresh");

        // Roslyn sent it as a request and the host owes it the answer. What crosses is a
        // notification, so the attached client consumes it without answering under an id its own
        // connection never issued.
        Assert.That(refresh.TryGetProperty("id", out _), Is.False);

        // The host answers the registrations, the configuration pulls and the progress-create itself
        // (rule 4). An attached client that saw them would be a second answerer for a question that
        // has one correct answer.
        Assert.That(client.Methods, Has.None.Matches<string>(method => method == "client/registerCapability"));
        Assert.That(client.Methods, Has.None.Matches<string>(method => method == "workspace/configuration"));
        Assert.That(client.Methods, Has.None.Matches<string>(method => method == "window/workDoneProgress/create"));
        Assert.That(client.Methods, Has.None.Matches<string>(method => method == "$/progress"));
    }

    /// <summary>
    /// Rule 6: Roslyn keeps one buffer per document, so a second <c>didOpen</c> is redundant and a
    /// <c>didClose</c> from one client would revert the other's live buffer to what is on disk.
    /// </summary>
    [Test]
    public async Task ADocumentTwoClientsOpenIsOpenedOnceAndClosedOnce()
    {
        const string Uri = "file:///w/Fixture/Fixture.Core/Shared.cs";

        await using var harness = await HostHarness.StartAsync();
        await using var first = harness.Attach();
        await using var second = harness.Attach();

        await first.HandshakeAsync(1);
        await second.HandshakeAsync(1);

        harness.Backend.CompleteProjectInitialization();
        await WaitUntilAsync(() => harness.Session.Gate.IsOpen);

        await first.SendAsync(DidOpen(Uri, "class Shared;"));
        await WaitUntilAsync(() => harness.OpensOf(Uri) == 1);

        await second.SendAsync(DidOpen(Uri, "class Shared;"));

        // Fenced on the second client's own connection before the first one closes. Two attached
        // clients are two independent streams and nothing orders one against the other: a close that
        // overtook the second open would be correct for the messages the host had actually seen, and
        // the test would be asserting an interleaving rather than a rule. It failed exactly that way
        // on Linux and never on Windows, which is C56's shape again.
        await second.SendAsync(Request(20, "textDocument/definition", Position()));
        await second.AwaitResponseAsync(20);

        await first.SendAsync(Notification("textDocument/didClose", TextDocument(Uri)));

        // Nothing new should reach Roslyn: the second open is redundant and the first close is not
        // the last one. Proven by a round trip that has to arrive after both of them.
        await first.SendAsync(Request(9, "textDocument/definition", Position()));
        await first.AwaitResponseAsync(9);

        Assert.That(harness.OpensOf(Uri), Is.EqualTo(1));
        Assert.That(harness.ClosesOf(Uri), Is.EqualTo(0));
        Assert.That(harness.Session.Documents.Find(Uri), Is.Not.Null);

        await second.SendAsync(Notification("textDocument/didClose", TextDocument(Uri)));
        await WaitUntilAsync(() => harness.ClosesOf(Uri) == 1);

        // And the mirror lets go with it, so a relaunch does not replay a document nobody has open.
        await WaitUntilAsync(() => harness.Session.Documents.Find(Uri) is null);
    }

    /// <summary>Rule 6: a client that goes away hands back what only it was holding.</summary>
    [Test]
    public async Task ADetachingClientsDocumentsAreGivenBack()
    {
        const string Uri = "file:///w/Fixture/Fixture.Core/Orphan.cs";

        await using var harness = await HostHarness.StartAsync();
        var client = harness.Attach();

        await client.HandshakeAsync(1);
        harness.Backend.CompleteProjectInitialization();
        await WaitUntilAsync(() => harness.Session.Gate.IsOpen);

        await client.SendAsync(DidOpen(Uri, "class Orphan;"));
        await WaitUntilAsync(() => harness.OpensOf(Uri) == 1);

        await client.DisposeAsync();

        await WaitUntilAsync(() => harness.ClosesOf(Uri) == 1);
        await WaitUntilAsync(() => harness.Host.ClientCount == 0);
    }

    /// <summary>
    /// Rule 8: an attached client's <c>shutdown</c> is about that client. The Roslyn stays up, and so
    /// does everybody else attached to it.
    /// </summary>
    [Test]
    public async Task AnAttachedShutdownDetachesOnlyThatClient()
    {
        await using var harness = await HostHarness.StartAsync();
        await using var leaving = harness.Attach();
        await using var staying = harness.Attach();

        await leaving.HandshakeAsync(1);
        await staying.HandshakeAsync(1);

        harness.Backend.CompleteProjectInitialization();
        await WaitUntilAsync(() => harness.Session.Gate.IsOpen);

        await leaving.SendAsync(Request(50, "shutdown", null));
        await leaving.AwaitResponseAsync(50);
        await leaving.SendAsync(Notification("exit", null));

        await WaitUntilAsync(() => harness.Host.ClientCount == 1);

        await staying.SendAsync(Request(51, "textDocument/definition", Position()));
        var answered = await staying.AwaitResponseAsync(51);

        Assert.That(answered.GetProperty("result").EnumerateArray(), Has.Exactly(1).Items);
        Assert.That(harness.Backend.ShutdownRequested, Is.False);
    }

    /// <summary>
    /// Rule 7: the workspace is already open, and opening it a second time starts a second load
    /// underneath the first.
    /// </summary>
    [Test]
    public async Task ASolutionOpenFromAnAttachedClientIsSwallowed()
    {
        await using var harness = await HostHarness.StartAsync();
        await using var client = harness.Attach();

        await client.HandshakeAsync(1);
        await client.SendAsync(Notification(
            "solution/open",
            """{"solution":"file:///w/Fixture/Fixture.slnx"}"""));

        harness.Backend.CompleteProjectInitialization();
        await client.AwaitFirstAsync(message =>
            message.TryGetProperty("method", out var method)
            && method.GetString() == "workspace/projectInitializationComplete");

        // Exactly one, and it was the host's.
        Assert.That(harness.Backend.ReceivedMethods, Has.Exactly(1).Matches<string>(method => method == "solution/open"));
    }

    /// <summary>
    /// D90: the attached engine's own responder is never asked anything, so an override has to be
    /// applied in the process Roslyn actually asks.
    /// </summary>
    [Test]
    public async Task SetOptionIsAppliedInTheHostsOwnConfigurationResponder()
    {
        const string Section = "csharp|background_analysis.dotnet_compiler_diagnostics_scope";

        await using var harness = await HostHarness.StartAsync(RepullingScript(Section));
        await using var client = harness.Attach();

        await client.HandshakeAsync(1);

        await client.SendAsync(Request(
            60,
            SharedRoslynHost.SetOptionMethod,
            $$"""{"section":"{{Section}}","value":"fullSolution"}"""));

        await client.AwaitResponseAsync(60);

        // The proof is on the wire on the *host's* connection: Roslyn asked for the section again and
        // was answered with the override rather than with the standing openFiles default (D48).
        Assert.That(
            harness.Backend.ReceivedMessages,
            Has.Some.Matches<string>(message => message!.Contains("fullSolution", StringComparison.Ordinal)));
    }

    /// <summary>
    /// D112: an attached MCP engine plans an edit against the file on disk, and Roslyn computed it
    /// against whatever a client holds — which only the host's mirror knows. Answered here, with the
    /// text another client opened, under a differently spelled URI for the same file, and with null
    /// for a document nobody has open.
    /// </summary>
    [Test]
    public async Task DocumentTextAnswersWhatAnotherClientHoldsAndNullForAClosedDocument()
    {
        const string Uri = "file:///w/Fixture/Fixture.Core/Held.cs";

        await using var harness = await HostHarness.StartAsync();
        await using var editor = harness.Attach();
        await using var engine = harness.Attach();

        await editor.HandshakeAsync(1);
        await engine.HandshakeAsync(1);

        await editor.SendAsync(DidOpen(Uri, "class Held; // unsaved"));
        await WaitUntilAsync(() => harness.Session.Documents.Find(Uri) is not null);

        await engine.SendAsync(Request(70, SharedRoslynHost.DocumentTextMethod, TextDocument(Uri.Replace("Held.cs", "./Held.cs", StringComparison.Ordinal))));
        await engine.SendAsync(Request(71, SharedRoslynHost.DocumentTextMethod, TextDocument("file:///w/Fixture/Fixture.Core/Closed.cs")));

        var held = await engine.AwaitResponseAsync(70);
        var closed = await engine.AwaitResponseAsync(71);

        Assert.That(held.GetProperty("result").GetString(), Is.EqualTo("class Held; // unsaved"));
        Assert.That(closed.GetProperty("result").ValueKind, Is.EqualTo(JsonValueKind.Null));
        Assert.That(
            harness.Backend.ReceivedMethods,
            Has.None.Matches<string>(method => method == SharedRoslynHost.DocumentTextMethod),
            "Roslyn has no such method; the host answers it itself");
    }

    /// <summary>
    /// D129: an attached MCP engine has no watcher of its own (D88), so before a tool asks anything it
    /// asks the host to flush the host's. The host handles that itself — Roslyn has no such method —
    /// and the request the engine sends next on the same pipe is answered as before.
    /// </summary>
    [Test]
    public async Task AFlushFromAnAttachedEngineIsTheHostsAndNeverReachesRoslyn()
    {
        await using var harness = await HostHarness.StartAsync();
        await using var engine = harness.Attach();

        await engine.HandshakeAsync(1);
        harness.Backend.CompleteProjectInitialization();

        await engine.SendAsync(Notification(SharedRoslynHost.FlushFileChangesMethod, null));
        await engine.SendAsync(Request(80, "textDocument/definition", Position()));

        var answered = await engine.AwaitResponseAsync(80);

        Assert.That(answered.GetProperty("result").EnumerateArray(), Is.Not.Empty);
        Assert.That(
            harness.Backend.ReceivedMethods,
            Has.None.Matches<string>(method => method == SharedRoslynHost.FlushFileChangesMethod),
            "Roslyn has no such method; the host flushes its own watcher");
    }

    [Test]
    public async Task ASetOptionWithoutASectionIsRefusedRatherThanApplied()
    {
        await using var harness = await HostHarness.StartAsync();
        await using var client = harness.Attach();

        await client.HandshakeAsync(1);
        await client.SendAsync(Request(61, SharedRoslynHost.SetOptionMethod, """{"value":"fullSolution"}"""));

        var answered = await client.AwaitResponseAsync(61);

        Assert.That(
            answered.GetProperty("error").GetProperty("code").GetInt32(),
            Is.EqualTo(JsonRpcErrors.InvalidParams));
    }

    /// <summary>
    /// D91: the host going away is the state an attached client's supervisor already knows what to do
    /// with, so it has to look like a backend that went away rather than like nothing at all.
    /// </summary>
    [Test]
    public async Task StoppingTheHostClosesEveryAttachedConnection()
    {
        await using var harness = await HostHarness.StartAsync();
        await using var client = harness.Attach();

        await client.HandshakeAsync(1);

        await harness.Host.DisposeAsync();

        await client.WaitForEndOfStreamAsync();
    }

    /// <summary>Rule 4, from the other direction: a client cannot answer a question it was not asked.</summary>
    [Test]
    public async Task AResponseFromAnAttachedClientIsDroppedRatherThanForwarded()
    {
        await using var harness = await HostHarness.StartAsync();
        await using var client = harness.Attach();

        await client.HandshakeAsync(1);
        await client.SendAsync("""{"jsonrpc":"2.0","id":1,"result":{"applied":true}}""");

        harness.Backend.CompleteProjectInitialization();
        await WaitUntilAsync(() => harness.Session.Gate.IsOpen);

        await client.SendAsync(Request(70, "textDocument/definition", Position()));
        await client.AwaitResponseAsync(70);

        // The backend saw the round trip that followed and nothing that looked like an answer to a
        // question it never asked.
        Assert.That(
            harness.Backend.ReceivedMessages,
            Has.None.Matches<string>(message => message!.Contains("\"applied\":true", StringComparison.Ordinal)));
    }

    /// <summary>
    /// D126: a result streamed under the partial result token one client's forwarded request carried goes
    /// to that client, ahead of its response, and to nobody else — not the other attached client, and
    /// not as a broadcast. The token crosses unchanged, as the request did.
    /// </summary>
    [Test]
    public async Task AStreamedResultGoesOnlyToTheClientWhoseRequestCarriedItsToken()
    {
        var calculator = Path.GetFullPath("/w/Fixture/Fixture.Core/Calculator.cs");
        var project = Path.GetFullPath("/w/Fixture/Fixture.Core/Fixture.Core.csproj");

        var pass = new ScriptedWorkspacePass
        {
            Plan = _ =>
            (
                [
                    ScriptedWorkspacePass.Report(calculator, ScriptedWorkspacePass.Diagnostic("CS0168", 3, "unused")),
                    ScriptedWorkspacePass.Report(project),
                ],
                true
            ),
        };

        var script = FakeRoslynScript.Roslyn512Startup(projectLoadDelay: null);
        script.Responders["workspace/diagnostic"] = pass.Respond;

        await using var harness = await HostHarness.StartAsync(script);
        await using var asking = harness.Attach();
        await using var other = harness.Attach();

        await asking.HandshakeAsync(1);
        await other.HandshakeAsync(1);

        harness.Backend.CompleteProjectInitialization();
        await WaitUntilAsync(() => harness.Session.Gate.IsOpen);

        var answered = await asking.RequestAsync(
            2,
            "workspace/diagnostic",
            """{"previousResultIds":[],"partialResultToken":"attached-pass"}""");

        Assert.That(answered.GetProperty("result").GetProperty("items").GetArrayLength(), Is.Zero);
        Assert.That(pass.Pulls.Single().Token, Is.EqualTo("attached-pass"));

        var received = asking.Received;
        var streamed = received
            .Select(static (message, index) => (message, index))
            .Where(static entry => entry.message.TryGetProperty("method", out var method) && method.GetString() == "$/progress")
            .ToArray();

        Assert.That(streamed, Has.Length.EqualTo(2));
        Assert.That(streamed.Select(static entry => entry.message.GetProperty("params")[0].GetString()), Has.All.EqualTo("attached-pass"));

        var response = received.FindIndex(static message =>
            message.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.Number && id.GetInt32() == 2);

        Assert.That(streamed.Max(static entry => entry.index), Is.LessThan(response), "the stream arrives ahead of the answer");

        // A round trip on the other client, so anything wrongly routed to it would have arrived by now.
        await other.RequestAsync(3, "textDocument/definition", Position());
        Assert.That(other.Methods, Has.None.EqualTo("$/progress"));
    }

    /// <summary>
    /// D133: a burst of edits is announced to the attached clients at most once per
    /// <see cref="SharedRoslynHost.AnnouncementWindow"/> — the first at once, the rest once when the window
    /// closes, carrying the count as it then stands — and an attached engine's flush before a tool call sends
    /// a pending one at once rather than at the window's end.
    /// </summary>
    [Test]
    public async Task ABurstOfEditsIsAnnouncedOncePerWindow()
    {
        const string Uri = "file:///w/Fixture/Fixture.Core/Typed.cs";
        const int Keystrokes = 50;

        var time = new TestTimeProvider();

        await using var harness = await HostHarness.StartAsync(hostTime: time);
        await using var editor = harness.Attach();
        await using var engine = harness.Attach();

        await editor.HandshakeAsync(1);
        await engine.HandshakeAsync(1);

        harness.Backend.CompleteProjectInitialization();
        await WaitUntilAsync(() => harness.Session.Gate.IsOpen);

        for (var keystroke = 1; keystroke <= Keystrokes; keystroke++)
        {
            await editor.SendAsync(DidChange(Uri, keystroke));
        }

        // The editor's round trip is dispatched after every keystroke, and the engine's after that, so by the
        // engine's answer everything the burst announced has reached it.
        await editor.RequestAsync(2, "textDocument/definition", Position());
        await engine.RequestAsync(2, "textDocument/definition", Position());

        Assert.That(Announcements(engine), Is.EqualTo([1]), "the first edit is told at once, the rest held back");

        await time.WaitForTimerAsync(SharedRoslynHost.AnnouncementWindow, Cancellation);
        time.Advance(SharedRoslynHost.AnnouncementWindow);
        await WaitUntilAsync(() => Announcements(engine).Count == 2);

        Assert.That(Announcements(engine), Is.EqualTo([1, Keystrokes]), "one more when the window closes, with the count as it stands");
        Assert.That(Announcements(editor), Is.EqualTo([1, Keystrokes]), "every attached client is told");

        // Inside the next window an edit is held back again, and the engine's flush before a tool call sends it.
        await editor.SendAsync(DidChange(Uri, Keystrokes + 1));
        await editor.RequestAsync(3, "textDocument/definition", Position());
        await engine.RequestAsync(3, "textDocument/definition", Position());
        Assert.That(Announcements(engine), Has.Count.EqualTo(2));

        await engine.SendAsync(Notification(SharedRoslynHost.FlushFileChangesMethod, null));
        await engine.RequestAsync(4, "textDocument/definition", Position());

        Assert.That(Announcements(engine), Is.EqualTo([1, Keystrokes, Keystrokes + 1]));
        Assert.That(
            harness.Backend.ReceivedMethods,
            Has.None.Matches<string>(method => method == WorkspaceChange.Method),
            "Roslyn has no such method; the host tells its clients");
    }

    /// <summary>The host's counts carried by every <c>workspaceChanged</c> a client has been sent, in order.</summary>
    private static List<int> Announcements(AttachedPeer peer) =>
    [
        .. peer.Received
            .Where(static message => message.TryGetProperty("method", out var method) && method.GetString() == WorkspaceChange.Method)
            .Select(static message => message.GetProperty("params").GetProperty("changes").GetInt32()),
    ];

    /// <summary>
    /// A script whose Roslyn narrates a save: one log line and one diagnostics refresh.
    /// </summary>
    /// <remarks>
    /// The refresh is deliberately a <em>request</em>, which is what the real server sends
    /// (C9's pull model needs an acknowledgement), so the conversion rule has something to convert.
    /// </remarks>
    private static FakeRoslynScript SavingScript()
    {
        var script = FakeRoslynScript.Roslyn512Startup(projectLoadDelay: null);

        script.Steps.Add(new FakeRoslynStep(
            "textDocument/didSave",
            TimeSpan.Zero,
            Encoding.UTF8.GetBytes(
                """
                {"jsonrpc":"2.0","method":"window/logMessage","params":{"type":3,"message":"[save] noted"}}
                """)));

        script.Steps.Add(new FakeRoslynStep(
            "textDocument/didSave",
            TimeSpan.Zero,
            Encoding.UTF8.GetBytes(
                """
                {"jsonrpc":"2.0","id":950,"method":"workspace/diagnostic/refresh"}
                """)));

        return script;
    }

    /// <summary>A script whose Roslyn re-pulls one section when it is told the configuration changed.</summary>
    /// <remarks>
    /// The real server does exactly this (C46, D77) and the standard startup script does not, because
    /// no earlier test needed it. Without the re-pull the round trip would fall back to its two-second
    /// ceiling and the test would pass slowly for the wrong reason.
    /// </remarks>
    private static FakeRoslynScript RepullingScript(string section)
    {
        var script = FakeRoslynScript.Roslyn512Startup(projectLoadDelay: null);

        script.Steps.Add(new FakeRoslynStep(
            "workspace/didChangeConfiguration",
            TimeSpan.Zero,
            Encoding.UTF8.GetBytes(
                $$$"""
                {"jsonrpc":"2.0","id":900,"method":"workspace/configuration","params":{"items":[{"section":"{{{section}}}"}]}}
                """)));

        return script;
    }

    /// <summary>
    /// Polls until a condition holds, because the conditions are about state several components away
    /// — "the gate is holding one request", "the backend has seen one didClose" — and a signal for
    /// each would be scaffolding in the product.
    /// </summary>
    /// <param name="condition">What has to become true.</param>
    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTimeOffset.UtcNow + Patience;

        while (!condition())
        {
            if (DateTimeOffset.UtcNow > deadline)
            {
                Assert.Fail($"The condition did not hold within {Patience.TotalSeconds:0} s.");
            }

            await Task.Delay(5, Cancellation).ConfigureAwait(false);
        }
    }

    private static string Request(int id, string method, string? parameters) =>
        parameters is null
            ? $$"""{"jsonrpc":"2.0","id":{{id}},"method":"{{method}}"}"""
            : $$"""{"jsonrpc":"2.0","id":{{id}},"method":"{{method}}","params":{{parameters}}}""";

    private static string Notification(string method, string? parameters) =>
        parameters is null
            ? $$"""{"jsonrpc":"2.0","method":"{{method}}"}"""
            : $$"""{"jsonrpc":"2.0","method":"{{method}}","params":{{parameters}}}""";

    private static string Position() =>
        """{"textDocument":{"uri":"file:///w/Fixture/Fixture.Core/Calculator.cs"},"position":{"line":7,"character":18}}""";

    private static string TextDocument(string uri) => $$$"""{"textDocument":{"uri":"{{{uri}}}"}}""";

    private static string DidChange(string uri, int version) => Notification(
        "textDocument/didChange",
        $$$"""{"textDocument":{"uri":"{{{uri}}}","version":{{{version}}}},"contentChanges":[{"text":"class Typed { int x{{{version}}}; }"}]}""");

    private static string DidOpen(string uri, string text) => Notification(
        "textDocument/didOpen",
        $$$"""{"textDocument":{"uri":"{{{uri}}}","languageId":"csharp","version":1,"text":"{{{text}}}"}}""");

    /// <summary>
    /// One <see cref="AdapterSession"/> hosting the scripted backend, with a
    /// <see cref="SharedRoslynHost"/> over it and a way to attach clients to it.
    /// </summary>
    private sealed class HostHarness : IAsyncDisposable
    {
        private readonly List<AttachedPeer> _attached = [];
        private readonly CancellationTokenSource _stopping = new();
        private readonly DuplexEnd _sessionEnd;
        private readonly DuplexEnd _clientEnd;
        private readonly LspFrameWriter _writer;
        private readonly Task<int> _run;
        private readonly Task _draining;

        private HostHarness(FakeRoslynScript script, TimeProvider? hostTime)
        {
            var (sessionEnd, clientEnd) = DuplexStreamPair.Create();

            _sessionEnd = sessionEnd;
            _clientEnd = clientEnd;
            _writer = new LspFrameWriter(clientEnd.Output);

            // Restartable, so a test can kill the backend under the host; one script for every backend.
            Factory = new RestartableFakeRoslynFactory(() => script);

            Session = new AdapterSession(
                sessionEnd.Input,
                sessionEnd.Output,
                Factory,
                ClaudeRoslynLspOptions.FromEnvironment(static _ => null),
                () => "/w/Fixture/Fixture.slnx",
                TimeProvider.System,
                NullLogger.Instance);

            Host = new SharedRoslynHost(Session, "test-pipe", NullLogger.Instance, hostTime);

            _run = Task.Run(() => Session.RunAsync(_stopping.Token), CancellationToken.None);
            _draining = Task.Run(DrainAsync, CancellationToken.None);
        }

        internal AdapterSession Session { get; }

        internal SharedRoslynHost Host { get; }

        internal RestartableFakeRoslynFactory Factory { get; }

        /// <summary>The backend connected most recently.</summary>
        internal FakeRoslynServer Backend => Factory.Latest!;

        internal static async Task<HostHarness> StartAsync(FakeRoslynScript? script = null, TimeProvider? hostTime = null)
        {
            var harness = new HostHarness(script ?? FakeRoslynScript.Roslyn512Startup(projectLoadDelay: null), hostTime);

            await harness.SendAsync(
                """
                {"jsonrpc":"2.0","id":1,"method":"initialize","params":{"processId":4242,"rootUri":"file:///w/Fixture","capabilities":{}}}
                """);

            await harness.SendAsync("""{"jsonrpc":"2.0","method":"initialized","params":{}}""");

            // The host cannot answer an attached initialize until it has one of its own to answer it
            // from, so every test starts from there.
            await WaitUntilAsync(() => harness.Factory.Latest is not null);
            await WaitUntilAsync(() =>
                harness.Backend.ReceivedMethods.Contains("solution/open", StringComparer.Ordinal));

            return harness;
        }

        internal AttachedPeer Attach()
        {
            var (hostEnd, peerEnd) = DuplexStreamPair.Create();
            var peer = new AttachedPeer(peerEnd);

            Host.Accept(hostEnd.Input, hostEnd.Output, () =>
            {
                hostEnd.CompleteOutput();
                return ValueTask.CompletedTask;
            });

            lock (_attached)
            {
                _attached.Add(peer);
            }

            return peer;
        }

        /// <summary>How many <c>didOpen</c> notifications for one URI reached the backend.</summary>
        internal int OpensOf(string uri) => CountOf("textDocument/didOpen", uri);

        /// <summary>How many <c>didClose</c> notifications for one URI reached the backend.</summary>
        internal int ClosesOf(string uri) => CountOf("textDocument/didClose", uri);

        public async ValueTask DisposeAsync()
        {
            AttachedPeer[] peers;

            lock (_attached)
            {
                peers = [.. _attached];
                _attached.Clear();
            }

            foreach (var peer in peers)
            {
                await peer.DisposeAsync().ConfigureAwait(false);
            }

            await Host.DisposeAsync().ConfigureAwait(false);
            await _stopping.CancelAsync().ConfigureAwait(false);
            _clientEnd.CompleteOutput();

            try
            {
                await _run.WaitAsync(Patience, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is TimeoutException or OperationCanceledException)
            {
            }

            await Session.DisposeAsync().ConfigureAwait(false);
            _sessionEnd.CompleteOutput();

            try
            {
                await _draining.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is TimeoutException or OperationCanceledException)
            {
            }

            _writer.Dispose();
            _stopping.Dispose();
        }

        private int CountOf(string method, string uri)
        {
            var count = 0;

            foreach (var message in Backend.ReceivedMessages)
            {
                if (message.Contains($"\"method\":\"{method}\"", StringComparison.Ordinal)
                    && message.Contains(uri, StringComparison.Ordinal))
                {
                    count++;
                }
            }

            return count;
        }

        private Task SendAsync(string message) =>
            _writer.WriteFrameAsync(Encoding.UTF8.GetBytes(message.Trim()), Cancellation).AsTask();

        /// <summary>Reads what the session writes to its own client, so the pipe cannot fill.</summary>
        private async Task DrainAsync()
        {
            var reader = new LspFrameReader(_clientEnd.Input);

            try
            {
                while (await reader.ReadFrameAsync(CancellationToken.None).ConfigureAwait(false) is not null)
                {
                }
            }
            catch (Exception exception) when (exception is LspProtocolException or IOException
                                                  or ObjectDisposedException or OperationCanceledException)
            {
            }
        }
    }

    /// <summary>One attached client, written and read from the test's side.</summary>
    private sealed class AttachedPeer : IAsyncDisposable
    {
        private readonly Lock _lock = new();
        private readonly List<JsonElement> _received = [];
        private readonly DuplexEnd _end;
        private readonly LspFrameWriter _writer;
        private readonly Task _reading;
        private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal AttachedPeer(DuplexEnd end)
        {
            _end = end;
            _writer = new LspFrameWriter(end.Output);
            _reading = Task.Run(ReadLoopAsync, CancellationToken.None);
        }

        /// <summary>Every message the host has sent this client, in arrival order.</summary>
        internal List<JsonElement> Received
        {
            get
            {
                lock (_lock)
                {
                    return [.. _received];
                }
            }
        }

        /// <summary>Every method the host has sent this client.</summary>
        internal IReadOnlyList<string> Methods
        {
            get
            {
                lock (_lock)
                {
                    return
                    [
                        .. _received
                            .Where(static message => message.TryGetProperty("method", out _))
                            .Select(static message => message.GetProperty("method").GetString() ?? string.Empty),
                    ];
                }
            }
        }

        internal Task SendAsync(string message) =>
            _writer.WriteFrameAsync(Encoding.UTF8.GetBytes(message.Trim()), Cancellation).AsTask();

        /// <summary>Sends a request and waits for its answer.</summary>
        internal async Task<JsonElement> RequestAsync(int id, string method, string parameters)
        {
            await SendAsync(Request(id, method, parameters)).ConfigureAwait(false);
            return await AwaitResponseAsync(id).ConfigureAwait(false);
        }

        /// <summary>Does what an attached session does: initialize, then initialized.</summary>
        internal async Task HandshakeAsync(int id)
        {
            await RequestAsync(id, "initialize", "{}").ConfigureAwait(false);
            await SendAsync(Notification("initialized", "{}")).ConfigureAwait(false);
        }

        internal JsonElement? TryFind(int id)
        {
            lock (_lock)
            {
                foreach (var message in _received)
                {
                    if (message.TryGetProperty("id", out var value)
                        && value.ValueKind == JsonValueKind.Number
                        && value.GetInt32() == id)
                    {
                        return message;
                    }
                }
            }

            return null;
        }

        internal Task<JsonElement> AwaitResponseAsync(int id) =>
            AwaitFirstAsync(message =>
                message.TryGetProperty("id", out var value)
                && value.ValueKind == JsonValueKind.Number
                && value.GetInt32() == id);

        internal async Task<JsonElement> AwaitFirstAsync(Func<JsonElement, bool> predicate)
        {
            var deadline = DateTimeOffset.UtcNow + Patience;

            while (true)
            {
                lock (_lock)
                {
                    foreach (var message in _received)
                    {
                        if (predicate(message))
                        {
                            return message;
                        }
                    }
                }

                if (DateTimeOffset.UtcNow > deadline)
                {
                    Assert.Fail($"The attached client saw nothing matching within {Patience.TotalSeconds:0} s.");
                }

                await Task.Delay(5, Cancellation).ConfigureAwait(false);
            }
        }

        /// <summary>Waits for the host to close this connection, which is D91's backend-gone signal.</summary>
        internal Task WaitForEndOfStreamAsync() => _closed.Task.WaitAsync(Patience, Cancellation);

        public async ValueTask DisposeAsync()
        {
            _end.CompleteOutput();

            try
            {
                await _reading.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is TimeoutException or OperationCanceledException)
            {
            }

            _writer.Dispose();
        }

        private async Task ReadLoopAsync()
        {
            var reader = new LspFrameReader(_end.Input);

            try
            {
                while (await reader.ReadFrameAsync(CancellationToken.None).ConfigureAwait(false) is { } body)
                {
                    using var document = JsonDocument.Parse(body);

                    lock (_lock)
                    {
                        _received.Add(document.RootElement.Clone());
                    }
                }
            }
            catch (Exception exception) when (exception is LspProtocolException or IOException
                                                  or ObjectDisposedException or OperationCanceledException)
            {
            }
            finally
            {
                _closed.TrySetResult();
            }
        }
    }
}