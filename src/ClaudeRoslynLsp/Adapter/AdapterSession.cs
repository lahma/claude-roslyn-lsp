using System.Text.Json;

using ClaudeRoslynLsp.Adapter.Recycling;
using ClaudeRoslynLsp.Adapter.Sharing;
using ClaudeRoslynLsp.Cli;
using ClaudeRoslynLsp.Configuration;
using ClaudeRoslynLsp.Protocol;

using Microsoft.Extensions.Logging;

namespace ClaudeRoslynLsp.Adapter;

/// <summary>
/// One <c>lsp</c> session: a client on one side, a Roslyn backend on the other, and the mediation
/// between them.
/// </summary>
/// <remarks>
/// <para>
/// <b>The adapter terminates both sessions</b> rather than relaying one. It is a server to Claude
/// and a client to Roslyn, and the two handshakes are independent: Claude's <c>initialize</c> is
/// answered from a capability document written here, immediately, while the backend is still being
/// launched; Roslyn's is sent later with a document authored for Roslyn. A byte relay with patches
/// applied in flight cannot do that — it has to wait for one side before it can answer the other,
/// and it has no state of its own to answer registrations, configuration or progress out of, all of
/// which the client refuses.
/// </para>
/// <para>
/// <b>Everything else crosses as bytes.</b> A navigation request and its answer are forwarded with
/// exactly one change: the JSON-RPC id token, replaced by a three-segment copy
/// (<see cref="LspMessageScanner"/>). That is what keeps this repository out of the business of
/// modelling Roslyn's result shapes — the opaque <c>data</c> on a call-hierarchy item or a code
/// action (C18, C24) round-trips because nothing here ever looks inside it.
/// </para>
/// <para>
/// <b>Two read loops, two single writers.</b> Each side has one reader and one
/// <see cref="OutboundQueue"/>; shared state lives in the small components this class composes
/// (<see cref="IdMap"/>, <see cref="ReadinessGate"/>, <see cref="DocumentMirror"/>,
/// <see cref="RegistrationTracker"/>), each of which owns its own <see cref="Lock"/>. The session's
/// own two mutable fields — the connected endpoint and whether shutdown was requested — are guarded
/// here.
/// </para>
/// </remarks>
internal sealed partial class AdapterSession : IAdapterChannel, ISharedEngineHost, IRecycleTarget, IAsyncDisposable
{
    /// <summary>How long <c>shutdown</c> waits for Roslyn to answer before answering the client anyway.</summary>
    /// <remarks>
    /// Five seconds, and then the client is answered regardless. A client that asked to shut down is
    /// entitled to an answer; a backend that will not acknowledge one is going to be killed in a
    /// moment either way, and holding the client's shutdown open is how an editor comes to hang on
    /// quit.
    /// </remarks>
    internal static readonly TimeSpan ShutdownWait = TimeSpan.FromSeconds(5);

    /// <summary>How long <c>exit</c> waits for the backend process to actually go.</summary>
    internal static readonly TimeSpan ExitWait = TimeSpan.FromSeconds(3);

    /// <summary>How many times one client request is re-held for a relaunched backend (D74).</summary>
    /// <remarks>
    /// Once. A request in flight when Roslyn dies is most likely a bystander, and replaying it is how
    /// the model never sees the crash. One still in flight at the <em>next</em> death, after its
    /// replay, is most likely the cause — C86's message killed every relaunch it was replayed into —
    /// and a third go would spend the crash budget (D57) on it and leave every later request refused.
    /// </remarks>
    internal const int MaxReplays = 1;

    private readonly Lock _stateLock = new();
    private readonly ClientEndpoint _client;
    private readonly IRoslynConnectionFactory _factory;
    private readonly ClaudeRoslynLspOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;

    private readonly IdMap _serverBound = new();
    private readonly IdMap _clientBound = new();
    private readonly DocumentMirror _mirror;
    private readonly RegistrationTracker _registrations;
    private readonly ConfigurationResponder _configuration;
    private readonly ProgressTracker _progress;
    private readonly ReadinessGate _gate;
    private readonly ServerRequestHandler _serverHandler;
    private readonly WorkspaceOpener _opener;
    private readonly RoslynSupervisor _supervisor;
    private readonly DiagnosticsBridge? _diagnostics;
    private readonly FileWatchBridge? _watching;
    private readonly BackendRecycler _recycler;
    private readonly GeneratedDocuments? _generated;
    private readonly bool _watchFiles;

    private TaskCompletionSource<byte[]> _handshake =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private ServerEndpoint? _server;
    private ServerEndpoint? _retired;
    private Task? _backendTask;
    private Task? _serverPump;
    private bool _shutdownRequested;
    private bool _stopping;
    private int _failureShown;
    private int _generation;
    private int? _recyclingGeneration;
    private int? _wakeGeneration;
    private int _wakeFailures;
    private int? _hostBackendProcessId;
    private int _processMismatchLogged;

    /// <summary>Creates a session over the client's streams.</summary>
    /// <param name="clientInput">The client's messages arrive here.</param>
    /// <param name="clientOutput">The adapter's messages leave here.</param>
    /// <param name="factory">What connects to the backend.</param>
    /// <param name="options">The environment configuration.</param>
    /// <param name="resolveSolution">
    /// Where the solution path comes from. The v1 implementation reads
    /// <c>CLAUDE_ROSLYN_LSP_SOLUTION</c>; WP3's discovery replaces it without touching this class.
    /// </param>
    /// <param name="time">The clock, so the readiness timeout is testable.</param>
    /// <param name="logger">The stderr log. Never the client's stream.</param>
    /// <param name="selectWorkspace">
    /// What to open, when discovery has already decided. Null falls back to
    /// <paramref name="resolveSolution"/>'s single path, which is what the mediation's own tests
    /// drive the session with.
    /// </param>
    /// <param name="sampleMemory">
    /// Measures a process by the idle policy's metric (D100). Null measures the real process; the
    /// tests pass a function, because a real Roslyn's memory is not something a test can arrange.
    /// </param>
    /// <param name="readMachineMemory">
    /// Measures the machine for the low-memory rule (D134). Null switches the rule off, which is what the
    /// scripted backends and the tests want: neither may behave differently on a busy machine.
    /// </param>
    /// <param name="compactor">What asks the child to give memory back before a recycle (D101).</param>
    /// <param name="generatedDocuments">
    /// What turns a generated document a navigation answer names into a file the client can read
    /// (D120), over <c>&lt;home&gt;/generated</c>. Null leaves such an answer as Roslyn gave it, which is
    /// what the mediation's own tests drive the session with, so that none of them writes into a real
    /// home.
    /// </param>
    internal AdapterSession(
        Stream clientInput,
        Stream clientOutput,
        IRoslynConnectionFactory factory,
        ClaudeRoslynLspOptions options,
        Func<string?> resolveSolution,
        TimeProvider time,
        ILogger logger,
        Func<WorkspaceSelection>? selectWorkspace = null,
        Func<int, long?>? sampleMemory = null,
        Func<MachineMemory?>? readMachineMemory = null,
        IBackendCompactor? compactor = null,
        GeneratedDocuments? generatedDocuments = null)
    {
        ArgumentNullException.ThrowIfNull(factory);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(resolveSolution);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(logger);

        _factory = factory;
        _options = options;
        _time = time;
        _logger = logger;
        _watchFiles = options.FileWatcher;

        _client = new ClientEndpoint(clientInput, clientOutput, logger);
        _mirror = new DocumentMirror(logger);
        _registrations = new RegistrationTracker(logger);
        _progress = new ProgressTracker(logger);
        _supervisor = new RoslynSupervisor(time, logger);

        _generated = generatedDocuments;

        if (options.Diagnostics)
        {
            _diagnostics = new DiagnosticsBridge(_mirror, this, options, time, logger);
        }
        else
        {
            Log.DiagnosticsOff(logger);
        }

        // The scope is raised only when the opt-in mode is on, and only for the compiler (C14).
        // Deciding it here rather than inside the responder keeps the one expensive setting tied to
        // the one feature that needs it.
        _configuration = new ConfigurationResponder(
            options.RoslynOptionsJson,
            logger,
            fullSolutionCompilerScope: _diagnostics?.WorkspaceMode ?? false);

        _gate = new ReadinessGate(
            time,
            TimeSpan.FromSeconds(options.ReadyTimeoutSeconds),
            logger,
            notice => _client.Log(LogMessageType.Info, $"{ServerVersion.Name}: {notice}"));

        _serverHandler = new ServerRequestHandler(_registrations, _configuration, _progress, _gate, logger);

        _opener = new WorkspaceOpener(
            selectWorkspace ?? (() => WorkspaceSelection.FromPath(resolveSolution())),
            logger,
            explanation => _client.Log(LogMessageType.Info, $"{ServerVersion.Name}: {explanation}"));

        if (_watchFiles)
        {
            // The root is passed as a delegate: this constructor runs before the client has sent
            // initialize, so there is no root yet (and reading one here watches nothing, silently).
            _watching = new FileWatchBridge(() => WorkspaceRootPath, _mirror, this, time, logger);
            _watching.ProjectFilesChanged += () => _diagnostics?.OnProjectFilesChanged();
            _registrations.Changed += () => _watching.Schedule(_registrations.Watchers);

            // D133: a write on disk to an open document is not Roslyn's to hear of (D56), but an MCP engine
            // attached to this session's Roslyn builds from the disk; the host tells it, as that kind.
            _watching.OpenDocumentChangedOnDisk += _ => WorkspaceChanged?.Invoke(WorkspaceChangeKind.Disk);
        }
        else
        {
            Log.WatcherOff(logger);
        }

        _gate.Opened += OnGateOpened;
        _serverHandler.RefreshRequested += method => _diagnostics?.OnRefreshRequested(method);

        // The idle policy (D96). Every request held while the backend is dormant is a request for it
        // back, whoever sent it, so the gate's signal is the activity clock's too.
        _recycler = new BackendRecycler(
            time,
            RecyclePolicy.From(options),
            this,
            sampleMemory ?? BackendMemory.PolicyBytes,
            readMachineMemory,
            compactor ?? NoBackendCompactor.Instance,
            logger);

        _gate.HeldWhileDormant += _recycler.RecordActivity;

        // D100: a workspace that finished loading after its budget ran out gets its baseline then,
        // rather than one sampled mid-load at the timeout.
        _gate.LoadedLate += _recycler.OnWorkspaceLoaded;

        // D105: when this session is attached, the host says so when its Roslyn is replaced.
        _serverHandler.BackendChanged += OnHostBackendChanged;
    }

    /// <summary>The readiness gate, exposed for tests and for WP4's bridges.</summary>
    internal ReadinessGate Gate => _gate;

    /// <summary>The document mirror, exposed for WP4's crash recovery.</summary>
    internal DocumentMirror Documents => _mirror;

    /// <summary>What Roslyn has registered for, exposed for WP4's diagnostics and watch bridges.</summary>
    internal RegistrationTracker Registrations => _registrations;

    /// <summary>The table that answers Roslyn's requests, exposed for WP4's refresh subscription.</summary>
    internal ServerRequestHandler ServerRequests => _serverHandler;

    /// <summary>The pull-to-push diagnostics bridge, or null when it is switched off.</summary>
    internal DiagnosticsBridge? Diagnostics => _diagnostics;

    /// <summary>The filesystem watch bridge, or null when it is switched off.</summary>
    internal FileWatchBridge? Watching => _watching;

    /// <summary>What decides whether a dead backend gets another go.</summary>
    internal RoslynSupervisor Supervisor => _supervisor;

    /// <summary>The idle policy, exposed for the tests and for the shared host (D95).</summary>
    internal BackendRecycler Recycler => _recycler;

    /// <inheritdoc />
    bool IAdapterChannel.BackendConnected => Server is not null;

    /// <inheritdoc />
    ReadinessState IAdapterChannel.Readiness => _gate.State;

    /// <inheritdoc />
    string? IAdapterChannel.WorkspaceRoot => WorkspaceRootPath;

    /// <summary>The client's workspace root as a local path, or null when it sent none usable.</summary>
    private string? WorkspaceRootPath
    {
        get
        {
            if (_client.RootUri is not { Length: > 0 } uri
                || !Uri.TryCreate(uri, UriKind.Absolute, out var parsed)
                || !parsed.IsFile)
            {
                return null;
            }

            try
            {
                return Path.GetFullPath(parsed.LocalPath);
            }
            catch (Exception exception) when (exception is ArgumentException or PathTooLongException
                                                  or NotSupportedException)
            {
                return null;
            }
        }
    }

    /// <summary>Runs the session until <c>exit</c>, end of stream, or a framing failure.</summary>
    /// <param name="cancellationToken">Cancels the read loop.</param>
    /// <returns>The process exit code.</returns>
    internal async Task<int> RunAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            while (true)
            {
                var body = await _client.ReadAsync(cancellationToken).ConfigureAwait(false);

                if (body is null)
                {
                    // The client closed the stream without saying goodbye — an editor that was
                    // killed is the ordinary cause. Treated exactly like `exit`, and the
                    // specification's rule about whether `shutdown` came first is what decides
                    // whether that was orderly.
                    Log.ClientClosed(_logger);
                    return ExitCode;
                }

                if (await DispatchClientAsync(body, cancellationToken).ConfigureAwait(false) is { } exitCode)
                {
                    return exitCode;
                }
            }
        }
        catch (LspProtocolException exception)
        {
            // Unrecoverable by construction: once framing is lost there is no way to find the start
            // of the next message, so continuing would answer garbage rather than nothing.
            Log.ClientNotFramed(_logger, exception);
            return CliDispatcher.ExitFailure;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return ExitCode;
        }
        finally
        {
            await StopAsync().ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);

        _diagnostics?.Dispose();
        _watching?.Dispose();
        _gate.Dispose();

        if (_server is { } server)
        {
            await server.DisposeAsync().ConfigureAwait(false);
        }

        await _client.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>The exit code the specification prescribes for wherever the loop happens to end.</summary>
    private int ExitCode
    {
        get
        {
            lock (_stateLock)
            {
                return _shutdownRequested ? CliDispatcher.ExitSuccess : CliDispatcher.ExitFailure;
            }
        }
    }

    /// <summary>The connected backend, or null when there is not one.</summary>
    private ServerEndpoint? Server
    {
        get
        {
            lock (_stateLock)
            {
                return _server;
            }
        }
    }

    // -----------------------------------------------------------------------------------------
    // Client -> adapter
    // -----------------------------------------------------------------------------------------

    /// <summary>Handles one client message, returning an exit code when it was the last one.</summary>
    /// <param name="body">The raw message.</param>
    /// <param name="cancellationToken">Cancels the awaited shutdown handshake.</param>
    private async Task<int?> DispatchClientAsync(byte[] body, CancellationToken cancellationToken)
    {
        var info = LspMessageScanner.Scan(body);

        if (info.Kind == LspMessageKind.Invalid)
        {
            // Well framed, badly written. The frame boundary is still known, so this is answerable
            // and the connection survives it — under a null id, because there was no readable one.
            Log.ClientSentGarbage(_logger);
            _client.Post(JsonRpcErrors.Error(default, JsonRpcErrors.ParseError, "The message body is not a JSON-RPC message."));
            return null;
        }

        if (info.Kind is LspMessageKind.Response or LspMessageKind.ErrorResponse)
        {
            CompleteClientResponse(body, info);
            return null;
        }

        // C86: a "params": null ends Roslyn's process, and the D74 replay would end every relaunch
        // the same way. Cut here, where the client's bytes enter and before anything routes, mirrors,
        // holds or forwards them, so every path below — a shared host's pipe included, whose attached
        // sessions run this same code — only ever sees the message without it.
        if (info.HasNullParams)
        {
            body = LspMessageScanner.WithoutParams(body, info);
            info = LspMessageScanner.Scan(body);
            Log.NullParamsRemoved(_logger, info.Method ?? string.Empty);
        }

        // C86's other values — a string, a number, a boolean — end Roslyn the same way and cannot be
        // cut without changing the question, so the message stops here rather than costing two
        // restarts and the crash budget (D74, D57).
        if (RequestRouter.RefusesParams(info))
        {
            var refused = info.Kind == LspMessageKind.Request;

            Log.ParamsRefused(_logger, info.Method!, info.ParamsKind, refused ? "answered -32600" : "dropped");

            if (refused)
            {
                _client.Post(JsonRpcErrors.Error(
                    info.IdToken(body),
                    JsonRpcErrors.InvalidRequest,
                    RefusedParamsMessage(info.Method!)));
            }

            return null;
        }

        var method = info.Method!;

        // D95: the activity stamp, and the place a dormant backend is woken from. After the two
        // short-circuits on purpose — a response is the client answering Roslyn, not asking it — and
        // before routing, so a document notification counts exactly as a request does.
        if (CountsAsActivity(method))
        {
            _recycler.RecordActivity();
        }

        switch (RequestRouter.Route(method, info.Kind == LspMessageKind.Request))
        {
            case ClientRoute.AnswerLocally:
                return await AnswerLocallyAsync(body, info, method, cancellationToken).ConfigureAwait(false);

            case ClientRoute.Cancel:
                CancelClientRequest(body);
                return null;

            case ClientRoute.Document:
                HandleDocumentNotification(body, method);
                return null;

            case ClientRoute.Gated:
                HoldOrForward(body, info);
                return null;

            case ClientRoute.Forward:
                if (string.Equals(method, "workspace/didChangeConfiguration", StringComparison.Ordinal))
                {
                    UpdateConfigurationFrom(body);
                }

                ForwardNotificationToServer(body, method);
                return null;

            case ClientRoute.Drop:
            default:
                Log.DroppedClientMessage(_logger, method);
                return null;
        }
    }

    /// <summary>Whether one client message counts as somebody using the backend (D95).</summary>
    /// <remarks>
    /// Everything does except three. <c>shutdown</c> and <c>exit</c> end the session, and waking a
    /// dormant Roslyn to shut it down again would be a whole load spent on a goodbye. A
    /// <c>$/cancelRequest</c> is the client giving up on something, which is the opposite of using
    /// it.
    /// </remarks>
    /// <param name="method">The message's method.</param>
    private static bool CountsAsActivity(string method) =>
        method is not ("shutdown" or "exit" or "$/cancelRequest");

    /// <summary>The four methods the adapter answers out of its own state.</summary>
    private async Task<int?> AnswerLocallyAsync(
        byte[] body,
        LspMessageInfo info,
        string method,
        CancellationToken cancellationToken)
    {
        switch (method)
        {
            case "initialize":
                _client.Post(_client.AcceptInitialize(body, info));
                _configuration.UpdateClientSettings(_client.InitializationOptions);
                _serverHandler.ClientAppliesEdits = _client.SupportsApplyEdit;
                _serverHandler.WorkspaceFolders = ResolveWorkspaceFolders();
                Log.Initialized(_logger, _client.RootUri ?? "(no root)", _client.SupportsApplyEdit);
                return null;

            case "initialized":
                StartBackend(cancellationToken);
                return null;

            case "shutdown":
                await ShutdownBackendAsync(cancellationToken).ConfigureAwait(false);

                lock (_stateLock)
                {
                    _shutdownRequested = true;
                }

                _client.Post(JsonRpcErrors.NullResult(info.IdToken(body)));
                return null;

            case "exit":
            default:
                var exitCode = ExitCode;
                await ExitBackendAsync(cancellationToken).ConfigureAwait(false);

                Log.Exiting(
                    _logger,
                    exitCode,
                    exitCode == CliDispatcher.ExitSuccess
                        ? "shutdown was requested first"
                        : "no shutdown was requested");

                return exitCode;
        }
    }

    /// <summary>Queues a request behind the readiness gate, or forwards it at once.</summary>
    /// <param name="body">The client's message.</param>
    /// <param name="info">Its scan.</param>
    /// <param name="replays">How many times it has already been re-held for a relaunch (D74).</param>
    private void HoldOrForward(byte[] body, LspMessageInfo info, int replays = 0)
    {
        _gate.TryHold(info.Id, info.Method!, outcome =>
        {
            switch (outcome)
            {
                case GateOutcome.Pass:
                    ForwardRequestToServer(body, info, replays);
                    break;

                case GateOutcome.Cancelled:
                    _client.Post(JsonRpcErrors.Error(
                        info.IdToken(body),
                        JsonRpcErrors.RequestCancelled,
                        "The request was cancelled while it was waiting for the workspace to load."));
                    break;

                case GateOutcome.Failed:
                default:
                    _client.Post(JsonRpcErrors.Error(
                        info.IdToken(body),
                        JsonRpcErrors.InternalError,
                        _gate.FailureMessage));
                    break;
            }
        });
    }

    /// <summary>Forwards one request under a fresh id, or refuses it when there is no backend.</summary>
    private void ForwardRequestToServer(byte[] body, LspMessageInfo info, int replays)
    {
        if (Server is not { } server)
        {
            _client.Post(JsonRpcErrors.Error(
                info.IdToken(body),
                JsonRpcErrors.InternalError,
                _gate.State == ReadinessState.Failed
                    ? _gate.FailureMessage
                    : $"{ServerVersion.Name} lost its Roslyn backend while this request was in flight."));

            return;
        }

        // The body is kept with the pending entry: a backend that dies while this is in flight is
        // relaunched, and the request is then sent again under a fresh id rather than refused (D74).
        var outboundId = _serverBound.Forward(info.Id, info.IdToken(body), info.Method!, body, replays);

        // D120: a request about a materialised file names the generated document Roslyn knows. Mapped
        // here, after the gate, rather than before it, so a replay maps the client's bytes afresh against
        // whatever the relaunched backend has been asked about since.
        if (_generated?.MapRequest(body) is { } mapped)
        {
            server.Post(LspMessageScanner.RewriteId(mapped, LspMessageScanner.Scan(mapped), IdMap.TokenFor(outboundId)));
            return;
        }

        server.Post(LspMessageScanner.RewriteId(body, info, IdMap.TokenFor(outboundId)));
    }

    /// <summary>Forwards a notification once the backend can accept one.</summary>
    private void ForwardNotificationToServer(byte[] body, string method)
    {
        if (Server is { } server && _gate.NotificationsAllowed)
        {
            server.Post(body);
            return;
        }

        // Roslyn refuses everything before its own initialize is answered, so a notification sent
        // now would be lost with no error. Document notifications are the exception and are handled
        // by the mirror, which replays them; the rest are one-shot facts the client will resend.
        Log.NotificationTooEarly(_logger, method);
    }

    /// <summary>Records a document notification in the mirror, then forwards it if it can.</summary>
    /// <remarks>
    /// The order is deliberate: mirror, then forward, then tell the diagnostics bridge. The bridge
    /// posts its pull onto the same outbound queue, which is FIFO with a single writer, so Roslyn
    /// always has the document before it is asked about it.
    /// </remarks>
    private void HandleDocumentNotification(byte[] body, string method)
    {
        // D120: a materialised generated document is Roslyn's own text. Opening it would add a
        // misc-files copy beside the generated one (C28), and an edit to it is an edit to a read-only
        // copy nobody reads back; requests about it reach Roslyn under the generated URI instead.
        if (_generated?.IsGeneratedDocumentNotification(body) == true)
        {
            Log.GeneratedDocumentNotification(_logger, method);
            return;
        }

        // Before anything reads the text: the mirror, Roslyn, and through a shared host every other
        // client all have to see one document, and the client's mark is not part of it (C67).
        body = DocumentMirror.WithoutByteOrderMark(body, method);

        // D133: the text a close lets go of, read before the mirror does, and only when a shared host is
        // listening for changes.
        var held = WorkspaceChanged is not null
                   && string.Equals(method, "textDocument/didClose", StringComparison.Ordinal)
                   && UriOf(body) is { } closing
            ? _mirror.Find(closing)?.Text
            : null;

        string? uri = null;
        string? opened = null;

        switch (method)
        {
            case "textDocument/didOpen":
                var document = _mirror.Open(body);
                uri = document?.Uri;
                opened = document?.Text;
                break;

            case "textDocument/didChange":
                uri = _mirror.Change(body)?.Uri;
                break;

            case "textDocument/didClose":
                uri = _mirror.Close(body);
                break;

            case "textDocument/didSave":
                // Not a mirror event — a save changes the disk, not the buffer — but it is the
                // strongest signal an agent gives that it wants to know whether the file compiles.
                uri = UriOf(body);
                break;

            default:
                break;
        }

        if (Server is { } server && _gate.NotificationsAllowed)
        {
            server.Post(body);
            NotifyDiagnostics(method, uri);
            AnnounceDocumentChange(method, uri, opened ?? held);
            return;
        }

        NotifyDiagnostics(method, uri);

        // Not queued as raw bytes: the mirror already holds the latest text, and replaying one
        // didOpen per document is both smaller and correct in the case a queue gets wrong — three
        // edits before the backend was up become one didOpen at the third text.
        Log.DocumentBuffered(_logger, method, _mirror.Count);
    }

    /// <summary>
    /// Tells a shared host listening on this session that the client's document notification, now at
    /// Roslyn, changed what it answers from or what a build reads (D133).
    /// </summary>
    /// <remarks>
    /// A session attached to another process's Roslyn has no host listening — the host it is attached to
    /// judges the notification when it arrives there — so this costs nothing unless this session hosts.
    /// </remarks>
    /// <param name="method">The notification's method.</param>
    /// <param name="uri">The document.</param>
    /// <param name="text">For an open the text it opened with, for a close the text Roslyn held until then.</param>
    private void AnnounceDocumentChange(string method, string? uri, string? text)
    {
        if (WorkspaceChanged is { } changed && WorkspaceChange.Counts(method, uri, text))
        {
            changed(WorkspaceChangeKind.Text);
        }
    }

    /// <summary>Tells the diagnostics bridge what the client just did to a document.</summary>
    private void NotifyDiagnostics(string method, string? uri)
    {
        if (_diagnostics is null || uri is not { Length: > 0 })
        {
            return;
        }

        switch (method)
        {
            case "textDocument/didOpen":
                _diagnostics.OnDidOpen(uri);
                break;

            case "textDocument/didChange":
                _diagnostics.OnDidChange(uri);
                break;

            case "textDocument/didSave":
                _diagnostics.OnDidSave(uri);
                break;

            case "textDocument/didClose":
                _diagnostics.OnDidClose(uri);
                break;

            default:
                break;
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

    /// <summary>Stores a <c>didChangeConfiguration</c>'s settings for the configuration responder.</summary>
    private void UpdateConfigurationFrom(byte[] body)
    {
        try
        {
            var notification = JsonSerializer.Deserialize(body, LspJsonContext.Default.RawParamsNotification);

            if (notification?.Params.ValueKind == JsonValueKind.Object)
            {
                _configuration.UpdateClientSettings(notification.Params);
            }
        }
        catch (JsonException)
        {
            Log.ConfigurationUnreadable(_logger);
        }
    }

    /// <summary>Cancels a held request, or maps the cancellation through to Roslyn.</summary>
    private void CancelClientRequest(byte[] body)
    {
        if (!LspMessageScanner.TryReadCancelRequestId(body, out var id))
        {
            return;
        }

        // The gate first: a held request has never reached Roslyn, so cancelling it there would
        // name an id Roslyn has never seen. Answering it -32800 here is what the client is waiting
        // for, and it is the only way the queue does not keep growing.
        if (_gate.TryCancel(id))
        {
            return;
        }

        if (_serverBound.TryResolveOutboundId(id, out var outboundId) && Server is { } server)
        {
            server.Post(RoslynResponses.BuildCancelRequest(outboundId));
        }
    }

    /// <summary>Routes the client's answer to a request Roslyn asked it.</summary>
    private void CompleteClientResponse(byte[] body, LspMessageInfo info)
    {
        if (!info.Id.TryGetInt32(out var outboundId)
            || !_clientBound.TryComplete(outboundId, out var pending)
            || pending.OriginalIdToken is null)
        {
            Log.UnmatchedResponse(_logger, "the client", info.Id);
            return;
        }

        Server?.Post(LspMessageScanner.RewriteId(body, info, pending.OriginalIdToken));
    }

    // -----------------------------------------------------------------------------------------
    // Backend lifecycle
    // -----------------------------------------------------------------------------------------

    /// <summary>Connects to the backend and drives its handshake, on its own task.</summary>
    private void StartBackend(CancellationToken cancellationToken)
    {
        int generation;

        lock (_stateLock)
        {
            if (_backendTask is not null)
            {
                return;
            }

            generation = _generation;
        }

        // Before the connect is started rather than inside it, so the process id the handshake
        // reports can never be overwritten by a "launching" that arrived late.
        _recycler.OnLaunching();
        _recycler.Start();

        lock (_stateLock)
        {
            if (_backendTask is not null)
            {
                return;
            }

            _gate.Start();
            _backendTask = Task.Run(() => ConnectAsync(generation, cancellationToken), CancellationToken.None);
        }
    }

    /// <summary>Whether a connect attempt is still the one this session is waiting on.</summary>
    /// <remarks>
    /// The whole reason the generation exists. A backend that dies <em>during</em> its own handshake
    /// produces two things at once: the pump's <see cref="OnBackendGone"/>, which decides to
    /// relaunch, and the abandoned <c>initialize</c> wait, which throws. Without this check the
    /// second one races the first and fails a session the supervisor had just decided to save — and
    /// it wins often enough on a loaded machine to be a real failure, not a theoretical one.
    /// </remarks>
    /// <param name="generation">The generation the attempt was started under.</param>
    private bool IsCurrentAttempt(int generation)
    {
        lock (_stateLock)
        {
            return _generation == generation;
        }
    }

    /// <summary>The whole backend startup: connect, initialize, replay, open the workspace.</summary>
    /// <param name="generation">Which connect attempt this is, so a superseded one stays quiet.</param>
    /// <param name="cancellationToken">Cancels the connection and the handshake.</param>
    private async Task ConnectAsync(int generation, CancellationToken cancellationToken)
    {
        ServerEndpoint server;

        try
        {
            Log.Connecting(_logger, _factory.Description);
            var connection = await _factory.ConnectAsync(cancellationToken).ConfigureAwait(false);
            server = new ServerEndpoint(connection, _logger);
        }
        catch (Exception exception) when (!BackendStartFailure.IsCancellation(exception, cancellationToken))
        {
            // Only the session's own cancellation is not a failure. A download that timed out is a
            // cancellation too, one nobody here asked for (C71), and it is reported like any other
            // start that failed (D51) rather than left to hold every request for the whole budget.
            FailIfCurrent(
                generation,
                $"the backend could not be started ({BackendStartFailure.Describe(exception)})",
                exception,
                server: null);

            return;
        }

        // D98: whatever the previous backend registered was registered by a process that has gone,
        // under ids the new one will never send an unregistration for. The new one registers its own
        // during its startup, which is the only set that is true.
        _registrations.Clear();

        // D120: so is every generated document id the previous backend minted (C69).
        _generated?.Forget();

        ServerEndpoint? retired;

        lock (_stateLock)
        {
            if (_stopping || _generation != generation)
            {
                // A relaunch that raced the session's own teardown, or an attempt a newer one has
                // already replaced. Nothing here may adopt it, or the child outlives the adapter
                // holding a whole solution in memory.
                _ = server.DisposeAsync().AsTask();
                return;
            }

            _server = server;
            _serverPump = Task.Run(() => PumpServerAsync(server), CancellationToken.None);

            retired = _retired;
            _retired = null;
        }

        if (retired is not null)
        {
            // D98: released only now that a successor exists. For a shared host this order is the
            // whole point — the wrapper withdraws the session file when the *current* connection is
            // disposed, and the factory's generation moved on when the successor connected, so this
            // disposal releases the dead process's handles and nothing else.
            await retired.DisposeAsync().ConfigureAwait(false);
        }

        var budget = TimeSpan.FromSeconds(_options.ReadyTimeoutSeconds);

        try
        {
            var completion = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
            var initializeId = _serverBound.Register("initialize", completion);

            server.Post(ServerEndpoint.BuildInitialize(
                IdMap.TokenFor(initializeId),
                _client.RootUri,
                _client.WorkspaceFolders,
                _watchFiles));

            // The same budget the readiness gate spends, spent earlier: a backend that has not
            // answered initialize inside it is not going to load a solution inside it either.
            var result = await completion.Task.WaitAsync(budget, _time, cancellationToken).ConfigureAwait(false);

            LogBackendIdentity(result);

            // The idle policy measures C45's process when it is the child this session launched, and
            // compacts only then (D100, D101); an attached session's backend is another process's
            // child, which that process measures and decides about itself.
            ReportLaunched(server, result);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || cancellationToken.IsCancellationRequested)
        {
            // The message names the exception rather than only the budget: the wait also ends when
            // the backend went away underneath it, and "did not answer within 120 s" said 40 ms
            // after a launch is a sentence that sends the reader looking in the wrong place.
            FailIfCurrent(
                generation,
                exception is TimeoutException
                    ? $"Roslyn did not answer initialize within {budget.TotalSeconds:0} s"
                    : $"the Roslyn handshake failed ({exception.Message})",
                exception,
                server);

            return;
        }

        server.Post(ServerEndpoint.BuildInitialized());
        _gate.MarkRoslynInitialized();

        // Anything the client opened while the backend was starting. One didOpen per document at
        // its latest text — the same primitive WP4's crash recovery uses.
        foreach (var replay in _mirror.BuildReplay())
        {
            server.Post(replay);
        }

        var open = _opener.Build();
        _gate.WorkspaceDescription = open.Description;

        if (open.Notification is { } notification)
        {
            server.Post(notification);
        }

        if (!open.OpensSomething)
        {
            // Nothing will ever send projectInitializationComplete, so holding requests would be a
            // hang. Misc-files mode is degraded, not broken (C28), and the log said so.
            _gate.MarkProjectsLoaded();
        }
    }

    /// <summary>Reads Roslyn's messages until the connection ends.</summary>
    private async Task PumpServerAsync(ServerEndpoint server)
    {
        try
        {
            while (true)
            {
                var body = await server.ReadAsync(CancellationToken.None).ConfigureAwait(false);

                if (body is null)
                {
                    break;
                }

                DispatchServer(server, body);
            }
        }
        catch (Exception exception) when (exception is LspProtocolException or IOException or ObjectDisposedException)
        {
            Log.BackendStreamFailed(_logger, exception);
        }
        finally
        {
            OnBackendGone(server);
        }
    }

    /// <summary>Handles one message from Roslyn.</summary>
    private void DispatchServer(ServerEndpoint server, byte[] body)
    {
        var info = LspMessageScanner.Scan(body);

        if (info.Kind == LspMessageKind.Invalid)
        {
            Log.BackendSentGarbage(_logger);
            return;
        }

        if (info.Kind is LspMessageKind.Response or LspMessageKind.ErrorResponse)
        {
            CompleteServerResponse(body, info);
            return;
        }

        _serverHandler.Handle(
            body,
            info,
            answer: message => server.Post(message),
            forward: outbound => ForwardServerMessageToClient(outbound, info.Kind == LspMessageKind.Request));

        // The shared host, when this process is one, filters its fan-out out of this stream (D89).
        // Raised after the table has run, so a request Roslyn is waiting on has already been answered
        // by the one process that owes it an answer.
        BackendMessage?.Invoke(body);
    }

    /// <summary>Routes an answer from Roslyn back to whoever asked the question.</summary>
    private void CompleteServerResponse(byte[] body, LspMessageInfo info)
    {
        if (!info.Id.TryGetInt32(out var outboundId)
            || !_serverBound.TryComplete(outboundId, out var pending))
        {
            Log.UnmatchedResponse(_logger, "Roslyn", info.Id);
            return;
        }

        if (pending.Completion is { } completion)
        {
            RoslynResponses.Complete(body, info, pending.Method, completion);
            return;
        }

        if (info.Kind == LspMessageKind.Response
            && _generated is { } generated
            && GeneratedDocuments.Applies(pending.Method)
            && GeneratedDocuments.Mentions(body))
        {
            // Not awaited: the text is fetched from Roslyn, and its answer arrives on this very loop.
            _ = MaterializeThenPostAsync(generated, body, info, pending);
            return;
        }

        if (info.Kind == LspMessageKind.Response && CallHierarchyDeduplicator.Applies(pending.Method))
        {
            _client.Post(DeduplicateCallHierarchy(body, pending));
            return;
        }

        _client.Post(LspMessageScanner.RewriteId(body, info, pending.OriginalIdToken!));
    }

    /// <summary>
    /// Answers the client once every generated document a navigation answer names is a file it can
    /// read (D120, C69).
    /// </summary>
    /// <remarks>
    /// The second result this adapter rewrites, after call hierarchy's de-duplication (D58), and it
    /// composes with it: the duplicates go first, so a document named once per framework is fetched
    /// once. <b>The answer is always posted.</b> A failure the component expects costs a location inside
    /// <see cref="GeneratedDocuments"/>; anything else — a writer or path bug, a session stopping under
    /// it, an edit nobody has made yet — is caught here and the answer goes out as Roslyn sent it, after
    /// the id rewrite. Nothing awaits this task, so an exception that escaped it would leave the client's
    /// request unanswered for ever: a hang, which is worse than the unreadable location it was avoiding.
    /// </remarks>
    private async Task MaterializeThenPostAsync(
        GeneratedDocuments generated,
        byte[] body,
        LspMessageInfo info,
        PendingRequest pending)
    {
        var outbound = LspMessageScanner.RewriteId(body, info, pending.OriginalIdToken!);

        try
        {
            if (CallHierarchyDeduplicator.Applies(pending.Method))
            {
                outbound = DeduplicateCallHierarchy(body, pending);
            }

            using var document = JsonDocument.Parse(outbound);

            if (document.RootElement.TryGetProperty("result", out var result)
                && await generated.MaterializeAsync(result, ((IAdapterChannel) this).AskAsync).ConfigureAwait(false) is { } rewritten)
            {
                outbound = JsonRpcErrors.RawResult(pending.OriginalIdToken!, rewritten);
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Log.MaterializationFailed(_logger, pending.Method, exception);
        }

        _client.Post(outbound);
    }

    /// <summary>
    /// Rewrites a call-hierarchy answer without its per-target-framework duplicates (C24).
    /// </summary>
    /// <remarks>
    /// One of the two places the adapter rewrites a <em>result</em> rather than an id (D120 is the
    /// other), and it is worth the exception. A multi-targeted project reports every call once per
    /// framework, which an agent reads as several distinct call sites: it reports the wrong number of
    /// callers, and a walk down the tree does every branch twice. Reserialisation is confined to the array itself — each
    /// surviving entry is copied verbatim, opaque <c>data</c> and all — and an answer with nothing to
    /// remove keeps its original bytes.
    /// </remarks>
    private byte[] DeduplicateCallHierarchy(byte[] body, PendingRequest pending)
    {
        var info = LspMessageScanner.Scan(body);

        try
        {
            using var document = JsonDocument.Parse(body);

            if (document.RootElement.TryGetProperty("result", out var result)
                && CallHierarchyDeduplicator.Deduplicate(pending.Method, result) is { } reduced)
            {
                if (_logger.IsEnabled(LogLevel.Debug))
                {
                    var before = result.GetArrayLength();
                    Log.Deduplicated(_logger, pending.Method, before);
                }

                return JsonRpcErrors.RawResult(pending.OriginalIdToken!, reduced);
            }
        }
        catch (JsonException exception)
        {
            Log.DeduplicationFailed(_logger, pending.Method, exception);
        }

        return LspMessageScanner.RewriteId(body, info, pending.OriginalIdToken!);
    }

    /// <summary>Forwards a Roslyn-originated message to the client, minting an id for a request.</summary>
    private void ForwardServerMessageToClient(byte[] body, bool isRequest)
    {
        if (!isRequest)
        {
            _client.Post(body);
            return;
        }

        // Roslyn's id would collide with the client's own counter exactly as the client's would
        // collide with Roslyn's, so the same treatment applies mirrored.
        var info = LspMessageScanner.Scan(body);

        if (!info.HasIdToken)
        {
            _client.Post(body);
            return;
        }

        var outboundId = _clientBound.Forward(info.Id, info.IdToken(body), info.Method ?? string.Empty);
        _client.Post(LspMessageScanner.RewriteId(body, info, IdMap.TokenFor(outboundId)));
    }

    /// <summary>
    /// The backend is gone: re-hold what can be replayed, fail what cannot, and decide about a
    /// relaunch.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>A client request that was in flight is re-held, not refused (D74).</b> The gate is closed
    /// <em>before</em> the drain, and every forwarded request that still has its original bytes goes
    /// back into it in arrival order — so a relaunch that succeeds answers them from the reloaded
    /// workspace under the ids the client is still waiting on, and the client never learns that
    /// anything happened. Refusing them with <c>-32603</c>, which is what this did, made a crash
    /// visible to the model as a failed tool call for no reason: the adapter was about to have a
    /// working backend again, and every request it forwards is a read.
    /// </para>
    /// <para>
    /// <b>Once (D74, amended 2026-12-06).</b> A request already re-held once, and in flight again at
    /// this death, is answered <see cref="ExitedTwiceMessage"/> instead: C86's message killed every
    /// relaunch it was replayed into until the supervisor gave up and the session refused everything.
    /// A bystander replayed beside it and still unanswered at the second death is answered the same
    /// way, because nothing here can tell the two apart.
    /// </para>
    /// <para>
    /// Adapter-originated requests still fail. Each of them — a diagnostic pull, a handshake — is
    /// re-issued on the adapter's own schedule once the workspace is back, and a pull replayed
    /// against a reloaded server would be answered from a result id that died with the old one.
    /// </para>
    /// <para>
    /// When the supervisor gives up there is nothing to replay into, so the held requests are
    /// released as <see cref="GateOutcome.Failed"/> — <c>-32603</c> with a <c>doctor</c> hint, which
    /// is the state a user can act on.
    /// </para>
    /// <para>
    /// <b>A recycle is not a crash (D99).</b> When the backend that went is the one an idle recycle
    /// was stopping — the flag is tagged with its generation and read in the same lock block as
    /// everything else here — the supervisor is not asked anything and nothing is relaunched: the
    /// gate is already dormant, and the next request wakes it. A backend that dies after the wake is
    /// a different generation, so it is a crash with the whole budget in front of it.
    /// </para>
    /// </remarks>
    /// <param name="server">The endpoint whose read loop ended.</param>
    private void OnBackendGone(ServerEndpoint server)
    {
        bool stopping;
        bool recycling;
        int generation;

        lock (_stateLock)
        {
            var current = ReferenceEquals(_server, server);
            stopping = _stopping;

            if (!current && !stopping)
            {
                // The read loop of a backend this session has already let go of — a recycle whose
                // stream would not end and was retired by hand. Everything below was done then.
                return;
            }

            if (current)
            {
                _server = null;
            }

            recycling = !stopping && _recyclingGeneration == _generation;
            _recyclingGeneration = null;

            if (current)
            {
                // D98: kept until a successor exists, or until the session's own teardown, rather than
                // disposed here. Disposing a shared host's current connection withdraws its session
                // file and closes every attached client's pipe, which is right for a session that is
                // ending and wrong for one that is about to relaunch — and never disposing it, which
                // is what this used to do, leaked a process handle per relaunch.
                _retired = server;
            }

            // Bumped here, before the drain, and that ordering is the whole point. The drain is
            // what faults an in-flight handshake, so a connect attempt whose backend has just died
            // is superseded from this instant — bumping it later (say, in the Restart branch) leaves
            // a window in which the abandoned attempt reports a failure, is still "current", and
            // fails a session the supervisor is in the middle of saving.
            generation = stopping ? _generation : ++_generation;
        }

        if (recycling)
        {
            OnRecycledBackendGone();
            return;
        }

        var attempt = 0;

        var decision = stopping
            ? RestartDecision.Expected
            : _supervisor.Decide(stopping: false, out attempt);

        if (decision == RestartDecision.Restart)
        {
            // Closed before anything is drained. A request re-held into an open gate would be
            // forwarded straight back into the backend that has just died, and a request arriving
            // in the gap must not reach one that has not loaded the solution either — that answer
            // would be empty and successful (C27), which is the failure the gate exists to prevent.
            _gate.MarkRestarting();
            _diagnostics?.Reset();

            lock (_stateLock)
            {
                // A relaunched Roslyn is a different process with a different _roslyn_processId
                // (C45), so a client attaching from now on must be told about the new one.
                _handshake = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }

        var pending = _serverBound.DrainAll();
        var replayed = 0;

        foreach (var request in pending)
        {
            if (request.Completion is { } completion)
            {
                completion.TrySetException(new IOException("The Roslyn backend closed the connection."));
                continue;
            }

            if (request.OriginalIdToken is not { } token || stopping)
            {
                continue;
            }

            if (decision == RestartDecision.Restart && request.Body is { } body)
            {
                if (request.Replays >= MaxReplays)
                {
                    // In flight at this death and at the one before it: likely the cause (C86), and
                    // a third go would cost the session. The one crash the model is told about.
                    Log.ReplayRefused(_logger, request.Method, request.Replays + 1);
                    _client.Post(JsonRpcErrors.Error(
                        token,
                        JsonRpcErrors.InternalError,
                        ExitedTwiceMessage(request.Method)));
                    continue;
                }

                HoldOrForward(body, LspMessageScanner.Scan(body), request.Replays + 1);
                replayed++;
                continue;
            }

            // Nothing is coming back for this one. Silence would leave the client waiting forever;
            // an answer, even a refusal, lets it move on.
            _client.Post(JsonRpcErrors.Error(
                token,
                JsonRpcErrors.InternalError,
                $"The Roslyn backend exited while '{request.Method}' was in flight."));
        }

        if (stopping)
        {
            return;
        }

        Log.BackendGone(_logger, pending.Count, replayed);

        switch (decision)
        {
            case RestartDecision.Restart:
                _client.Log(
                    LogMessageType.Info,
                    $"{ServerVersion.Name}: the Roslyn backend exited; relaunching it "
                    + $"(attempt {attempt} of {RoslynSupervisor.MaxRestarts}). Requests are held "
                    + "until the workspace has loaded again.");

                _recycler.OnLaunching();
                _ = Task.Run(() => ConnectAsync(generation, CancellationToken.None), CancellationToken.None);
                break;

            case RestartDecision.GiveUp:
            default:
                Fail(RoslynSupervisor.GiveUpReason, exception: null);
                break;
        }
    }

    /// <summary>The answer to a request in flight at two deaths of the backend in a row (D74).</summary>
    /// <remarks>
    /// The one place a crash reaches the model, so it says what happened, why the request was not
    /// sent again, that the session carries on, and where the reason is: Roslyn writes its own last
    /// words to stderr (C86's are an unhandled exception), which the adapter relays to its log.
    /// </remarks>
    /// <param name="method">The request's method.</param>
    internal static string ExitedTwiceMessage(string method) =>
        $"The Roslyn backend exited twice while answering '{method}', so {ServerVersion.Name} did not send "
        + "it a third time: the request itself is the likely cause. Other requests are answered by the "
        + $"relaunched backend. Run `{ServerVersion.Name} doctor`, and read the server's stderr log, for why "
        + "Roslyn exited.";

    /// <summary>
    /// The answer to a request whose <c>params</c> is a string, a number or a boolean (C86).
    /// </summary>
    /// <param name="method">The request's method.</param>
    internal static string RefusedParamsMessage(string method) =>
        $"'{method}' was not sent to Roslyn: its 'params' is neither an object nor an array, which "
        + "JSON-RPC 2.0 (section 4) and LSP 3.17 require when the member is present, and Roslyn exits on "
        + "any other value. Send an object or an array, or leave 'params' out.";

    /// <summary>
    /// The backend an idle recycle was stopping has gone: leave everything dormant (D96, D99).
    /// </summary>
    /// <remarks>
    /// The same drain as a crash, with one difference that matters. A client request that was in
    /// flight — one that passed the gate in the instant before it closed — is re-held exactly as D74
    /// re-holds it, but into a <em>dormant</em> gate: holding it is what asks for the backend back, so
    /// the request that raced the recycle is also the one that undoes it, and it is answered from the
    /// relaunched workspace under the id the client is still waiting on.
    /// </remarks>
    private void OnRecycledBackendGone()
    {
        lock (_stateLock)
        {
            // A client that attaches while this is dormant waits for the relaunched backend's own
            // handshake, which carries the new _roslyn_processId (C45), rather than the corpse's.
            _handshake = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        var pending = _serverBound.DrainAll();
        var rehold = 0;

        foreach (var request in pending)
        {
            if (request.Completion is { } completion)
            {
                completion.TrySetException(new IOException("The Roslyn backend was stopped because the session is idle."));
                continue;
            }

            if (request.OriginalIdToken is not null && request.Body is { } body)
            {
                // A recycle is a stop this session asked for, not a death the request may have caused,
                // so it neither spends nor resets the request's replay (D74).
                HoldOrForward(body, LspMessageScanner.Scan(body), request.Replays);
                rehold++;
            }
        }

        Log.Recycled(_logger, rehold);
    }

    /// <summary>The gate opened, or gave up. Either way the bridges stop waiting.</summary>
    private void OnGateOpened(ReadinessState state)
    {
        if (state is ReadinessState.ProjectsLoaded or ReadinessState.LoadTimedOut)
        {
            _diagnostics?.OnProjectsLoaded();

            // The registrations arrived while the solution was loading; this is the first moment
            // they are complete enough to be worth standing watchers up for.
            _watching?.Schedule(_registrations.Watchers);

            // The idle clock's baseline is due a minute from now — when the workspace really loaded;
            // after a timeout it waits for LoadedLate instead (D100).
            _recycler.OnWorkspaceReady(loaded: state == ReadinessState.ProjectsLoaded);

            lock (_stateLock)
            {
                _wakeGeneration = null;
                _wakeFailures = 0;
            }
        }
    }

    /// <summary>
    /// The host this session is attached to replaced its Roslyn, or changed what it is doing (D105).
    /// </summary>
    /// <remarks>
    /// The result ids the diagnostics bridge holds are tokens in the memory of a process that may have
    /// gone (D57), so they are forgotten every time. And when the host reports a <em>new</em> Roslyn
    /// running, every open document is pulled again, as this session's own gate opening would have:
    /// that gate never closes while the host reloads, so without this the diagnostics published before
    /// a host recycle would stand until the next edit.
    /// </remarks>
    private void OnHostBackendChanged()
    {
        _diagnostics?.Reset();

        if (_serverHandler.HostBackend is not { State: BackendStatus.RunningState, ProcessId: { } processId })
        {
            return;
        }

        bool replaced;

        lock (_stateLock)
        {
            replaced = _hostBackendProcessId is { } previous && previous != processId;
            _hostBackendProcessId = processId;
        }

        if (replaced)
        {
            // D120: a new Roslyn behind the host minted new document ids (C69).
            _generated?.Forget();
        }

        if (replaced && _gate.IsOpen)
        {
            _diagnostics?.OnProjectsLoaded();
        }
    }

    /// <summary>Tells the idle policy which process to measure, and whether it may be compacted.</summary>
    private void ReportLaunched(ServerEndpoint server, JsonElement result)
    {
        if (server.Connection.Attached)
        {
            // The host's Roslyn, whose C45 id crosses the pipe verbatim (D88): what a later
            // backendChanged is compared against to tell a reload from a status change (D105).
            lock (_stateLock)
            {
                _hostBackendProcessId = RoslynResponses.ProcessIdOf(result);
            }

            _recycler.OnLaunched(null, compactable: false);
            return;
        }

        var announced = RoslynResponses.ProcessIdOf(result);
        var launched = server.Connection.LaunchedProcessId;
        var (processId, compactable, mismatch) = BackendRecycler.ChooseProcess(announced, launched);

        if (mismatch && Interlocked.Exchange(ref _processMismatchLogged, 1) == 0)
        {
            Log.ProcessMismatch(_logger, announced ?? 0, launched ?? 0);
        }

        _recycler.OnLaunched(processId, compactable);
    }

    /// <summary>
    /// Records a startup failure and refuses everything that was waiting.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>The adapter stays alive.</b> Every reason this is reached is ordinary — an offline laptop,
    /// a machine with no .NET 10 runtime, a proxy serving HTML where a nupkg should be, a hash that
    /// does not match the pin — and a process that exits over one leaves its client with a dead pipe
    /// and no channel to be told why, because stdout <em>is</em> the channel. So the session keeps
    /// answering: the handshake stands, and every request gets <c>-32603</c> with a sentence naming
    /// <c>doctor</c>.
    /// </para>
    /// <para>
    /// Both message kinds, and each exactly once. <c>window/showMessage</c> is what a client
    /// surfaces; <c>window/logMessage</c> is what it files where somebody looking for the reason will
    /// find it. Sending them on every subsequent failure would train the reader to dismiss them.
    /// </para>
    /// </remarks>
    /// <param name="generation">Which connect attempt is reporting; a superseded one is ignored.</param>
    /// <param name="reason">What went wrong, in a sentence the user can act on.</param>
    /// <param name="exception">The failure, when there was one.</param>
    /// <param name="server">The endpoint the attempt adopted, when it got that far.</param>
    private void FailIfCurrent(int generation, string reason, Exception? exception, ServerEndpoint? server)
    {
        if (!IsCurrentAttempt(generation))
        {
            Log.AttemptSuperseded(_logger, reason);
            return;
        }

        if (TryFailWake(generation, reason, server))
        {
            return;
        }

        Fail(reason, exception);
    }

    /// <summary>
    /// A wake's relaunch failed: refuse what waited for it and go back to sleep, rather than failing a
    /// session that was working (D96).
    /// </summary>
    /// <remarks>
    /// A wake is a launch the session would never have made if it had kept its child, so a transient
    /// failure in it is the recycle's to absorb. The requests held for it are answered with the
    /// reason and an invitation to try again; the gate and the policy are dormant again, so the next
    /// request relaunches. An endpoint the attempt adopted is retired — taken out of
    /// <c>_server</c> so the next wake is not refused, and its process ended without disposing the
    /// connection, which for a shared host would withdraw the session file (D97). After
    /// <see cref="BackendRecycler.MaxConsecutiveWakeFailures"/> in a row the session fails as it
    /// always did, because a setup that is genuinely broken has to say so.
    /// </remarks>
    /// <returns>True when the failure was a wake's and has been absorbed.</returns>
    private bool TryFailWake(int generation, string reason, ServerEndpoint? server)
    {
        ServerEndpoint? abandoned = null;
        int failures;

        lock (_stateLock)
        {
            if (_stopping || _wakeGeneration != generation)
            {
                return false;
            }

            _wakeGeneration = null;
            failures = ++_wakeFailures;

            if (failures >= BackendRecycler.MaxConsecutiveWakeFailures)
            {
                return false;
            }

            if (server is not null && ReferenceEquals(_server, server))
            {
                _server = null;
                _retired = server;
                abandoned = server;
            }

            // Superseded, so the abandoned attempt's read loop stays quiet when its stream ends.
            _generation++;
        }

        var message =
            $"the Roslyn backend could not be relaunched after this session was idle ({reason}); "
            + "the next request tries again";

        if (!_gate.ReturnToDormant(message))
        {
            return false;
        }

        _recycler.OnWakeFailed();

        // In this order, and then looked at once more. A request held in the instant between the
        // gate going back to sleep and the policy doing the same asked a policy that was still
        // "starting" for a wake, which it ignores; without this it would wait in a dormant gate
        // that nothing is going to wake. The other order is worse: a wake asked for in between
        // would find the gate not yet dormant and leave the policy starting for good.
        if (_gate.HeldCount > 0)
        {
            _recycler.RecordActivity();
        }

        if (abandoned is not null)
        {
            _ = TerminateQuietlyAsync(abandoned);
        }

        Log.WakeFailed(_logger, failures, BackendRecycler.MaxConsecutiveWakeFailures, reason);
        _client.Log(LogMessageType.Error, $"{ServerVersion.Name}: {message}.");

        return true;
    }

    /// <summary>Ends a backend's process without disposing its connection, and never throws.</summary>
    private async Task TerminateQuietlyAsync(ServerEndpoint server)
    {
        try
        {
            await server.Connection.TerminateAsync().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Log.TerminateFailed(_logger, exception.Message);
        }
    }

    /// <inheritdoc cref="FailIfCurrent"/>
    private void Fail(string reason, Exception? exception)
    {
        Log.BackendFailed(_logger, reason, exception);
        _gate.MarkFailed(reason);

        var message =
            $"{ServerVersion.Name}: {reason}. Run `{ServerVersion.Name} doctor` for the resolution chain "
            + "and what to do about it. C# navigation and diagnostics are unavailable until it is fixed; "
            + "the adapter itself is still running.";

        _client.Log(LogMessageType.Error, message);

        if (Interlocked.Exchange(ref _failureShown, 1) == 0)
        {
            _client.ShowMessage(LogMessageType.Error, message);
        }
    }

    /// <summary>Sends <c>shutdown</c> to Roslyn and waits, briefly, for its answer.</summary>
    private async Task ShutdownBackendAsync(CancellationToken cancellationToken)
    {
        if (Server is not { } server)
        {
            return;
        }

        try
        {
            var completion = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
            var shutdownId = _serverBound.Register("shutdown", completion);

            server.Post(ServerEndpoint.BuildShutdown(IdMap.TokenFor(shutdownId)));
            await completion.Task.WaitAsync(ShutdownWait, _time, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || cancellationToken.IsCancellationRequested)
        {
            Log.ShutdownNotAcknowledged(_logger, ShutdownWait.TotalSeconds, exception);
        }
    }

    /// <summary>Sends <c>exit</c> to Roslyn and waits, briefly, for the process to go.</summary>
    private async Task ExitBackendAsync(CancellationToken cancellationToken)
    {
        if (Server is not { } server)
        {
            return;
        }

        lock (_stateLock)
        {
            _stopping = true;
        }

        server.Post(ServerEndpoint.BuildExit());

        try
        {
            await server.DrainAsync().ConfigureAwait(false);
            await server.Connection.Exited.WaitAsync(ExitWait, _time, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || cancellationToken.IsCancellationRequested)
        {
            Log.BackendDidNotExit(_logger, ExitWait.TotalSeconds, exception);
        }
    }

    /// <summary>Tears everything down, idempotently.</summary>
    private async Task StopAsync()
    {
        ServerEndpoint? server;
        ServerEndpoint? retired;

        lock (_stateLock)
        {
            _stopping = true;
            server = _server;
            _server = null;
            retired = _retired;
            _retired = null;
        }

        // Nothing may be recycled or woken from here on; the session is going away.
        _recycler.Dispose();

        if (server is not null)
        {
            await server.DisposeAsync().ConfigureAwait(false);
        }

        if (retired is not null)
        {
            // D98: the backend that went last. While the session is dormant this is the only
            // connection there is, so disposing it is what withdraws a shared host's session file
            // and closes its attached clients' pipes — the step a dormant host would otherwise skip,
            // leaving a file that names a live process and a pipe nobody is serving.
            await retired.DisposeAsync().ConfigureAwait(false);
        }

        if (_serverPump is { } pump)
        {
            try
            {
                await pump.WaitAsync(ExitWait, _time, CancellationToken.None).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                Log.PumpDidNotStop(_logger);
            }
        }

        await _client.DrainAsync().ConfigureAwait(false);
    }

    // -----------------------------------------------------------------------------------------
    // Helpers
    // -----------------------------------------------------------------------------------------

    /// <summary>The folders <c>workspace/workspaceFolders</c> answers with.</summary>
    private IReadOnlyList<WorkspaceFolder> ResolveWorkspaceFolders()
    {
        if (_client.WorkspaceFolders is { Count: > 0 } folders)
        {
            return folders;
        }

        return _client.RootUri is { Length: > 0 } root
            ? [new WorkspaceFolder { Uri = root, Name = "workspace" }]
            : [];
    }

    /// <summary>Reports what the backend said it was, which is the first thing a bug report needs.</summary>
    private void LogBackendIdentity(JsonElement result)
    {
        // Kept whole, because a process that goes on to host the shared engine answers an attached
        // client's initialize out of exactly these bytes (D88) rather than authoring a second
        // capability document that would drift from this one.
        TaskCompletionSource<byte[]> handshake;

        lock (_stateLock)
        {
            handshake = _handshake;
        }

        handshake.TrySetResult(
            result.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null
                ? "{}"u8.ToArray()
                : System.Text.Encoding.UTF8.GetBytes(result.GetRawText()));

        var name = "(unnamed)";
        var version = string.Empty;

        if (result.ValueKind == JsonValueKind.Object
            && result.TryGetProperty("serverInfo", out var serverInfo)
            && serverInfo.ValueKind == JsonValueKind.Object)
        {
            if (serverInfo.TryGetProperty("name", out var nameValue) && nameValue.ValueKind == JsonValueKind.String)
            {
                name = nameValue.GetString() ?? name;
            }

            if (serverInfo.TryGetProperty("version", out var versionValue)
                && versionValue.ValueKind == JsonValueKind.String)
            {
                version = versionValue.GetString() ?? string.Empty;
            }
        }

        // Roslyn's own document is deliberately not adopted: the adapter already answered its client
        // with an authored one, and Roslyn advertises four providers it would then be promising on
        // Roslyn's behalf (C26).
        Log.BackendReady(_logger, name, version.Length == 0 ? "(no version)" : version);
    }

    // -----------------------------------------------------------------------------------------
    // IAdapterChannel - what the bridges are allowed to do
    // -----------------------------------------------------------------------------------------

    /// <inheritdoc />
    /// <remarks>
    /// Only the watcher sends through here (D55), so every call is a change on disk that a shared host's
    /// attached clients are told of (D133). The configuration round trip posts through
    /// <see cref="PostToServer"/> instead, because a setting is not a change to the code.
    /// </remarks>
    void IAdapterChannel.NotifyServer(ReadOnlyMemory<byte> body)
    {
        PostToServer(body);
        WorkspaceChanged?.Invoke(WorkspaceChangeKind.Text);
    }

    /// <summary>Sends a notification to Roslyn, dropping it when there is no backend.</summary>
    private void PostToServer(ReadOnlyMemory<byte> body) => Server?.Post(body);

    /// <inheritdoc />
    void IAdapterChannel.NotifyClient(ReadOnlyMemory<byte> body) => _client.Post(body);

    /// <inheritdoc />
    void IAdapterChannel.LogToClient(int type, string message) => _client.Log(type, message);

    /// <summary>Sends a <c>window/logMessage</c> from outside the session.</summary>
    /// <remarks>
    /// The one thing the <c>lsp</c> verb needs that the channel interface does not give it: the
    /// factory reports download progress, and it exists before the session does.
    /// </remarks>
    /// <param name="type">The severity: 1 error, 2 warning, 3 info, 4 log.</param>
    /// <param name="message">The text.</param>
    internal void TellClient(int type, string message) => _client.Log(type, message);

    /// <inheritdoc />
    async Task<JsonElement> IAdapterChannel.AskAsync(
        string method,
        ReadOnlyMemory<byte> rawParams,
        CancellationToken cancellationToken)
    {
        if (Server is not { } server)
        {
            throw new IOException($"there is no Roslyn backend to ask '{method}'.");
        }

        var completion = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var outboundId = _serverBound.Register(method, completion);

        server.Post(JsonRpcErrors.Request(IdMap.TokenFor(outboundId), method, rawParams.Span));

        // Cancelling both forgets the pending entry and tells Roslyn to stop: a diagnostic pull the
        // bridge abandoned is a compilation Roslyn would otherwise finish for nobody.
        await using var registration = cancellationToken.Register(() =>
        {
            if (_serverBound.TryComplete(outboundId, out _))
            {
                Server?.Post(RoslynResponses.BuildCancelRequest(outboundId));
                completion.TrySetCanceled(cancellationToken);
            }
        }).ConfigureAwait(false);

        return await completion.Task.ConfigureAwait(false);
    }

    // -----------------------------------------------------------------------------------------
    // IRecycleTarget - the session's half of an idle recycle (D96-D99)
    // -----------------------------------------------------------------------------------------

    /// <inheritdoc />
    bool IRecycleTarget.CanRecycle
    {
        get
        {
            ServerEndpoint? server;
            bool stopping;

            lock (_stateLock)
            {
                server = _server;
                stopping = _stopping;
            }

            // Everything in flight counts, not only the client's own: an attached client's request
            // and a diagnostic pull are both in this table, and a recycle under either of them would
            // answer it with an error for no reason. Every entry is bounded, so this only defers.
            return !stopping
                   && server is { Connection.Attached: false }
                   && _gate.IsOpen
                   && _gate.HeldCount == 0
                   && _serverBound.PendingCount == 0;
        }
    }

    /// <inheritdoc />
    async Task<bool> IRecycleTarget.RecycleAsync(RecycleDecision decision)
    {
        ServerEndpoint server;
        int generation;
        Task? pump;

        lock (_stateLock)
        {
            if (_stopping || _server is not { Connection.Attached: false } current)
            {
                return false;
            }

            server = current;
            generation = _generation;
            pump = _serverPump;

            // Tagged with the generation being stopped, and read in OnBackendGone's own lock block:
            // the backend going away from here on is this recycle, and a backend that dies after the
            // wake is a different generation and therefore a crash (D99).
            _recyclingGeneration = generation;
        }

        // Closed first (D96): anything that arrives from this instant is held — and holding it asks
        // for the backend back — rather than forwarded into a server that is about to shut down.
        if (!_gate.MarkDormant())
        {
            AbandonRecycle(generation);
            return false;
        }

        // The last moment the recycle can still be undone for free. A request that passed the gate in
        // the instant before it closed, or activity that arrived since the decision, means somebody is
        // using this backend after all; nothing has been said to Roslyn yet, so reopening costs nothing.
        if (_serverBound.PendingCount > 0 || _recycler.WakePending)
        {
            if (AbandonRecycle(generation))
            {
                _gate.CancelDormant();
                return false;
            }

            // The backend went away on its own in the meantime, and OnBackendGone took it as this
            // recycle: it is dormant already, and the pending wake brings it back.
            return true;
        }

        // Nothing below may throw out of here (finding 2 of the 0.2.0 review): the gate is dormant
        // now, and a recycle that failed half way and reported "nothing changed" would leave it
        // dormant under a policy that thinks the backend is running — every later request held, and
        // nothing ever waking it.
        var told = false;

        try
        {
            _diagnostics?.Reset();

            told = true;
            await server.StopByProtocolAsync(_serverBound, _time).ConfigureAwait(false);

            if (pump is not null)
            {
                try
                {
                    await pump.WaitAsync(ExitWait, _time, CancellationToken.None).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    // The process has gone (or has been killed) but the stream has not ended, which a
                    // transport that is not a process can do. Retire it by hand; the read loop, when
                    // it does stop, finds the endpoint already let go of and does nothing.
                    Log.StreamOutlivedBackend(_logger);
                    OnBackendGone(server);
                }
            }

            return true;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Log.RecycleStopFailed(_logger, exception.Message);

            // Nothing said to Roslyn yet: undo the recycle, which is still free.
            if (!told && AbandonRecycle(generation))
            {
                _gate.CancelDormant();
                return false;
            }

            // Told to shut down, so it cannot be put back into service: end it as best we can and
            // retire it by hand. The gate is dormant and the next request wakes a fresh one.
            await TerminateQuietlyAsync(server).ConfigureAwait(false);
            OnBackendGone(server);

            return true;
        }
    }

    /// <inheritdoc />
    void IRecycleTarget.Wake()
    {
        int generation;

        lock (_stateLock)
        {
            if (_stopping || _server is not null)
            {
                return;
            }

            generation = _generation;
            _wakeGeneration = generation;
        }

        if (!_gate.MarkWaking())
        {
            return;
        }

        _recycler.OnLaunching();

        _client.Log(
            LogMessageType.Info,
            $"{ServerVersion.Name}: the Roslyn backend was stopped while this session was idle, to give "
            + "its memory back; it is being relaunched now, and requests are held until the workspace has "
            + "loaded again.");

        // The crash path's reconnect (D57) — replay the mirror at its latest text, re-open the
        // solution — without the crash path's supervisor, whose budget is for crashes (D99).
        _ = Task.Run(() => ConnectAsync(generation, CancellationToken.None), CancellationToken.None);
    }

    /// <inheritdoc />
    bool IRecycleTarget.IsDormant
    {
        get
        {
            lock (_stateLock)
            {
                if (_server is not null)
                {
                    return false;
                }
            }

            return _gate.State == ReadinessState.Dormant;
        }
    }

    /// <summary>Clears a recycle's flag, when the backend it was set for is still the current one.</summary>
    /// <returns>True when the recycle was undone; false when the backend had gone already.</returns>
    private bool AbandonRecycle(int generation)
    {
        lock (_stateLock)
        {
            if (_recyclingGeneration != generation || _generation != generation || _server is null)
            {
                return false;
            }

            _recyclingGeneration = null;
            return true;
        }
    }

    // -----------------------------------------------------------------------------------------
    // ISharedEngineHost - what an attached claude-roslyn-lsp process is allowed to do (D87)
    // -----------------------------------------------------------------------------------------

    /// <inheritdoc />
    ReadinessGate ISharedEngineHost.Gate => _gate;

    /// <inheritdoc />
    BackendRecycler ISharedEngineHost.Recycler => _recycler;

    /// <inheritdoc />
    DocumentMirror ISharedEngineHost.Documents => _mirror;

    /// <inheritdoc />
    public event Action<byte[]>? BackendMessage;

    /// <inheritdoc />
    /// <remarks>
    /// Raised for this session's own client's edits and its watcher's batches, and as a disk-only change for a
    /// write its watcher saw to a document a client holds open.
    /// </remarks>
    public event Action<WorkspaceChangeKind>? WorkspaceChanged;

    /// <inheritdoc />
    /// <remarks>
    /// Nothing to move: an <c>lsp</c> session keeps no test run or workspace pass a change could make
    /// stale, and its diagnostics bridge is driven by Roslyn's refreshes. The host announces the change.
    /// </remarks>
    void ISharedEngineHost.RecordClientChange()
    {
    }

    /// <inheritdoc />
    async Task<byte[]> ISharedEngineHost.BackendInitializeResultAsync(CancellationToken cancellationToken)
    {
        TaskCompletionSource<byte[]> handshake;

        lock (_stateLock)
        {
            handshake = _handshake;
        }

        return await handshake.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    Task<byte[]> ISharedEngineHost.ForwardAsync(
        byte[] request,
        byte[] replyIdToken,
        CancellationToken cancellationToken) =>
        SharedForwarding.ForwardAsync(
            request,
            replyIdToken,
            ((IAdapterChannel) this).AskAsync,
            cancellationToken);

    /// <inheritdoc />
    void ISharedEngineHost.NotifyBackend(ReadOnlyMemory<byte> body)
    {
        if (Server is { } server && _gate.NotificationsAllowed)
        {
            server.Post(body);
        }
    }

    /// <inheritdoc />
    void ISharedEngineHost.FlushFileChanges() => _watching?.Flush();

    /// <inheritdoc />
    Task ISharedEngineHost.SetOptionAsync(string section, byte[] rawValue, CancellationToken cancellationToken) =>
        ConfigurationRoundTrip.ApplyAsync(
            _configuration,
            section,
            rawValue,
            PostToServer,
            _time,
            _logger,
            cancellationToken);

    /// <summary>The <c>window/logMessage</c> severities, so the numbers are not bare.</summary>
    private static class LogMessageType
    {
        internal const int Error = 1;
        internal const int Info = 3;
    }

    /// <summary>Source-generated log methods (CA1873).</summary>
    private static partial class Log
    {
        [LoggerMessage(EventId = 100, Level = LogLevel.Information, Message = "The client closed the connection.")]
        internal static partial void ClientClosed(ILogger logger);

        [LoggerMessage(
            EventId = 101,
            Level = LogLevel.Error,
            Message = "The inbound stream is not well-framed LSP; stopping.")]
        internal static partial void ClientNotFramed(ILogger logger, Exception exception);

        [LoggerMessage(
            EventId = 102,
            Level = LogLevel.Warning,
            Message = "Discarding a client message that is not a JSON-RPC message.")]
        internal static partial void ClientSentGarbage(ILogger logger);

        [LoggerMessage(
            EventId = 103,
            Level = LogLevel.Information,
            Message = "Client handshake complete: root {RootUri}, applies edits: {AppliesEdits}.")]
        internal static partial void Initialized(ILogger logger, string rootUri, bool appliesEdits);

        [LoggerMessage(EventId = 104, Level = LogLevel.Information, Message = "Connecting to {Backend}.")]
        internal static partial void Connecting(ILogger logger, string backend);

        [LoggerMessage(
            EventId = 105,
            Level = LogLevel.Information,
            Message = "Roslyn backend ready: {Name} {Version}.")]
        internal static partial void BackendReady(ILogger logger, string name, string version);

        [LoggerMessage(EventId = 106, Level = LogLevel.Error, Message = "The Roslyn backend is unusable: {Reason}.")]
        internal static partial void BackendFailed(ILogger logger, string reason, Exception? exception);

        [LoggerMessage(
            EventId = 107,
            Level = LogLevel.Warning,
            Message = "The Roslyn backend went away with {Count} request(s) in flight; {Replayed} of them " +
                      "were re-held for the relaunch (D74) and the rest were answered with an error.")]
        internal static partial void BackendGone(ILogger logger, int count, int replayed);

        [LoggerMessage(
            EventId = 137,
            Level = LogLevel.Warning,
            Message = "'{Method}' was in flight at {Deaths} deaths of the Roslyn backend in a row; answered " +
                      "with an error rather than replayed again (D74).")]
        internal static partial void ReplayRefused(ILogger logger, string method, int deaths);

        [LoggerMessage(
            EventId = 138,
            Level = LogLevel.Debug,
            Message = "Removed a null 'params' from the client's {Method}; Roslyn exits on one (C86).")]
        internal static partial void NullParamsRemoved(ILogger logger, string method);

        [LoggerMessage(
            EventId = 139,
            Level = LogLevel.Warning,
            Message = "The client's {Method} carried a {Kind} 'params', which Roslyn exits on (C86); {Outcome}.")]
        internal static partial void ParamsRefused(ILogger logger, string method, JsonTokenType kind, string outcome);

        [LoggerMessage(EventId = 108, Level = LogLevel.Debug, Message = "Reading from Roslyn stopped.")]
        internal static partial void BackendStreamFailed(ILogger logger, Exception exception);

        [LoggerMessage(
            EventId = 109,
            Level = LogLevel.Warning,
            Message = "Discarding a Roslyn message that is not a JSON-RPC message.")]
        internal static partial void BackendSentGarbage(ILogger logger);

        [LoggerMessage(
            EventId = 110,
            Level = LogLevel.Debug,
            Message = "{Peer} answered id {Id}, which nothing was waiting for.")]
        internal static partial void UnmatchedResponse(ILogger logger, string peer, JsonRpcId id);

        [LoggerMessage(
            EventId = 111,
            Level = LogLevel.Debug,
            Message = "Buffered {Method} in the document mirror; {Count} document(s) will be replayed once " +
                      "Roslyn is initialised.")]
        internal static partial void DocumentBuffered(ILogger logger, string method, int count);

        [LoggerMessage(
            EventId = 112,
            Level = LogLevel.Debug,
            Message = "Dropping the {Method} notification: Roslyn is not initialised yet and would refuse it.")]
        internal static partial void NotificationTooEarly(ILogger logger, string method);

        [LoggerMessage(EventId = 113, Level = LogLevel.Debug, Message = "Consumed the {Method} message here.")]
        internal static partial void DroppedClientMessage(ILogger logger, string method);

        [LoggerMessage(
            EventId = 114,
            Level = LogLevel.Warning,
            Message = "A workspace/didChangeConfiguration could not be read; Roslyn keeps the settings it has.")]
        internal static partial void ConfigurationUnreadable(ILogger logger);

        [LoggerMessage(
            EventId = 115,
            Level = LogLevel.Warning,
            Message = "Roslyn did not acknowledge shutdown within {Seconds:0} s; answering the client anyway.")]
        internal static partial void ShutdownNotAcknowledged(ILogger logger, double seconds, Exception exception);

        [LoggerMessage(
            EventId = 116,
            Level = LogLevel.Warning,
            Message = "Roslyn had not exited {Seconds:0} s after being told to; the transport is being " +
                      "closed under it.")]
        internal static partial void BackendDidNotExit(ILogger logger, double seconds, Exception exception);

        [LoggerMessage(EventId = 117, Level = LogLevel.Debug, Message = "The Roslyn read loop did not stop in time.")]
        internal static partial void PumpDidNotStop(ILogger logger);

        [LoggerMessage(EventId = 118, Level = LogLevel.Information, Message = "Exiting with code {ExitCode} ({Reason}).")]
        internal static partial void Exiting(ILogger logger, int exitCode, string reason);

        [LoggerMessage(
            EventId = 119,
            Level = LogLevel.Warning,
            Message = "CLAUDE_ROSLYN_LSP_DIAGNOSTICS is off; this session is navigation-only and will " +
                      "never publish a diagnostic.")]
        internal static partial void DiagnosticsOff(ILogger logger);

        [LoggerMessage(
            EventId = 120,
            Level = LogLevel.Warning,
            Message = "CLAUDE_ROSLYN_LSP_FILE_WATCHER is off, so the didChangeWatchedFiles capability is " +
                      "not declared and Roslyn will register no watchers at all (C34). A file created " +
                      "outside the editor will not join its project until the session restarts.")]
        internal static partial void WatcherOff(ILogger logger);

        [LoggerMessage(
            EventId = 121,
            Level = LogLevel.Debug,
            Message = "De-duplicated the {Method} answer, which carried {Count} entries before the " +
                      "per-target-framework copies were removed (C24).")]
        internal static partial void Deduplicated(ILogger logger, string method, int count);

        [LoggerMessage(
            EventId = 135,
            Level = LogLevel.Debug,
            Message = "Kept a {Method} for a materialised generated document away from Roslyn, which owns that text (D120).")]
        internal static partial void GeneratedDocumentNotification(ILogger logger, string method);

        [LoggerMessage(
            EventId = 136,
            Level = LogLevel.Warning,
            Message = "Materialising the generated documents a {Method} answer names failed; the answer was forwarded as Roslyn sent it (D120).")]
        internal static partial void MaterializationFailed(ILogger logger, string method, Exception exception);

        [LoggerMessage(
            EventId = 122,
            Level = LogLevel.Debug,
            Message = "The {Method} answer could not be read for de-duplication; it crosses unchanged.")]
        internal static partial void DeduplicationFailed(ILogger logger, string method, Exception exception);

        [LoggerMessage(
            EventId = 123,
            Level = LogLevel.Debug,
            Message = "A backend attempt that has already been replaced reported '{Reason}'; the " +
                      "relaunch under way owns the session now.")]
        internal static partial void AttemptSuperseded(ILogger logger, string reason);

        [LoggerMessage(
            EventId = 126,
            Level = LogLevel.Debug,
            Message = "The recycled Roslyn backend has gone; the gate is dormant, {Count} request(s) that " +
                      "raced the recycle were re-held, and the next request relaunches it (D96).")]
        internal static partial void Recycled(ILogger logger, int count);

        [LoggerMessage(
            EventId = 127,
            Level = LogLevel.Warning,
            Message = "The recycled Roslyn backend's stream did not end after its process went; it has " +
                      "been retired without waiting for it.")]
        internal static partial void StreamOutlivedBackend(ILogger logger);

        [LoggerMessage(
            EventId = 131,
            Level = LogLevel.Warning,
            Message = "Stopping the idle Roslyn backend failed part way ({Reason}); it has been ended and " +
                      "retired, and the next request relaunches it.")]
        internal static partial void RecycleStopFailed(ILogger logger, string reason);

        [LoggerMessage(
            EventId = 132,
            Level = LogLevel.Warning,
            Message = "Relaunching the idle-recycled Roslyn backend failed ({Reason}), {Failures} of {Limit} " +
                      "in a row; the session stays up and the next request tries again.")]
        internal static partial void WakeFailed(ILogger logger, int failures, int limit, string reason);

        [LoggerMessage(
            EventId = 133,
            Level = LogLevel.Debug,
            Message = "Ending an abandoned Roslyn backend failed ({Reason}).")]
        internal static partial void TerminateFailed(ILogger logger, string reason);

        [LoggerMessage(
            EventId = 134,
            Level = LogLevel.Information,
            Message = "Roslyn reports process {Announced} as holding the workspace but this session launched " +
                      "process {Launched}; the launched one is measured and neither is compacted (D101).")]
        internal static partial void ProcessMismatch(ILogger logger, int announced, int launched);
    }
}
