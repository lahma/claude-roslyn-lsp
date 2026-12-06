using System.Text;

using ClaudeRoslynLsp.Adapter;
using ClaudeRoslynLsp.Protocol;
using ClaudeRoslynLsp.Testing;

using NUnit.Framework;

namespace ClaudeRoslynLsp.Tests.Adapter;

/// <summary>
/// The whole session, end to end, for the two things WP4 added to it: diagnostics reach the client
/// as a push, and a backend that dies is absorbed rather than forwarded.
/// </summary>
/// <remarks>
/// At this level rather than at the bridges' because both claims are about the <em>seam</em>: that a
/// <c>didOpen</c> the client sent turns into a pull on the wire and a <c>publishDiagnostics</c> back,
/// and that a stream that simply ends turns into a relaunch, a replayed mirror and a gate that
/// closes and reopens. A unit test of either bridge can prove neither.
/// </remarks>
public class AdapterRecoveryTests
{
    private const string ProgramUri = "file:///w/Hello.App/Program.cs";

    /// <summary>One CS0029 and one IDE0005, which is what the fixture's Program.cs really produces.</summary>
    private const string Report = """
        {"kind":"full","resultId":"r1","items":[
          {"range":{"start":{"line":21,"character":16},"end":{"line":21,"character":19}},"severity":1,
           "code":"CS0029","message":"Cannot implicitly convert type 'string' to 'int'"},
          {"range":{"start":{"line":0,"character":0},"end":{"line":1,"character":18}},"severity":4,
           "code":"IDE0005","message":"Using directive is unnecessary.","tags":[1,2147483645]}]}
        """;

    private static CancellationToken Cancellation => TestContext.CurrentContext.CancellationToken;

    /// <summary>
    /// A <c>didOpen</c> on a loaded workspace becomes a pull on the wire and a push to the client —
    /// the translation the whole product exists for, proved through the session rather than around
    /// it.
    /// </summary>
    [Test]
    public async Task ADidOpenTurnsIntoAPullAndAPublish()
    {
        var factory = new RestartableFakeRoslynFactory(
            () => RestartableFakeRoslynFactory.ScriptWithDiagnostics(Report));

        await using var harness = new SessionHarness(factory);

        await harness.HandshakeAsync(Cancellation);
        await SessionHarness.WaitAsync(() => factory.Latest is not null, Cancellation);
        factory.Latest!.CompleteProjectInitialization();

        await harness.SendAsync(DidOpen(ProgramUri, 1), Cancellation);

        var published = await harness.AwaitPublishAsync(ProgramUri, Cancellation);
        var diagnostics = published.GetProperty("diagnostics");

        Assert.That(diagnostics.GetArrayLength(), Is.EqualTo(1));
        Assert.That(diagnostics[0].GetProperty("code").GetString(), Is.EqualTo("CS0029"));
        Assert.That(published.GetProperty("version").GetInt32(), Is.EqualTo(1));

        // The pull carried no identifier (C9) and reached the backend as a real request.
        Assert.That(
            factory.Latest.ReceivedMessages,
            Has.Some.Matches<string>(x => x!.Contains("\"method\":\"textDocument/diagnostic\"", StringComparison.Ordinal)
                 && !x.Contains("\"identifier\"", StringComparison.Ordinal)));
    }

    /// <summary>
    /// A backend that dies is relaunched, told about the documents the client has open, and told to
    /// open the solution again — and the client is never sent an error about any of it.
    /// </summary>
    [Test]
    public async Task AKilledBackendIsRelaunchedWithTheMirrorReplayed()
    {
        var factory = new RestartableFakeRoslynFactory();
        await using var harness = new SessionHarness(factory);

        await harness.HandshakeAsync(Cancellation);
        await SessionHarness.WaitAsync(() => factory.Latest is not null, Cancellation);

        var first = factory.Latest!;
        first.CompleteProjectInitialization();

        await harness.SendAsync(DidOpen(ProgramUri, 3), Cancellation);
        await SessionHarness.WaitAsync(
            () => first.ReceivedMethods.Contains("textDocument/didOpen"),
            Cancellation);

        factory.Kill();

        await SessionHarness.WaitAsync(() => factory.ConnectCount == 2, Cancellation);

        var second = factory.Latest!;

        await SessionHarness.WaitAsync(
            () => second.ReceivedMethods.Contains("solution/open")
                  && second.ReceivedMethods.Contains("textDocument/didOpen"),
            Cancellation);

        // The replay is one didOpen per document at its latest text, not a queue of notifications.
        Assert.That(
            second.ReceivedMessages,
            Has.Exactly(1).Matches<string>(x => x!.Contains("\"method\":\"textDocument/didOpen\"", StringComparison.Ordinal)));
        var replay = second.ReceivedMessages.Single(x => x.Contains("\"method\":\"textDocument/didOpen\"", StringComparison.Ordinal));

        Assert.That(replay, Contains.Substring("\"version\":3").Using(StringComparison.Ordinal));
        Assert.That(replay, Contains.Substring(ProgramUri).Using(StringComparison.Ordinal));

        // And the gate is shut again, which is what stops an empty answer (C27) reaching the client
        // during the gap. Not asserted as Starting specifically: by the time the replay has landed
        // the second backend has usually answered initialize, and RoslynInitialized still holds
        // every request.
        Assert.That(harness.Session.Gate.IsOpen, Is.False);
        Assert.That(
            harness.Session.Gate.State != ReadinessState.Failed, Is.True,
            harness.Session.Gate.FailureReason ?? "(no reason recorded)");

        second.CompleteProjectInitialization();
        await SessionHarness.WaitAsync(() => harness.Session.Gate.State == ReadinessState.ProjectsLoaded, Cancellation);
    }

    /// <summary>
    /// A request issued during the relaunch is <em>held</em> and then answered — Claude never sees
    /// the crash, only a slow answer.
    /// </summary>
    [Test]
    public async Task ARequestIssuedDuringTheRelaunchIsHeldAndThenAnswered()
    {
        var factory = new RestartableFakeRoslynFactory();
        await using var harness = new SessionHarness(factory);

        await harness.HandshakeAsync(Cancellation);
        await SessionHarness.WaitAsync(() => factory.Latest is not null, Cancellation);
        factory.Latest!.CompleteProjectInitialization();

        await harness.SendAsync(DidOpen(ProgramUri, 1), Cancellation);
        factory.Kill();

        await SessionHarness.WaitAsync(() => factory.ConnectCount == 2, Cancellation);
        await harness.SendAsync(Definition(7, ProgramUri), Cancellation);

        // Asserted as "the gate is holding it", not as "no answer arrived within N milliseconds".
        // The second formulation is a race with the clock — it fails on a loaded machine for a
        // session that is behaving perfectly — and it is also the weaker claim: a request the gate
        // has queued cannot have been answered, because the queue is what answers it.
        await SessionHarness.WaitAsync(() => harness.Session.Gate.HeldCount > 0, Cancellation);

        Assert.That(harness.TryFindResponse(7), Is.Null);

        factory.Latest!.CompleteProjectInitialization();

        var response = await harness.AwaitResponseAsync(7, Cancellation);

        Assert.That(response.TryGetProperty("error", out _), Is.False);
        Assert.That(response.GetProperty("result").GetArrayLength() > 0, Is.True);
    }

    /// <summary>
    /// A request that was <em>already in flight</em> when the backend died is re-held and answered
    /// from the relaunched one, under the id the client is still waiting on (D74).
    /// </summary>
    /// <remarks>
    /// The case the sibling test above cannot reach: there, the request arrives during the gap and
    /// the gate is already shut. Here it was forwarded to a live backend, which then died holding it
    /// — the ordering CI reproduced on Linux and this machine almost never does (C56). Refusing it
    /// with <c>-32603</c> was a crash made visible to the model for no reason: every request the
    /// adapter forwards is a read, and the backend was about to be back.
    /// </remarks>
    [Test]
    public async Task ARequestInFlightWhenTheBackendDiesIsReplayedRatherThanRefused()
    {
        using var reached = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);

        var connections = 0;

        var factory = new RestartableFakeRoslynFactory(
            () => Interlocked.Increment(ref connections) == 1
                ? ScriptWithHangingDefinition(reached, release)
                : FakeRoslynScript.Roslyn512Startup(projectLoadDelay: null));

        await using var harness = new SessionHarness(factory);

        await harness.HandshakeAsync(Cancellation);
        await SessionHarness.WaitAsync(() => factory.Latest is not null, Cancellation);

        var first = factory.Latest!;
        first.CompleteProjectInitialization();
        await SessionHarness.WaitAsync(() => harness.Session.Gate.IsOpen, Cancellation);

        await harness.SendAsync(Definition(77, ProgramUri), Cancellation);

        // The request is genuinely at the backend, not merely sent: the responder has it and is
        // holding it, which is the only way to make "died mid-request" deterministic.
        await SessionHarness.WaitAsync(() => reached.IsSet, Cancellation);

        factory.Kill();

        await SessionHarness.WaitAsync(() => factory.ConnectCount == 2, Cancellation);

        // Let the first backend's blocked responder unwind; its answer goes to a closed stream.
        release.Set();

        // Re-held rather than refused: the gate has it, and nothing has been sent to the client.
        await SessionHarness.WaitAsync(() => harness.Session.Gate.HeldCount > 0, Cancellation);
        Assert.That(harness.TryFindResponse(77), Is.Null);

        factory.Latest!.CompleteProjectInitialization();

        var response = await harness.AwaitResponseAsync(77, Cancellation);

        Assert.That(response.TryGetProperty("error", out _), Is.False);
        Assert.That(response.GetProperty("result").GetArrayLength() > 0, Is.True);
    }

    /// <summary>
    /// A request that kills every backend it reaches is replayed once, then answered with an error,
    /// and the session goes on: the next request is answered by the third backend (D74, C86).
    /// </summary>
    /// <remarks>
    /// The shape of C86 as the 1.2.1 binary met it: the replay put the same message into every
    /// relaunch, each relaunch died on it, and once the supervisor's budget (D57) was spent every later
    /// request was refused. The fake dies on <c>test/poison</c> the way Roslyn died on a null
    /// <c>params</c> — with the request in hand and unanswered — which the adapter now removes before it
    /// gets that far, so this is a poison it has no way to recognise.
    /// </remarks>
    [Test]
    public async Task ARequestInFlightAtTwoDeathsInARowIsAnsweredWithAnErrorAndTheSessionGoesOn()
    {
        RestartableFakeRoslynFactory factory = null!;
        factory = new RestartableFakeRoslynFactory(
            () => RestartableFakeRoslynFactory.ScriptDyingOn("test/poison", () => factory.Kill()));

        await using var harness = new SessionHarness(factory);

        await harness.HandshakeAsync(Cancellation);
        await SessionHarness.WaitAsync(() => factory.Latest is not null, Cancellation);
        factory.Latest!.CompleteProjectInitialization();
        await SessionHarness.WaitAsync(() => harness.Session.Gate.IsOpen, Cancellation);

        await harness.SendAsync(Request(41, "test/poison"), Cancellation);

        // The first death: re-held for the relaunch, not answered.
        await SessionHarness.WaitAsync(() => factory.ConnectCount == 2, Cancellation);
        await SessionHarness.WaitAsync(() => harness.Session.Gate.HeldCount > 0, Cancellation);
        Assert.That(harness.TryFindResponse(41), Is.Null);

        // The relaunch loads, the request is replayed into it, and it dies again.
        factory.Latest!.CompleteProjectInitialization();
        await SessionHarness.WaitAsync(() => factory.ConnectCount == 3, Cancellation);

        var refused = await harness.AwaitResponseAsync(41, Cancellation);
        var error = refused.GetProperty("error");

        Assert.That(error.GetProperty("code").GetInt32(), Is.EqualTo(JsonRpcErrors.InternalError));
        Assert.That(error.GetProperty("message").GetString(), Is.EqualTo(AdapterSession.ExitedTwiceMessage("test/poison")));
        Assert.That(error.GetProperty("message").GetString()!, Contains.Substring("doctor").Using(StringComparison.Ordinal));

        // Replayed once, into the second backend, and never into the third.
        var servers = factory.Servers;

        Assert.That(servers[0].ReceivedMethods.Count(x => x == "test/poison"), Is.EqualTo(1));
        Assert.That(servers[1].ReceivedMethods.Count(x => x == "test/poison"), Is.EqualTo(1));

        // The next, unrelated request is answered by the third backend once it has loaded.
        servers[2].CompleteProjectInitialization();
        await harness.SendAsync(Definition(42, ProgramUri), Cancellation);

        var answered = await harness.AwaitResponseAsync(42, Cancellation);

        Assert.That(answered.TryGetProperty("error", out _), Is.False);
        Assert.That(answered.GetProperty("result").GetArrayLength() > 0, Is.True);
        Assert.That(servers[2].ReceivedMethods, Has.None.EqualTo("test/poison"));

        // Two of the budget's restarts spent and the session alive: a third death in the window would
        // still end it, which is D57 doing its job for a backend that is really dying.
        Assert.That(harness.Session.Supervisor.RestartsInWindow, Is.EqualTo(RoslynSupervisor.MaxRestarts));
        Assert.That(harness.Session.Gate.State, Is.EqualTo(ReadinessState.ProjectsLoaded));
        Assert.That(harness.RunTask.IsCompleted, Is.False);
    }

    /// <summary>
    /// A client's <c>"params": null</c> reaches Roslyn as the same message without the member, and the
    /// backend — which dies on one, as Roslyn does (C86) — answers it.
    /// </summary>
    [Test]
    public async Task ANullParamsNeverReachesTheBackendAndTheRequestIsAnswered()
    {
        var factory = new RestartableFakeRoslynFactory();
        await using var harness = new SessionHarness(factory);

        await harness.HandshakeAsync(Cancellation);
        await SessionHarness.WaitAsync(() => factory.Latest is not null, Cancellation);

        var backend = factory.Latest!;
        backend.CompleteProjectInitialization();
        await SessionHarness.WaitAsync(() => harness.Session.Gate.IsOpen, Cancellation);

        await harness.SendAsync(
            """{"jsonrpc":"2.0","id":31,"method":"workspace/_roslyn_restorableProjects","params":null}""",
            Cancellation);
        await harness.SendAsync("""{"jsonrpc":"2.0","method":"custom/notice","params":null}""", Cancellation);

        var answered = await harness.AwaitResponseAsync(31, Cancellation);

        Assert.That(answered.TryGetProperty("error", out _), Is.False);

        await SessionHarness.WaitAsync(
            () => backend.ReceivedMessages.Any(x => x.Contains("custom/notice", StringComparison.Ordinal)),
            Cancellation);

        // Byte for byte the client's message without the member, under the adapter's own id (D47).
        var request = backend.ReceivedMessages.Single(x => x.Contains("_roslyn_restorableProjects", StringComparison.Ordinal));
        var token = Encoding.UTF8.GetString(LspMessageScanner.Scan(Encoding.UTF8.GetBytes(request)).IdToken(Encoding.UTF8.GetBytes(request)));

        Assert.That(request, Is.EqualTo($$"""{"jsonrpc":"2.0","id":{{token}},"method":"workspace/_roslyn_restorableProjects"}"""));
        Assert.That(
            backend.ReceivedMessages.Single(x => x.Contains("custom/notice", StringComparison.Ordinal)),
            Is.EqualTo("""{"jsonrpc":"2.0","method":"custom/notice"}"""));

        Assert.That(factory.ConnectCount, Is.EqualTo(1));
    }

    /// <summary>
    /// A string, number or boolean <c>params</c> is refused where it enters: a request is answered
    /// <c>-32600</c> at once and a notification is dropped, neither reaches the backend — which dies on
    /// one, as Roslyn does (C86) — and the session goes on answering from the backend that loaded.
    /// </summary>
    /// <param name="parameters">The params value sent.</param>
    [TestCase("\"x\"")]
    [TestCase("5")]
    [TestCase("true")]
    public async Task ParamsThatAreNotAnObjectOrAnArrayAreRefusedAndNeverReachTheBackend(string parameters)
    {
        var factory = new RestartableFakeRoslynFactory();
        await using var harness = new SessionHarness(factory);

        await harness.HandshakeAsync(Cancellation);
        await SessionHarness.WaitAsync(() => factory.Latest is not null, Cancellation);

        var backend = factory.Latest!;
        backend.CompleteProjectInitialization();
        await SessionHarness.WaitAsync(() => harness.Session.Gate.IsOpen, Cancellation);

        await harness.SendAsync($$"""{"jsonrpc":"2.0","method":"custom/notice","params":{{parameters}}}""", Cancellation);
        await harness.SendAsync(
            $$"""{"jsonrpc":"2.0","id":51,"method":"workspace/_roslyn_restorableProjects","params":{{parameters}}}""",
            Cancellation);

        var refused = await harness.AwaitResponseAsync(51, Cancellation);
        var error = refused.GetProperty("error");

        Assert.That(error.GetProperty("code").GetInt32(), Is.EqualTo(JsonRpcErrors.InvalidRequest));
        Assert.That(
            error.GetProperty("message").GetString(),
            Is.EqualTo(AdapterSession.RefusedParamsMessage("workspace/_roslyn_restorableProjects")));

        // Answered by the backend that loaded, behind both refused messages on the one queue to it, so
        // neither can still be on its way there.
        await harness.SendAsync(Definition(52, ProgramUri), Cancellation);

        var answered = await harness.AwaitResponseAsync(52, Cancellation);

        Assert.That(answered.TryGetProperty("error", out _), Is.False);
        Assert.That(answered.GetProperty("result").GetArrayLength() > 0, Is.True);
        Assert.That(
            backend.ReceivedMessages,
            Has.None.Matches<string>(x => x!.Contains("_roslyn_restorableProjects", StringComparison.Ordinal)
                                          || x.Contains("custom/notice", StringComparison.Ordinal)));
        Assert.That(factory.ConnectCount, Is.EqualTo(1));
    }

    /// <summary>
    /// Three deaths inside the window and the session gives up: every request is refused with a
    /// <c>doctor</c> hint, and the client is shown one message rather than a silence.
    /// </summary>
    [Test]
    public async Task TheFourthDeathFailsTheSessionWithADoctorHint()
    {
        var factory = new RestartableFakeRoslynFactory();
        await using var harness = new SessionHarness(factory);

        await harness.HandshakeAsync(Cancellation);

        for (var attempt = 1; attempt <= 3; attempt++)
        {
            await SessionHarness.WaitAsync(() => factory.ConnectCount == attempt, Cancellation);
            factory.Kill();
        }

        await SessionHarness.WaitAsync(() => harness.Session.Gate.State == ReadinessState.Failed, Cancellation);

        Assert.That(factory.ConnectCount - 1, Is.EqualTo(RoslynSupervisor.MaxRestarts));

        await harness.SendAsync(Definition(9, ProgramUri), Cancellation);
        var response = await harness.AwaitResponseAsync(9, Cancellation);

        var error = response.GetProperty("error");

        Assert.That(error.GetProperty("code").GetInt32(), Is.EqualTo(JsonRpcErrors.InternalError));
        Assert.That(error.GetProperty("message").GetString()!, Contains.Substring("doctor").Using(StringComparison.Ordinal));

        // The one channel a client actually surfaces, sent once.
        var shown = harness.Notifications("window/showMessage");

        Assert.That(shown, Has.Exactly(1).Items);
        Assert.That(shown[0].GetProperty("params").GetProperty("type").GetInt32(), Is.EqualTo(1));
        Assert.That(
            shown[0].GetProperty("params").GetProperty("message").GetString()!,
            Contains.Substring("doctor").Using(StringComparison.Ordinal));
    }

    /// <summary>An orderly shutdown is not a crash, and must not spend a restart.</summary>
    [Test]
    public async Task AnOrderlyShutdownDoesNotRelaunchAnything()
    {
        var factory = new RestartableFakeRoslynFactory();
        await using var harness = new SessionHarness(factory);

        await harness.HandshakeAsync(Cancellation);
        await SessionHarness.WaitAsync(() => factory.Latest is not null, Cancellation);
        factory.Latest!.CompleteProjectInitialization();

        await harness.SendAsync("""{"jsonrpc":"2.0","id":50,"method":"shutdown"}""", Cancellation);
        await harness.AwaitResponseAsync(50, Cancellation);
        await harness.SendAsync("""{"jsonrpc":"2.0","method":"exit"}""", Cancellation);

        Assert.That(await harness.RunTask, Is.EqualTo(0));
        Assert.That(factory.ConnectCount, Is.EqualTo(1));
        Assert.That(harness.Session.Supervisor.RestartsInWindow, Is.EqualTo(0));
    }

    /// <summary>
    /// The standard startup script with one responder that never answers until the test says so.
    /// </summary>
    /// <remarks>
    /// Blocking the fake's read loop is deliberate: it is the closest thing to a real server that
    /// accepted a request and then died with it, and killing the connection does not depend on that
    /// loop being free — <c>Kill</c> completes the <em>writer</em>, which the adapter sees as end of
    /// stream regardless.
    /// </remarks>
    /// <param name="reached">Set once the responder has the request.</param>
    /// <param name="release">Waited on before the responder returns.</param>
    private static FakeRoslynScript ScriptWithHangingDefinition(
        ManualResetEventSlim reached,
        ManualResetEventSlim release)
    {
        var script = FakeRoslynScript.Roslyn512Startup(projectLoadDelay: null);

        return new FakeRoslynScript
        {
            InitializeResult = script.InitializeResult,
            Steps = script.Steps,
            ProjectLoadDelay = script.ProjectLoadDelay,
            Responders = new Dictionary<string, FakeRoslynResponder>(script.Responders, StringComparer.Ordinal)
            {
                ["textDocument/definition"] = (_, _) =>
                {
                    reached.Set();
                    release.Wait(TimeSpan.FromSeconds(30));

                    return "[]"u8.ToArray();
                },
            },
        };
    }

    private static string Request(int id, string method) => $$"""{"jsonrpc":"2.0","id":{{id}},"method":"{{method}}"}""";

    private static string DidOpen(string uri, int version) => $$$"""
        {"jsonrpc":"2.0","method":"textDocument/didOpen","params":{"textDocument":
         {"uri":"{{{uri}}}","languageId":"csharp","version":{{{version}}},"text":"class Program { }"}
        }}
        """;

    private static string Definition(int id, string uri) => $$$"""
        {"jsonrpc":"2.0","id":{{{id}}},"method":"textDocument/definition","params":{
         "textDocument":{"uri":"{{{uri}}}"},"position":{"line":0,"character":6}
        }}
        """;
}
