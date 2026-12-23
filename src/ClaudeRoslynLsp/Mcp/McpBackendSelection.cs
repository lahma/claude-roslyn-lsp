using ClaudeRoslynLsp.Adapter;
using ClaudeRoslynLsp.Adapter.Recycling;
using ClaudeRoslynLsp.Adapter.Sharing;
using ClaudeRoslynLsp.Configuration;
using ClaudeRoslynLsp.Mcp.Engine;
using ClaudeRoslynLsp.Roslyn;
using ClaudeRoslynLsp.Testing;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace ClaudeRoslynLsp.Mcp;

/// <summary>
/// Which Roslyn the <c>mcp</c> verb runs against, and how the smoke test gets one without a
/// download.
/// </summary>
/// <remarks>
/// <para>
/// The mirror image of <c>LspAdapterServer.SelectFactory</c>, and deliberately the same vocabulary
/// (D80): <c>--smoke</c> is the scripted backend inside this process,
/// <c>CLAUDE_ROSLYN_LSP_FAKE_BACKEND=child</c> is the same script in a child process, and anything
/// else is the real launcher. One value is new here — <c>none</c>, which registers
/// <see cref="NotWiredRoslynEngine"/> and is what proves D69's claim that the handshake and
/// <c>tools/list</c> do not depend on a backend at all. That leg used to be the default, which made
/// it accidental; the eager start (D76) would have turned it into a 70 MB download on five release
/// runners, so it is now spelled out.
/// </para>
/// <para>
/// Both fakes stay behind an explicit opt-in for the reason the <c>lsp</c> verb states: a backend
/// that answers navigation from a script is indistinguishable from a working one until somebody
/// trusts an answer.
/// </para>
/// </remarks>
internal static partial class McpBackendSelection
{
    /// <summary>The flag that swaps the real backend for the scripted one, in this process.</summary>
    internal const string SmokeFlag = "--smoke";

    /// <summary>The value of <see cref="LspAdapterServer.FakeBackendVariable"/> that wires nothing at all.</summary>
    internal const string NoBackend = "none";

    /// <summary>
    /// Builds the engine factory for one <c>mcp</c> run, or <see langword="null"/> for no backend.
    /// </summary>
    /// <param name="smoke">Whether <c>--smoke</c> was passed.</param>
    internal static Func<IServiceProvider, IRoslynEngine>? Resolve(bool smoke)
    {
        var fake = Environment.GetEnvironmentVariable(LspAdapterServer.FakeBackendVariable);

        if (string.Equals(fake, NoBackend, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return services => Build(services, smoke, fake);
    }

    /// <summary>Starts the backend as the client arrives (D76), when the engine is one that has to be started.</summary>
    /// <param name="engine">The engine the container resolved.</param>
    internal static void Start(IRoslynEngine engine)
    {
        if (engine is OwnedRoslynEngine owned)
        {
            owned.StartEagerly();
        }
    }

    private static OwnedRoslynEngine Build(IServiceProvider services, bool smoke, string? fake)
    {
        var options = services.GetRequiredService<ClaudeRoslynLspOptions>();
        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger("ClaudeRoslynLsp.Mcp.Engine");
        var root = McpServerSetup.ResolveWorkspaceRoot();

        if (smoke)
        {
            return new OwnedRoslynEngine(
                new InProcessFakeRoslynFactory(logger),
                options,
                () => WorkspaceSelection.None("the scripted backend needs no solution"),
                root,
                TimeProvider.System,
                logger,
                static () => new RoslynBackendIdentity("scripted-fake", Environment.ProcessId));
        }

        if (string.Equals(fake, "child", StringComparison.OrdinalIgnoreCase))
        {
            return new OwnedRoslynEngine(
                new ChildProcessFakeRoslynFactory(logger),
                options,
                () => WorkspaceSelection.None("the scripted backend needs no solution"),
                root,
                TimeProvider.System,
                logger,
                static () => new RoslynBackendIdentity("scripted-fake", null));
        }

        var paths = AdapterPaths.Resolve(options);
        var launcher = new LaunchedRoslynFactory(options, paths, logger);

        // Discovery runs once and both callers read the same answer: the opener needs what to open,
        // and the shared engine needs the path its session key is derived from (D85).
        var workspace = new Lazy<WorkspaceSelection>(() => SelectWorkspace(options, logger));

        var sharing = options.Share
            ? new SharingRoslynFactory(
                launcher,
                SessionRegistry.ForHome(paths.Home, logger),
                () => workspace.Value.SolutionPath,
                TimeProvider.System,
                logger)
            : null;

        var engine = new OwnedRoslynEngine(
            sharing ?? (IRoslynConnectionFactory) launcher,
            options,
            () => workspace.Value,
            root,
            TimeProvider.System,
            logger,
            () => new RoslynBackendIdentity(
                launcher.Resolution?.Version ?? RoslynServerManifest.Version,
                launcher.ProcessId),
            // D134: the scripted backends above never look at the machine, so a smoke test starts one
            // however busy the machine is.
            readMachineMemory: MachineMemory.Read,
            // D101: the real launcher's child is the only one asked to compact; the scripted
            // backends above keep the no-op, because the process id they report is not theirs.
            compactor: new DiagnosticsIpcCompactor(logger));

        // The seam runs both ways by construction: the engine takes the factory, and the factory
        // needs something to host with. Claimed here, before Start() can connect (D92).
        sharing?.Own(engine);

        return engine;
    }

    /// <summary>
    /// Runs solution discovery and reduces it to what the opener needs.
    /// </summary>
    /// <remarks>
    /// The same decision the <c>lsp</c> verb makes, from the same class (D39-D42), against the
    /// process's working directory — which is what every MCP client sets to the workspace (D68).
    /// What is different is where the explanation goes: there is no <c>window/logMessage</c> here, so
    /// it goes to stderr and, through <c>getWorkspaceStatus</c>, to the model.
    /// </remarks>
    private static WorkspaceSelection SelectWorkspace(ClaudeRoslynLspOptions options, ILogger logger)
    {
        SolutionDiscoveryResult result;

        try
        {
            result = SolutionDiscovery.Discover(
                Environment.CurrentDirectory,
                options.Solution,
                options.SolutionVariable);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                                              or ArgumentException)
        {
            Log.DiscoveryFailed(logger, exception);
            return WorkspaceSelection.None($"the workspace could not be scanned ({exception.Message})");
        }

        if (logger.IsEnabled(LogLevel.Information))
        {
            var outcome = result.Outcome.ToString();
            Log.Discovered(logger, outcome, result.Explanation);
        }

        return new WorkspaceSelection(
            result.SolutionPath,
            result.ProjectPaths,
            result.Explanation,
            result.Outcome == SolutionDiscoveryOutcome.Failed);
    }

    /// <summary>Source-generated log methods (CA1873).</summary>
    private static partial class Log
    {
        [LoggerMessage(EventId = 5200, Level = LogLevel.Information, Message = "Workspace ({Outcome}): {Explanation}")]
        internal static partial void Discovered(ILogger logger, string outcome, string explanation);

        [LoggerMessage(
            EventId = 5201,
            Level = LogLevel.Warning,
            Message = "Solution discovery could not read the workspace; the MCP tools will answer from " +
                      "misc-files mode, which is wrong for anything that crosses a file.")]
        internal static partial void DiscoveryFailed(ILogger logger, Exception exception);
    }
}
