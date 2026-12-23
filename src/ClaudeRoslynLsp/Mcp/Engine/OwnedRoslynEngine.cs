using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

using ClaudeRoslynLsp.Adapter;
using ClaudeRoslynLsp.Adapter.Recycling;
using ClaudeRoslynLsp.Adapter.Sharing;
using ClaudeRoslynLsp.Configuration;
using ClaudeRoslynLsp.Protocol;

using Microsoft.Extensions.Logging;

namespace ClaudeRoslynLsp.Mcp.Engine;

/// <summary>
/// The MCP process's own Roslyn: it launches one, opens the workspace, keeps it alive, and answers
/// <see cref="IRoslynEngine"/> out of it.
/// </summary>
/// <remarks>
/// <para>
/// <b>Composed from the mediation's components, not from its session (D75).</b> Everything here that
/// carries a decision is a class the <c>lsp</c> verb already uses and this one reuses unchanged:
/// <see cref="ServerEndpoint"/> and the authored <c>initialize</c> in it (D14),
/// <see cref="ReadinessGate"/> (D46, C27), <see cref="ConfigurationResponder"/> (D48),
/// <see cref="RegistrationTracker"/>, <see cref="ProgressTracker"/>,
/// <see cref="ServerRequestHandler"/>, <see cref="WorkspaceOpener"/>,
/// <see cref="RoslynSupervisor"/> (D57), <see cref="FileWatchBridge"/> (D55, D56),
/// <see cref="DocumentMirror"/> and <see cref="IdMap"/> (D47). What is written here is the lifecycle
/// glue that joins them, and it is deliberately <em>not</em> shared with
/// <see cref="AdapterSession"/>: that class's glue exists to serve a peer — forwarding bytes,
/// rewriting ids in two directions, holding a queue of somebody else's requests, de-duplicating a
/// call hierarchy on the way back — and none of that exists here, where the caller is a method on
/// this object. Extracting a common session would mean inventing an abstraction for "the peer" whose
/// only second implementation is "there isn't one", and it would put a refactor with no test of its
/// own underneath the mediation that WP4 spent a live session getting right. The seam that was worth
/// cutting turned out to be the narrow one WP9 cut instead: <see cref="ISharedEngineHost"/>, which
/// this class implements without being restructured, and which lets another process attach to this
/// one's Roslyn rather than launching a second (D23, D87).
/// </para>
/// <para>
/// <b>File watching is mandatory here, not optional.</b> C48: without <c>project.assets.json</c>
/// arriving as a watched-file event, a repository that needs a restore never finishes loading at all
/// — the MCP half would sit at <c>status: "loading"</c> until the readiness budget ran out, on a
/// freshly cloned repository, which is the commonest first run there is. And C33: an edit made
/// outside this process only reaches Roslyn when the owning project file is reported changed. So
/// <c>CLAUDE_ROSLYN_LSP_FILE_WATCHER=off</c> is honoured in <c>lsp</c> mode, where the client is an
/// editor that tells the server what it did, and ignored here, where nobody does.
/// </para>
/// <para>
/// <b>Nothing is pushed anywhere.</b> The <c>lsp</c> verb's diagnostics bridge exists to turn
/// Roslyn's pull model into the push a client renders (D52); an MCP client has no such channel and
/// asks instead, so <c>getDiagnostics</c> pulls per call and the bridge is absent. Roslyn's log and
/// progress streams go to stderr.
/// </para>
/// </remarks>
internal sealed partial class OwnedRoslynEngine
    : IRoslynEngine, IAdapterChannel, ISharedEngineHost, IRecycleTarget, IAsyncDisposable
{
    /// <summary>How long <c>shutdown</c> waits for Roslyn to acknowledge before the process is closed.</summary>
    internal static readonly TimeSpan ShutdownWait = TimeSpan.FromSeconds(5);

    /// <summary>The longest one workspace diagnostic pass may run before it is cancelled (D126).</summary>
    /// <remarks>
    /// <para>
    /// A pass runs in the background of the call that started it, so nothing waits on this; what it
    /// bounds is the one request the pass keeps open at Roslyn, which also holds off the idle recycle
    /// (D100 never looks while anything is in flight). Fifteen minutes: the first pass took 35 s on
    /// Quartz.NET and 92 s on OrchardCore's 239 projects (C76), so a solution several times that size
    /// still finishes inside it. A pass that does not is cancelled, and the next call starts another,
    /// which re-walks what Roslyn has already computed (C77) and carries on from there.
    /// </para>
    /// </remarks>
    internal static readonly TimeSpan PassCap = TimeSpan.FromMinutes(15);

    /// <summary>How long a pass that has started streaming may then go silent before it is let go (C77).</summary>
    /// <remarks>
    /// <para>
    /// A held pass is not found by its silence. Roslyn holds a pass only after it has streamed every
    /// source (C77), so a warm one is complete — and let go — the moment its last project file has
    /// reported as often as in the last answered pass, which on Quartz.NET is a fifth of a second after
    /// it started rather than D83's ten. Silence before the first report is Roslyn computing, never a
    /// hold: OrchardCore's second pass sent nothing for longer than ten seconds while it recomputed,
    /// and a rule that read that as a hold stopped a good pass and answered "0 of 239 analysed".
    /// </para>
    /// <para>
    /// What this bounds is the anomaly: a stream that started, stopped short of the last answered one,
    /// and went silent — which a solution change, the only thing that alters what a pass reports, would
    /// not produce, because a change releases the hold. A minute, long past any gap between two
    /// projects of OrchardCore's recompute, so the rule never cuts a pass that is still working, and
    /// the request is not left open for the whole of <see cref="PassCap"/> if the reasoning above ever
    /// stops holding. A cold pass is never stopped by it; it is completed by it, once the solution's
    /// own project list (D78) has reported in full.
    /// </para>
    /// </remarks>
    internal static readonly TimeSpan StalledPass = TimeSpan.FromSeconds(60);

    /// <summary>The prefix of every partial result token this engine asks a workspace pass with.</summary>
    /// <remarks>
    /// Unique per pass, and distinct from anything an attached client chooses, because a shared host
    /// routes <c>$/progress</c> by token (D126) and this engine drops a report whose token is not the current
    /// pass's: one that arrives after its pass was replaced describes the world before a change.
    /// </remarks>
    internal const string PassTokenPrefix = "claude-roslyn-lsp/workspace-diagnostic/";

    /// <summary>How long a diagnostic scope change is given to reach Roslyn's analysis (C57).</summary>
    /// <remarks>
    /// Two seconds, measured: a pull issued straight after the configuration round trip still answers
    /// from the old scope, and one issued about two seconds later carries the new set. A request
    /// already in flight when the change lands is not woken by it, so this is a delay before asking
    /// rather than a longer wait for an answer.
    /// </remarks>
    internal static readonly TimeSpan ScopeSettle = TimeSpan.FromSeconds(1.5);

    /// <summary>How long a confirming attempt waits for a <c>workspace/diagnostic/refresh</c>.</summary>
    /// <remarks>
    /// Roslyn sends one on an idle machine and does not always send one on a loaded machine, so this
    /// is a shortcut rather than a dependency: when it arrives the next sample happens at once, and
    /// when it does not the loop falls back to sampling on <see cref="ScopeSettle"/>.
    /// </remarks>
    internal static readonly TimeSpan RefreshWait = TimeSpan.FromSeconds(2);

    /// <summary>
    /// How long a scope change is given to show up in a pull before the first answer stands.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A budget rather than a count of attempts, because what varies is how long Roslyn takes to run
    /// every analyzer over every file, and that is a property of the machine and the solution rather
    /// than of a number chosen here: the same three-project fixture confirmed on the first sample
    /// idle and had not confirmed after six on a box running the rest of the test suite.
    /// </para>
    /// <para>
    /// Eight seconds, deliberately short of what a contended machine needs. Sampling for longer does
    /// not rescue that case — a box running a whole test suite beside Roslyn had not produced the
    /// analyzer set after thirty — and it does make the common case, where the first pull was already
    /// right, eight seconds slower for nothing. The answer to "a solution-wide pull may not carry
    /// analyzer diagnostics for closed files on a busy machine" is `scope: "file"`, which always
    /// does, and that is where `fixDiagnostics` looks for its site when it is given a path.
    /// </para>
    /// </remarks>
    internal static readonly TimeSpan ScopeConfirmBudget = TimeSpan.FromSeconds(8);

    /// <summary>What an attached engine tells its host at the start of every tool call (D95).</summary>
    private static readonly byte[] ActivityNotification =
        JsonRpcErrors.Notification(SharedRoslynHost.ActivityMethod, default);

    /// <summary>What an attached engine asks its host for before a tool asks Roslyn anything (D129).</summary>
    private static readonly byte[] FlushFileChangesNotification =
        JsonRpcErrors.Notification(SharedRoslynHost.FlushFileChangesMethod, default);

    private readonly Lock _stateLock = new();
    private readonly IRoslynConnectionFactory _factory;
    private readonly ClaudeRoslynLspOptions _options;
    private readonly Func<WorkspaceSelection> _selectWorkspace;
    private readonly string _workspaceRoot;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly Func<RoslynBackendIdentity>? _identity;
    private readonly Func<MachineMemory?>? _readMachineMemory;

    private readonly IdMap _serverBound = new();
    private readonly DocumentMirror _mirror;
    private readonly RegistrationTracker _registrations;
    private readonly ConfigurationResponder _configuration;
    private readonly ProgressTracker _progress;
    private readonly ReadinessGate _gate;
    private readonly ServerRequestHandler _serverHandler;
    private readonly WorkspaceOpener _opener;
    private readonly RoslynSupervisor _supervisor;
    private readonly FileWatchBridge _watching;
    private readonly BackendRecycler _recycler;
    private readonly WorkspaceLoadTracker _load = new();

    private ServerEndpoint? _server;
    private ServerEndpoint? _retired;
    private Task? _startTask;
    private Task? _serverPump;
    private int? _recyclingGeneration;
    private bool _reloadingAfterRecycle;
    private int? _wakeGeneration;
    private int _wakeFailures;
    private string? _wakeFailure;
    private (int? ProcessId, int Recycles)? _hostBackendSeen;
    private int _processMismatchLogged;
    private TaskCompletionSource _opened = Completion();
    private WorkspaceSelection? _selection;
    private IReadOnlyList<WorkspaceProject>? _projects;
    private CompilerDiagnosticsScope? _compilerScope;
    private CompilerDiagnosticsScope? _analyzerScope;
    private readonly WorkspaceDiagnosticCache _workspaceDiagnostics;
    private readonly TestRunHub _testRuns;
    private WorkspacePass? _pass;
    private TaskCompletionSource _passProgress = Completion();
    private int _changeEpoch;
    private int _diskOnlyChanges;
    private int _streamedReports;
    private TaskCompletionSource _diagnosticsRefreshed = Completion();
    /// <summary>How long a ready report waits for the handshake that opened the gate to be recorded.</summary>
    /// <remarks>
    /// Seconds, not the load budget: the gate is already open, so the initialize answer has
    /// arrived and is only being dispatched on another thread.
    /// </remarks>
    private static readonly TimeSpan HandshakeSettle = TimeSpan.FromSeconds(5);

    private TaskCompletionSource<byte[]> _handshake = Completion<byte[]>();
    private bool _scopeChangedSincePull;
    private bool? _organizeImports;
    private int? _backendProcessId;
    private bool _attached;
    private int? _hostProcessId;
    private bool _stopping;
    private int _generation;

    /// <summary>Creates the engine. Nothing is launched until <see cref="Start"/> runs.</summary>
    /// <param name="factory">What connects to Roslyn: the launcher, or a scripted fake under <c>--smoke</c>.</param>
    /// <param name="options">The process's configuration.</param>
    /// <param name="selectWorkspace">What to open. Called once per backend start, so a relaunch re-opens the same thing.</param>
    /// <param name="workspaceRoot">The directory the process was launched in (D68).</param>
    /// <param name="time">The clock, so the readiness budget is testable.</param>
    /// <param name="logger">The stderr log. stdout is the MCP channel.</param>
    /// <param name="identity">
    /// What to report about the backend when the wire does not say: the pinned version, and the
    /// launched process id as a fallback for the one <c>initialize</c> names (C45).
    /// </param>
    /// <param name="sampleMemory">
    /// Measures a process by the idle policy's metric (D100). Null measures the real process.
    /// </param>
    /// <param name="readMachineMemory">
    /// Measures the machine for the low-memory rule and the eager start (D134). Null switches both off,
    /// which is what the scripted backends and the tests want: neither may behave differently on a busy
    /// machine.
    /// </param>
    /// <param name="compactor">What asks the child to give memory back before a recycle (D101).</param>
    internal OwnedRoslynEngine(
        IRoslynConnectionFactory factory,
        ClaudeRoslynLspOptions options,
        Func<WorkspaceSelection> selectWorkspace,
        string workspaceRoot,
        TimeProvider time,
        ILogger logger,
        Func<RoslynBackendIdentity>? identity = null,
        Func<int, long?>? sampleMemory = null,
        Func<MachineMemory?>? readMachineMemory = null,
        IBackendCompactor? compactor = null)
    {
        ArgumentNullException.ThrowIfNull(factory);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(selectWorkspace);
        ArgumentNullException.ThrowIfNull(workspaceRoot);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(logger);

        _factory = factory;
        _options = options;
        _selectWorkspace = selectWorkspace;
        _workspaceRoot = workspaceRoot;
        _time = time;
        _logger = logger;
        _identity = identity;
        _readMachineMemory = readMachineMemory;

        _mirror = new DocumentMirror(logger);
        _workspaceDiagnostics = new WorkspaceDiagnosticCache(time);
        _testRuns = new TestRunHub(
            (request, cancellationToken) => AskAsync(
                "textDocument/runTests",
                request,
                RoslynEngineJsonContext.Default.RunTestsRequest,
                cancellationToken),
            () => BuildInputCount,
            time,
            logger);
        _registrations = new RegistrationTracker(logger);
        _progress = new ProgressTracker(logger);
        _supervisor = new RoslynSupervisor(time, logger);
        _configuration = new ConfigurationResponder(options.RoslynOptionsJson, logger);

        _gate = new ReadinessGate(
            time,
            TimeSpan.FromSeconds(options.ReadyTimeoutSeconds),
            logger,
            notice => Log.Notice(logger, notice));

        _serverHandler = new ServerRequestHandler(_registrations, _configuration, _progress, _gate, logger)
        {
            WorkspaceFolders = [new WorkspaceFolder { Uri = RootUri, Name = Path.GetFileName(workspaceRoot) }],
        };

        _opener = new WorkspaceOpener(_selectWorkspace, logger);

        // Mandatory, unlike in `lsp` mode: see the class remarks (C48, C33).
        _watching = new FileWatchBridge(() => _workspaceRoot, _mirror, this, time, logger);
        _registrations.Changed += () => _watching.Schedule(_registrations.Watchers);

        // D133: a write on disk to a document held open — by an LSP client attached to this engine's Roslyn,
        // or by this engine itself — is not posted (D56), and still changes what a test run builds.
        _watching.OpenDocumentChangedOnDisk += _ => OnOpenDocumentChangedOnDisk();

        // Roslyn's own "your diagnostics are stale, ask again" signal, which is what a scope change
        // eventually produces (D83). Waiting for it beats guessing at a settle delay, and the guess
        // stays as the fallback for a build that stops sending it.
        _serverHandler.RefreshRequested += method =>
        {
            if (!string.Equals(method, "workspace/diagnostic/refresh", StringComparison.Ordinal))
            {
                return;
            }

            TaskCompletionSource refreshed;

            lock (_stateLock)
            {
                refreshed = _diagnosticsRefreshed;
            }

            refreshed.TrySetResult();
        };

        _gate.Opened += OnGateOpened;
        _gate.WorkspaceDescription = "the workspace";

        // The idle policy (D96): the same component the lsp verb runs, fed here by tool calls (D95)
        // and, when this process hosts, by every attached client through the shared host.
        _recycler = new BackendRecycler(
            time,
            RecyclePolicy.From(options),
            this,
            sampleMemory ?? BackendMemory.PolicyBytes,
            readMachineMemory,
            compactor ?? NoBackendCompactor.Instance,
            logger);

        _gate.HeldWhileDormant += _recycler.RecordActivity;
        _gate.LoadedLate += _recycler.OnWorkspaceLoaded;

        // D105: an attached engine learns from its host that the Roslyn behind the pipe was replaced.
        _serverHandler.BackendChanged += OnHostBackendChanged;

        // D133: and that an edit reached it through the host — another client's, or the host's own watcher's —
        // or a write on disk to a document a client there holds open, which only a build reads.
        _serverHandler.WorkspaceChanged += (_, kind) => OnHostWorkspaceChanged(kind);
    }

    /// <summary>The readiness gate, exposed for the live tests.</summary>
    internal ReadinessGate Gate => _gate;

    /// <summary>The idle policy, exposed for the tests.</summary>
    internal BackendRecycler Recycler => _recycler;

    /// <summary>The file-watch bridge, exposed for the live tests (D129).</summary>
    internal FileWatchBridge Watching => _watching;

    /// <inheritdoc />
    public int ChangeCount => Volatile.Read(ref _changeEpoch);

    /// <inheritdoc />
    /// <remarks>
    /// The sum of <see cref="ChangeCount"/> and the disk-only writes, rather than a third counter moved beside
    /// the first, so that it moves whenever the change count does by construction: a place that moves one
    /// and forgets the other cannot exist. Both are only compared for equality, so the sum may wrap.
    /// </remarks>
    public int BuildInputCount => unchecked(ChangeCount + Volatile.Read(ref _diskOnlyChanges));

    /// <inheritdoc />
    /// <remarks>
    /// The selection the opener reads; the <c>mcp</c> verb's is a <see cref="Lazy{T}"/> (D85), so asking
    /// here runs discovery at most once, and a setting naming a file that is not there opens nothing (D39).
    /// </remarks>
    public bool OpensWorkspace => _selectWorkspace() is { Failed: false, OpensSomething: true };

    /// <summary>Whether a workspace diagnostic pass has covered this backend's workspace (D126), for the tests.</summary>
    internal bool HasCachedWorkspaceReport => _workspaceDiagnostics.HasReference;

    /// <summary>How many streamed workspace reports this engine has accepted (C76), for the live tests.</summary>
    internal int StreamedWorkspaceReports => Volatile.Read(ref _streamedReports);

    /// <summary>
    /// What <c>getWorkspaceStatus</c> reports for <c>engine</c> when this process launched its own.
    /// </summary>
    internal const string Engine = "owned";

    /// <summary>
    /// What it reports when this process is using another one's Roslyn over the shared pipe (D23).
    /// </summary>
    /// <remarks>
    /// The distinction is worth an answer rather than only a log line: it is how a user finds out
    /// that the <c>lsp</c> and <c>mcp</c> servers in one session are one Roslyn instead of two, and
    /// <c>hostProcessId</c> beside it names which process to look at when the memory question comes
    /// up.
    /// </remarks>
    internal const string AttachedEngine = "attached";

    /// <summary>The workspace root as a <c>file:</c> URI.</summary>
    private string RootUri => new Uri(_workspaceRoot).AbsoluteUri;

    /// <summary>
    /// Starts the backend for a client that has shown up and asked for nothing yet (D76), unless the
    /// machine is short of memory (D134): then the first tool call starts it.
    /// </summary>
    /// <remarks>
    /// <b>Called as soon as a client shows up — <c>notifications/initialized</c> on 2025-06-18, its
    /// first request on 2026-07-28 — not from the first tool call (D76).</b> Every MCP client
    /// starts its servers when the session starts and calls a tool minutes later, if at all — so
    /// launching Roslyn at the handshake spends the 3-45 s load (C31, C53) during time the user is
    /// already spending, and a first tool call then answers immediately instead of being the thing
    /// that pays. A session that never asks a C# question pays for a child process it did not need,
    /// which is the trade this makes deliberately: the alternative makes the *first* question the
    /// slow one, and the first question is the one that decides whether the model uses these tools
    /// again. On a machine short of memory the trade is the other way round, because that child would
    /// be stopped again a few idle minutes later.
    /// </remarks>
    internal void StartEagerly()
    {
        if (_options.LowMemoryShutdownMinutes > 0 && _readMachineMemory?.Invoke() is { IsShort: true } machine)
        {
            if (_logger.IsEnabled(LogLevel.Information))
            {
                var freeMegabytes = BackendMemory.Megabytes(machine.FreeBytes) ?? -1;
                var totalMegabytes = BackendMemory.Megabytes(machine.TotalBytes) ?? -1;

                Log.EagerStartSkipped(_logger, freeMegabytes, totalMegabytes, machine.FreePercent);
            }

            return;
        }

        Start();
    }

    /// <summary>
    /// Starts the backend in the background, once: as a client arrives (<see cref="StartEagerly"/>), or
    /// for the first tool call when nothing has yet.
    /// </summary>
    internal void Start()
    {
        int generation;

        lock (_stateLock)
        {
            if (_startTask is not null || _stopping)
            {
                return;
            }

            generation = _generation;
        }

        // Before the connect is started, so the process id the handshake reports can never be
        // overwritten by a "launching" that arrived late.
        _recycler.OnLaunching();
        _recycler.Start();

        lock (_stateLock)
        {
            if (_startTask is not null || _stopping)
            {
                return;
            }

            _gate.Start();
            _startTask = Task.Run(() => ConnectAsync(generation, CancellationToken.None), CancellationToken.None);
        }

        Log.Starting(_logger, _factory.Description, _workspaceRoot);
    }

    // ---------------------------------------------------------------------------------------------
    // IRoslynEngine
    // ---------------------------------------------------------------------------------------------

    /// <inheritdoc />
    /// <remarks>
    /// <b>The MCP half's activity stamp and its wake point (D95, D96).</b> Every tool calls this
    /// first, <c>getWorkspaceStatus</c> included, so a call is what keeps an owned backend alive and
    /// what relaunches a dormant one. The stamp comes before <c>_opened</c> is read, because the
    /// recycle replaced it as the gate closed and the stamp is what starts the load that completes
    /// the replacement: read the other way round, the call could see the recycled backend's "open".
    /// </remarks>
    public async Task<WorkspaceState> EnsureReadyAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        Start();
        _recycler.RecordActivity();

        Task opened;
        Task handshake;
        ServerEndpoint? host;
        bool wakeFailed;

        lock (_stateLock)
        {
            opened = _opened.Task;
            handshake = _handshake.Task;
            host = _attached ? _server : null;

            // The wake this call asked for may already have failed and replaced _opened (D96); that
            // replacement completes only when a later wake loads, and waiting on it would spend the
            // whole budget to report what is already known.
            wakeFailed = _wakeFailure is not null;
        }

        // An attached engine's activity is the host's to count (D95), and a solution-wide diagnostic
        // pull — which the host deliberately does not count — may be the only thing this call sends.
        host?.Post(ActivityNotification);

        if (!wakeFailed)
        {
            try
            {
                await opened.WaitAsync(timeout, _time, cancellationToken).ConfigureAwait(false);

                // An open gate whose handshake has not been recorded yet is an attached engine whose
                // host replayed readiness right behind its initialize answer: the identity is
                // milliseconds away, and a snapshot taken now would report no Roslyn process at all.
                // Only an open gate: one released because a wake failed (D96) has no handshake coming.
                if (_gate.IsOpen && !handshake.IsCompleted)
                {
                    await handshake.WaitAsync(HandshakeSettle, _time, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (TimeoutException)
            {
                // Not a failure: a workspace that is still loading is the normal state of a session
                // that has just started, and the caller answers with a status rather than an error
                // (D66).
            }
        }

        await FlushFileChangesAsync(cancellationToken).ConfigureAwait(false);

        return Snapshot();
    }

    /// <summary>
    /// Sends the watcher's pending batch, with the hand-over of its changed documents, before the tool
    /// that called <see cref="EnsureReadyAsync"/> asks Roslyn anything (D129).
    /// </summary>
    /// <remarks>
    /// <para>
    /// An edit nobody told Roslyn about — an agent's own <c>Edit</c> tool, a shell — is pending here for
    /// up to the bridge's 200 ms batch, and then reaches the workspace 200 ms or more after that (C80).
    /// Every tool calls <see cref="EnsureReadyAsync"/> first, the mutating ones too, whose edit Roslyn
    /// computes against the text it holds; so an event the operating system has delivered is in the
    /// workspace before any tool's first request, ordered by Roslyn's queue (C81). Nothing pending costs
    /// two uncontended locks. A document moved into place the moment before is waited for, up to
    /// <see cref="FileWatchBridge.MembershipBudget"/>, until Roslyn has said whether a project holds it,
    /// so that a replaced file is handed over rather than reported as new (C92).
    /// </para>
    /// <para>
    /// An attached engine has no watcher of its own (D88): it asks the host to flush the batch Roslyn's
    /// registrations gave the host, and its next request follows on the same pipe, behind it. The host's
    /// flush does not wait for an open question; its answer is normally in by then.
    /// </para>
    /// </remarks>
    /// <param name="cancellationToken">The tool call's cancellation.</param>
    private Task FlushFileChangesAsync(CancellationToken cancellationToken)
    {
        ServerEndpoint? host;

        lock (_stateLock)
        {
            host = _attached ? _server : null;
        }

        if (host is not null)
        {
            host.Post(FlushFileChangesNotification);
            return Task.CompletedTask;
        }

        return _watching.FlushAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<SymbolInformation>> WorkspaceSymbolAsync(
        string query,
        CancellationToken cancellationToken)
    {
        var result = await AskAsync(
            "workspace/symbol",
            new WorkspaceSymbolRequest { Query = query },
            RoslynEngineJsonContext.Default.WorkspaceSymbolRequest,
            cancellationToken).ConfigureAwait(false);

        return Read(result, RoslynEngineJsonContext.Default.SymbolInformationArray) ?? [];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<LspLocation>> ReferencesAsync(
        string uri,
        LspPosition position,
        bool includeDeclaration,
        CancellationToken cancellationToken)
    {
        var result = await AskAsync(
            "textDocument/references",
            new ReferencesRequest
            {
                TextDocument = new TextDocumentRef { Uri = uri },
                Position = position,
                Context = new ReferenceContextShape { IncludeDeclaration = includeDeclaration },
            },
            RoslynEngineJsonContext.Default.ReferencesRequest,
            cancellationToken).ConfigureAwait(false);

        return Read(result, RoslynEngineJsonContext.Default.LspLocationArray) ?? [];
    }

    /// <inheritdoc />
    /// <remarks>
    /// The handler answers <c>Location[]</c> whatever the client declared about links
    /// (<c>FindImplementationsHandler.cs</c> in <c>dotnet/roslyn</c>), so it is read the way
    /// <c>textDocument/references</c> is. An attached engine asks the same way, through the host,
    /// which forwards a request it has no rule of its own for unchanged.
    /// </remarks>
    public async Task<IReadOnlyList<LspLocation>> ImplementationsAsync(
        string uri,
        LspPosition position,
        CancellationToken cancellationToken)
    {
        var result = await AskAsync(
            "textDocument/implementation",
            Position(uri, position),
            RoslynEngineJsonContext.Default.TextDocumentPositionRequest,
            cancellationToken).ConfigureAwait(false);

        return Read(result, RoslynEngineJsonContext.Default.LspLocationArray) ?? [];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<LspLocation>> DefinitionAsync(
        string uri,
        LspPosition position,
        CancellationToken cancellationToken)
    {
        var result = await AskAsync(
            "textDocument/definition",
            Position(uri, position),
            RoslynEngineJsonContext.Default.TextDocumentPositionRequest,
            cancellationToken).ConfigureAwait(false);

        return ReadLocations(result);
    }

    /// <summary>
    /// Reads a navigation answer in any shape LSP 3.17 allows for it: <c>null</c>, one
    /// <c>Location</c>, <c>Location[]</c>, or <c>LocationLink[]</c>, a link read as its target's name.
    /// </summary>
    /// <param name="result">The <c>result</c> member.</param>
    internal static IReadOnlyList<LspLocation> ReadLocations(JsonElement result)
    {
        if (result.ValueKind == JsonValueKind.Object)
        {
            return ReadLocation(result) is { } one ? [one] : [];
        }

        if (result.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var locations = new List<LspLocation>(result.GetArrayLength());

        foreach (var element in result.EnumerateArray())
        {
            if (ReadLocation(element) is { } location)
            {
                locations.Add(location);
            }
        }

        return locations;
    }

    /// <summary>One <c>Location</c> or <c>LocationLink</c>, or null for anything else.</summary>
    /// <param name="element">The element.</param>
    private static LspLocation? ReadLocation(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (!element.TryGetProperty("targetUri", out _))
        {
            return Read(element, RoslynEngineJsonContext.Default.LspLocation);
        }

        return Read(element, RoslynEngineJsonContext.Default.LspLocationLink) is { } link
            ? new LspLocation { Uri = link.TargetUri, Range = link.TargetSelectionRange ?? link.TargetRange }
            : null;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<CallHierarchyItem>> PrepareCallHierarchyAsync(
        string uri,
        LspPosition position,
        CancellationToken cancellationToken)
    {
        var result = await AskAsync(
            "textDocument/prepareCallHierarchy",
            Position(uri, position),
            RoslynEngineJsonContext.Default.TextDocumentPositionRequest,
            cancellationToken).ConfigureAwait(false);

        return Read(result, RoslynEngineJsonContext.Default.CallHierarchyItemArray) ?? [];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<CallHierarchyIncomingCall>> IncomingCallsAsync(
        CallHierarchyItem item,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(item);

        var result = await AskAsync(
            "callHierarchy/incomingCalls",
            new CallHierarchyCallsRequest { Item = item },
            RoslynEngineJsonContext.Default.CallHierarchyCallsRequest,
            cancellationToken).ConfigureAwait(false);

        return Read(result, RoslynEngineJsonContext.Default.CallHierarchyIncomingCallArray) ?? [];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<CallHierarchyOutgoingCall>> OutgoingCallsAsync(
        CallHierarchyItem item,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(item);

        var result = await AskAsync(
            "callHierarchy/outgoingCalls",
            new CallHierarchyCallsRequest { Item = item },
            RoslynEngineJsonContext.Default.CallHierarchyCallsRequest,
            cancellationToken).ConfigureAwait(false);

        return Read(result, RoslynEngineJsonContext.Default.CallHierarchyOutgoingCallArray) ?? [];
    }

    /// <inheritdoc />
    public async Task<LspRange?> PrepareRenameAsync(
        string uri,
        LspPosition position,
        CancellationToken cancellationToken)
    {
        var result = await AskAsync(
            "textDocument/prepareRename",
            Position(uri, position),
            RoslynEngineJsonContext.Default.TextDocumentPositionRequest,
            cancellationToken).ConfigureAwait(false);

        if (result.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        // C23 says a bare Range, and that is what this build sends; the { range, placeholder } shape
        // the specification also allows is read rather than silently deserialised into zeros.
        return result.TryGetProperty("range", out _)
            ? Read(result, RoslynEngineJsonContext.Default.PrepareRenameResult)?.Range
            : Read(result, RoslynEngineJsonContext.Default.LspRange);
    }

    /// <inheritdoc />
    public async Task<WorkspaceEdit?> RenameAsync(
        string uri,
        LspPosition position,
        string newName,
        CancellationToken cancellationToken)
    {
        var result = await AskAsync(
            "textDocument/rename",
            new RenameRequest
            {
                TextDocument = new TextDocumentRef { Uri = uri },
                Position = position,
                NewName = newName,
            },
            RoslynEngineJsonContext.Default.RenameRequest,
            cancellationToken).ConfigureAwait(false);

        return Read(result, RoslynEngineJsonContext.Default.WorkspaceEdit);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<RawCodeAction>> CodeActionsAsync(
        string uri,
        LspRange range,
        IReadOnlyList<RawDiagnostic>? diagnostics,
        CancellationToken cancellationToken)
    {
        var result = await AskAsync(
            "textDocument/codeAction",
            new CodeActionRequest
            {
                TextDocument = new TextDocumentRef { Uri = uri },
                Range = range,
                Context = new CodeActionContextShape { Diagnostics = diagnostics?.ToArray() ?? [] },
            },
            RoslynEngineJsonContext.Default.CodeActionRequest,
            cancellationToken).ConfigureAwait(false);

        return Read(result, RoslynEngineJsonContext.Default.RawCodeActionArray) ?? [];
    }

    /// <inheritdoc />
    public async Task<RawCodeAction> ResolveCodeActionAsync(
        RawCodeAction action,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(action);

        var result = await AskAsync(
            "codeAction/resolve",
            action,
            RoslynEngineJsonContext.Default.RawCodeAction,
            cancellationToken).ConfigureAwait(false);

        return Read(result, RoslynEngineJsonContext.Default.RawCodeAction) ?? action;
    }

    /// <inheritdoc />
    public async Task<WorkspaceEdit?> ResolveFixAllAsync(
        string title,
        JsonElement data,
        FixAllScope scope,
        CancellationToken cancellationToken)
    {
        var result = await AskAsync(
            "codeAction/resolveFixAll",
            new ResolveFixAllRequest { Title = title, Data = data, Scope = scope.ToString() },
            RoslynEngineJsonContext.Default.ResolveFixAllRequest,
            cancellationToken).ConfigureAwait(false);

        if (result.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        // The answer is a resolved code action carrying the edit. Read as a workspace edit too,
        // because a build that answered with the edit directly would otherwise resolve to nothing
        // and read as "there was no fix", which is the wrong thing to tell a model.
        return Read(result, RoslynEngineJsonContext.Default.RawCodeAction)?.Edit
            ?? (result.TryGetProperty("documentChanges", out _)
                ? Read(result, RoslynEngineJsonContext.Default.WorkspaceEdit)
                : null);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<LspTextEdit>> FormattingAsync(
        string uri,
        LspFormattingOptions options,
        CancellationToken cancellationToken)
    {
        var result = await AskAsync(
            "textDocument/formatting",
            new FormattingRequest
            {
                TextDocument = new TextDocumentRef { Uri = uri },
                Options = new FormattingOptionsShape
                {
                    // Clamped, and not defensively-in-general: C59 is that `tabSize: 0` makes
                    // Roslyn's formatter fail a Contract assertion deep inside the trivia engine
                    // and answer -32000 with a stack trace, rather than refusing the argument. This
                    // is the last gate before the wire, so it is where the impossible value stops.
                    TabSize = Math.Max(1, options.TabSize),
                    InsertSpaces = options.InsertSpaces,
                },
            },
            RoslynEngineJsonContext.Default.FormattingRequest,
            cancellationToken).ConfigureAwait(false);

        return Read(result, RoslynEngineJsonContext.Default.LspTextEditArray) ?? [];
    }

    /// <inheritdoc />
    public async Task<DocumentDiagnosticReport> DocumentDiagnosticAsync(
        string uri,
        CancellationToken cancellationToken)
    {
        var result = await AskAsync(
            "textDocument/diagnostic",
            new DocumentDiagnosticRequest { TextDocument = new TextDocumentRef { Uri = uri } },
            RoslynEngineJsonContext.Default.DocumentDiagnosticRequest,
            cancellationToken).ConfigureAwait(false);

        return Read(result, RoslynEngineJsonContext.Default.DocumentDiagnosticReport) ?? new DocumentDiagnosticReport();
    }

    /// <summary>
    /// <c>workspace/diagnostic</c> as a streamed pass that outlives the call (D126), bounded, and
    /// confirmed after a scope change (D83).
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>One pass at a time, in the background.</b> Roslyn processes the workspace pull one source at a
    /// time and, given a partial result token, sends each report the moment it is computed (C76). So the
    /// first project- or solution-scoped call starts a pass, waits for it only as long as its budget,
    /// and answers from whatever has arrived; the pass goes on, and the next call joins it and sees more.
    /// A pass ends when Roslyn answers, when the backend or the scope changes, when it reaches
    /// <see cref="PassCap"/>, or — warm — when it has streamed what the last answered pass did, which is
    /// the moment Roslyn starts holding it (C58, C77).
    /// </para>
    /// <para>
    /// <b>A change restarts it.</b> A pass started before this engine told Roslyn a file changed —
    /// a tool's own edit, or one its watcher saw (D55) — reports what it computed before the change for
    /// every project it had already passed, so the next call replaces it rather than joining it. The
    /// re-walk costs Roslyn little: a held pass re-streamed 2,326 reports in 0.17 s (C77).
    /// </para>
    /// <para>
    /// C57: raising a diagnostic scope does not reach the pull that immediately follows it. So after a
    /// change the cache is dropped (its reports are the old scope's), the pass waits for Roslyn's
    /// refresh and a settle before it starts, and a pass Roslyn answers inside
    /// <see cref="ScopeConfirmBudget"/> that still looks like the old scope — no project reported at all,
    /// or exactly the count from before — is sampled again. Without it,
    /// <c>fixDiagnostics IDE0005 scope: "solution"</c> reports "no occurrence" on a solution that has
    /// one — a confidently wrong answer, which is the failure this product exists to remove.
    /// </para>
    /// </remarks>
    /// <param name="projectPath">The project a project-scoped call asks about, or null for the solution.</param>
    /// <param name="budget">How long this call waits for its scope to be covered.</param>
    /// <param name="cancellationToken">The client's cancellation; it ends the wait, never the pass.</param>
    public async Task<WorkspaceDiagnosticAnswer> WorkspaceDiagnosticAsync(
        string? projectPath,
        TimeSpan budget,
        CancellationToken cancellationToken)
    {
        var started = _time.GetTimestamp();
        bool scopeChanged;

        lock (_stateLock)
        {
            scopeChanged = _scopeChangedSincePull;
            _scopeChangedSincePull = false;
        }

        var baseline = -1;

        if (scopeChanged)
        {
            // Everything held was computed under the old scope, and a pass already running chose its
            // sources under it too (C57): neither may answer for the new one.
            baseline = _workspaceDiagnostics.DiagnosticCount;
            StopPass(TakePass(), "the diagnostic scope changed under it");
            _workspaceDiagnostics.Forget();

            await WaitForRefreshAsync(cancellationToken).ConfigureAwait(false);
            await Task.Delay(ScopeSettle, _time, cancellationToken).ConfigureAwait(false);
        }

        var projects = ResolveProjects();
        var sampling = _time.GetTimestamp();
        var samples = 0;

        while (true)
        {
            samples++;
            EnsurePass(restart: samples > 1);

            await WaitForPassAsync(projects, projectPath, started, budget, cancellationToken).ConfigureAwait(false);

            if (!scopeChanged || !LooksLikeTheOldScope(baseline))
            {
                if (samples > 1)
                {
                    var seconds = _time.GetElapsedTime(sampling).TotalSeconds;
                    Log.ScopeConfirmed(_logger, samples, seconds);
                }

                break;
            }

            if (_time.GetElapsedTime(sampling) >= ScopeConfirmBudget || _time.GetElapsedTime(started) >= budget)
            {
                Log.ScopeUnconfirmed(_logger, samples, ScopeConfirmBudget.TotalSeconds);
                break;
            }

            await WaitForRefreshAsync(cancellationToken).ConfigureAwait(false);
            await Task.Delay(ScopeSettle, _time, cancellationToken).ConfigureAwait(false);
        }

        return _workspaceDiagnostics.Snapshot(projects, projectPath);
    }

    /// <inheritdoc />
    /// <remarks>
    /// The runs are <see cref="TestRunHub"/>'s; this engine sends their requests, routes their streams by
    /// token, and lets them go when its backend changes. Through a shared host the request is forwarded
    /// with its token, and each <c>$/progress</c> carrying it comes back to this process only (D89, D126).
    /// The gate is the tool's to pass first (D66), as for every question: one asked before the workspace
    /// has loaded is answered as if the workspace were empty (C27).
    /// </remarks>
    public Task<TestRunSnapshot> RunTestsAsync(
        string uri,
        LspRange range,
        TimeSpan budget,
        Action<TestRunUpdate>? onUpdate,
        CancellationToken cancellationToken)
    {
        // A run is somebody using the workspace (D95), however long it then streams on its own.
        _recycler.RecordActivity();

        return _testRuns.RunAsync(uri, range, budget, onUpdate, cancellationToken);
    }

    /// <summary>How many <c>textDocument/runTests</c> requests this engine has sent: what a test of joining counts.</summary>
    internal int TestRunRequests => _testRuns.RequestsSent;

    /// <summary>How many test runs have not ended.</summary>
    internal int TestRunsInFlight => _testRuns.InFlight;

    /// <summary>
    /// Whether a pass Roslyn has answered still looks like it chose its sources under the scope before a
    /// change (C57): no project reported at all, or exactly as many diagnostics as before.
    /// </summary>
    /// <remarks>
    /// "No project" is exact for the compiler scope, because under <c>openFiles</c> a workspace pull has
    /// no closed-file sources at all (<c>WorkspaceDocumentsAndProjectDiagnosticSourceProvider</c> in
    /// dotnet/roslyn). The count is the heuristic D83 always used for the analyzer scope: a scope is only
    /// ever raised here, so more is the shape the change takes, and when the budget expires the answer
    /// stands.
    /// </remarks>
    /// <param name="baseline">The cache's diagnostic count before the change, or -1 when it held nothing.</param>
    private bool LooksLikeTheOldScope(int baseline)
    {
        var answered = _workspaceDiagnostics.PassEnded && _workspaceDiagnostics.HasReference;

        return answered
               && (_workspaceDiagnostics.ProjectReportCount == 0
                   || (baseline >= 0 && _workspaceDiagnostics.DiagnosticCount == baseline));
    }

    /// <summary>Waits until the query is covered, the pass ends, or the budget runs out.</summary>
    private async Task WaitForPassAsync(
        IReadOnlyList<WorkspaceProject> projects,
        string? projectPath,
        long started,
        TimeSpan budget,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            Task progress;

            lock (_stateLock)
            {
                // Taken before the checks below, so a signal raised between them is not lost.
                progress = _passProgress.Task;
            }

            if (_workspaceDiagnostics.IsAnswered(projects, projectPath) || _workspaceDiagnostics.PassEnded)
            {
                return;
            }

            var remaining = budget - _time.GetElapsedTime(started);

            if (remaining <= TimeSpan.Zero)
            {
                return;
            }

            try
            {
                await progress.WaitAsync(remaining, _time, cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                return;
            }
        }
    }

    /// <summary>Starts a pass unless one is running that no change has overtaken.</summary>
    /// <param name="restart">Start a new one regardless: a confirming sample after a scope change.</param>
    private void EnsurePass(bool restart)
    {
        WorkspacePass? stale;
        WorkspacePass pass;

        lock (_stateLock)
        {
            var epoch = Volatile.Read(ref _changeEpoch);

            if (!restart && _pass is { } running && running.ChangeEpoch == epoch)
            {
                return;
            }

            stale = _pass;

            pass = new WorkspacePass(
                PassTokenPrefix + Guid.NewGuid().ToString("N"),
                epoch,
                new CancellationTokenSource(PassCap, _time));

            _pass = pass;

            // Begun under the lock that published the pass, so a report can never reach the cache under
            // a token the cache has not been told about.
            _workspaceDiagnostics.Begin(pass.Token);
        }

        StopPass(stale, "a file changed after it started");

        // Armed by the first report and pushed back by every one after it: silence before the stream
        // starts is Roslyn computing, not holding (C77).
        pass.Quiet = _time.CreateTimer(
            static state => ((OwnedRoslynEngine) state!).OnPassQuiet(),
            this,
            Timeout.InfiniteTimeSpan,
            Timeout.InfiniteTimeSpan);

        Log.PassStarted(_logger, pass.Token);
        _ = Task.Run(() => RunPassAsync(pass), CancellationToken.None);
    }

    /// <summary>Sends the pass's one request and records how it ended.</summary>
    private async Task RunPassAsync(WorkspacePass pass)
    {
        try
        {
            var result = await AskAsync(
                "workspace/diagnostic",
                new WorkspaceDiagnosticRequest { PartialResultToken = pass.Token },
                RoslynEngineJsonContext.Default.WorkspaceDiagnosticRequest,
                pass.Cancellation.Token).ConfigureAwait(false);

            // C76: with a token everything was streamed and the response carries nothing, but a build
            // that buffered would put it all here, and it is merged the same way.
            _workspaceDiagnostics.Answer(
                pass.Token,
                Read(result, RoslynEngineJsonContext.Default.WorkspaceDiagnosticReport)?.Items ?? []);

            Log.PassAnswered(_logger, _workspaceDiagnostics.ProjectReportCount);
        }
        catch (OperationCanceledException)
        {
            _workspaceDiagnostics.Stop(
                pass.Token,
                pass.StopReason ?? $"it reached the {PassCap.TotalMinutes:0}-minute limit one pass is given");
        }
        catch (Exception exception) when (exception is IOException or RoslynRequestException or JsonException)
        {
            // The backend went away (D57, D96) or refused: the next call starts another pass on whatever
            // backend there is then.
            _workspaceDiagnostics.Stop(pass.Token, $"the language server stopped answering it ({exception.Message})");
        }
        finally
        {
            lock (_stateLock)
            {
                if (ReferenceEquals(_pass, pass))
                {
                    _pass = null;
                }
            }

            pass.Dispose();
            SignalPassProgress();
        }
    }

    /// <summary>One batch of a pass's stream, off the read loop (C76).</summary>
    private void OnPassReport(string token, JsonElement value)
    {
        // LSP's WorkspaceDiagnosticReportPartialResult, { items: [...] }; a bare array is read too, in
        // case a build ever sends the items alone.
        WorkspaceDocumentDiagnosticReport[]? items;

        try
        {
            items = value.ValueKind switch
            {
                JsonValueKind.Object => value.Deserialize(RoslynEngineJsonContext.Default.WorkspaceDiagnosticReport)?.Items,
                JsonValueKind.Array => value.Deserialize(RoslynEngineJsonContext.Default.WorkspaceDocumentDiagnosticReportArray),
                _ => null,
            };
        }
        catch (JsonException)
        {
            items = null;
        }

        var progress = _workspaceDiagnostics.Accept(token, items ?? []);

        if (!progress.Accepted)
        {
            Log.PassReportDropped(_logger, token);
            return;
        }

        WorkspacePass? pass;

        lock (_stateLock)
        {
            pass = _pass is { } current && string.Equals(current.Token, token, StringComparison.Ordinal) ? current : null;
        }

        pass?.Quiet?.Change(StalledPass, Timeout.InfiniteTimeSpan);

        // Counted once the quiet timer has been pushed back, so whoever waits on the count sees the timer
        // as this report left it.
        Interlocked.Add(ref _streamedReports, items?.Length ?? 0);

        if (progress.MatchesReference && _workspaceDiagnostics.CompleteHeld(token))
        {
            // Everything the last answered pass reported has been reported again, so whatever Roslyn
            // does next is the hold (C77): the pass is complete, and the request is let go now.
            Log.PassHeld(_logger, matched: true);
            StopPass(pass is null ? null : TakePassIf(pass), "it had reported everything");
        }

        if (progress.ProjectArrived)
        {
            SignalPassProgress();
        }
    }

    /// <summary>A pass that had started streaming went <see cref="StalledPass"/> without a report.</summary>
    private void OnPassQuiet()
    {
        WorkspacePass? pass;

        lock (_stateLock)
        {
            pass = _pass;
        }

        if (pass is null)
        {
            return;
        }

        if (_workspaceDiagnostics.CompleteHeld(pass.Token, ResolveProjects()))
        {
            Log.PassHeld(_logger, matched: true);
            StopPass(TakePassIf(pass), "it had reported everything");
            SignalPassProgress();
            return;
        }

        if (_workspaceDiagnostics.HasReference)
        {
            // Warm, short of what the last answered pass reported, and silent for a minute: the anomaly
            // StalledPass exists for. The request is let go, as D83 has always let a held pull go, and
            // the next call starts another pass that re-walks what is already computed.
            Log.PassHeld(_logger, matched: false);
            var taken = TakePassIf(pass);
            _workspaceDiagnostics.Stop(pass.Token, $"Roslyn sent nothing more for {StalledPass.TotalSeconds:0} s");
            StopPass(taken, "it went quiet");
            SignalPassProgress();
        }
    }

    /// <summary>Detaches the running pass, if any, so nothing else can stop or join it.</summary>
    private WorkspacePass? TakePass()
    {
        lock (_stateLock)
        {
            var pass = _pass;
            _pass = null;
            return pass;
        }
    }

    /// <summary>Detaches a pass only if it is still the running one.</summary>
    private WorkspacePass? TakePassIf(WorkspacePass pass)
    {
        lock (_stateLock)
        {
            if (!ReferenceEquals(_pass, pass))
            {
                return null;
            }

            _pass = null;
            return pass;
        }
    }

    /// <summary>Cancels a detached pass's request; Roslyn is told to stop as well (D126).</summary>
    private static void StopPass(WorkspacePass? pass, string reason)
    {
        if (pass is null)
        {
            return;
        }

        pass.StopReason ??= reason;

        try
        {
            pass.Cancellation.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // It ended on its own in the meantime.
        }
    }

    /// <summary>Wakes every call waiting on a pass, and arms the next signal.</summary>
    private void SignalPassProgress()
    {
        TaskCompletionSource signal;

        lock (_stateLock)
        {
            signal = _passProgress;
            _passProgress = Completion();
        }

        signal.TrySetResult();
    }

    /// <summary>Forgets every pass and every report: the backend they describe has gone (D98).</summary>
    private void ForgetWorkspaceDiagnostics(string reason)
    {
        // A new Roslyn is a change too: whatever a tool kept from the old one is stale (D126).
        Interlocked.Increment(ref _changeEpoch);
        StopPass(TakePass(), reason);
        _workspaceDiagnostics.Forget();
        SignalPassProgress();
    }

    /// <summary>
    /// Waits, briefly, for Roslyn to say the client's diagnostics have gone stale.
    /// </summary>
    /// <remarks>
    /// Consumes the signal and arms the next one, so two confirming attempts wait for two refreshes
    /// rather than both returning on the first. A timeout is not a failure: it means Roslyn did not
    /// send one, and the settle delay beside this call is what covers that.
    /// </remarks>
    private async Task WaitForRefreshAsync(CancellationToken cancellationToken)
    {
        TaskCompletionSource refreshed;

        lock (_stateLock)
        {
            refreshed = _diagnosticsRefreshed;
        }

        try
        {
            await refreshed.Task.WaitAsync(RefreshWait, _time, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return;
        }

        lock (_stateLock)
        {
            if (ReferenceEquals(_diagnosticsRefreshed, refreshed))
            {
                _diagnosticsRefreshed = Completion();
            }
        }
    }

    /// <summary>One workspace diagnostic pass: its token, its cancellation, and its quiet timer (D126).</summary>
    private sealed class WorkspacePass(string token, int changeEpoch, CancellationTokenSource cancellation) : IDisposable
    {
        /// <summary>The partial result token every report of the pass arrives under.</summary>
        internal string Token { get; } = token;

        /// <summary>The engine's change count when the pass started; a later change overtakes it.</summary>
        internal int ChangeEpoch { get; } = changeEpoch;

        /// <summary>Cancels the request: at <see cref="PassCap"/>, on a change, or once it is held.</summary>
        internal CancellationTokenSource Cancellation { get; } = cancellation;

        /// <summary>Fires when a warm pass has gone quiet (C77).</summary>
        internal ITimer? Quiet { get; set; }

        /// <summary>Why it was stopped, for the note a partial answer carries.</summary>
        internal string? StopReason { get; set; }

        public void Dispose()
        {
            Quiet?.Dispose();
            Cancellation.Dispose();
        }
    }

    /// <inheritdoc />
    public Task SetCompilerDiagnosticsScopeAsync(
        CompilerDiagnosticsScope scope,
        CancellationToken cancellationToken)
    {
        lock (_stateLock)
        {
            if (_compilerScope == scope)
            {
                // Already in effect. The round trip is not free and Roslyn keeps the setting for the
                // life of the session, so a second solution pull costs one request instead of three.
                return Task.CompletedTask;
            }

            _compilerScope = scope;

            // C57: the pull that immediately follows a scope change still answers from the old one.
            _scopeChangedSincePull = true;
        }

        return ApplyConfigurationAsync(
            ConfigurationResponder.CompilerDiagnosticsScopeSection,
            scope == CompilerDiagnosticsScope.FullSolution
                ? "\"fullSolution\""u8.ToArray()
                : "\"openFiles\""u8.ToArray(),
            cancellationToken);
    }

    /// <inheritdoc />
    public Task SetAnalyzerDiagnosticsScopeAsync(
        CompilerDiagnosticsScope scope,
        CancellationToken cancellationToken)
    {
        lock (_stateLock)
        {
            if (_analyzerScope == scope)
            {
                return Task.CompletedTask;
            }

            _analyzerScope = scope;
            _scopeChangedSincePull = true;
        }

        return ApplyConfigurationAsync(
            ConfigurationResponder.AnalyzerDiagnosticsScopeSection,
            scope == CompilerDiagnosticsScope.FullSolution
                ? "\"fullSolution\""u8.ToArray()
                : "\"openFiles\""u8.ToArray(),
            cancellationToken);
    }

    /// <inheritdoc />
    public Task SetOrganizeImportsOnFormatAsync(bool enabled, CancellationToken cancellationToken)
    {
        lock (_stateLock)
        {
            if (_organizeImports == enabled)
            {
                return Task.CompletedTask;
            }

            _organizeImports = enabled;
        }

        return ApplyConfigurationAsync(
            ConfigurationResponder.OrganizeImportsOnFormatSection,
            enabled ? "true"u8.ToArray() : "false"u8.ToArray(),
            cancellationToken);
    }

    /// <inheritdoc />
    public Task OpenDocumentAsync(string uri, string text, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(uri);
        ArgumentNullException.ThrowIfNull(text);

        // Through the mirror, so a backend that dies gets every open document replayed at the text
        // it was opened with (D57) rather than at whatever is on disk by then.
        var body = DocumentMirror.BuildDidOpen(new MirroredDocument(uri, "csharp", 1, text));
        _mirror.Open(body);

        // After the mirror, so a wake this causes replays the document it was woken for (D95).
        _recycler.RecordActivity();
        Notify(body);

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task CloseDocumentAsync(string uri, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(uri);

        var body = JsonRpcErrors.Notification(
            "textDocument/didClose",
            JsonSerializer.SerializeToUtf8Bytes(
                new DidCloseRequest { TextDocument = new TextDocumentRef { Uri = uri } },
                RoslynEngineJsonContext.Default.DidCloseRequest));

        _mirror.Close(body);
        _recycler.RecordActivity();
        Notify(body);

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public bool IsDocumentOpen(string uri) => _mirror.Find(uri) is not null;

    /// <inheritdoc />
    public async Task<string?> OpenTextAsync(string uri, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(uri);

        bool attached;

        lock (_stateLock)
        {
            attached = _attached;
        }

        if (!attached)
        {
            // The mirror holds every client's documents when this engine hosts (D91), its own otherwise.
            return _mirror.FindFile(uri)?.Text;
        }

        try
        {
            var result = await RequestAsync(
                    SharedRoslynHost.DocumentTextMethod,
                    BuildDocumentTextRequest(uri),
                    cancellationToken)
                .ConfigureAwait(false);

            return result.ValueKind == JsonValueKind.String ? result.GetString() : null;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            Log.DocumentTextFailed(_logger, uri, exception.Message);
            return null;
        }
    }

    /// <summary>Renders the shared host's <c>documentText</c> parameters: a bare <c>textDocument</c>.</summary>
    /// <param name="uri">The document.</param>
    private static byte[] BuildDocumentTextRequest(string uri)
    {
        var buffer = new System.Buffers.ArrayBufferWriter<byte>(uri.Length + 32);

        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteStartObject("textDocument"u8);
            writer.WriteString("uri"u8, uri);
            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        return buffer.WrittenSpan.ToArray();
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<DocumentSymbolNode>> DocumentSymbolAsync(
        string uri,
        CancellationToken cancellationToken)
    {
        var result = await AskAsync(
            "textDocument/documentSymbol",
            new DocumentDiagnosticRequest { TextDocument = new TextDocumentRef { Uri = uri } },
            RoslynEngineJsonContext.Default.DocumentDiagnosticRequest,
            cancellationToken).ConfigureAwait(false);

        return Read(result, RoslynEngineJsonContext.Default.DocumentSymbolNodeArray) ?? [];
    }

    /// <inheritdoc />
    /// <remarks>
    /// Roslyn answers <c>null</c> for a file no project holds (C83). An answer that cannot be read is an
    /// error rather than that <c>null</c>, because "no project holds it" is a verdict D128 acts on.
    /// </remarks>
    public async Task<IReadOnlyList<ProjectContext>?> ProjectContextsAsync(string uri, CancellationToken cancellationToken)
    {
        var result = await AskAsync(
            "textDocument/_vs_getProjectContexts",
            new ProjectContextsRequest { TextDocument = new TextDocumentRef { Uri = uri } },
            RoslynEngineJsonContext.Default.ProjectContextsRequest,
            cancellationToken).ConfigureAwait(false);

        if (result.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return null;
        }

        return Read(result, RoslynEngineJsonContext.Default.ProjectContextList) is { } list
            ? list.ProjectContexts ?? []
            : throw new InvalidDataException(
                "Roslyn answered 'textDocument/_vs_getProjectContexts' with an unreadable " + result.ValueKind + ".");
    }

    /// <inheritdoc />
    public Task NotifyFilesChangedAsync(IReadOnlyList<FileChange> changes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(changes);

        if (changes.Count == 0)
        {
            return Task.CompletedTask;
        }

        // A tool wrote files (D95). A dormant backend loses nothing by not hearing about them — the
        // reload reads the disk — but the call that wrote them is somebody using the workspace.
        _recycler.RecordActivity();

        // A workspace pass that started before this has already reported some of these files (D126).
        Interlocked.Increment(ref _changeEpoch);

        var events = new List<FileEventShape>(changes.Count + 1);
        var nudged = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var change in changes)
        {
            if (change.HandedOver)
            {
                // Roslyn holds its text already (D128), and at the pin an entry for it would only reload
                // a single-target project (C93).
                continue;
            }

            events.Add(new FileEventShape { Uri = change.Uri, Type = (int) change.Type });

            // C33: a Created event for a new .cs file does nothing at all. What makes Roslyn
            // re-evaluate — and the new type appear — is a Changed event for the owning project file,
            // even with that file untouched on disk. `applyCodeAction` on "Move type to X.cs" is
            // exactly this case, so without the nudge the moved type would vanish from the workspace.
            if (!TryLocalPath(change.Uri, out var path)
                || !FileWatchBridge.NeedsProjectNudge(path, (int) change.Type)
                || FileWatchBridge.NearestProjectFile(path, _workspaceRoot) is not { } project
                || !nudged.Add(project))
            {
                continue;
            }

            events.Add(new FileEventShape
            {
                Uri = new Uri(project).AbsoluteUri,
                Type = FileWatchBridge.Changed,
            });
        }

        // Sent even with nothing left in it: through a shared host this notification is how the write is
        // counted (D133), and Roslyn does nothing with an empty list.
        Notify(JsonRpcErrors.Notification(
            "workspace/didChangeWatchedFiles",
            JsonSerializer.SerializeToUtf8Bytes(
                new DidChangeWatchedFilesRequest { Changes = [.. events] },
                RoslynEngineJsonContext.Default.DidChangeWatchedFilesRequest)));

        // And every client attached to this engine's Roslyn is told (D133).
        WorkspaceChanged?.Invoke(WorkspaceChangeKind.Text);

        if (nudged.Count > 0)
        {
            Log.Nudged(_logger, nudged.Count);
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public async Task<string?> HoverAsync(string uri, LspPosition position, CancellationToken cancellationToken)
    {
        var result = await AskAsync(
            "textDocument/hover",
            Position(uri, position),
            RoslynEngineJsonContext.Default.TextDocumentPositionRequest,
            cancellationToken).ConfigureAwait(false);

        var hover = Read(result, RoslynEngineJsonContext.Default.HoverResult);

        return SignatureOf(hover?.Contents?.Value);
    }

    /// <summary>
    /// The signature line out of Roslyn's hover markdown: the first line of its opening
    /// <c>```csharp</c> fence (S5).
    /// </summary>
    /// <remarks>
    /// Everything after that fence is documentation — the summary, the parameter list, the remarks —
    /// which is worth reading in an editor and is noise in a list of symbol matches. If the fence is
    /// not there the first non-empty line is used, because a hover that changed shape should degrade
    /// to something rather than to nothing.
    /// </remarks>
    /// <param name="markdown">The hover's markdown, or null.</param>
    internal static string? SignatureOf(string? markdown)
    {
        if (markdown is not { Length: > 0 })
        {
            return null;
        }

        var lines = markdown.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var inFence = false;

        foreach (var line in lines)
        {
            var trimmed = line.Trim();

            if (trimmed.StartsWith("```", StringComparison.Ordinal))
            {
                if (inFence)
                {
                    break;
                }

                inFence = true;
                continue;
            }

            if (inFence && trimmed.Length > 0)
            {
                return trimmed;
            }
        }

        foreach (var line in lines)
        {
            var trimmed = line.Trim();

            if (trimmed.Length > 0 && !trimmed.StartsWith("```", StringComparison.Ordinal))
            {
                return trimmed;
            }
        }

        return null;
    }

    // ---------------------------------------------------------------------------------------------
    // IAdapterChannel - what the file-watch bridge is allowed to do
    // ---------------------------------------------------------------------------------------------

    /// <inheritdoc />
    bool IAdapterChannel.BackendConnected => Server is not null;

    /// <inheritdoc />
    ReadinessState IAdapterChannel.Readiness => _gate.State;

    /// <inheritdoc />
    string? IAdapterChannel.WorkspaceRoot => _workspaceRoot;

    /// <inheritdoc />
    /// <remarks>
    /// Only the watcher sends through here (D55), so every call is a change on disk that a running
    /// workspace pass may already have reported on (D126).
    /// </remarks>
    void IAdapterChannel.NotifyServer(ReadOnlyMemory<byte> body)
    {
        Interlocked.Increment(ref _changeEpoch);
        Server?.Post(body);
        WorkspaceChanged?.Invoke(WorkspaceChangeKind.Text);
    }

    /// <inheritdoc />
    /// <remarks>There is no LSP client in this process; an MCP client asks rather than being told.</remarks>
    void IAdapterChannel.NotifyClient(ReadOnlyMemory<byte> body)
    {
    }

    /// <inheritdoc />
    void IAdapterChannel.LogToClient(int type, string message) => Log.Notice(_logger, message);

    /// <inheritdoc />
    Task<JsonElement> IAdapterChannel.AskAsync(
        string method,
        ReadOnlyMemory<byte> rawParams,
        CancellationToken cancellationToken) => RequestAsync(method, rawParams, cancellationToken);

    // ---------------------------------------------------------------------------------------------
    // ISharedEngineHost - what an attached claude-roslyn-lsp process is allowed to do (D87)
    // ---------------------------------------------------------------------------------------------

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
    /// Raised for this engine's own writes (<see cref="NotifyFilesChangedAsync"/>) and its watcher's batches,
    /// the two places its count moved before D133, and as a disk-only change for a write its watcher saw to a
    /// document a client holds open; an attached client's change is
    /// <see cref="ISharedEngineHost.RecordClientChange"/>, which the host announces itself.
    /// </remarks>
    public event Action<WorkspaceChangeKind>? WorkspaceChanged;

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
    /// <remarks>
    /// An LSP client attached to this engine's Roslyn edited a document it has open, which the watcher will
    /// never report (D56): a test run or a workspace pass from before it is of code that is gone (D133).
    /// </remarks>
    void ISharedEngineHost.RecordClientChange() => Interlocked.Increment(ref _changeEpoch);

    /// <inheritdoc />
    async Task<byte[]> ISharedEngineHost.ForwardAsync(
        byte[] request,
        byte[] replyIdToken,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(replyIdToken);

        return await SharedForwarding
            .ForwardAsync(request, replyIdToken, RequestAsync, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    void ISharedEngineHost.NotifyBackend(ReadOnlyMemory<byte> body) => Notify(body);

    /// <inheritdoc />
    void ISharedEngineHost.FlushFileChanges() => _watching.Flush();

    /// <inheritdoc />
    Task ISharedEngineHost.SetOptionAsync(string section, byte[] rawValue, CancellationToken cancellationToken) =>
        ConfigurationRoundTrip.ApplyAsync(_configuration, section, rawValue, Notify, _time, _logger, cancellationToken);

    // ---------------------------------------------------------------------------------------------
    // IRecycleTarget - this engine's half of an idle recycle (D96-D99)
    // ---------------------------------------------------------------------------------------------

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

            return !stopping
                   && server is { Connection.Attached: false }
                   && _gate.IsOpen
                   && _gate.HeldCount == 0
                   && _serverBound.PendingCount == 0;
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// Unlike the <c>lsp</c> verb this engine has no replay for a request that is already at Roslyn
    /// — a tool call is a method waiting on an answer, not bytes that can be sent again — so the
    /// recycle is abandoned whenever anything is in flight once the gate has closed, rather than
    /// stopping the backend under it.
    /// </remarks>
    async Task<bool> IRecycleTarget.RecycleAsync(RecycleDecision decision)
    {
        ServerEndpoint server;
        int generation;
        Task? pump;
        TaskCompletionSource closed;

        lock (_stateLock)
        {
            if (_stopping || _server is not { Connection.Attached: false } current)
            {
                return false;
            }

            server = current;
            generation = _generation;
            pump = _serverPump;
            _recyclingGeneration = generation;
        }

        if (!_gate.MarkDormant())
        {
            AbandonRecycle(generation);
            return false;
        }

        lock (_stateLock)
        {
            // Replaced as the gate closes, so a tool call that stamps activity from now on waits for
            // the relaunched workspace instead of reading the recycled one's "open" and asking a
            // server that is shutting down.
            closed = Completion();
            _opened = closed;
        }

        if (_serverBound.PendingCount > 0 || _recycler.WakePending)
        {
            if (AbandonRecycle(generation))
            {
                // Somebody is using it after all, and nothing has been said to Roslyn yet: open again,
                // and let whoever started waiting on the replacement go.
                _gate.CancelDormant();
                closed.TrySetResult();
                return false;
            }

            return true;
        }

        // Nothing below may throw out of here (finding 2 of the 0.2.0 review): the gate is dormant and
        // _opened replaced, and a recycle that failed half way and reported "nothing changed" would
        // leave every later call waiting on a gate nothing wakes.
        try
        {
            await server.StopByProtocolAsync(_serverBound, _time).ConfigureAwait(false);

            if (pump is not null)
            {
                try
                {
                    await pump.WaitAsync(ShutdownWait, _time, CancellationToken.None).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    Log.StreamOutlivedBackend(_logger);
                    OnBackendGone(server);
                }
            }

            return true;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // Told to shut down, so it cannot be put back into service: end it as best we can and
            // retire it by hand. The gate is dormant and the next call wakes a fresh one.
            Log.RecycleStopFailed(_logger, exception.Message);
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
            _wakeFailure = null;
        }

        if (!_gate.MarkWaking())
        {
            return;
        }

        _load.Reset();
        _recycler.OnLaunching();

        lock (_stateLock)
        {
            _reloadingAfterRecycle = true;
        }

        Log.Waking(_logger);

        // The crash path's reconnect (D57) without its supervisor (D99): replay the mirror, re-apply
        // the settings a tool changed, re-open the solution.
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

    // ---------------------------------------------------------------------------------------------
    // Backend lifecycle
    // ---------------------------------------------------------------------------------------------

    /// <summary>Connect, initialize, replay the mirror, open the workspace.</summary>
    /// <param name="generation">Which attempt this is, so a superseded one stays quiet (D57).</param>
    /// <param name="cancellationToken">Abandons the attempt.</param>
    private async Task ConnectAsync(int generation, CancellationToken cancellationToken)
    {
        ServerEndpoint server;

        try
        {
            var connection = await _factory.ConnectAsync(cancellationToken).ConfigureAwait(false);
            server = new ServerEndpoint(connection, _logger);
        }
        catch (Exception exception) when (!BackendStartFailure.IsCancellation(exception, cancellationToken))
        {
            // Every start here is given CancellationToken.None, so every cancellation that ends one is
            // a failure — a download that timed out above all (C71). Filtering them out, as this did,
            // left the task faulted with nobody observing it and the tools answering `loading` until
            // the readiness budget ran out (D66), never `failed` with a reason.
            FailIfCurrent(
                generation,
                $"the Roslyn backend could not be started ({BackendStartFailure.Describe(exception)})",
                exception,
                server: null);

            return;
        }

        // D98: the previous backend's registrations were made under ids the new one will never
        // unregister, and its watchers would otherwise pile up one set per relaunch.
        _registrations.Clear();

        ServerEndpoint? retired;

        lock (_stateLock)
        {
            if (_stopping || _generation != generation)
            {
                _ = server.DisposeAsync().AsTask();
                return;
            }

            _server = server;
            _serverPump = Task.Run(() => PumpServerAsync(server), CancellationToken.None);

            // Which of the two backends this is decides how a configuration change is routed (D90)
            // and what getWorkspaceStatus reports for `engine` (D23).
            _attached = server.Connection.Attached;
            _hostProcessId = server.Connection.HostProcessId;

            // Everything this engine remembers about a particular Roslyn process belongs to the one
            // that went. C45's id is read again from the new handshake, and the cached workspace
            // report is not a fallback any more: a pull the new process holds means "nothing new
            // since I last told you", and this process has told us nothing yet (C58).
            _backendProcessId = null;
            _hostBackendSeen = null;

            retired = _retired;
            _retired = null;
        }

        ForgetWorkspaceDiagnostics("the language server was relaunched");
        _testRuns.StopAll("the language server was relaunched");

        if (retired is not null)
        {
            // D98: released only now that a successor exists, so a shared host's wrapper sees a
            // superseded connection and releases the dead process's handles without withdrawing the
            // session file the attached clients are using.
            await retired.DisposeAsync().ConfigureAwait(false);
        }

        var budget = TimeSpan.FromSeconds(_options.ReadyTimeoutSeconds);

        try
        {
            var completion = Completion<JsonElement>();
            var initializeId = _serverBound.Register("initialize", completion);

            server.Post(ServerEndpoint.BuildInitialize(
                IdMap.TokenFor(initializeId),
                RootUri,
                workspaceFolders: null,
                watchFiles: true));

            var result = await completion.Task.WaitAsync(budget, _time, cancellationToken).ConfigureAwait(false);

            RecordBackendIdentity(result);

            // The idle policy measures C45's process when it is the child this engine launched, and
            // compacts only then (D100, D101); an attached engine's is the host's child, and the host
            // measures and decides about it itself.
            ReportLaunched(server, result);
        }
        catch (Exception exception) when (exception is not OperationCanceledException
                                              || cancellationToken.IsCancellationRequested)
        {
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

        // A relaunch re-opens whatever this engine had open, at the text it was opened with (D57).
        foreach (var replay in _mirror.BuildReplay())
        {
            server.Post(replay);
        }

        // Whatever a tool changed before the crash has to be re-applied too: Roslyn keeps these for
        // the life of a process and the new one has never heard of them.
        ReapplyConfiguration(server);

        var selection = _selectWorkspace();

        lock (_stateLock)
        {
            _selection = selection;
        }

        var open = _opener.Build();
        _gate.WorkspaceDescription = open.Description;

        if (open.Notification is { } notification)
        {
            server.Post(notification);
        }

        if (!open.OpensSomething)
        {
            // Nothing will ever report projectInitializationComplete, so waiting would be a hang.
            // Misc-files mode is degraded, not broken (C28), and the log says so.
            _gate.MarkProjectsLoaded();
        }
    }

    /// <summary>Reads Roslyn's messages until the connection ends.</summary>
    private async Task PumpServerAsync(ServerEndpoint server)
    {
        try
        {
            while (await server.ReadAsync(CancellationToken.None).ConfigureAwait(false) is { } body)
            {
                DispatchServer(server, body);
            }
        }
        catch (Exception exception) when (exception is LspProtocolException or IOException or ObjectDisposedException)
        {
            Log.StreamFailed(_logger, exception);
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

        switch (info.Kind)
        {
            case LspMessageKind.Invalid:
                Log.NotAMessage(_logger);
                return;

            case LspMessageKind.Response:
            case LspMessageKind.ErrorResponse:
                CompleteServerResponse(body, info);
                return;

            default:
                break;
        }

        // A workspace pass's stream (C76, D126) or a test run's (C87, D132). Kept from the handler table,
        // which would log it as work-done progress — but still raised for a shared host, because an
        // attached engine's pass and run tokens have the same prefixes as this engine's own: the host
        // routes a token to the client whose forwarded request carried it, and drops the rest (D88),
        // where consuming the report here would drop the attached client's stream instead.
        if (string.Equals(info.Method, "$/progress", StringComparison.Ordinal)
            && PartialResults.TryReadProgress(body, out var token, out var value))
        {
            if (token.StartsWith(PassTokenPrefix, StringComparison.Ordinal))
            {
                OnPassReport(token, value);
                BackendMessage?.Invoke(body);
                return;
            }

            // A run that is no longer waited for is one that was let go, and its late results are
            // nobody's here (C89).
            if (token.StartsWith(TestRunHub.TokenPrefix, StringComparison.Ordinal))
            {
                _testRuns.OnPartial(token, value);
                BackendMessage?.Invoke(body);
                return;
            }
        }

        Observe(body, info);

        // Everything the mediation answers on the client's behalf — registrations, configuration,
        // progress, projectInitializationComplete, the prompts a headless client cannot answer — is
        // answered here by the same table (D44's argument, minus the peer to forward to).
        _serverHandler.Handle(body, info, answer: message => server.Post(message), forward: static _ => { });

        // The shared host, when there is one, filters its fan-out out of this stream (D89). Raised
        // after the table has run, so a request Roslyn is waiting on has already been answered by the
        // one process that owes it an answer.
        BackendMessage?.Invoke(body);
    }

    /// <summary>Reads the two notifications that say how the load is going.</summary>
    /// <remarks>
    /// A pure observation, before the handler table runs and without changing what it does. The
    /// progress stream carries the project count at every log level; the log lines carry the
    /// per-project outcomes and only exist when somebody raised the child's level (D37).
    /// </remarks>
    private void Observe(ReadOnlySpan<byte> body, in LspMessageInfo info)
    {
        switch (info.Method)
        {
            case "$/progress":
                if (ParamsOf(body, LspJsonContext.Default.ProgressParams)?.Value is { } value)
                {
                    _load.OnProgressMessage(value.Message);
                    _load.OnProgressMessage(value.Title);
                }

                return;

            case "window/logMessage":
            case "window/showMessage":
                if (ParamsOf(body, LspJsonContext.Default.LogMessageParams) is { } log)
                {
                    _load.OnLogMessage(log.Message, log.Type);
                    Log.FromRoslyn(_logger, log.Message ?? string.Empty);
                }

                return;

            default:
                return;
        }
    }

    /// <summary>Routes an answer back to the call that asked for it.</summary>
    private void CompleteServerResponse(byte[] body, in LspMessageInfo info)
    {
        if (!info.Id.TryGetInt32(out var outboundId) || !_serverBound.TryComplete(outboundId, out var pending))
        {
            Log.Unmatched(_logger, info.Id);
            return;
        }

        if (pending.Completion is { } completion)
        {
            RoslynResponses.Complete(body, info, pending.Method, completion);
        }
    }

    /// <summary>The backend went away: fail what was waiting, and decide about a relaunch (D57).</summary>
    /// <remarks>
    /// A backend an idle recycle was stopping is not a crash (D99): the flag is tagged with its
    /// generation and read in the same lock block, the supervisor is not asked anything, and the gate
    /// stays dormant until the next call wakes it.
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
                // A read loop this engine has already let go of — a recycle retired by hand.
                return;
            }

            if (current)
            {
                _server = null;

                // D98: released once a successor exists, or at disposal — never here, where a shared
                // host's wrapper would read it as the host going away.
                _retired = server;
            }

            recycling = !stopping && _recyclingGeneration == _generation;
            _recyclingGeneration = null;
            generation = stopping ? _generation : ++_generation;

            if (recycling)
            {
                // A client attaching while this is dormant waits for the relaunched backend's own
                // handshake (C45) rather than being answered out of the corpse's.
                _handshake = Completion<byte[]>();
            }
        }

        foreach (var request in _serverBound.DrainAll())
        {
            request.Completion?.TrySetException(new IOException(
                recycling
                    ? "The Roslyn backend was stopped because the session is idle; the next call relaunches it."
                    : "The Roslyn backend closed the connection."));
        }

        if (stopping || recycling)
        {
            return;
        }

        switch (_supervisor.Decide(stopping: false, out var attempt))
        {
            case RestartDecision.Restart:
                // Shut again first: a tool call that arrives in the gap waits for the reloaded
                // workspace rather than being answered emptily by a backend that has not loaded it
                // (C27).
                _gate.MarkRestarting();
                _load.Reset();

                lock (_stateLock)
                {
                    _opened = Completion();

                    // A relaunched Roslyn is a different process with a different _roslyn_processId
                    // (C45), so a client attaching from now on must be told about the new one rather
                    // than about the corpse.
                    _handshake = Completion<byte[]>();
                }

                Log.Relaunching(_logger, attempt, RoslynSupervisor.MaxRestarts);
                _recycler.OnLaunching();
                _ = Task.Run(() => ConnectAsync(generation, CancellationToken.None), CancellationToken.None);
                break;

            case RestartDecision.GiveUp:
            default:
                FailIfCurrent(generation, RoslynSupervisor.GiveUpReason, exception: null, server: null);
                break;
        }
    }

    /// <summary>The gate opened, or gave up. Either way every waiting call stops waiting.</summary>
    private void OnGateOpened(ReadinessState state)
    {
        if (state is ReadinessState.ProjectsLoaded or ReadinessState.LoadTimedOut)
        {
            // The registrations arrived while the solution was loading; this is the first moment they
            // are complete enough to be worth standing watchers up for.
            _watching.Schedule(_registrations.Watchers);

            // The idle clock's baseline is due a minute from now — when the workspace really loaded;
            // after a timeout it waits for LoadedLate instead (D100).
            _recycler.OnWorkspaceReady(loaded: state == ReadinessState.ProjectsLoaded);
        }

        TaskCompletionSource opened;

        lock (_stateLock)
        {
            opened = _opened;
            _reloadingAfterRecycle = false;
            _wakeGeneration = null;
            _wakeFailures = 0;
            _wakeFailure = null;
        }

        opened.TrySetResult();
    }

    /// <summary>Records a startup failure, unless a newer attempt has already superseded this one.</summary>
    private void FailIfCurrent(int generation, string reason, Exception? exception, ServerEndpoint? server)
    {
        lock (_stateLock)
        {
            if (_generation != generation)
            {
                Log.Superseded(_logger, reason);
                return;
            }
        }

        if (TryFailWake(generation, reason, server))
        {
            return;
        }

        Log.Failed(_logger, reason, exception);
        _gate.MarkFailed(reason);
    }

    /// <summary>
    /// A wake's relaunch failed: answer the calls that waited for it and go back to sleep, rather than
    /// failing an engine that was working (D96). The same rule, and the same budget, as the
    /// <c>lsp</c> verb's.
    /// </summary>
    /// <returns>True when the failure was a wake's and has been absorbed.</returns>
    private bool TryFailWake(int generation, string reason, ServerEndpoint? server)
    {
        ServerEndpoint? abandoned = null;
        TaskCompletionSource waiting;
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

            _generation++;
            _reloadingAfterRecycle = false;
            _wakeFailure = reason;

            // The calls waiting on this wake are let go now, with the state below; the next one waits
            // on a fresh wake.
            waiting = _opened;
            _opened = Completion();
        }

        if (!_gate.ReturnToDormant(
                $"the Roslyn backend could not be relaunched after this session was idle ({reason}); "
                + "the next call tries again"))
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

        waiting.TrySetResult();

        if (abandoned is not null)
        {
            _ = TerminateQuietlyAsync(abandoned);
        }

        Log.WakeFailed(_logger, failures, BackendRecycler.MaxConsecutiveWakeFailures, reason);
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

    /// <summary>Tells the idle policy which process to measure, and whether it may be compacted.</summary>
    private void ReportLaunched(ServerEndpoint server, JsonElement result)
    {
        if (server.Connection.Attached)
        {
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
    /// The host this engine is attached to replaced its Roslyn, or changed what it is doing (D105).
    /// </summary>
    /// <remarks>
    /// The cached workspace report is the C58 fallback — "Roslyn holding the pull means nothing has
    /// changed since it last answered" — and that is untrue of a Roslyn that has never answered this
    /// engine. Without forgetting it, an attached <c>getDiagnostics scope: "solution"</c> that
    /// woke a dormant host would be held through the reload past its warm budget and fall back to
    /// the report of the process that was recycled, answering <c>ok</c> about a workspace nobody had
    /// looked at.
    /// </remarks>
    private void OnHostBackendChanged()
    {
        if (_serverHandler.HostBackend is not { } host)
        {
            return;
        }

        bool forget;

        lock (_stateLock)
        {
            (int? ProcessId, int Recycles) seen = (host.ProcessId, host.Recycles);

            // A host that is stopping or relaunching its Roslyn has no backend the report could be
            // about, and a running one under a different process id or recycle count is a backend
            // this engine has never been answered by.
            forget = host.State != BackendStatus.RunningState
                     || (_hostBackendSeen is { } previous && previous != seen);

            _hostBackendSeen = seen;

            if (host.ProcessId is { } processId)
            {
                _backendProcessId = processId;
            }
        }

        if (forget)
        {
            // And a pass forwarded to the old one is cancelled, so the host stops forwarding it (D126).
            ForgetWorkspaceDiagnostics("the shared host's language server changed");
            _testRuns.StopAll("the shared host's language server changed");
        }
    }

    /// <summary>
    /// The host this engine is attached to told Roslyn of a change this engine did not make, or saw a write
    /// on disk to a document a client there holds open (D133).
    /// </summary>
    /// <remarks>
    /// Another client's edit to a document it has open, or the host's own watcher's batch: an attached
    /// engine has neither the watcher (Roslyn registers it with the host, D88) nor the client, so this is
    /// the only word of either it gets. A count moves once per announcement; the host coalesces a burst
    /// into a few (<see cref="SharedRoslynHost.AnnouncementWindow"/>), and its own number is not read. A
    /// disk-only announcement moves the build count alone: Roslyn's text is the client's still, so a
    /// workspace pass and the Razor answers kept from it are as current as they were.
    /// </remarks>
    /// <param name="kind">What the announced changes reached.</param>
    private void OnHostWorkspaceChanged(WorkspaceChangeKind kind)
    {
        if (kind == WorkspaceChangeKind.Disk)
        {
            Interlocked.Increment(ref _diskOnlyChanges);
        }
        else
        {
            Interlocked.Increment(ref _changeEpoch);
        }
    }

    /// <summary>
    /// This engine's watcher saw a write on disk to a document a client holds open, which it did not post to
    /// Roslyn (D56): what a test run builds has changed, and what Roslyn answers from has not (D133).
    /// </summary>
    /// <remarks>
    /// Every client attached to this engine's Roslyn is told, as a disk-only change: its own watcher is
    /// this one (D88).
    /// </remarks>
    private void OnOpenDocumentChangedOnDisk()
    {
        Interlocked.Increment(ref _diskOnlyChanges);
        WorkspaceChanged?.Invoke(WorkspaceChangeKind.Disk);
    }

    // ---------------------------------------------------------------------------------------------
    // Requests
    // ---------------------------------------------------------------------------------------------

    /// <summary>Serialises a request's parameters and asks Roslyn.</summary>
    private Task<JsonElement> AskAsync<T>(
        string method,
        T parameters,
        JsonTypeInfo<T> typeInfo,
        CancellationToken cancellationToken) =>
        RequestAsync(method, JsonSerializer.SerializeToUtf8Bytes(parameters, typeInfo), cancellationToken);

    /// <summary>Sends one request and waits for its answer.</summary>
    /// <remarks>
    /// Cancelling both forgets the pending entry and tells Roslyn to stop, because a request the
    /// caller abandoned is a compilation Roslyn would otherwise finish for nobody.
    /// </remarks>
    private async Task<JsonElement> RequestAsync(
        string method,
        ReadOnlyMemory<byte> rawParams,
        CancellationToken cancellationToken)
    {
        if (Server is not { } server)
        {
            throw new IOException(
                $"There is no Roslyn backend to ask '{method}'. "
                + (_gate.FailureReason is { } reason
                    ? reason + "; run `" + ServerVersion.Name + " doctor`."
                    : "It is being relaunched; try again in a moment."));
        }

        var completion = Completion<JsonElement>();
        var outboundId = _serverBound.Register(method, completion);

        server.Post(JsonRpcErrors.Request(IdMap.TokenFor(outboundId), method, rawParams.Span));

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

    /// <summary>Sends a notification, dropping it when there is no backend to send it to.</summary>
    private void Notify(ReadOnlyMemory<byte> body)
    {
        if (Server is { } server && _gate.NotificationsAllowed)
        {
            server.Post(body);
        }
    }

    /// <summary>
    /// Changes one Roslyn setting and waits for the pull that makes it real (D77, D90).
    /// </summary>
    /// <remarks>
    /// Two routes, because there are two things this engine can be talking to. Over its own Roslyn it
    /// sets the override in its own responder and tells Roslyn to re-read. Attached to another
    /// process's Roslyn it can do neither: Roslyn asks the <em>host</em> for configuration, so an
    /// override set here would be a value nobody ever reads and the call that needed it —
    /// <c>getDiagnostics scope: "solution"</c> without a <c>fullSolution</c> compiler scope (C14) —
    /// would answer emptily and successfully. So it asks the host to do it, and waits for the host's
    /// answer, which arrives only once the host's own round trip has come back.
    /// </remarks>
    private async Task ApplyConfigurationAsync(
        string section,
        byte[] rawValue,
        CancellationToken cancellationToken)
    {
        bool attached;

        lock (_stateLock)
        {
            attached = _attached;
        }

        if (!attached)
        {
            await ConfigurationRoundTrip
                .ApplyAsync(_configuration, section, rawValue, Notify, _time, _logger, cancellationToken)
                .ConfigureAwait(false);

            return;
        }

        try
        {
            await RequestAsync(
                    SharedRoslynHost.SetOptionMethod,
                    BuildSetOption(section, rawValue),
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // The same trade the direct route makes: a setting that did not take is a slower or a
            // narrower answer, not a failed call, and the tool above still has something to say.
            Log.SharedOptionFailed(_logger, section, exception.Message);
        }
    }

    /// <summary>Renders the shared host's <c>setOption</c> parameters.</summary>
    /// <param name="section">The exact section name.</param>
    /// <param name="rawValue">Its raw JSON value.</param>
    private static byte[] BuildSetOption(string section, byte[] rawValue)
    {
        var buffer = new System.Buffers.ArrayBufferWriter<byte>(section.Length + rawValue.Length + 32);

        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("section"u8, section);
            writer.WritePropertyName("value"u8);
            writer.WriteRawValue(rawValue, skipInputValidation: false);
            writer.WriteEndObject();
        }

        return buffer.WrittenSpan.ToArray();
    }

    /// <summary>Re-pushes the settings a tool changed, for a backend that has never heard of them.</summary>
    private void ReapplyConfiguration(ServerEndpoint server)
    {
        bool needed;

        lock (_stateLock)
        {
            // An attached engine holds no overrides of its own — the host does, and the host's
            // Roslyn is the one that was relaunched, so the host re-applies them.
            needed = !_attached
                     && (_compilerScope is not null || _analyzerScope is not null || _organizeImports is not null);
        }

        if (!needed)
        {
            return;
        }

        server.Post(ConfigurationRoundTrip.Notification);
    }

    // ---------------------------------------------------------------------------------------------
    // State
    // ---------------------------------------------------------------------------------------------

    /// <summary>The connected backend, or null when there is not one right now.</summary>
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

    /// <summary>Builds the state every tool gates on and <c>getWorkspaceStatus</c> reports.</summary>
    private WorkspaceState Snapshot()
    {
        var state = _gate.State;

        var status = state switch
        {
            ReadinessState.Failed => WorkspaceLoadStatus.Failed,
            ReadinessState.ProjectsLoaded or ReadinessState.LoadTimedOut => WorkspaceLoadStatus.Ready,
            _ => WorkspaceLoadStatus.Loading,
        };

        var projects = ResolveProjects();
        var total = Math.Max(_load.ReportedTotal, projects.Count);
        var loaded = status == WorkspaceLoadStatus.Ready
            ? total
            : Math.Min(_load.LoadedProjects.Count, total);

        var errors = new List<string>(_load.Errors);

        if (state == ReadinessState.LoadTimedOut)
        {
            errors.Insert(
                0,
                $"The workspace did not finish loading within {_options.ReadyTimeoutSeconds} s, so answers may be "
                + "incomplete. Raise CLAUDE_ROSLYN_LSP_READY_TIMEOUT_SECONDS if this solution is simply large.");
        }

        var identity = _identity?.Invoke() ?? default;

        int? processId;
        bool attached;
        int? hostProcessId;
        bool reloading;
        string? wakeFailure;

        lock (_stateLock)
        {
            processId = _backendProcessId ?? identity.ProcessId;
            attached = _attached;
            hostProcessId = _hostProcessId;
            reloading = _reloadingAfterRecycle;
            wakeFailure = _wakeFailure;
        }

        // D105: an attached engine's backend is the host's, and the host says when it replaced it —
        // which is the only way this side learns the new process id and how often that has happened.
        var recycler = _recycler.Status;
        var host = attached ? _serverHandler.HostBackend : null;

        if (host is not null)
        {
            // Null while the host is dormant, which is the truth: there is no Roslyn process to name.
            processId = host.ProcessId;
        }

        // C38: a loaded solution is 350 MB to 2 GB depending on its size and the GC mode (C54, D79),
        // and it is by far the largest thing this product puts on a machine; both figures, because on
        // Windows an idle child's working set is trimmed to a fraction of what it holds (D100).
        var memory = processId is { } id ? BackendMemory.Sample(id) : null;

        return new WorkspaceState(
            status,
            SolutionPathOf(),
            loaded,
            total,
            projects,
            errors,
            identity.Version,
            processId,
            memory?.WorkingSetBytes,
            status switch
            {
                WorkspaceLoadStatus.Failed => _gate.FailureMessage,
                WorkspaceLoadStatus.Loading when wakeFailure is { } why =>
                    $"The language server was stopped while this session was idle, and relaunching it failed "
                    + $"({why}). Call the tool again: the next call tries once more.",
                WorkspaceLoadStatus.Loading when reloading =>
                    $"The workspace is loading again ({loaded} of {total} project(s)): the language server was "
                    + "stopped while this session was idle, to give its memory back, and this call relaunched it. "
                    + "Call getWorkspaceStatus again, or retry the tool in a few seconds.",
                WorkspaceLoadStatus.Loading =>
                    $"The workspace is still loading ({loaded} of {total} project(s)). "
                    + "Call getWorkspaceStatus again, or retry the tool in a few seconds.",
                _ => null,
            },
            attached ? AttachedEngine : Engine,
            hostProcessId,
            memory?.PrivateBytes,
            host?.Recycles ?? recycler.Recycles,
            host?.BaselineMegabytes is { } hostBaseline ? hostBaseline * 1024L * 1024 : recycler.BaselineBytes,
            host is not null ? host.LastRecycleAt : recycler.LastRecycleAt);
    }

    /// <summary>The solution or project this session opened, once discovery has run.</summary>
    private string? SolutionPathOf()
    {
        lock (_stateLock)
        {
            return _selection?.SolutionPath
                   ?? (_selection?.ProjectPaths is { Count: 1 } single ? single[0] : null);
        }
    }

    /// <summary>The project list, read once from the solution and remembered (D78).</summary>
    private IReadOnlyList<WorkspaceProject> ResolveProjects()
    {
        WorkspaceSelection? selection;

        lock (_stateLock)
        {
            if (_projects is { Count: > 0 } cached)
            {
                return cached;
            }

            selection = _selection;
        }

        if (selection is null)
        {
            return [];
        }

        var projects = WorkspaceProjects.Read(selection.SolutionPath, selection.ProjectPaths);

        lock (_stateLock)
        {
            _projects = projects;
        }

        return projects;
    }

    /// <summary>Remembers what the backend said it was, including C45's real process id.</summary>
    private void RecordBackendIdentity(JsonElement result)
    {
        // Kept whole, because a process that goes on to host the shared engine answers an attached
        // client's initialize out of exactly these bytes (D88) rather than authoring a second
        // capability document that would drift from this one.
        TaskCompletionSource<byte[]> handshake;

        lock (_stateLock)
        {
            handshake = _handshake;
        }

        var raw = result.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null
            ? "{}"u8.ToArray()
            : System.Text.Encoding.UTF8.GetBytes(result.GetRawText());

        // Completed last, and whatever happens: EnsureReadyAsync waits on it before it reports, so
        // by the time anybody is released the process id below is already recorded. An attached
        // engine's gate can open before this runs at all — the host replays readiness right behind
        // its initialize answer, and the two are dispatched on different threads.
        try
        {
            if (result.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            // C45: the initialize result carries a non-standard _roslyn_processId naming the process
            // that actually holds the workspace, which is not always the one that was launched.
            if (result.TryGetProperty("_roslyn_processId", out var pid)
                && pid.ValueKind == JsonValueKind.Number
                && pid.TryGetInt32(out var parsed))
            {
                lock (_stateLock)
                {
                    _backendProcessId = parsed;
                }
            }

            var name = result.TryGetProperty("serverInfo", out var serverInfo)
                       && serverInfo.ValueKind == JsonValueKind.Object
                       && serverInfo.TryGetProperty("name", out var nameValue)
                ? nameValue.GetString() ?? "(unnamed)"
                : "(unnamed)";

            Log.BackendReady(_logger, name, _backendProcessId ?? 0);
        }
        finally
        {
            handshake.TrySetResult(raw);
        }
    }

    // ---------------------------------------------------------------------------------------------
    // Shutdown
    // ---------------------------------------------------------------------------------------------

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        ServerEndpoint? server;
        ServerEndpoint? retired;

        lock (_stateLock)
        {
            if (_stopping)
            {
                return;
            }

            _stopping = true;
            server = _server;
            _server = null;
            retired = _retired;
            _retired = null;
        }

        _recycler.Dispose();
        _watching.Dispose();
        _testRuns.Dispose();

        if (retired is not null)
        {
            // D98: while dormant this is the only connection there is, and disposing it is what
            // withdraws a shared host's session file and closes its attached clients' pipes.
            await retired.DisposeAsync().ConfigureAwait(false);
        }

        if (server is not null)
        {
            try
            {
                var completion = Completion<JsonElement>();
                var shutdownId = _serverBound.Register("shutdown", completion);

                server.Post(ServerEndpoint.BuildShutdown(IdMap.TokenFor(shutdownId)));
                await completion.Task.WaitAsync(ShutdownWait, _time, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                Log.ShutdownNotAcknowledged(_logger, exception);
            }

            server.Post(ServerEndpoint.BuildExit());

            try
            {
                await server.DrainAsync().ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException)
            {
            }

            await server.DisposeAsync().ConfigureAwait(false);
        }

        if (_serverPump is { } pump)
        {
            try
            {
                await pump.WaitAsync(ShutdownWait, _time, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is TimeoutException or OperationCanceledException)
            {
            }
        }

        _gate.Dispose();
    }

    // ---------------------------------------------------------------------------------------------
    // Helpers
    // ---------------------------------------------------------------------------------------------

    private static TaskCompletionSource Completion() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static TaskCompletionSource<T> Completion<T>() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static TextDocumentPositionRequest Position(string uri, LspPosition position) =>
        new() { TextDocument = new TextDocumentRef { Uri = uri }, Position = position };

    /// <summary>Deserialises a result, treating <c>null</c> and an unreadable shape alike.</summary>
    private static T? Read<T>(JsonElement result, JsonTypeInfo<T> typeInfo)
        where T : class
    {
        if (result.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return null;
        }

        try
        {
            return result.Deserialize(typeInfo);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Reads a notification's <c>params</c>, treating anything unreadable as absent.</summary>
    private static T? ParamsOf<T>(ReadOnlySpan<byte> body, JsonTypeInfo<T> typeInfo)
        where T : class
    {
        try
        {
            var envelope = JsonSerializer.Deserialize(body, LspJsonContext.Default.RawParamsNotification);

            return envelope?.Params.ValueKind is JsonValueKind.Object or JsonValueKind.Array
                ? envelope.Params.Deserialize(typeInfo)
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Turns a <c>file:</c> URI into a local path, treating anything else as absent.</summary>
    private static bool TryLocalPath(string uri, out string path)
    {
        if (Uri.TryCreate(uri, UriKind.Absolute, out var parsed) && parsed.IsFile)
        {
            try
            {
                path = Path.GetFullPath(parsed.LocalPath);
                return true;
            }
            catch (Exception exception) when (exception is ArgumentException or PathTooLongException
                                                  or NotSupportedException)
            {
            }
        }

        path = string.Empty;
        return false;
    }

    /// <summary>Source-generated log methods (CA1873).</summary>
    private static partial class Log
    {
        [LoggerMessage(
            EventId = 5100,
            Level = LogLevel.Information,
            Message = "Starting the owned Roslyn backend ({Backend}) for {Root}.")]
        internal static partial void Starting(ILogger logger, string backend, string root);

        [LoggerMessage(
            EventId = 5126,
            Level = LogLevel.Information,
            Message = "Not starting Roslyn before a tool asks for it, because the machine is short of memory: " +
                      "{FreeMegabytes} of {TotalMegabytes} MB free ({FreePercent}%). The first tool call starts it (D134).")]
        internal static partial void EagerStartSkipped(ILogger logger, int freeMegabytes, int totalMegabytes, int freePercent);

        [LoggerMessage(
            EventId = 5101,
            Level = LogLevel.Information,
            Message = "Roslyn backend ready: {Name}, workspace held by process {ProcessId}.")]
        internal static partial void BackendReady(ILogger logger, string name, int processId);

        [LoggerMessage(EventId = 5102, Level = LogLevel.Error, Message = "The Roslyn backend is unusable: {Reason}.")]
        internal static partial void Failed(ILogger logger, string reason, Exception? exception);

        [LoggerMessage(EventId = 5103, Level = LogLevel.Debug, Message = "Reading from Roslyn stopped.")]
        internal static partial void StreamFailed(ILogger logger, Exception exception);

        [LoggerMessage(
            EventId = 5104,
            Level = LogLevel.Warning,
            Message = "Discarding a Roslyn message that is not a JSON-RPC message.")]
        internal static partial void NotAMessage(ILogger logger);

        [LoggerMessage(EventId = 5105, Level = LogLevel.Debug, Message = "Roslyn answered id {Id}, which nothing was waiting for.")]
        internal static partial void Unmatched(ILogger logger, JsonRpcId id);

        [LoggerMessage(
            EventId = 5106,
            Level = LogLevel.Warning,
            Message = "The Roslyn backend exited; relaunching it (attempt {Attempt} of {Limit}). Tool calls " +
                      "report the workspace as loading until it is back.")]
        internal static partial void Relaunching(ILogger logger, int attempt, int limit);

        [LoggerMessage(
            EventId = 5107,
            Level = LogLevel.Debug,
            Message = "A backend attempt that has already been replaced reported '{Reason}'.")]
        internal static partial void Superseded(ILogger logger, string reason);

        [LoggerMessage(
            EventId = 5108,
            Level = LogLevel.Warning,
            Message = "The shared host would not set {Section} ({Reason}); the answer stands but it may " +
                      "be narrower than the caller asked for.")]
        internal static partial void SharedOptionFailed(ILogger logger, string section, string reason);

        [LoggerMessage(
            EventId = 5109,
            Level = LogLevel.Debug,
            Message = "Reported {Count} project file(s) as changed alongside the files that were written, " +
                      "because a created or deleted .cs file alone tells Roslyn nothing (C33).")]
        internal static partial void Nudged(ILogger logger, int count);

        [LoggerMessage(
            EventId = 5110,
            Level = LogLevel.Warning,
            Message = "Roslyn did not acknowledge shutdown; the transport is being closed under it.")]
        internal static partial void ShutdownNotAcknowledged(ILogger logger, Exception exception);

        [LoggerMessage(EventId = 5111, Level = LogLevel.Information, Message = "[roslyn] {Message}")]
        internal static partial void FromRoslyn(ILogger logger, string message);

        [LoggerMessage(EventId = 5112, Level = LogLevel.Information, Message = "{Message}")]
        internal static partial void Notice(ILogger logger, string message);

        [LoggerMessage(
            EventId = 5114,
            Level = LogLevel.Debug,
            Message = "The diagnostic scope change showed up on sample {Attempts} after {Seconds:0.0} s (C57).")]
        internal static partial void ScopeConfirmed(ILogger logger, int attempts, double seconds);

        [LoggerMessage(
            EventId = 5115,
            Level = LogLevel.Warning,
            Message = "A diagnostic scope change had not changed what a pull reports after {Attempts} " +
                      "sample(s) over {Seconds:0} s; answering from what Roslyn has now, which may not " +
                      "include analyzer diagnostics for files nobody has open (C14, C57).")]
        internal static partial void ScopeUnconfirmed(ILogger logger, int attempts, double seconds);

        [LoggerMessage(
            EventId = 5113,
            Level = LogLevel.Debug,
            Message = "The workspace diagnostic pass is being held by Roslyn (C58, C77); it is let go " +
                      "(it reported everything the last answered pass did: {Matched}).")]
        internal static partial void PassHeld(ILogger logger, bool matched);

        [LoggerMessage(
            EventId = 5123,
            Level = LogLevel.Debug,
            Message = "Started a workspace diagnostic pass under token {Token} (D126).")]
        internal static partial void PassStarted(ILogger logger, string token);

        [LoggerMessage(
            EventId = 5124,
            Level = LogLevel.Information,
            Message = "Roslyn answered a workspace diagnostic pass after {Count} project-file report(s) (C76).")]
        internal static partial void PassAnswered(ILogger logger, int count);

        [LoggerMessage(
            EventId = 5125,
            Level = LogLevel.Trace,
            Message = "Dropped a workspace diagnostic report for {Token}, a pass that has been replaced.")]
        internal static partial void PassReportDropped(ILogger logger, string token);

        [LoggerMessage(
            EventId = 5116,
            Level = LogLevel.Information,
            Message = "Relaunching the Roslyn backend that was stopped while this session was idle; tool " +
                      "calls report the workspace as loading until it is back (D96).")]
        internal static partial void Waking(ILogger logger);

        [LoggerMessage(
            EventId = 5117,
            Level = LogLevel.Warning,
            Message = "The recycled Roslyn backend's stream did not end after its process went; it has " +
                      "been retired without waiting for it.")]
        internal static partial void StreamOutlivedBackend(ILogger logger);

        [LoggerMessage(
            EventId = 5118,
            Level = LogLevel.Warning,
            Message = "Stopping the idle Roslyn backend failed part way ({Reason}); it has been ended and " +
                      "retired, and the next call relaunches it.")]
        internal static partial void RecycleStopFailed(ILogger logger, string reason);

        [LoggerMessage(
            EventId = 5119,
            Level = LogLevel.Warning,
            Message = "Relaunching the idle-recycled Roslyn backend failed ({Reason}), {Failures} of {Limit} " +
                      "in a row; the engine stays up and the next call tries again.")]
        internal static partial void WakeFailed(ILogger logger, int failures, int limit, string reason);

        [LoggerMessage(
            EventId = 5120,
            Level = LogLevel.Debug,
            Message = "Ending an abandoned Roslyn backend failed ({Reason}).")]
        internal static partial void TerminateFailed(ILogger logger, string reason);

        [LoggerMessage(
            EventId = 5121,
            Level = LogLevel.Information,
            Message = "Roslyn reports process {Announced} as holding the workspace but this engine launched " +
                      "process {Launched}; the launched one is measured and neither is compacted (D101).")]
        internal static partial void ProcessMismatch(ILogger logger, int announced, int launched);

        [LoggerMessage(
            EventId = 5122,
            Level = LogLevel.Warning,
            Message = "The shared host would not say what text Roslyn holds for {Uri} ({Reason}); the edit is " +
                      "planned against the file on disk unchecked (D112).")]
        internal static partial void DocumentTextFailed(ILogger logger, string uri, string reason);
    }
}

/// <summary>What the launcher knows about the backend that the wire does not say.</summary>
/// <param name="Version">The Roslyn version that was resolved, pinned or overridden (D25).</param>
/// <param name="ProcessId">The launched process id, as a fallback for C45's own.</param>
internal readonly record struct RoslynBackendIdentity(string? Version = null, int? ProcessId = null);