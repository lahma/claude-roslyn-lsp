using System.Buffers;
using System.Globalization;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;

using ClaudeRoslynLsp.Adapter.Recycling;
using ClaudeRoslynLsp.Protocol;

using Microsoft.Extensions.Logging;

namespace ClaudeRoslynLsp.Adapter.Sharing;

/// <summary>
/// The pipe server in whichever process launched Roslyn: it accepts other <c>claude-roslyn-lsp</c>
/// processes and multiplexes them onto the one backend.
/// </summary>
/// <remarks>
/// <para>
/// <b>D88 — the multiplexing rules, in one list, because every one of them is a decision.</b>
/// </para>
/// <list type="number">
/// <item><description>
/// An attached client's <c>initialize</c> is answered <em>here</em>, out of the result Roslyn gave
/// the host, with <c>serverInfo</c> replaced by one naming this process. It is never forwarded:
/// Roslyn has exactly one client and a second handshake on the same connection is a protocol error.
/// Everything else in the document — including <c>_roslyn_processId</c> (C45) — crosses verbatim, so
/// an attached engine reports the same backend process the host does.
/// </description></item>
/// <item><description>
/// Requests are forwarded under the host's own <see cref="IdMap"/> and answered under the id the
/// attached client used. That is D47 applied a second time and for the same reason: two peers that
/// have never met both count from one.
/// </description></item>
/// <item><description>
/// Every forwarded request goes through the host's <see cref="ReadinessGate"/> first (D46). A
/// request that arrives over a pipe before the workspace has loaded would be answered empty and
/// successfully by Roslyn (C27), which is no less wrong for having come from another process.
/// </description></item>
/// <item><description>
/// Server-to-client <em>requests</em> — <c>client/registerCapability</c>,
/// <c>workspace/configuration</c>, <c>window/workDoneProgress/create</c>,
/// <c>workspace/applyEdit</c> — stay host-owned and are never sent to an attached client. There is
/// one correct answer to each and the host already gives it; a second answerer would be a second
/// opinion about the same question.
/// </description></item>
/// <item><description>
/// Four notifications <em>are</em> fanned out: <c>window/logMessage</c>, <c>window/showMessage</c>,
/// <c>workspace/projectInitializationComplete</c> and <c>workspace/diagnostic/refresh</c> — the last
/// converted from a request into a notification, so the attached client consumes it without owing
/// anybody an answer. A client that attaches after the load gets the readiness notification replayed,
/// because otherwise it would hold every request until its own budget ran out on a workspace that is
/// already loaded. Two more are this host's own: <see cref="BackendChange"/> (D105) and
/// <see cref="WorkspaceChange"/> (D133).
/// </description></item>
/// <item><description>
/// A <c>$/progress</c> whose token a client's forwarded request carried as its
/// <c>partialResultToken</c> goes to that client and to nobody else (D126): it is that request's result,
/// streamed (C76). The token is the client's own and crosses unchanged, as the request did.
/// </description></item>
/// <item><description>
/// Documents are ref-counted per URI: <c>didOpen</c> reaches Roslyn on the first open from anyone,
/// <c>didClose</c> on the last, and <c>didChange</c> always. Roslyn keeps one buffer per document, so
/// a second <c>didOpen</c> is redundant and — much worse — a <c>didClose</c> from one client would
/// silently revert the other client's live buffer to what is on disk.
/// </description></item>
/// <item><description>
/// <c>solution/open</c> and <c>project/open</c> are swallowed. The workspace is already open, and
/// opening it again is how a second load gets started underneath the first.
/// </description></item>
/// <item><description>
/// <c>shutdown</c> and <c>exit</c> from an attached client detach that client and nothing else. The
/// host's own shutdown closes every pipe, which the attached clients see as a backend that went away
/// — the state their supervisors already know what to do with (D57).
/// </description></item>
/// </list>
/// <para>
/// The class is a component of its owner rather than a session of its own: everything that carries a
/// decision — the gate, the id map, the configuration responder, the document mirror — belongs to
/// <see cref="ISharedEngineHost"/>, and what is written here is the peer-serving glue D75 declined to
/// share between the two owners.
/// </para>
/// </remarks>
internal sealed partial class SharedRoslynHost : IAsyncDisposable
{
    /// <summary>
    /// The custom method an attached client changes a Roslyn setting with (D90).
    /// </summary>
    /// <remarks>
    /// A <em>request</em>, not a notification, because the caller has to know when the change is in
    /// effect: Roslyn only applies a setting once it has re-pulled it (D77), and an attached engine
    /// that fired and forgot would race its own <c>getDiagnostics scope: "solution"</c> against the
    /// scope change that call depends on. The host answers when the pull has come back.
    /// </remarks>
    internal const string SetOptionMethod = "claude-roslyn-lsp/setOption";

    /// <summary>
    /// The custom notification an attached MCP engine sends at the start of every tool call (D95).
    /// </summary>
    /// <remarks>
    /// It is what lets the host tell a person's question from bridge traffic. Diagnostic pulls are
    /// not counted as activity, because an attached LSP session sends them in answer to the refreshes
    /// this host fans out — but an MCP <c>getDiagnostics scope: "solution"</c> sends nothing
    /// <em>except</em> a <c>workspace/diagnostic</c> pull, so without this a session whose only
    /// question was a solution-wide diagnostic pass would look idle and be recycled under it. The
    /// message carries nothing; it is counted and swallowed.
    /// </remarks>
    internal const string ActivityMethod = "claude-roslyn-lsp/activity";

    /// <summary>
    /// The custom request an attached MCP engine asks what text Roslyn holds for a document with
    /// (D112): the host's mirror has every client's open documents, the attached engine's has only its
    /// own. Answered here, never forwarded — Roslyn has no such method — with the text, or null when
    /// nobody has the document open.
    /// </summary>
    internal const string DocumentTextMethod = "claude-roslyn-lsp/documentText";

    /// <summary>
    /// The custom notification an attached MCP engine sends before a tool asks anything (D129): the
    /// host sends its pending watched-file batch, with the hand-over of its changed documents, at once.
    /// </summary>
    /// <remarks>
    /// A notification, not a request, and handled before the next message from the same client is
    /// read: everything the flush posts to Roslyn is posted before this returns, so the tool's request
    /// that follows on the same pipe is ordered behind it without a round trip. Never forwarded —
    /// Roslyn has no such method.
    /// </remarks>
    internal const string FlushFileChangesMethod = "claude-roslyn-lsp/flushFileChanges";

    /// <summary>Notifications every attached client is given verbatim.</summary>
    /// <remarks>
    /// Four from Roslyn, and two this host originates itself (D105, D133): the readiness and diagnostics
    /// rules are D89's, and <see cref="BackendChange.Method"/> and <see cref="WorkspaceChange.Method"/> are
    /// here too so that this set stays the one place that says what an attached client sees.
    /// </remarks>
    private static readonly HashSet<string> FannedOut = new(StringComparer.Ordinal)
    {
        "window/logMessage",
        "window/showMessage",
        "workspace/projectInitializationComplete",
        "workspace/diagnostic/refresh",
        BackendChange.Method,
        WorkspaceChange.Method,
    };

    /// <summary>The shortest gap between two <see cref="WorkspaceChange"/> announcements (D133).</summary>
    /// <remarks>
    /// <para>
    /// An editor sends a <c>didChange</c> per keystroke, and one announcement each would put a message on
    /// every attached client's pipe per keystroke. So the first change after a quiet window is announced at
    /// once, and whatever follows inside the window is announced once, when it closes, with the count as it
    /// then stands: at most one announcement per window to each client however fast anybody types, and
    /// the last change of a burst told at most this long after it.
    /// </para>
    /// <para>
    /// The count itself needs no coalescing. Moving it starts nothing — a test run or a workspace pass is
    /// compared with it when the next call comes, and a burst of moves between two calls costs that call
    /// what one move would. A quarter of a second is long against a typist's keystrokes and short against
    /// any model's turn; and an attached engine's flush before a tool call (D129) sends a pending
    /// announcement at once rather than at the window's end.
    /// </para>
    /// </remarks>
    internal static readonly TimeSpan AnnouncementWindow = TimeSpan.FromMilliseconds(250);

    /// <summary>The readiness notification, replayed to a client that attached after the load.</summary>
    private static readonly byte[] ProjectsLoadedNotification =
        JsonRpcErrors.Notification("workspace/projectInitializationComplete", default);

    private readonly Lock _lock = new();
    private readonly List<SharedClient> _clients = [];
    private readonly Dictionary<string, DocumentOwners> _documents = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SharedClient> _partialResults = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _stopping = new();
    private readonly ISharedEngineHost _owner;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;

    private Task? _accepting;
    private int _nextClientId;
    private bool _projectsLoaded;
    private (string State, int? ProcessId, int Recycles)? _lastAnnounced;
    private int _changes;
    private long? _changesAnnouncedAt;
    private bool _announcementDue;
    private WorkspaceChangeKind _announcementKind;
    private ITimer? _announcementTimer;
    private int _disposed;

    /// <summary>Creates a host over an owner's backend. Nothing is accepted until <see cref="Listen"/>.</summary>
    /// <param name="owner">Whichever half of this product launched the Roslyn being shared.</param>
    /// <param name="pipeName">The pipe to accept on, which is what the session file publishes.</param>
    /// <param name="logger">The stderr log. stdout is the protocol channel in both verbs.</param>
    /// <param name="time">The clock <see cref="AnnouncementWindow"/> is measured on; the system's when null.</param>
    internal SharedRoslynHost(ISharedEngineHost owner, string pipeName, ILogger logger, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(pipeName);
        ArgumentNullException.ThrowIfNull(logger);

        _owner = owner;
        _time = time ?? TimeProvider.System;
        _logger = logger;
        PipeName = pipeName;

        _owner.BackendMessage += OnBackendMessage;
        _owner.Recycler.StatusChanged += OnBackendStatusChanged;
        _owner.WorkspaceChanged += Announce;
    }

    /// <summary>The pipe this host accepts on.</summary>
    internal string PipeName { get; }

    /// <summary>
    /// Raised after a client attaches or detaches, so the session file can say how many are (D102).
    /// </summary>
    internal event Action? ClientsChanged;

    /// <summary>How many clients are attached right now. Used by the tests and by <c>doctor</c>.</summary>
    internal int ClientCount
    {
        get
        {
            lock (_lock)
            {
                return _clients.Count;
            }
        }
    }

    /// <summary>
    /// A pipe name unique to this process and this host.
    /// </summary>
    /// <remarks>
    /// The random half is not decoration: a host that is torn down and started again inside one
    /// process — which is what a relaunch after a crash does — would otherwise re-use a name a client
    /// may still be holding, and the new host would inherit the old one's half-closed connections.
    /// </remarks>
    internal static string CreatePipeName() =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"{ServerVersion.Name}-share-{Environment.ProcessId}-{Random.Shared.Next():x8}");

    /// <summary>
    /// Starts accepting on the named pipe, with the first instance created before this returns.
    /// </summary>
    /// <remarks>
    /// Synchronous creation of the first instance is what makes the publish order safe: the session
    /// file is written only after this has returned, so a process that reads the file and connects
    /// cannot arrive before there is something listening.
    /// </remarks>
    internal void Listen()
    {
        var first = CreateServerStream();

        lock (_lock)
        {
            _accepting = Task.Run(() => AcceptLoopAsync(first), CancellationToken.None);
        }

        Log.Listening(_logger, PipeName);
    }

    /// <summary>
    /// Adds one already-connected client.
    /// </summary>
    /// <remarks>
    /// Separate from the accept loop so the tests can attach a client over an in-memory pipe pair,
    /// which is the only way the multiplexing rules can be exercised without two processes and a real
    /// Roslyn between them.
    /// </remarks>
    /// <param name="input">What the host reads from this client.</param>
    /// <param name="output">What the host writes to this client.</param>
    /// <param name="dispose">Releases the transport when the client goes.</param>
    internal void Accept(Stream input, Stream output, Func<ValueTask> dispose)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(dispose);

        SharedClient client;

        lock (_lock)
        {
            client = new SharedClient(++_nextClientId, input, output, dispose, _logger);
            _clients.Add(client);
        }

        Log.Attached(_logger, client.Id, ClientCount);
        client.Pump = Task.Run(() => ServeAsync(client), CancellationToken.None);

        ClientsChanged?.Invoke();
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _owner.BackendMessage -= OnBackendMessage;
        _owner.Recycler.StatusChanged -= OnBackendStatusChanged;
        _owner.WorkspaceChanged -= Announce;
        await _stopping.CancelAsync().ConfigureAwait(false);

        ITimer? announcement;

        lock (_lock)
        {
            announcement = _announcementTimer;
            _announcementTimer = null;
        }

        announcement?.Dispose();

        SharedClient[] clients;

        lock (_lock)
        {
            clients = [.. _clients];
            _clients.Clear();
        }

        foreach (var client in clients)
        {
            // Every attached client sees this as a backend that went away, which is a state its own
            // supervisor already handles: it relaunches, finds no session file or a stale one, and
            // becomes the host itself (D91).
            await client.DisposeAsync().ConfigureAwait(false);
        }

        if (_accepting is { } accepting)
        {
            try
            {
                await accepting.ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is OperationCanceledException or IOException
                                                  or ObjectDisposedException)
            {
            }
        }

        _stopping.Dispose();
        Log.Stopped(_logger, PipeName);
    }

    // ---------------------------------------------------------------------------------------------
    // Accepting
    // ---------------------------------------------------------------------------------------------

    /// <summary>Creates one pipe instance with the same options the Roslyn launcher uses (C8).</summary>
    private NamedPipeServerStream CreateServerStream() =>
        new(
            PipeName,
            PipeDirection.InOut,
            NamedPipeServerStream.MaxAllowedServerInstances,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

    /// <summary>Accepts clients until the host is disposed.</summary>
    private async Task AcceptLoopAsync(NamedPipeServerStream first)
    {
        var server = first;

        while (!_stopping.IsCancellationRequested)
        {
            try
            {
                await server.WaitForConnectionAsync(_stopping.Token).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is OperationCanceledException or IOException
                                                  or ObjectDisposedException)
            {
                await server.DisposeAsync().ConfigureAwait(false);

                if (_stopping.IsCancellationRequested)
                {
                    return;
                }

                Log.AcceptFailed(_logger, exception);

                try
                {
                    server = CreateServerStream();
                    continue;
                }
                catch (IOException create)
                {
                    Log.ListenLost(_logger, PipeName, create.Message);
                    return;
                }
            }

            var accepted = server;
            Accept(accepted, accepted, () => accepted.DisposeAsync());

            try
            {
                server = CreateServerStream();
            }
            catch (IOException exception)
            {
                Log.ListenLost(_logger, PipeName, exception.Message);
                return;
            }
        }

        await server.DisposeAsync().ConfigureAwait(false);
    }

    // ---------------------------------------------------------------------------------------------
    // One attached client
    // ---------------------------------------------------------------------------------------------

    /// <summary>Reads one client's messages until it goes away.</summary>
    private async Task ServeAsync(SharedClient client)
    {
        try
        {
            while (await client.ReadAsync(_stopping.Token).ConfigureAwait(false) is { } body)
            {
                Dispatch(client, body);
            }
        }
        catch (Exception exception) when (exception is LspProtocolException or IOException
                                              or ObjectDisposedException or OperationCanceledException)
        {
            Log.ClientStreamEnded(_logger, client.Id, exception.Message);
        }
        finally
        {
            await DetachAsync(client).ConfigureAwait(false);
        }
    }

    /// <summary>Applies the multiplexing rules to one message from an attached client.</summary>
    private void Dispatch(SharedClient client, byte[] body)
    {
        var info = LspMessageScanner.Scan(body);

        if (info.Kind == LspMessageKind.Invalid)
        {
            Log.ClientSentGarbage(_logger, client.Id);
            return;
        }

        if (info.Kind is LspMessageKind.Response or LspMessageKind.ErrorResponse)
        {
            // The host never asks an attached client anything (rule 4), so nothing can be waiting
            // for this. Dropped rather than forwarded: forwarding it would deliver an answer to
            // Roslyn under an id Roslyn never issued.
            Log.UnexpectedResponse(_logger, client.Id);
            return;
        }

        // C86: a "params": null ends Roslyn's process. An attached session of this binary has already
        // cut it where its own client's bytes entered (AdapterSession), and a request is rebuilt from
        // its params on the way to Roslyn anyway (SharedForwarding); this is for a notification from
        // anything else that reaches the pipe, which is forwarded as it arrived.
        if (info.HasNullParams)
        {
            body = LspMessageScanner.WithoutParams(body, info);
            info = LspMessageScanner.Scan(body);
        }

        var method = info.Method!;
        var isRequest = info.Kind == LspMessageKind.Request;
        var idToken = info.IdToken(body).ToArray();

        // C86's other values, refused as AdapterSession refuses them where its client's bytes enter:
        // a request rebuilt from a string, number or boolean params would carry it to Roslyn intact.
        if (RequestRouter.RefusesParams(info))
        {
            Log.ParamsRefused(_logger, client.Id, method, info.ParamsKind);

            if (isRequest)
            {
                client.Post(JsonRpcErrors.Error(
                    idToken,
                    JsonRpcErrors.InvalidRequest,
                    AdapterSession.RefusedParamsMessage(method)));
            }

            return;
        }

        // D95: an attached client's activity is the host's activity — one clock, so the shared Roslyn
        // is recycled only when everybody using it has been quiet. Stamped before the switch so that
        // an initialize from a new attacher wakes a dormant backend before AnswerInitializeAsync waits
        // on that backend's handshake.
        if (CountsAsActivity(method, isRequest))
        {
            _owner.Recycler.RecordActivity();
        }

        switch (method)
        {
            case "initialize":
                _ = AnswerInitializeAsync(client, idToken);
                return;

            case "initialized":
                return;

            case "shutdown":
                if (isRequest)
                {
                    client.Post(JsonRpcErrors.NullResult(idToken));
                }

                Log.ClientShuttingDown(_logger, client.Id);
                return;

            case "exit":
                _ = DetachAsync(client).AsTask();
                return;

            case "$/cancelRequest":
                if (LspMessageScanner.TryReadCancelRequestId(body, out var cancelled))
                {
                    client.Cancel(cancelled);
                }

                return;

            case "solution/open":
            case "project/open":
                // Rule 7: the workspace is already open. Answering with the readiness notification is
                // what stops a client that attached after the load from holding every request until
                // its own budget runs out.
                Log.OpenSwallowed(_logger, client.Id, method);
                ReplayReadiness(client);
                return;

            case "workspace/didChangeConfiguration":
                // Rule 4's other half: Roslyn asks the host for configuration, so an attached client's
                // idea of the settings can only be applied through setOption, which routes it into
                // the host's own responder.
                Log.ConfigurationDropped(_logger, client.Id);
                return;

            case SetOptionMethod:
                _ = SetOptionAsync(client, body, idToken, isRequest);
                return;

            case ActivityMethod:
                // Counted above, and nothing else: Roslyn has no use for it.
                return;

            case FlushFileChangesMethod:
                // Synchronously, so the request this client sends next is posted behind the flush. A change
                // the flush sent, or one still waiting out the announcement window, is told at once: this
                // client is about to compare its count with what it kept (D133).
                _owner.FlushFileChanges();
                AnnounceIfDue();
                return;

            case DocumentTextMethod:
                if (isRequest)
                {
                    client.Post(JsonRpcErrors.RawResult(idToken, DocumentText(UriOf(body))));
                }

                return;

            case "textDocument/didOpen":
            case "textDocument/didChange":
            case "textDocument/didClose":
            case "textDocument/didSave":
                HandleDocument(client, body, method);
                return;

            default:
                if (isRequest)
                {
                    ForwardGated(client, body, info, idToken);
                }
                else
                {
                    _owner.NotifyBackend(body);

                    // An attached engine's own write (NotifyFilesChangedAsync): a change from anyone is a
                    // change to everyone else's results (D133).
                    if (string.Equals(method, "workspace/didChangeWatchedFiles", StringComparison.Ordinal))
                    {
                        RecordClientChange();
                    }
                }

                return;
        }
    }

    /// <summary>
    /// Whether one attached client's message counts as somebody using the shared Roslyn (D95).
    /// </summary>
    /// <remarks>
    /// <para>
    /// The same three exclusions the host's own client has — <c>shutdown</c>, <c>exit</c> and
    /// <c>$/cancelRequest</c> — and two more that only an attached client sends:
    /// <c>textDocument/diagnostic</c> and <c>workspace/diagnostic</c>. An attached LSP session's
    /// diagnostics bridge sends those in response to the <c>workspace/diagnostic/refresh</c> this host
    /// fans out (D89), and Roslyn sends a refresh whenever background analysis finishes or a project
    /// file changes on disk. Counting the pulls would let Roslyn keep itself awake through its client:
    /// the session goes quiet, the analysis settles, the refresh goes out, the pull comes back, and
    /// the idle clock starts again.
    /// </para>
    /// <para>
    /// Excluding them from the clock does not let them wait for ever: a pull that arrives while the
    /// backend is dormant is held, and a held request wakes it (D96).
    /// </para>
    /// <para>
    /// The pull itself cannot say who sent it — an LSP bridge answering a refresh and an MCP tool
    /// answering a person send the same request — so the MCP engine says so separately, with
    /// <see cref="ActivityMethod"/> at the start of every tool call, which this method counts like
    /// any other message.
    /// </para>
    /// </remarks>
    /// <param name="method">The message's method.</param>
    /// <param name="isRequest">Whether it is a request.</param>
    private static bool CountsAsActivity(string method, bool isRequest) => method switch
    {
        "shutdown" or "exit" or "$/cancelRequest" => false,
        "textDocument/diagnostic" or "workspace/diagnostic" when isRequest => false,
        _ => true,
    };

    /// <summary>Answers an attached client's handshake out of the host's own (rule 1).</summary>
    private async Task AnswerInitializeAsync(SharedClient client, byte[] idToken)
    {
        try
        {
            var result = await _owner.BackendInitializeResultAsync(_stopping.Token).ConfigureAwait(false);

            client.Post(JsonRpcErrors.RawResult(idToken, RenameServer(result)));
            Log.Handshake(_logger, client.Id);

            // D105: a client that attaches after a recycle would otherwise know the backend only from
            // the handshake, which says nothing about how many times it has been replaced.
            client.Post(BackendChange.Build(_owner.Recycler.Status));

            ReplayReadiness(client);
        }
        catch (OperationCanceledException)
        {
            // The host is going away; the client's transport is about to close under it, which is the
            // signal its supervisor acts on.
        }
        catch (Exception exception) when (exception is IOException or JsonException)
        {
            client.Post(JsonRpcErrors.Error(
                idToken,
                JsonRpcErrors.InternalError,
                $"The shared {ServerVersion.Name} host could not report its Roslyn handshake "
                + $"({exception.Message})."));
        }
    }

    /// <summary>
    /// Copies Roslyn's <c>initialize</c> result with <c>serverInfo</c> replaced by this host's.
    /// </summary>
    /// <remarks>
    /// Everything else is written back with <see cref="JsonElement.WriteTo"/>, which reproduces the
    /// sub-tree it was parsed from — so the capability document an attached client sees is the one
    /// Roslyn actually sent, and <c>_roslyn_processId</c> still names the process that holds the
    /// workspace (C45). Only the name changes, and it changes because "which server am I talking to"
    /// is the first line of every log an attached session writes.
    /// </remarks>
    private static byte[] RenameServer(byte[] result)
    {
        var buffer = new ArrayBufferWriter<byte>(result.Length + 128);

        using (var document = JsonDocument.Parse(result))
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();

            if (document.RootElement.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in document.RootElement.EnumerateObject())
                {
                    if (string.Equals(property.Name, "serverInfo", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    property.WriteTo(writer);
                }
            }

            writer.WriteStartObject("serverInfo"u8);
            writer.WriteString(
                "name"u8,
                $"{ServerVersion.Name} shared engine (host process {Environment.ProcessId})");
            writer.WriteString("version"u8, ServerVersion.Value);
            writer.WriteEndObject();

            writer.WriteEndObject();
        }

        return buffer.WrittenSpan.ToArray();
    }

    /// <summary>Tells one client that the workspace is loaded, when it already is.</summary>
    private void ReplayReadiness(SharedClient client)
    {
        bool loaded;

        lock (_lock)
        {
            loaded = _projectsLoaded;
        }

        if (loaded || _owner.Gate.IsOpen)
        {
            client.Post(ProjectsLoadedNotification);
            Log.ReadinessReplayed(_logger, client.Id);
        }
    }

    /// <summary>Holds a request behind the host's gate, then forwards it (rules 2 and 3).</summary>
    private void ForwardGated(SharedClient client, byte[] body, LspMessageInfo info, byte[] idToken)
    {
        var method = info.Method!;
        var cancellation = client.Register(info.Id, _stopping.Token);

        // Registered before the request can reach Roslyn, so not one streamed report can arrive ahead of
        // the route it needs (D126).
        var partialResultToken = PartialResults.TryReadRequestToken(body, out var token) ? token : null;

        if (partialResultToken is not null)
        {
            lock (_lock)
            {
                _partialResults[partialResultToken] = client;
            }
        }

        _owner.Gate.TryHold(info.Id, method, outcome =>
        {
            switch (outcome)
            {
                case GateOutcome.Pass:
                    _ = ForwardAsync(client, body, idToken, info.Id, method, cancellation, partialResultToken);
                    break;

                case GateOutcome.Cancelled:
                    ReleasePartialResults(client, partialResultToken);
                    client.Complete(info.Id);
                    client.Post(JsonRpcErrors.Error(
                        idToken,
                        JsonRpcErrors.RequestCancelled,
                        "The request was cancelled while it was waiting for the shared workspace to load."));
                    break;

                case GateOutcome.Failed:
                default:
                    ReleasePartialResults(client, partialResultToken);
                    client.Complete(info.Id);
                    client.Post(JsonRpcErrors.Error(idToken, JsonRpcErrors.InternalError, _owner.Gate.FailureMessage));
                    break;
            }
        });
    }

    /// <summary>Drops a finished request's partial result route, if it is still that client's.</summary>
    private void ReleasePartialResults(SharedClient client, string? token)
    {
        if (token is null)
        {
            return;
        }

        lock (_lock)
        {
            if (_partialResults.TryGetValue(token, out var owner) && ReferenceEquals(owner, client))
            {
                _partialResults.Remove(token);
            }
        }
    }

    /// <summary>
    /// Forwards one request, and asks again once when the backend died holding it (D74, shared).
    /// </summary>
    /// <remarks>
    /// A backend that dies holding the second try too is not asked a third time, and the client is
    /// answered with the text a direct client gets for the same thing (<see cref="AskAgainAsync"/>).
    /// </remarks>
    /// <remarks>
    /// The same argument as D74 makes over a direct connection: everything an attached client
    /// forwards is a read, the host is about to have a working backend again, and answering
    /// <c>-32603</c> in the gap would put a crash in front of the model as a failed tool call seconds
    /// before the relaunched server could have answered correctly. The retry waits on the gate, which
    /// the owner closes for the relaunch, so nothing is replayed into a corpse or into a server that
    /// has not loaded the solution (C27).
    /// </remarks>
    private async Task ForwardAsync(
        SharedClient client,
        byte[] body,
        byte[] idToken,
        JsonRpcId id,
        string method,
        CancellationTokenSource cancellation,
        string? partialResultToken)
    {
        try
        {
            byte[] reply;

            try
            {
                reply = await _owner.ForwardAsync(body, idToken, cancellation.Token).ConfigureAwait(false);
            }
            catch (IOException) when (!cancellation.IsCancellationRequested)
            {
                Log.Replaying(_logger, client.Id, method);

                reply = await WaitForGateAsync(method, cancellation.Token).ConfigureAwait(false)
                    ? await AskAgainAsync(client, body, idToken, method, cancellation.Token).ConfigureAwait(false)
                    : JsonRpcErrors.Error(idToken, JsonRpcErrors.InternalError, _owner.Gate.FailureMessage);
            }

            client.Post(reply);
        }
        catch (OperationCanceledException)
        {
            client.Post(JsonRpcErrors.Error(
                idToken,
                JsonRpcErrors.RequestCancelled,
                $"'{method}' was cancelled."));
        }
        catch (Exception exception)
        {
            client.Post(JsonRpcErrors.Error(
                idToken,
                exception is RoslynRequestException failure ? failure.Code : JsonRpcErrors.InternalError,
                exception.Message));
        }
        finally
        {
            // After the reply is posted: every report Roslyn streamed came before its response on the one
            // connection, and was routed while the read loop dispatched it (D126).
            ReleasePartialResults(client, partialResultToken);
            client.Complete(id);
            cancellation.Dispose();
        }
    }

    /// <summary>The second and last try at one attached client's request (D74, shared).</summary>
    /// <remarks>
    /// The answer to a second death is D74's "exited twice" text, as a direct session gives it, not
    /// the connection's own message: in the plugin `mcp` hosts and `lsp` attaches, so this is the
    /// text Claude Code's model reads, and it is the one that says what happened and where to look.
    /// </remarks>
    private async Task<byte[]> AskAgainAsync(
        SharedClient client,
        byte[] body,
        byte[] idToken,
        string method,
        CancellationToken cancellationToken)
    {
        try
        {
            return await _owner.ForwardAsync(body, idToken, cancellationToken).ConfigureAwait(false);
        }
        catch (IOException) when (!cancellationToken.IsCancellationRequested)
        {
            Log.NotAskedAgain(_logger, client.Id, method);

            return JsonRpcErrors.Error(idToken, JsonRpcErrors.InternalError, AdapterSession.ExitedTwiceMessage(method));
        }
    }

    /// <summary>Waits for the host's gate to reopen after a relaunch.</summary>
    private Task<bool> WaitForGateAsync(string method, CancellationToken cancellationToken)
    {
        var reopened = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        _owner.Gate.TryHold(JsonRpcId.Absent, method, outcome => reopened.TrySetResult(outcome == GateOutcome.Pass));

        return reopened.Task.WaitAsync(cancellationToken);
    }

    /// <summary>The text the host's mirror holds for a document, as a JSON string, or <c>null</c>.</summary>
    /// <param name="uri">The document, or null when the request named none.</param>
    private byte[] DocumentText(string? uri)
    {
        if (uri is null || _owner.Documents.FindFile(uri)?.Text is not { } text)
        {
            return "null"u8.ToArray();
        }

        var buffer = new System.Buffers.ArrayBufferWriter<byte>(text.Length + 16);

        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStringValue(text);
        }

        return buffer.WrittenSpan.ToArray();
    }

    /// <summary>Applies one attached client's configuration override in the host (rule 4, D90).</summary>
    private async Task SetOptionAsync(SharedClient client, byte[] body, byte[] idToken, bool isRequest)
    {
        string? section = null;
        byte[]? value = null;

        try
        {
            var envelope = JsonSerializer.Deserialize(body, LspJsonContext.Default.RawParamsRequest);

            if (envelope?.Params is { ValueKind: JsonValueKind.Object } parameters
                && parameters.TryGetProperty("section", out var name)
                && name.ValueKind == JsonValueKind.String
                && parameters.TryGetProperty("value", out var raw))
            {
                section = name.GetString();
                value = Encoding.UTF8.GetBytes(raw.GetRawText());
            }
        }
        catch (JsonException)
        {
            // Falls through to the invalid-params answer below.
        }

        if (section is not { Length: > 0 } || value is null)
        {
            Log.BadSetOption(_logger, client.Id);

            if (isRequest)
            {
                client.Post(JsonRpcErrors.Error(
                    idToken,
                    JsonRpcErrors.InvalidParams,
                    $"{SetOptionMethod} needs a 'section' string and a 'value'."));
            }

            return;
        }

        try
        {
            await _owner.SetOptionAsync(section, value, _stopping.Token).ConfigureAwait(false);
            Log.OptionSet(_logger, client.Id, section);

            if (isRequest)
            {
                client.Post(JsonRpcErrors.NullResult(idToken));
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            if (isRequest)
            {
                client.Post(JsonRpcErrors.Error(idToken, JsonRpcErrors.InternalError, exception.Message));
            }
        }
    }

    // ---------------------------------------------------------------------------------------------
    // Document ownership (rule 6)
    // ---------------------------------------------------------------------------------------------

    /// <summary>Applies the ref-counting rules to one document notification.</summary>
    private void HandleDocument(SharedClient client, byte[] body, string method)
    {
        var uri = UriOf(body);

        if (uri is not { Length: > 0 })
        {
            Log.DocumentUnreadable(_logger, client.Id, method);
            return;
        }

        switch (method)
        {
            case "textDocument/didOpen":
                OpenDocument(client, body, uri);
                return;

            case "textDocument/didChange":
                // Always forwarded, and always mirrored. The text on disk is shared between the two
                // processes and the last writer wins; mirroring is what makes the other client's next
                // pull see it, and what makes a Roslyn relaunch replay it (D57).
                _owner.Documents.Change(body);
                _owner.NotifyBackend(body);
                RecordDocumentChange(method, uri, null);
                return;

            case "textDocument/didClose":
                CloseDocument(client, body, uri);
                return;

            case "textDocument/didSave":
            default:
                _owner.NotifyBackend(body);
                RecordDocumentChange(method, uri, null);
                return;
        }
    }

    /// <summary>
    /// Counts one attached client's document notification that has reached Roslyn, when it changed what
    /// Roslyn answers from or what a build reads (D133).
    /// </summary>
    /// <param name="method">The notification's method.</param>
    /// <param name="uri">The document.</param>
    /// <param name="text">For an open the text it opened with, for a close the text Roslyn held until then.</param>
    private void RecordDocumentChange(string method, string uri, string? text)
    {
        if (WorkspaceChange.Counts(method, uri, text))
        {
            RecordClientChange();
        }
    }

    /// <summary>
    /// An attached client changed what Roslyn answers from: the owner counts it, and every attached client
    /// is told (D133).
    /// </summary>
    private void RecordClientChange()
    {
        _owner.RecordClientChange();
        Announce(WorkspaceChangeKind.Text);
    }

    /// <summary>Forwards <c>didOpen</c> only when nobody had the document open already.</summary>
    private void OpenDocument(SharedClient client, byte[] body, string uri)
    {
        bool forward;

        lock (_lock)
        {
            if (!_documents.TryGetValue(uri, out var entry))
            {
                entry = new DocumentOwners();
                _documents[uri] = entry;
            }

            // "The host itself has it open" is asked before this open is mirrored, and it excludes
            // documents this ledger opened on an attached client's behalf — otherwise the mirror
            // entry we are about to write would make every later close look like the host's.
            var hostOwns = !entry.Shared && _owner.Documents.Find(uri) is not null;

            forward = entry.Clients.Count == 0 && !hostOwns;
            entry.Shared |= forward;
            entry.Clients.Add(client.Id);
            client.Documents.Add(uri);
        }

        if (forward)
        {
            var opened = _owner.Documents.Open(body);
            _owner.NotifyBackend(body);
            RecordDocumentChange("textDocument/didOpen", uri, opened?.Text);
        }

        Log.DocumentOpened(_logger, client.Id, uri, forward);
    }

    /// <summary>Forwards <c>didClose</c> only when the last owner let go.</summary>
    private void CloseDocument(SharedClient client, byte[] body, string uri)
    {
        bool forward;

        lock (_lock)
        {
            client.Documents.Remove(uri);

            if (!_documents.TryGetValue(uri, out var entry) || !entry.Clients.Remove(client.Id))
            {
                return;
            }

            forward = entry.Clients.Count == 0 && entry.Shared;

            if (entry.Clients.Count == 0)
            {
                _documents.Remove(uri);
            }
        }

        if (forward)
        {
            // Read before the mirror lets go: a close changes something only if what Roslyn held was not
            // the disk's (D133).
            var held = _owner.Documents.Find(uri)?.Text;

            _owner.Documents.Close(body);
            _owner.NotifyBackend(body);
            RecordDocumentChange("textDocument/didClose", uri, held);
        }

        Log.DocumentClosed(_logger, client.Id, uri, forward);
    }

    /// <summary>Closes everything one client still had open, as if it had said so itself.</summary>
    private void ReleaseDocuments(SharedClient client)
    {
        string[] open;

        lock (_lock)
        {
            open = [.. client.Documents];
        }

        foreach (var uri in open)
        {
            // A didClose for a client that went away without sending one.
            CloseDocument(client, DocumentMirror.BuildDidClose(uri), uri);
        }
    }

    /// <summary>Reads a document notification's URI, treating anything unreadable as absent.</summary>
    private static string? UriOf(byte[] body)
    {
        try
        {
            var envelope = JsonSerializer.Deserialize(body, LspJsonContext.Default.RawParamsNotification);

            return envelope?.Params.ValueKind == JsonValueKind.Object
                ? envelope.Params.Deserialize(LspJsonContext.Default.TextDocumentParams)?.TextDocument?.Uri
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // ---------------------------------------------------------------------------------------------
    // Fan-out (rule 5)
    // ---------------------------------------------------------------------------------------------

    /// <summary>Decides whether one Roslyn message reaches the attached clients, and in what form.</summary>
    private void OnBackendMessage(byte[] body)
    {
        var info = LspMessageScanner.Scan(body);

        if (string.Equals(info.Method, "$/progress", StringComparison.Ordinal))
        {
            RoutePartialResult(body);
            return;
        }

        if (info.Method is not { } method || !FannedOut.Contains(method))
        {
            return;
        }

        if (string.Equals(method, "workspace/projectInitializationComplete", StringComparison.Ordinal))
        {
            lock (_lock)
            {
                _projectsLoaded = true;
            }
        }

        // A request becomes a notification: the host owes Roslyn the answer and has already given it,
        // and an attached client that received the request form would answer a second time under an
        // id its own connection never issued.
        Broadcast(info.Kind == LspMessageKind.Request ? JsonRpcErrors.Notification(method, default) : body);
    }

    /// <summary>
    /// The owner's backend changed: forget that the workspace was loaded, and tell the attached
    /// clients who is behind the pipe now (D105).
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>The reset is the bug this fixes.</b> <c>_projectsLoaded</c> used to be set by the first
    /// <c>projectInitializationComplete</c> and never cleared, so a client attaching while the backend
    /// was being relaunched — after a crash, or now after a recycle — was told the workspace was
    /// loaded, opened its own gate, and forwarded requests that the reload then answered empty
    /// (C27). Cleared whenever the backend is anything but running, it is set again by the reloaded
    /// workspace's own notification, which is fanned out like the first one was.
    /// </para>
    /// <para>
    /// Announced only when the state, the process or the recycle count actually moved: the status
    /// also changes when a baseline is taken, and an attached client has nothing to do about that.
    /// </para>
    /// </remarks>
    private void OnBackendStatusChanged(BackendStatus status)
    {
        (string State, int? ProcessId, int Recycles) announced = (status.StateName, status.ProcessId, status.Recycles);
        bool changed;

        lock (_lock)
        {
            if (status.Phase != BackendPhase.Running)
            {
                _projectsLoaded = false;
            }

            changed = _lastAnnounced != announced;
            _lastAnnounced = announced;
        }

        if (changed)
        {
            // Through the same filter as Roslyn's own notifications, so the fan-out list stays the
            // one place that decides what an attached client sees.
            OnBackendMessage(BackendChange.Build(status));
        }
    }

    /// <summary>
    /// Sends a streamed result to the one client whose request asked for it, and nowhere else (D126).
    /// </summary>
    /// <remarks>
    /// Never fanned out: a report under another client's token is an answer to a question this client
    /// did not ask, and an attached engine drops a token it does not know anyway. A token nobody holds —
    /// the host's own work-done progress, a pass the owner runs itself — is the owner's business and has
    /// already been handled by it.
    /// </remarks>
    private void RoutePartialResult(byte[] body)
    {
        if (!PartialResults.TryReadProgressToken(body, out var token))
        {
            return;
        }

        SharedClient? client;

        lock (_lock)
        {
            _partialResults.TryGetValue(token, out client);
        }

        client?.Post(body);
    }

    /// <summary>
    /// Tells every attached client that what Roslyn answers from has changed, or only what a build reads, at
    /// most once per <see cref="AnnouncementWindow"/> (D133).
    /// </summary>
    /// <remarks>
    /// <para>
    /// The first change after a quiet window goes at once; one inside it is announced when the window
    /// closes, with the count as it then stands. Two announcements can cross on their way out, which costs
    /// nothing: a client moves its own count once per announcement and reads no order into the numbers.
    /// </para>
    /// <para>
    /// An announcement held for a window carries a change to the text if any of the changes it gathered was
    /// one, and is a disk-only one otherwise: a write on disk to an open document must never reach an
    /// attached engine as a change to the text, which would throw away the workspace pass and the Razor
    /// answers it keeps for nothing (D133).
    /// </para>
    /// </remarks>
    /// <param name="kind">What the change reached.</param>
    private void Announce(WorkspaceChangeKind kind)
    {
        byte[] body;

        lock (_lock)
        {
            _changes++;

            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            if (_announcementDue)
            {
                _announcementKind = WorkspaceChange.Merge(_announcementKind, kind);
                return;
            }

            var since = _changesAnnouncedAt is { } last ? _time.GetElapsedTime(last) : AnnouncementWindow;

            if (since < AnnouncementWindow)
            {
                _announcementDue = true;
                _announcementKind = kind;
                _announcementTimer ??= _time.CreateTimer(
                    static state => ((SharedRoslynHost) state!).AnnounceIfDue(),
                    this,
                    Timeout.InfiniteTimeSpan,
                    Timeout.InfiniteTimeSpan);

                _announcementTimer.Change(AnnouncementWindow - since, Timeout.InfiniteTimeSpan);
                return;
            }

            body = TakeAnnouncementLocked(kind);
        }

        // Through the same filter as Roslyn's own notifications, as BackendChange is.
        OnBackendMessage(body);
    }

    /// <summary>Sends the announcement a window is holding back, if there is one, now.</summary>
    private void AnnounceIfDue()
    {
        byte[] body;

        lock (_lock)
        {
            if (!_announcementDue || Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            _announcementDue = false;
            _announcementTimer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            body = TakeAnnouncementLocked(_announcementKind);
        }

        OnBackendMessage(body);
    }

    /// <summary>Renders the count as it stands and starts the next window, with the lock held.</summary>
    /// <param name="kind">What the changes the announcement carries reached.</param>
    private byte[] TakeAnnouncementLocked(WorkspaceChangeKind kind)
    {
        _changesAnnouncedAt = _time.GetTimestamp();
        return WorkspaceChange.Build(_changes, kind);
    }

    /// <summary>Sends one message to every attached client.</summary>
    private void Broadcast(byte[] body)
    {
        SharedClient[] clients;

        lock (_lock)
        {
            if (_clients.Count == 0)
            {
                return;
            }

            clients = [.. _clients];
        }

        foreach (var client in clients)
        {
            client.Post(body);
        }
    }

    // ---------------------------------------------------------------------------------------------
    // Detaching
    // ---------------------------------------------------------------------------------------------

    /// <summary>Removes one client and gives Roslyn back whatever only that client was holding.</summary>
    private async ValueTask DetachAsync(SharedClient client)
    {
        bool removed;

        lock (_lock)
        {
            removed = _clients.Remove(client);
        }

        if (!removed)
        {
            return;
        }

        ReleaseDocuments(client);

        lock (_lock)
        {
            foreach (var token in _partialResults.Where(route => ReferenceEquals(route.Value, client)).Select(route => route.Key).ToArray())
            {
                _partialResults.Remove(token);
            }
        }

        client.CancelAll();

        await client.DisposeAsync().ConfigureAwait(false);

        Log.Detached(_logger, client.Id, ClientCount);
        ClientsChanged?.Invoke();
    }

    /// <summary>Who has one document open, and whether Roslyn has it because of them.</summary>
    private sealed class DocumentOwners
    {
        /// <summary>The attached clients holding it.</summary>
        internal HashSet<int> Clients { get; } = [];

        /// <summary>
        /// Whether the <c>didOpen</c> Roslyn is holding came from this ledger rather than from the
        /// host's own client — which is what decides whether a <c>didClose</c> may be forwarded.
        /// </summary>
        internal bool Shared { get; set; }
    }

    /// <summary>Source-generated log methods (CA1873).</summary>
    private static partial class Log
    {
        [LoggerMessage(
            EventId = 5400,
            Level = LogLevel.Information,
            Message = "Sharing this Roslyn: listening for attached clients on pipe {PipeName}.")]
        internal static partial void Listening(ILogger logger, string pipeName);

        [LoggerMessage(
            EventId = 5401,
            Level = LogLevel.Information,
            Message = "Client {ClientId} attached to the shared Roslyn; {Count} attached now.")]
        internal static partial void Attached(ILogger logger, int clientId, int count);

        [LoggerMessage(
            EventId = 5402,
            Level = LogLevel.Information,
            Message = "Client {ClientId} detached; {Count} attached now.")]
        internal static partial void Detached(ILogger logger, int clientId, int count);

        [LoggerMessage(
            EventId = 5403,
            Level = LogLevel.Debug,
            Message = "Answered client {ClientId}'s initialize from this host's own handshake.")]
        internal static partial void Handshake(ILogger logger, int clientId);

        [LoggerMessage(
            EventId = 5404,
            Level = LogLevel.Debug,
            Message = "Client {ClientId} attached after the workspace had loaded; replaying " +
                      "workspace/projectInitializationComplete so its readiness gate opens.")]
        internal static partial void ReadinessReplayed(ILogger logger, int clientId);

        [LoggerMessage(
            EventId = 5405,
            Level = LogLevel.Debug,
            Message = "Client {ClientId} sent {Method}; the shared workspace is already open, so it was " +
                      "answered rather than forwarded.")]
        internal static partial void OpenSwallowed(ILogger logger, int clientId, string method);

        [LoggerMessage(
            EventId = 5406,
            Level = LogLevel.Debug,
            Message = "Client {ClientId} opened {Uri} (forwarded to Roslyn: {Forwarded}).")]
        internal static partial void DocumentOpened(ILogger logger, int clientId, string uri, bool forwarded);

        [LoggerMessage(
            EventId = 5407,
            Level = LogLevel.Debug,
            Message = "Client {ClientId} closed {Uri} (forwarded to Roslyn: {Forwarded}).")]
        internal static partial void DocumentClosed(ILogger logger, int clientId, string uri, bool forwarded);

        [LoggerMessage(
            EventId = 5408,
            Level = LogLevel.Debug,
            Message = "Client {ClientId} set the Roslyn option {Section} through the shared host.")]
        internal static partial void OptionSet(ILogger logger, int clientId, string section);

        [LoggerMessage(
            EventId = 5409,
            Level = LogLevel.Warning,
            Message = "Client {ClientId} sent a claude-roslyn-lsp/setOption without a section and a value.")]
        internal static partial void BadSetOption(ILogger logger, int clientId);

        [LoggerMessage(
            EventId = 5410,
            Level = LogLevel.Debug,
            Message = "Client {ClientId} sent workspace/didChangeConfiguration; the host owns the " +
                      "configuration Roslyn asks for, so it was dropped (use claude-roslyn-lsp/setOption).")]
        internal static partial void ConfigurationDropped(ILogger logger, int clientId);

        [LoggerMessage(
            EventId = 5411,
            Level = LogLevel.Debug,
            Message = "Client {ClientId} is shutting down; it is detaching, and the shared Roslyn stays up.")]
        internal static partial void ClientShuttingDown(ILogger logger, int clientId);

        [LoggerMessage(
            EventId = 5412,
            Level = LogLevel.Debug,
            Message = "The connection to client {ClientId} ended ({Reason}).")]
        internal static partial void ClientStreamEnded(ILogger logger, int clientId, string reason);

        [LoggerMessage(
            EventId = 5413,
            Level = LogLevel.Warning,
            Message = "Discarding a message from client {ClientId} that is not a JSON-RPC message.")]
        internal static partial void ClientSentGarbage(ILogger logger, int clientId);

        [LoggerMessage(
            EventId = 5414,
            Level = LogLevel.Debug,
            Message = "Client {ClientId} answered a request the host never asked it; dropped.")]
        internal static partial void UnexpectedResponse(ILogger logger, int clientId);

        [LoggerMessage(
            EventId = 5415,
            Level = LogLevel.Warning,
            Message = "A document notification from client {ClientId} ({Method}) had no readable URI.")]
        internal static partial void DocumentUnreadable(ILogger logger, int clientId, string method);

        [LoggerMessage(
            EventId = 5416,
            Level = LogLevel.Information,
            Message = "The Roslyn backend went away while client {ClientId}'s '{Method}' was in flight; " +
                      "it will be asked again once the relaunched workspace has loaded (D74).")]
        internal static partial void Replaying(ILogger logger, int clientId, string method);

        [LoggerMessage(EventId = 5417, Level = LogLevel.Debug, Message = "Accepting a shared client failed.")]
        internal static partial void AcceptFailed(ILogger logger, Exception exception);

        [LoggerMessage(
            EventId = 5418,
            Level = LogLevel.Warning,
            Message = "The shared host can no longer accept on {PipeName} ({Reason}); processes that " +
                      "attach from now on will launch their own Roslyn instead.")]
        internal static partial void ListenLost(ILogger logger, string pipeName, string reason);

        [LoggerMessage(
            EventId = 5420,
            Level = LogLevel.Warning,
            Message = "Client {ClientId}'s {Method} carried a {Kind} 'params', which Roslyn exits on; refused (C86).")]
        internal static partial void ParamsRefused(ILogger logger, int clientId, string method, JsonTokenType kind);

        [LoggerMessage(
            EventId = 5421,
            Level = LogLevel.Warning,
            Message = "The Roslyn backend went away again while client {ClientId}'s '{Method}' was in flight; " +
                      "answered with an error rather than asked a third time (D74).")]
        internal static partial void NotAskedAgain(ILogger logger, int clientId, string method);

        [LoggerMessage(EventId = 5419, Level = LogLevel.Information, Message = "Stopped sharing on {PipeName}.")]
        internal static partial void Stopped(ILogger logger, string pipeName);
    }
}