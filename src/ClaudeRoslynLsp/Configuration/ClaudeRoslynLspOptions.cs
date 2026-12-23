using System.Globalization;

using Microsoft.Extensions.Logging;

namespace ClaudeRoslynLsp.Configuration;

/// <summary>
/// Every knob the adapter has, read once from environment variables. There are deliberately no
/// configuration files and no <c>Microsoft.Extensions.Configuration</c> providers: an LSP or MCP
/// client launches the binary with an environment block and nothing else.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="FromEnvironment()"/> never throws. A malformed number, flag or log level falls back to
/// the documented default, because failing startup over a typo would leave the client with a dead
/// process and no way to see why — stdout is the protocol channel in both server modes, so there is
/// nowhere to complain. The fallback is recorded in <see cref="RejectedValues"/>, which <c>lsp</c>,
/// <c>mcp</c> and <c>doctor</c> log to stderr and <c>doctor</c> lists (D10). Anything genuinely
/// unusable (a solution path that does not exist, a Roslyn directory with no server in it) surfaces
/// later as a live, non-crashing failure state with a <c>doctor</c> hint.
/// </para>
/// <para>
/// Values that only later work packages consume are kept as trimmed strings here rather than parsed
/// into types this work package would have to invent: <see cref="Transport"/>,
/// <see cref="DiagnosticMinSeverity"/>, <see cref="WorkspaceDiagnostics"/> and
/// <see cref="RoslynOptionsJson"/> are validated where they are used (WP3/WP4), because the
/// vocabulary each one accepts is decided there. What this type guarantees for all of them is the
/// part that is easy to get wrong and impossible to see: the plugin-option precedence, and that a
/// blank value means <em>absent</em>.
/// </para>
/// </remarks>
internal sealed record ClaudeRoslynLspOptions
{
    /// <summary>Default minimum log level for this adapter's own stderr logger.</summary>
    internal const LogLevel DefaultLogLevel = LogLevel.Information;

    /// <summary>
    /// Default number of seconds a request may be held while the Roslyn workspace loads, before it
    /// is passed through unheld. The plugin sets Claude Code's LSP <c>requestTimeout</c> 30 s above
    /// it, so a held request is answered before the client gives up on it (D130).
    /// </summary>
    internal const int DefaultReadyTimeoutSeconds = 120;

    /// <summary>Lower and upper bounds on <see cref="ReadyTimeoutSeconds"/>.</summary>
    internal const int MinReadyTimeoutSeconds = 1;

    /// <inheritdoc cref="MinReadyTimeoutSeconds"/>
    internal const int MaxReadyTimeoutSeconds = 3600;

    /// <summary>
    /// Default number of idle minutes after which a Roslyn that has grown past its threshold is
    /// recycled (D96).
    /// </summary>
    /// <remarks>
    /// Twenty minutes: longer than the gap between two turns of a working session — a model that is
    /// thinking, a human reading a diff, a test run — and short enough that a session left open
    /// over lunch gives its memory back before the afternoon starts.
    /// </remarks>
    internal const int DefaultIdleRecycleMinutes = 20;

    /// <summary>
    /// Default number of idle minutes after which a Roslyn is shut down while the machine is short of
    /// memory (D134).
    /// </summary>
    /// <remarks>
    /// Five minutes: past the pauses inside a turn — a build, a test run, a long edit — so a session that
    /// is working keeps its Roslyn even then, and short enough to give the memory back while whatever is
    /// short of it is still running.
    /// </remarks>
    internal const int DefaultLowMemoryShutdownMinutes = 5;

    /// <summary>The upper bound on every idle window: a week.</summary>
    internal const int MaxIdleMinutes = 10080;

    /// <summary>Default growth factor a backend must exceed over its baseline before it is recycled.</summary>
    internal const double DefaultRecycleGrowthFactor = 2.0;

    /// <summary>Lower and upper bounds on <see cref="RecycleGrowthFactor"/>.</summary>
    /// <remarks>
    /// 1.2 at the bottom, because a child idles a few percent above its load size anyway and a
    /// factor below that would recycle a session that did nothing; 20 at the top, because past that
    /// the absolute floor (baseline + 512 MB) is the only arm that could ever trip.
    /// </remarks>
    internal const double MinRecycleGrowthFactor = 1.2;

    /// <inheritdoc cref="MinRecycleGrowthFactor"/>
    internal const double MaxRecycleGrowthFactor = 20;

    /// <summary>
    /// The <c>DOTNET_GCConserveMemory</c> level the Roslyn child is given unless the environment
    /// already names one (D104). Zero means "do not set it".
    /// </summary>
    internal const int DefaultGcConserveMemory = 7;

    /// <summary>The highest level the runtime accepts.</summary>
    internal const int MaxGcConserveMemory = 9;

    /// <summary>
    /// The prefix the Claude Code plugin launcher's values arrive under.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A plugin manifest maps each declared option into the server's environment through a
    /// <c>${user_config.KEY}</c> placeholder, and an option the user never filled in substitutes as
    /// the <b>empty string</b> rather than being omitted. Mapping such an option straight onto
    /// <c>CLAUDE_ROSLYN_LSP_SOLUTION</c> would therefore set that variable to <c>""</c> in the child
    /// process and <em>shadow</em> a perfectly good value the user already had in their environment.
    /// </para>
    /// <para>
    /// So the manifest writes to <c>CLAUDE_PLUGIN_OPTION_*</c> instead, and these are read
    /// <b>first, in preference to</b> the plain names, with blank treated as absent. A user who
    /// fills the option in gets their value; a user who leaves it blank falls through to whatever
    /// their environment already said. Nobody sets these by hand — they are the plugin launcher's
    /// half of the contract, and the prefix is Claude Code's own convention for the same values.
    /// This is a sibling repository's hard-won lesson (sonarqube-mcp issue #1), adopted before it
    /// could be re-learned here; <c>PluginManifestTests</c> fails if the manifest is "simplified"
    /// back to the plain names.
    /// </para>
    /// </remarks>
    internal const string PluginOptionPrefix = "CLAUDE_PLUGIN_OPTION_";

    /// <summary>
    /// <c>CLAUDE_ROSLYN_LSP_SOLUTION</c> — the <c>.slnx</c>, <c>.sln</c> or <c>.csproj</c> to open.
    /// Absent means discovery decides (WP3), which is right in a single-solution repository and
    /// usually wrong in a monorepo.
    /// </summary>
    internal string? Solution { get; init; }

    /// <summary>Which variable <see cref="Solution"/> came from, or <see langword="null"/>.</summary>
    /// <remarks>Reported by <c>doctor</c> so a shadowed value is visible rather than merely wrong.</remarks>
    internal string? SolutionVariable { get; init; }

    /// <summary>
    /// <c>CLAUDE_ROSLYN_LSP_ROSLYN_PATH</c> — a directory that already holds
    /// <c>Microsoft.CodeAnalysis.LanguageServer.dll</c>, used instead of downloading one. First in
    /// the resolution chain (D2), and a value that does not resolve fails loudly rather than
    /// silently falling through to a download.
    /// </summary>
    /// <remarks>
    /// <c>CLAUDE_ROSLYN_LSP_SERVER_PATH</c> is accepted as an alias. The design document names the
    /// knob both ways; the plugin manifest and the smoke test use the <c>ROSLYN_</c> spelling, so
    /// that one is canonical and the other is read as a fallback rather than left to be a silent
    /// no-op for whoever followed the other half of the document.
    /// </remarks>
    internal string? RoslynPath { get; init; }

    /// <summary>Which variable <see cref="RoslynPath"/> came from, or <see langword="null"/>.</summary>
    internal string? RoslynPathVariable { get; init; }

    /// <summary>
    /// <c>CLAUDE_ROSLYN_LSP_ROSLYN_VERSION</c> (alias <c>CLAUDE_ROSLYN_LSP_SERVER_VERSION</c>) —
    /// overrides the pinned <c>roslyn-language-server</c> version. The pin is the only version a
    /// release is tested against, so an override is downloaded into its own cache directory, has no
    /// hash to check against and is reported by <c>doctor</c> as unverified (D25); the launcher also
    /// drops the flags only the pinned build is known to accept (D26).
    /// </summary>
    internal string? RoslynVersion { get; init; }

    /// <summary>
    /// <c>CLAUDE_ROSLYN_LSP_ROSLYN_ARGS</c> — extra arguments for the launched Roslyn process,
    /// space-separated. Exists for the smoke test, which points the launcher at this same binary's
    /// <c>fake-roslyn</c> verb so a release RID can be proven without a 70 MB download.
    /// </summary>
    internal string? RoslynArguments { get; init; }

    /// <summary>
    /// <c>CLAUDE_ROSLYN_LSP_CACHE_DIR</c> — where downloaded Roslyn servers are extracted. Moves the
    /// payloads only; logs and staged downloads stay under <see cref="Home"/> (D27).
    /// </summary>
    internal string? CacheDirectory { get; init; }

    /// <summary>
    /// <c>CLAUDE_ROSLYN_LSP_HOME</c> — the adapter's per-user state directory. The plugin manifest
    /// sets it to <c>${CLAUDE_PLUGIN_DATA}</c> so an installed plugin keeps its downloads inside its
    /// own data directory instead of a second copy under the home directory; unset, the chain is
    /// <c>CLAUDE_PLUGIN_DATA</c> and then the platform's cache location — <c>%LOCALAPPDATA%</c>,
    /// <c>~/Library/Caches</c>, <c>$XDG_CACHE_HOME</c> or <c>~/.cache</c> (D27,
    /// <see cref="Roslyn.AdapterPaths"/>).
    /// </summary>
    internal string? Home { get; init; }

    /// <summary>
    /// <c>CLAUDE_ROSLYN_LSP_OFFLINE</c> — refuse to download a Roslyn server. Turns a missing cache
    /// entry into an immediate, explained failure instead of a 70 MB fetch nobody asked for.
    /// </summary>
    internal bool Offline { get; init; }

    /// <summary>
    /// <c>CLAUDE_ROSLYN_LSP_TRANSPORT</c> — how the adapter talks to Roslyn (<c>pipe</c>, the
    /// default, or <c>stdio</c>). Parsed by
    /// <see cref="Roslyn.RoslynProcessLauncher.ParseTransport"/> (D37); an unrecognised value warns
    /// and uses the pipe rather than refusing to start.
    /// </summary>
    internal string? Transport { get; init; }

    /// <summary>
    /// <c>CLAUDE_ROSLYN_LSP_READY_TIMEOUT_SECONDS</c> — how long requests are held while the
    /// workspace loads before they are passed through anyway.
    /// </summary>
    internal int ReadyTimeoutSeconds { get; init; } = DefaultReadyTimeoutSeconds;

    /// <summary>
    /// <c>CLAUDE_ROSLYN_LSP_DIAGNOSTICS</c> — the pull-to-push diagnostics bridge. On by default:
    /// Claude Code consumes push diagnostics only, so with this off the adapter is navigation-only.
    /// </summary>
    internal bool Diagnostics { get; init; } = true;

    /// <summary>
    /// <c>CLAUDE_ROSLYN_LSP_DIAGNOSTIC_MIN_SEVERITY</c> — the severity floor applied before
    /// diagnostics are published. Parsed in WP4; the default floor is Warning.
    /// </summary>
    internal string? DiagnosticMinSeverity { get; init; }

    /// <summary>
    /// <c>CLAUDE_ROSLYN_LSP_WORKSPACE_DIAGNOSTICS</c> — opt-in workspace-wide diagnostics for files
    /// that are not open. Off unless set, because it needs a full-solution compiler scope. Parsed in
    /// WP4.
    /// </summary>
    internal string? WorkspaceDiagnostics { get; init; }

    /// <summary>
    /// <c>CLAUDE_ROSLYN_LSP_FILE_WATCHER</c> — the file-watch bridge. On by default: without it a
    /// file created by Bash or by git never joins its project and every later answer is silently
    /// stale.
    /// </summary>
    internal bool FileWatcher { get; init; } = true;

    /// <summary>
    /// <c>CLAUDE_ROSLYN_LSP_SHARE</c> — whether the <c>lsp</c> and <c>mcp</c> servers share one
    /// Roslyn per solution (D23). On by default.
    /// </summary>
    /// <remarks>
    /// Off means what every version before this one did: each verb launches a Roslyn of its own, so a
    /// session running both loads the solution twice and pays for it twice in memory. It is a knob
    /// rather than a fixed behaviour because sharing puts a named pipe between two processes, and a
    /// machine where that is refused — a hardened container, a policy that forbids pipes — should
    /// degrade to something slower rather than to something broken. <c>getWorkspaceStatus</c> reports
    /// which of the two happened, so it is never a guess.
    /// </remarks>
    internal bool Share { get; init; } = true;

    /// <summary>
    /// <c>CLAUDE_ROSLYN_LSP_SKILLS</c> — whether the <c>mcp</c> server serves the shipped skill over MCP,
    /// through the Skills extension (D117). On unless turned off.
    /// </summary>
    /// <remarks>
    /// The Claude Code plugin turns it off with a fixed value under the plugin-option prefix, which is
    /// read first and therefore wins over the user's environment: the plugin installs the same file as
    /// a plugin skill, and a client that loaded both would list it twice. Off, the server declares
    /// neither the extension nor the resources capability. An unreadable value keeps the default, as
    /// every other flag here does.
    /// </remarks>
    internal bool ServeSkills { get; init; } = true;

    /// <summary>
    /// <c>CLAUDE_ROSLYN_LSP_GC</c> — which garbage collector the Roslyn child runs with:
    /// <c>workstation</c> (the default) or <c>server</c>.
    /// </summary>
    /// <remarks>
    /// C54 measured the trade on OrchardCore's 239 projects: server GC — which is what Roslyn's own
    /// <c>runtimeconfig.json</c> asks for — peaks at 1,931-2,089 MB of working set and loads in
    /// 20.4 s; workstation GC peaks at <b>577 MB</b> and loads in 28.2 s. This adapter defaults to
    /// workstation and says so in <c>doctor</c> (D79): 8 seconds once per session is a cost a user
    /// notices and forgives, and 1.5 GB is a cost their whole machine pays for as long as the session
    /// lasts. A <c>DOTNET_gcServer</c> — or the older <c>COMPlus_gcServer</c> — already in the
    /// environment is left exactly as it is, because somebody who set it meant it.
    /// </remarks>
    internal string? GarbageCollector { get; init; }

    /// <summary>
    /// <c>CLAUDE_ROSLYN_LSP_GC_CONSERVE</c> — the <c>DOTNET_GCConserveMemory</c> level, 0-9, the
    /// Roslyn child runs with. Default <see cref="DefaultGcConserveMemory"/>; 0 sets nothing.
    /// </summary>
    /// <remarks>
    /// The runtime's cap on how far gen2 may grow past its live data before the next full collection —
    /// about 1.21× at level 7 — and therefore on how much free space the collector keeps committed
    /// after a compacting one (D104, C66): on Quartz.NET 717 MB committed against 534 MB live, where the
    /// runtime's default kept 1,050 MB against 555 MB.
    /// It does not make an idle child collect; the compactor does that (D101). A
    /// <c>DOTNET_GCConserveMemory</c> or <c>COMPlus_GCConserveMemory</c> already in the environment is
    /// left exactly as it is, by the same rule as D79's <c>DOTNET_gcServer</c>.
    /// </remarks>
    internal int GcConserveMemory { get; init; } = DefaultGcConserveMemory;

    /// <summary>Which variable <see cref="GcConserveMemory"/> came from, or null for the default.</summary>
    /// <remarks>Reported by <c>doctor</c>, which has to say where the effective value came from.</remarks>
    internal string? GcConserveMemoryVariable { get; init; }

    /// <summary>
    /// <c>CLAUDE_ROSLYN_LSP_IDLE_RECYCLE_MINUTES</c> — how long a session has to be idle before a
    /// Roslyn that has grown past its threshold is shut down, to be relaunched on the next request
    /// (D96). Default 20; 0 switches the growth recycle off.
    /// </summary>
    internal int IdleRecycleMinutes { get; init; } = DefaultIdleRecycleMinutes;

    /// <summary>
    /// <c>CLAUDE_ROSLYN_LSP_RECYCLE_GROWTH_FACTOR</c> — how far past its baseline a Roslyn has to
    /// have grown before an idle recycle is worth a reload: the threshold is
    /// <c>max(baseline × factor, baseline + 512 MB)</c>. A decimal read with the invariant culture,
    /// 1.2-20, default 2.
    /// </summary>
    internal double RecycleGrowthFactor { get; init; } = DefaultRecycleGrowthFactor;

    /// <summary>
    /// <c>CLAUDE_ROSLYN_LSP_IDLE_SHUTDOWN_MINUTES</c> — shut Roslyn down after this many idle minutes
    /// whatever its size, to be relaunched on the next request. Default 0, which is off.
    /// </summary>
    internal int IdleShutdownMinutes { get; init; }

    /// <summary>
    /// <c>CLAUDE_ROSLYN_LSP_LOW_MEMORY_SHUTDOWN_MINUTES</c> — the same while the machine is short of
    /// memory (D134), where the <c>mcp</c> verb also does not start a Roslyn before a tool asks for one.
    /// Default 5; 0 switches both off.
    /// </summary>
    internal int LowMemoryShutdownMinutes { get; init; } = DefaultLowMemoryShutdownMinutes;

    /// <summary><c>CLAUDE_ROSLYN_LSP_LOG_LEVEL</c> — minimum level for this adapter's stderr logger.</summary>
    internal LogLevel LogLevel { get; init; } = DefaultLogLevel;

    /// <summary>
    /// <c>CLAUDE_ROSLYN_LSP_ROSLYN_LOG_LEVEL</c> — the level handed to the Roslyn child process.
    /// <see langword="null"/> means "not configured": the default belongs to the launcher
    /// (<see cref="Roslyn.RoslynLaunchRequest.DefaultRoslynLogLevel"/>, which is <c>Warning</c>),
    /// because that is where the cost of Roslyn's vocabulary in stderr volume is known — and
    /// inventing one here would make an unset variable indistinguishable from a deliberate choice.
    /// Roslyn's own level names are the same words as this enum's, so the value crosses unchanged.
    /// </summary>
    internal LogLevel? RoslynLogLevel { get; init; }

    /// <summary>
    /// <c>CLAUDE_ROSLYN_LSP_OPTIONS</c> — a JSON object merged into the answers the adapter gives
    /// Roslyn's <c>workspace/configuration</c> requests. Kept as raw text here: it is parsed where it
    /// is consumed (WP4), and a syntax error there is a logged warning, never a startup failure.
    /// </summary>
    internal string? RoslynOptionsJson { get; init; }

    /// <summary>
    /// Every value read here that could not be used and fell back, in the order read; empty when
    /// every one was usable (D10).
    /// </summary>
    /// <remarks>
    /// Recorded rather than logged, because the options exist before any logger does:
    /// <see cref="RejectedValue.Report"/> logs them once a verb's logger exists, and <c>doctor</c>
    /// lists them. The empty list is one shared instance, so two reads of one environment are still
    /// equal records, which <c>ConfigurationTests</c> compares.
    /// </remarks>
    internal IReadOnlyList<RejectedValue> RejectedValues { get; init; } = [];

    /// <summary>Reads the options from the process environment.</summary>
    internal static ClaudeRoslynLspOptions FromEnvironment() =>
        FromEnvironment(static name => Environment.GetEnvironmentVariable(name));

    /// <summary>
    /// Reads the options from an arbitrary variable source. Tests use this overload so they never
    /// have to mutate the (process-wide, test-parallelism-hostile) real environment.
    /// </summary>
    /// <param name="read">Returns the raw value of a variable, or <see langword="null"/> if unset.</param>
    internal static ClaudeRoslynLspOptions FromEnvironment(Func<string, string?> read)
    {
        ArgumentNullException.ThrowIfNull(read);

        var rejected = new List<RejectedValue>();
        var solution = ReadConfiguredWithSource(read, "CLAUDE_ROSLYN_LSP_SOLUTION");
        var roslynPath = ReadAliasedWithSource(read, "CLAUDE_ROSLYN_LSP_ROSLYN_PATH", "CLAUDE_ROSLYN_LSP_SERVER_PATH");
        var gcConserve = ReadInt32WithSource(
            read,
            "CLAUDE_ROSLYN_LSP_GC_CONSERVE",
            DefaultGcConserveMemory,
            0,
            MaxGcConserveMemory,
            rejected);

        var options = new ClaudeRoslynLspOptions
        {
            Solution = solution.Value,
            SolutionVariable = solution.Source,
            RoslynPath = roslynPath.Value,
            RoslynPathVariable = roslynPath.Source,
            RoslynVersion = ReadAliasedWithSource(
                read, "CLAUDE_ROSLYN_LSP_ROSLYN_VERSION", "CLAUDE_ROSLYN_LSP_SERVER_VERSION").Value,
            RoslynArguments = ReadConfigured(read, "CLAUDE_ROSLYN_LSP_ROSLYN_ARGS"),
            CacheDirectory = ReadConfigured(read, "CLAUDE_ROSLYN_LSP_CACHE_DIR"),
            Home = ReadConfigured(read, "CLAUDE_ROSLYN_LSP_HOME"),
            Offline = ReadBoolean(read, "CLAUDE_ROSLYN_LSP_OFFLINE", defaultValue: false, rejected),
            Transport = ReadConfigured(read, "CLAUDE_ROSLYN_LSP_TRANSPORT"),
            ReadyTimeoutSeconds = ReadInt32(
                read,
                "CLAUDE_ROSLYN_LSP_READY_TIMEOUT_SECONDS",
                DefaultReadyTimeoutSeconds,
                MinReadyTimeoutSeconds,
                MaxReadyTimeoutSeconds,
                rejected),
            Diagnostics = ReadBoolean(read, "CLAUDE_ROSLYN_LSP_DIAGNOSTICS", defaultValue: true, rejected),
            DiagnosticMinSeverity = ReadConfigured(read, "CLAUDE_ROSLYN_LSP_DIAGNOSTIC_MIN_SEVERITY"),
            WorkspaceDiagnostics = ReadConfigured(read, "CLAUDE_ROSLYN_LSP_WORKSPACE_DIAGNOSTICS"),
            FileWatcher = ReadBoolean(read, "CLAUDE_ROSLYN_LSP_FILE_WATCHER", defaultValue: true, rejected),
            Share = ReadBoolean(read, "CLAUDE_ROSLYN_LSP_SHARE", defaultValue: true, rejected),
            ServeSkills = ReadBoolean(read, "CLAUDE_ROSLYN_LSP_SKILLS", defaultValue: true, rejected),
            GarbageCollector = ReadConfigured(read, "CLAUDE_ROSLYN_LSP_GC"),
            GcConserveMemory = gcConserve.Value,
            GcConserveMemoryVariable = gcConserve.Source,
            IdleRecycleMinutes = ReadInt32(
                read,
                "CLAUDE_ROSLYN_LSP_IDLE_RECYCLE_MINUTES",
                DefaultIdleRecycleMinutes,
                0,
                MaxIdleMinutes,
                rejected),
            RecycleGrowthFactor = ReadDouble(
                read,
                "CLAUDE_ROSLYN_LSP_RECYCLE_GROWTH_FACTOR",
                DefaultRecycleGrowthFactor,
                MinRecycleGrowthFactor,
                MaxRecycleGrowthFactor,
                rejected),
            IdleShutdownMinutes = ReadInt32(read, "CLAUDE_ROSLYN_LSP_IDLE_SHUTDOWN_MINUTES", 0, 0, MaxIdleMinutes, rejected),
            LowMemoryShutdownMinutes = ReadInt32(
                read,
                "CLAUDE_ROSLYN_LSP_LOW_MEMORY_SHUTDOWN_MINUTES",
                DefaultLowMemoryShutdownMinutes,
                0,
                MaxIdleMinutes,
                rejected),
            LogLevel = ReadLogLevel(read, "CLAUDE_ROSLYN_LSP_LOG_LEVEL", $"the default ({DefaultLogLevel})", rejected)
                       ?? DefaultLogLevel,
            RoslynLogLevel = ReadLogLevel(
                read,
                "CLAUDE_ROSLYN_LSP_ROSLYN_LOG_LEVEL",
                $"Roslyn's default level ({Roslyn.RoslynLaunchRequest.DefaultRoslynLogLevel})",
                rejected),

            // Deliberately not trimmed of anything but surrounding whitespace: it is a JSON document
            // and its own parser is the only thing entitled to an opinion about its contents.
            RoslynOptionsJson = ReadConfigured(read, "CLAUDE_ROSLYN_LSP_OPTIONS"),
        };

        // Set once every read above has had its say. With nothing rejected the default stays, which
        // is the one shared empty list.
        return rejected.Count == 0 ? options : options with { RejectedValues = [.. rejected] };
    }

    /// <summary>
    /// Reads a variable the Claude Code plugin manifest also writes, preferring the plugin's value
    /// and falling back to the plain name when the plugin left it blank.
    /// </summary>
    /// <remarks>
    /// Blank means <em>absent</em> here, not "configured as empty" — see
    /// <see cref="PluginOptionPrefix"/> for why that distinction is the whole point.
    /// </remarks>
    /// <param name="read">The environment reader.</param>
    /// <param name="name">The plain variable name, which is also the option's suffix.</param>
    private static string? ReadConfigured(Func<string, string?> read, string name) =>
        ReadConfiguredWithSource(read, name).Value;

    /// <summary>The same read, reporting <em>which</em> variable supplied the value.</summary>
    /// <remarks>
    /// The values <c>doctor</c> has to explain need this, and so does every parsed value, whose
    /// rejection names the variable to change. "Set" without "set from where" is exactly the report
    /// that makes a shadowed plugin option take an afternoon to find.
    /// </remarks>
    /// <param name="read">The environment reader.</param>
    /// <param name="name">The plain variable name.</param>
    private static (string? Value, string? Source) ReadConfiguredWithSource(Func<string, string?> read, string name)
    {
        if (ReadString(read, PluginOptionPrefix + name) is { } fromPlugin)
        {
            return (fromPlugin, PluginOptionPrefix + name);
        }

        return ReadString(read, name) is { } plain ? (plain, name) : (null, null);
    }

    /// <summary>
    /// Reads a value that has two accepted spellings, canonical first, each through the plugin-option
    /// layer.
    /// </summary>
    /// <param name="read">The environment reader.</param>
    /// <param name="canonical">The name the manifest and the documentation use.</param>
    /// <param name="alias">The older spelling, still honoured so it is not a silent no-op.</param>
    private static (string? Value, string? Source) ReadAliasedWithSource(
        Func<string, string?> read,
        string canonical,
        string alias)
    {
        var primary = ReadConfiguredWithSource(read, canonical);
        return primary.Value is not null ? primary : ReadConfiguredWithSource(read, alias);
    }

    /// <summary>Trims, and normalises an unset or all-whitespace variable to <see langword="null"/>.</summary>
    private static string? ReadString(Func<string, string?> read, string name)
    {
        var raw = read(name);
        return string.IsNullOrWhiteSpace(raw) ? null : raw.Trim();
    }

    /// <summary>
    /// Parses an integer, falling back to <paramref name="defaultValue"/> when unparsable or out of
    /// range, and recording the fallback in <paramref name="rejected"/>.
    /// </summary>
    private static int ReadInt32(
        Func<string, string?> read,
        string name,
        int defaultValue,
        int min,
        int max,
        List<RejectedValue> rejected) =>
        ReadInt32WithSource(read, name, defaultValue, min, max, rejected).Value;

    /// <summary>
    /// The same read, reporting which variable supplied a value that was actually used — null when
    /// the default stands, including when the value was there but unusable.
    /// </summary>
    private static (int Value, string? Source) ReadInt32WithSource(
        Func<string, string?> read,
        string name,
        int defaultValue,
        int min,
        int max,
        List<RejectedValue> rejected)
    {
        if (ReadConfiguredWithSource(read, name) is not (string raw, string source))
        {
            return (defaultValue, null);
        }

        if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            && value >= min
            && value <= max)
        {
            return (value, source);
        }

        rejected.Add(new RejectedValue(
            source,
            raw,
            string.Create(CultureInfo.InvariantCulture, $"a whole number from {min} to {max}"),
            string.Create(CultureInfo.InvariantCulture, $"the default ({defaultValue})")));

        return (defaultValue, null);
    }

    /// <summary>
    /// Parses a decimal with the invariant culture, falling back to <paramref name="defaultValue"/>
    /// when unparsable or out of range, and recording the fallback in <paramref name="rejected"/>.
    /// </summary>
    /// <remarks>
    /// The invariant culture is not a nicety: on a machine set to a culture that writes the decimal
    /// separator as a comma, a culture-sensitive parse would read <c>2.5</c> as twenty-five and
    /// recycle nothing for ever. A comma is therefore not a decimal separator here, and
    /// <c>2,5</c> falls back to the default like any other typo. The range check is written so that
    /// <c>NaN</c> fails it, which a pair of less-than comparisons would not.
    /// </remarks>
    private static double ReadDouble(
        Func<string, string?> read,
        string name,
        double defaultValue,
        double min,
        double max,
        List<RejectedValue> rejected)
    {
        if (ReadConfiguredWithSource(read, name) is not (string raw, string source))
        {
            return defaultValue;
        }

        if (double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
            && value >= min
            && value <= max)
        {
            return value;
        }

        rejected.Add(new RejectedValue(
            source,
            raw,
            string.Create(CultureInfo.InvariantCulture, $"a number from {min} to {max} written with a decimal point"),
            string.Create(CultureInfo.InvariantCulture, $"the default ({defaultValue})")));

        return defaultValue;
    }

    /// <summary>
    /// Parses a boolean flag. <c>1/true/yes/on</c> and <c>0/false/no/off</c> are accepted (either
    /// case); anything else falls back to <paramref name="defaultValue"/>, and the fallback is recorded
    /// in <paramref name="rejected"/>.
    /// </summary>
    private static bool ReadBoolean(Func<string, string?> read, string name, bool defaultValue, List<RejectedValue> rejected)
    {
        if (ReadConfiguredWithSource(read, name) is not (string raw, string source))
        {
            return defaultValue;
        }

        switch (raw.ToUpperInvariant())
        {
            case "1" or "TRUE" or "YES" or "ON":
                return true;

            case "0" or "FALSE" or "NO" or "OFF":
                return false;

            default:
                rejected.Add(new RejectedValue(
                    source,
                    raw,
                    "one of 1, true, yes, on, 0, false, no or off",
                    defaultValue ? "the default (on)" : "the default (off)"));

                return defaultValue;
        }
    }

    /// <summary>
    /// Parses a <see cref="Microsoft.Extensions.Logging.LogLevel"/> name, or
    /// <see langword="null"/> when the variable is unset or unrecognised; an unrecognised one is
    /// recorded in <paramref name="rejected"/>, with <paramref name="fallback"/> as what is used instead.
    /// </summary>
    private static LogLevel? ReadLogLevel(
        Func<string, string?> read,
        string name,
        string fallback,
        List<RejectedValue> rejected)
    {
        if (ReadConfiguredWithSource(read, name) is not (string raw, string source))
        {
            return null;
        }

        // Enum.TryParse also accepts raw numbers, so IsDefined is what actually rejects "42" —
        // which would otherwise become a LogLevel of 42 and silently suppress every log line.
        if (Enum.TryParse<LogLevel>(raw, ignoreCase: true, out var level) && Enum.IsDefined(level))
        {
            return level;
        }

        rejected.Add(new RejectedValue(
            source,
            raw,
            "one of Trace, Debug, Information, Warning, Error, Critical or None",
            fallback));

        return null;
    }
}
