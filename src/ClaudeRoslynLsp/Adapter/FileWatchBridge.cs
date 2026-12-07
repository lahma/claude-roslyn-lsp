using System.Buffers;
using System.Text.Json;

using ClaudeRoslynLsp.Edits;
using ClaudeRoslynLsp.Protocol;

using Microsoft.Extensions.Logging;

namespace ClaudeRoslynLsp.Adapter;

/// <summary>
/// Watches the workspace on Roslyn's behalf, because the client refuses to.
/// </summary>
/// <remarks>
/// <para>
/// <b>Without this the adapter is stale and silent about it.</b> Roslyn has no in-process file
/// watcher and no fallback (C34): it registers 135-149 <c>workspace/didChangeWatchedFiles</c>
/// watchers with its client and relies on being told. Claude Code answers every one of those
/// registrations with <c>-32601</c> and never sends a watched-file notification, so a file created
/// by Bash or pulled in by <c>git checkout</c> never joins its project — and every later answer is
/// silently wrong rather than missing, which is the worst failure mode available to a language
/// server.
/// </para>
/// <para>
/// <b>The C33 rule is the whole reason this is more than a loop over FileSystemWatcher.</b> A
/// <c>Created</c> event for a new <c>.cs</c> file in a multi-targeted project does <em>nothing</em> —
/// Roslyn takes it and carries on, and the new type stays invisible (C93 has why). What makes it
/// re-evaluate is a <c>Changed</c> event for the owning <c>.csproj</c>, even with the project file
/// untouched on disk; the symbol then appears 1.6-2.1 s later. So every appearance or disappearance
/// of a <c>.cs</c> file is accompanied by a synthetic <c>Changed</c> for the nearest project file
/// above it, which a project with one target framework does not need and does no harm to. That single
/// mapping is the difference between "a file created by Bash is found" and "restart your editor".
/// </para>
/// <para>
/// <b>A file replaced in place is a change, not a disappearance and an appearance (C85).</b> A write
/// that moves a temporary file over its target — this product's own applier, <c>sed -i</c> — reaches
/// a Windows watcher as a deletion and a creation of the same path. Reported as that, it would cost a
/// project reload for a file set that did not change, and keep the batch from being handed over; so a
/// path a batch deleted and created again, which was there before and is there when the batch goes
/// out, is reported once, as changed (<see cref="ReportReplacedAsChanged"/>). A Linux watcher reports
/// the same move as the move alone, the target created and nothing deleted (C85), so a document moved
/// into place with no deletion before it is asked about: Roslyn says whether a project already holds
/// it (C92), and one that does was replaced too.
/// </para>
/// <para>
/// <b>113 of Roslyn's watchers are one per reference assembly under the NuGet cache</b> (C32), and
/// standing up a filesystem watcher on the package cache would be absurd — it is shared, enormous,
/// and written to by every build on the machine. Bases outside the workspace root are therefore
/// dropped. The one thing that survives the exclusion list is <c>project.assets.json</c> under a
/// project's <c>obj</c>: <c>obj</c> is otherwise ignored as build output, but that file <em>is</em>
/// the restore result, and Roslyn reloads a project's references when it changes.
/// </para>
/// <para>
/// <b>Open documents are excluded.</b> The client is already telling Roslyn about those through
/// <c>didChange</c>, at a version number; a watched-file event for the same path would make Roslyn
/// re-read the copy on disk and quietly discard the unsaved buffer it was given. The write is still
/// raised, as <see cref="OpenDocumentChangedOnDisk"/>, because a test run builds from the disk (C87): the
/// owner moves its build count on it, and not the count of changes to the text Roslyn answers from (D133).
/// </para>
/// <para>
/// <b>A changed document is handed over as text (D129).</b> Roslyn reloads a closed file 200 ms
/// after the notification, outside its request queue (C80), so each changed document's text goes to it
/// as a <c>didOpen</c> and a <c>didClose</c> at once, which Roslyn orders ahead of the next request
/// (C81) — at most <see cref="MaxHandOver"/> of them, only in a loaded workspace, and never in a batch
/// that adds or removes a document (C82) — and the batch's notification leaves those documents out,
/// since an entry would only reload their project (C93). <see cref="Flush"/> sends a pending batch
/// now, for a caller about to ask Roslyn something.
/// </para>
/// </remarks>
internal sealed partial class FileWatchBridge : IDisposable
{
    /// <summary>How long events are batched before one notification goes out.</summary>
    /// <remarks>
    /// A <c>git checkout</c> or a build produces hundreds of events in a few milliseconds, and each
    /// one Roslyn receives separately is a separate piece of work on the solution-load path. Two
    /// hundred milliseconds collapses a checkout into one notification and is still below the point
    /// where a person notices.
    /// </remarks>
    internal static readonly TimeSpan BatchWindow = TimeSpan.FromMilliseconds(200);

    /// <summary>
    /// How long after the <em>first</em> pending registration change the watcher set is rebuilt.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Roslyn sends its ~140 registrations as ~140 separate <c>client/registerCapability</c>
    /// requests during startup, so rebuilding on each one would create and tear down the same
    /// watchers a hundred times over. But the delay is measured from the first pending change and
    /// <b>not extended</b> by the ones that follow, which is the whole point: registrations keep
    /// arriving for as long as the session lives (C51), so a trailing debounce postpones the first
    /// rebuild indefinitely — and the events lost while nothing is watching include the restore that
    /// the very first load is waiting for (C48).
    /// </para>
    /// </remarks>
    internal static readonly TimeSpan RebuildDelay = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// How long after the watchers come up a workspace that still has not loaded is re-synchronised.
    /// </summary>
    /// <remarks>
    /// The belt to the debounce's braces, and the cheapest insurance against C48 there is. Anything
    /// that happened on disk before the first watcher existed is simply gone — and on a repository
    /// that has never been restored, the thing that happened is Roslyn writing
    /// <c>project.assets.json</c> and then waiting to be told about it. Five seconds after the
    /// watchers are up, a workspace that still has not reported itself loaded gets one synthetic
    /// change for every project file, which is exactly what unblocks it. A workspace that loaded
    /// normally pays nothing, because the check is skipped.
    /// </remarks>
    internal static readonly TimeSpan CatchUpDelay = TimeSpan.FromSeconds(5);

    /// <summary>
    /// The point at which per-directory watching is abandoned for one recursive watcher on the
    /// workspace root.
    /// </summary>
    /// <remarks>
    /// <b>A switch, not a cap.</b> It was a cap, and Quartz.NET showed why that was wrong: 30
    /// projects produce 91 distinct watch directories inside the root (C49), so a limit of 64 left
    /// 27 of them unwatched — silently, and in exactly the way this class exists to prevent. One
    /// recursive watcher on the root covers all of them for one handle and one buffer; the extra
    /// events it sees are removed by the same exclusion list and glob filter every other event goes
    /// through. Per-directory watching is still preferred below the threshold because on a monorepo
    /// the root subtree is far larger than the part Roslyn asked about.
    /// </remarks>
    internal const int MaxWatchers = 64;

    /// <summary>The most changed documents one batch hands to Roslyn as text (D129).</summary>
    /// <remarks>
    /// <para>
    /// An agent's edit is one file per tool call, a scripted one a few dozen: Quartz.NET's widest
    /// rename touches 38 files (C80). A branch switch or a formatter run reports hundreds, and nobody
    /// asks for diagnostics in the middle of one; a batch over the cap is a bulk operation, and the
    /// watcher's notification alone carries it, as it did before D129.
    /// </para>
    /// <para>
    /// Sixty-four leaves that 38-file rename room. On Quartz.NET, 64 files cost 12-13 ms here, and
    /// Roslyn's compiling them made the next request 0.6-0.7 s slower than a settled one (C84) — a price
    /// a correct answer pays anyway, but one that grows with every file past the point where anybody is
    /// waiting on the answer.
    /// </para>
    /// </remarks>
    internal const int MaxHandOver = 64;

    /// <summary>
    /// How long <see cref="FlushAsync"/> waits for Roslyn to say whether a project holds a document moved
    /// into place (C92).
    /// </summary>
    /// <remarks>
    /// The question is asked as the event arrives, and Roslyn answers it in a few milliseconds, so a tool
    /// that flushes finds it answered unless it asked the moment the file moved or Roslyn is busy. What
    /// is not answered in time keeps its creation and the project nudge: a project reload, never a new
    /// file left out of its project.
    /// </remarks>
    internal static readonly TimeSpan MembershipBudget = TimeSpan.FromSeconds(1);

    /// <summary>Roslyn's request for the projects, one per target framework, that hold a document (C83).</summary>
    private const string ProjectContextsMethod = "textDocument/_vs_getProjectContexts";

    /// <summary>LSP <c>FileChangeType.Created</c>.</summary>
    internal const int Created = 1;

    /// <summary>LSP <c>FileChangeType.Changed</c>.</summary>
    internal const int Changed = 2;

    /// <summary>LSP <c>FileChangeType.Deleted</c>.</summary>
    internal const int Deleted = 3;

    /// <summary>
    /// Directories whose contents are build output, machine state or somebody else's package.
    /// </summary>
    /// <remarks>
    /// The same list the solution scan skips (D41), for the same reason: what is in them is not
    /// anybody's source. <c>obj</c> is on it and is also the one with an exception, because
    /// <c>project.assets.json</c> lives there and is the only evidence a restore happened.
    /// </remarks>
    internal static readonly string[] ExcludedDirectories =
        ["bin", "obj", ".git", "node_modules", ".vs", "artifacts", "TestResults"];

    /// <summary>The one file under an excluded directory that is still worth a notification.</summary>
    internal const string RestoreResultFile = "project.assets.json";

    /// <summary>The files a resynchronisation reports, when individual events were lost.</summary>
    private static readonly string[] ResyncPatterns =
        ["*.csproj", "*.vbproj", "*.fsproj", "*.props", "*.targets", RestoreResultFile];

    /// <summary>The files Roslyn holds as documents: C#, and the C# in Razor files (C79).</summary>
    private static readonly string[] DocumentExtensions = [".cs", ".razor", ".cshtml"];

    private readonly Lock _lock = new();
    private readonly Lock _rootLock = new();

    /// <summary>
    /// Held for the whole of a flush, so a caller that flushes before a request waits for one the
    /// timer started to finish posting, rather than finding nothing pending and asking too early.
    /// </summary>
    private readonly Lock _flushLock = new();
    private readonly List<FileSystemWatcher> _watchers = [];
    private readonly List<FileChange> _pending = [];
    private readonly HashSet<string> _pendingKeys = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// For each document of the pending batch moved into place with no deletion before it, whether a
    /// project held it when the move was reported (C92); a question that fails answers false.
    /// </summary>
    private readonly Dictionary<string, Task<bool>> _membership = new(StringComparer.Ordinal);

    private readonly Func<string?> _rootSource;
    private readonly DocumentMirror _mirror;
    private readonly IAdapterChannel _channel;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;

    private ITimer? _batchTimer;
    private ITimer? _rebuildTimer;
    private ITimer? _catchUpTimer;
    private IReadOnlyList<CollapsedWatcher> _registered = [];
    private List<WatchTarget> _applied = [];
    private string? _root;
    private bool _rebuildPending;
    private bool _caughtUp;
    private bool _disposed;

    /// <summary>Creates the bridge. Nothing is watched until <see cref="Schedule"/> runs.</summary>
    /// <param name="workspaceRoot">
    /// Returns the workspace root as a local path, or null when there is not one yet.
    /// </param>
    /// <param name="mirror">The open documents, which are excluded from every batch.</param>
    /// <param name="channel">Where the notification goes.</param>
    /// <param name="time">The clock, so the batch window is testable.</param>
    /// <param name="logger">The stderr log.</param>
    internal FileWatchBridge(
        Func<string?> workspaceRoot,
        DocumentMirror mirror,
        IAdapterChannel channel,
        TimeProvider time,
        ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(workspaceRoot);
        ArgumentNullException.ThrowIfNull(mirror);
        ArgumentNullException.ThrowIfNull(channel);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(logger);

        _rootSource = workspaceRoot;
        _mirror = mirror;
        _channel = channel;
        _time = time;
        _logger = logger;
    }

    /// <summary>
    /// The workspace root, resolved on first use and remembered.
    /// </summary>
    /// <remarks>
    /// <b>A delegate, not a value, and the reason cost a live test.</b> The bridge is built with the
    /// rest of the session, which happens before the client has sent <c>initialize</c> — so the root
    /// does not exist yet. Reading it in the constructor produced a bridge that watched nothing at
    /// all, silently, for the whole session: no error, no warning, and every answer about a file
    /// created outside the editor quietly stale, which is precisely the failure this class exists to
    /// remove.
    /// </remarks>
    private string? Root
    {
        get
        {
            lock (_rootLock)
            {
                return _root ??= NormaliseRoot(_rootSource());
            }
        }
    }

    /// <summary>Raised when a project, props or targets file changed, so diagnostics can be re-pulled.</summary>
    internal event Action? ProjectFilesChanged;

    /// <summary>
    /// Raised with the URI and the LSP change type of every change put in the batch, for the tests:
    /// for a filesystem event it is the moment the operating system has delivered it, which no request
    /// can observe. A C33 nudge is added when the batch goes out, and is not one of them.
    /// </summary>
    internal event Action<string, int>? ChangeObserved;

    /// <summary>
    /// Raised with the URI of a document a client holds open when the operating system reports its file
    /// changed, created or deleted on disk — an event that is not put in the batch, because Roslyn answers
    /// from the client's text (D56).
    /// </summary>
    /// <remarks>
    /// A shell's <c>sed -i</c>, a script or a <c>git checkout</c> rewriting an open file reaches Roslyn no
    /// other way, and a build reads it (C87), so the owner counts it as a change to what a build reads only
    /// (D133). Raised at once rather than with the batch, since nothing is posted and nothing waits on the
    /// window; a write that a client also reports, as Claude Code's <c>Edit</c> does, is counted both ways,
    /// which moves a count once more than it had to and costs nothing.
    /// </remarks>
    internal event Action<string>? OpenDocumentChangedOnDisk;

    /// <summary>How many filesystem watchers are live.</summary>
    internal int WatcherCount
    {
        get
        {
            lock (_lock)
            {
                return _watchers.Count;
            }
        }
    }

    /// <summary>Queues a rebuild from the current registration set, after the settle delay.</summary>
    /// <param name="watchers">What Roslyn has registered, collapsed by base URI (C32).</param>
    internal void Schedule(IReadOnlyList<CollapsedWatcher> watchers)
    {
        ArgumentNullException.ThrowIfNull(watchers);

        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            _registered = watchers;

            if (_rebuildPending)
            {
                // Already armed. Deliberately not re-armed: see RebuildDelay.
                return;
            }

            _rebuildPending = true;

            _rebuildTimer ??= _time.CreateTimer(
                static x => ((FileWatchBridge) x!).Rebuild(),
                this,
                Timeout.InfiniteTimeSpan,
                Timeout.InfiniteTimeSpan);

            _rebuildTimer.Change(RebuildDelay, Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>
    /// Tells Roslyn that every project file in the workspace changed.
    /// </summary>
    /// <remarks>
    /// The answer to a <see cref="FileSystemWatcher"/> that reported an error or overflowed its
    /// buffer. Once events have been lost there is no way to know <em>which</em> were lost, and the
    /// C33 rule gives the recovery for free: a <c>Changed</c> for every project file makes Roslyn
    /// re-evaluate all of them, which picks up whatever appeared or vanished while nobody was
    /// looking. It costs a reload; the alternative costs a workspace that is wrong until somebody
    /// restarts the editor.
    /// </remarks>
    internal void Resynchronise()
    {
        if (Root is not { } root)
        {
            return;
        }

        var count = 0;

        foreach (var pattern in ResyncPatterns)
        {
            foreach (var path in EnumerateWorkspace(root, pattern))
            {
                Enqueue(path, Changed);
                count++;
            }
        }

        // No direct ProjectFilesChanged here: everything just queued IS a project file, so the
        // batch flush raises it once with the rest. Raising it here as well would only make the
        // diagnostics bridge arm its one-second debounce twice for the same event.
        Log.Resynchronised(_logger, count);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
            DisposeWatchers();
            _applied = [];
            _batchTimer?.Dispose();
            _rebuildTimer?.Dispose();
            _catchUpTimer?.Dispose();
            _batchTimer = null;
            _rebuildTimer = null;
            _catchUpTimer = null;
        }
    }

    /// <summary>Whether a path lies under a directory this bridge never reports.</summary>
    /// <param name="path">The full path.</param>
    internal static bool IsExcluded(string path)
    {
        ArgumentNullException.ThrowIfNull(path);

        if (string.Equals(FileNameOf(path), RestoreResultFile, StringComparison.OrdinalIgnoreCase))
        {
            // The restore result, which is exactly what a consumer of obj/ wants to hear about.
            return false;
        }

        foreach (var segment in path.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var excluded in ExcludedDirectories)
            {
                if (string.Equals(segment, excluded, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// The last segment of a path, treating <c>/</c> <b>and</b> <c>\</c> as separators whatever the
    /// host does.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Not <see cref="Path.GetFileName(string)"/>, and CI paid to find out why (C55).</b> On Linux
    /// a backslash is an ordinary filename character, so <c>Path.GetFileName</c> reports the whole of
    /// <c>obj\project.assets.json</c> as the name — which made
    /// <see cref="IsExcluded"/> miss the one file that must survive the <c>obj</c> exclusion and drop
    /// the restore result that C48 shows the first load is waiting for. The paths that reach this
    /// class are not all the host's own: a watcher registration's <c>baseUri</c> and glob come from
    /// Roslyn, and a test writes both spellings.
    /// </para>
    /// <para>
    /// Splitting on both is also the only spelling that agrees with the exclusion walk directly
    /// below, which has always split on both: a file genuinely named <c>obj\x</c> on Linux was
    /// already excluded by that loop, so reading its name the same way removes an inconsistency
    /// rather than adding one.
    /// </para>
    /// </remarks>
    /// <param name="path">The path.</param>
    internal static string FileNameOf(string path)
    {
        ArgumentNullException.ThrowIfNull(path);

        var separator = path.AsSpan().LastIndexOfAny('/', '\\');

        return separator < 0 ? path : path[(separator + 1)..];
    }

    /// <summary>Whether a path names a file Roslyn holds as a document, which is what a hand-over opens (D128, D129).</summary>
    /// <param name="path">The path.</param>
    internal static bool IsSourceDocument(string path)
    {
        ArgumentNullException.ThrowIfNull(path);

        return Array.Exists(DocumentExtensions, extension => path.EndsWith(extension, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Whether a change to this file needs the C33 synthetic project-file event.</summary>
    /// <param name="path">The full path.</param>
    /// <param name="changeType">The LSP change type.</param>
    internal static bool NeedsProjectNudge(string path, int changeType) =>
        changeType != Changed
        && path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase);

    /// <summary>The nearest project file above a path, or null when there is none under the root.</summary>
    /// <param name="path">The file that appeared or vanished.</param>
    /// <param name="root">The workspace root, which the walk never climbs past.</param>
    internal static string? NearestProjectFile(string path, string? root)
    {
        if (root is not { Length: > 0 })
        {
            return null;
        }

        var directory = Path.GetDirectoryName(path);

        while (directory is { Length: > 0 } && directory.StartsWith(root, StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                foreach (var project in Directory.EnumerateFiles(directory, "*.csproj"))
                {
                    return project;
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return null;
            }

            var parent = Path.GetDirectoryName(directory);

            if (string.Equals(parent, directory, StringComparison.Ordinal))
            {
                return null;
            }

            directory = parent;
        }

        return null;
    }

    /// <summary>Rebuilds the watcher set from the registrations recorded so far.</summary>
    private void Rebuild()
    {
        lock (_lock)
        {
            _rebuildPending = false;
        }

        if (Root is not { } root)
        {
            Log.NoRoot(_logger);
            return;
        }

        IReadOnlyList<CollapsedWatcher> registered;

        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            registered = _registered;
        }

        var kept = new List<WatchTarget>();
        var outside = 0;

        foreach (var watcher in registered)
        {
            var directory = BaseDirectoryOf(watcher.BaseUri) ?? root;

            if (!IsUnderRoot(root, directory))
            {
                outside++;
                continue;
            }

            if (!Directory.Exists(directory))
            {
                continue;
            }

            var recursive = watcher.Patterns.Any(GlobMatcher.IsRecursive);
            var existing = kept.FindIndex(x =>
                string.Equals(x.Directory, directory, StringComparison.OrdinalIgnoreCase));

            if (existing >= 0)
            {
                kept[existing] = kept[existing] with
                {
                    Patterns = [.. kept[existing].Patterns, .. watcher.Patterns],
                    Recursive = kept[existing].Recursive || recursive,
                };

                continue;
            }

            kept.Add(new WatchTarget(directory, watcher.Patterns, recursive));
        }

        if (kept.Count > MaxWatchers)
        {
            Log.CollapsingToRoot(_logger, kept.Count, MaxWatchers);
            kept = [CollapseToRoot(root, kept)];
        }

        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            if (SameTargets(_applied, kept))
            {
                // Nothing about the watch set changed. Tearing the watchers down and standing them
                // up again would be pure cost — and worse than cost: OrchardCore's 245 projects
                // register for 45 seconds (C53), so a rebuild every debounce would open forty-odd
                // windows during the one load where a missed event matters most (C48).
                Log.WatchSetUnchanged(_logger, _watchers.Count);
                return;
            }

            DisposeWatchers();

            foreach (var target in kept)
            {
                if (Create(target) is { } created)
                {
                    _watchers.Add(created);
                }
            }

            _applied = kept;

            Log.Watching(_logger, _watchers.Count, outside);
            ArmCatchUp();
        }
    }

    /// <summary>
    /// Rewrites one registered pattern so it still matches when measured from the workspace root.
    /// </summary>
    /// <remarks>
    /// A pattern with no wildcard is a project file's own name — <c>OrchardCore.Users.csproj</c>,
    /// relative to that project's directory — and there is one per project. Prefixing each with
    /// <c>**/</c> would be correct and would also give a 245-project solution 245 patterns that
    /// arrive a few at a time over the whole load, so the collapsed watch set would never stop
    /// changing and would be rebuilt on every debounce. Generalising it to <c>**/*.csproj</c> makes
    /// the set converge after the first few projects. The widening is free: the root watcher already
    /// sees every one of those files, the exclusion list and the open-document filter still apply,
    /// and reporting a project file Roslyn did not ask about is a no-op for it — which is exactly
    /// what a lost-event resynchronisation already does deliberately.
    /// </remarks>
    /// <param name="pattern">The pattern as registered, relative to its own base directory.</param>
    private static string Rebase(string pattern)
    {
        if (pattern.StartsWith("**/", StringComparison.Ordinal))
        {
            return pattern;
        }

        if (pattern.AsSpan().IndexOfAny('*', '?', '{') >= 0)
        {
            return "**/" + pattern;
        }

        var extension = Path.GetExtension(pattern);

        return extension.Length > 1 ? "**/*" + extension : "**/" + pattern;
    }

    /// <summary>Whether two watch-target sets would produce the same watchers.</summary>
    private static bool SameTargets(List<WatchTarget> left, List<WatchTarget> right)
    {
        if (left.Count != right.Count)
        {
            return false;
        }

        for (var index = 0; index < left.Count; index++)
        {
            if (!string.Equals(left[index].Directory, right[index].Directory, StringComparison.OrdinalIgnoreCase)
                || left[index].Recursive != right[index].Recursive
                || !left[index].Patterns.SequenceEqual(right[index].Patterns, StringComparer.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Arms the one-shot catch-up, the first time there is anything to catch up from.</summary>
    /// <remarks>Called under the lock.</remarks>
    private void ArmCatchUp()
    {
        if (_caughtUp || _watchers.Count == 0)
        {
            return;
        }

        _catchUpTimer ??= _time.CreateTimer(
            static x => ((FileWatchBridge) x!).CatchUp(),
            this,
            Timeout.InfiniteTimeSpan,
            Timeout.InfiniteTimeSpan);

        _catchUpTimer.Change(CatchUpDelay, Timeout.InfiniteTimeSpan);
    }

    /// <summary>Re-synchronises a workspace that has not managed to finish loading (C48).</summary>
    private void CatchUp()
    {
        lock (_lock)
        {
            if (_caughtUp || _disposed)
            {
                return;
            }

            _caughtUp = true;
        }

        if (_channel.Readiness is ReadinessState.ProjectsLoaded or ReadinessState.LoadTimedOut)
        {
            // It loaded on its own. Nothing to do, and nothing paid.
            return;
        }

        Log.CatchingUp(_logger, CatchUpDelay.TotalSeconds);
        Resynchronise();
    }

    /// <summary>
    /// Folds every kept target into one recursive watcher on the workspace root.
    /// </summary>
    /// <remarks>
    /// Each pattern is re-based rather than reused: a bare <c>Quartz.csproj</c> is relative to its
    /// own project directory and would match nothing measured from the root, so anything that does
    /// not already begin with <c>**/</c> gets one. That widens each pattern to "anywhere below the
    /// root", which is exactly what a single root watcher can honour and is the same set the
    /// per-directory watchers would have covered between them.
    /// </remarks>
    private static WatchTarget CollapseToRoot(string root, List<WatchTarget> kept)
    {
        var patterns = new List<string>();

        foreach (var target in kept)
        {
            foreach (var pattern in target.Patterns)
            {
                var rebased = Rebase(pattern);

                if (!patterns.Contains(rebased, StringComparer.OrdinalIgnoreCase))
                {
                    patterns.Add(rebased);
                }
            }
        }

        patterns.Sort(StringComparer.Ordinal);

        return new WatchTarget(root, patterns, Recursive: true);
    }

    /// <summary>Stands up one <see cref="FileSystemWatcher"/>, or reports why it could not.</summary>
    private FileSystemWatcher? Create(WatchTarget target)
    {
        try
        {
            var watcher = new FileSystemWatcher(target.Directory)
            {
                IncludeSubdirectories = target.Recursive,
                NotifyFilter = NotifyFilters.FileName
                               | NotifyFilters.DirectoryName
                               | NotifyFilters.LastWrite
                               | NotifyFilters.Size,

                // The default 8 KB overflows on a git checkout of any size, and an overflow costs a
                // full resynchronisation. 64 KB is the documented maximum that stays in non-paged
                // pool on Windows.
                InternalBufferSize = 64 * 1024,
            };

            var patterns = target.Patterns;

            watcher.Created += (_, e) => OnEvent(e.FullPath, Created, patterns, target.Directory);
            watcher.Changed += (_, e) => OnEvent(e.FullPath, Changed, patterns, target.Directory);
            watcher.Deleted += (_, e) => OnEvent(e.FullPath, Deleted, patterns, target.Directory);

            watcher.Renamed += (_, e) =>
            {
                // A rename is a disappearance and an appearance, and Roslyn has no other way to
                // learn that the old name is gone. The new name may have replaced a file, which only
                // Windows reports (C85).
                OnEvent(e.OldFullPath, Deleted, patterns, target.Directory);
                OnEvent(e.FullPath, Created, patterns, target.Directory, movedIntoPlace: true);
            };

            watcher.Error += (_, e) =>
            {
                Log.WatcherError(_logger, target.Directory, e.GetException());
                Resynchronise();
            };

            watcher.EnableRaisingEvents = true;
            return watcher;
        }
        catch (Exception exception) when (exception is ArgumentException or IOException
                                              or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            // On Linux this is where an exhausted inotify instance budget surfaces. Reported once
            // per directory rather than swallowed, because the consequence — a stale workspace — is
            // otherwise invisible.
            Log.WatcherRefused(_logger, target.Directory, exception.Message);
            return null;
        }
    }

    /// <summary>Filters one filesystem event and queues what survives.</summary>
    private void OnEvent(
        string fullPath,
        int changeType,
        IReadOnlyList<string> patterns,
        string baseDirectory,
        bool movedIntoPlace = false)
    {
        if (IsExcluded(fullPath))
        {
            return;
        }

        var relative = Relative(baseDirectory, fullPath);

        if (relative is null || !GlobMatcher.IsMatchAny(patterns, relative))
        {
            return;
        }

        Enqueue(fullPath, changeType, movedIntoPlace);
    }

    /// <summary>Adds a change to the batch; the C33 project nudge is added when the batch goes out.</summary>
    /// <param name="fullPath">The file.</param>
    /// <param name="changeType">The LSP change type.</param>
    /// <param name="movedIntoPlace">
    /// Set for the new name of a rename, which may have replaced a file without a deletion being reported
    /// (C85): a document gets its membership question (<see cref="AskWhetherHeldAsync"/>).
    /// </param>
    private void Enqueue(string fullPath, int changeType, bool movedIntoPlace = false)
    {
        if (UriOf(fullPath) is not { } uri)
        {
            return;
        }

        if (_mirror.Find(uri) is not null)
        {
            // The client owns this file's contents right now. Telling Roslyn to re-read it from
            // disk would discard the unsaved buffer the client already sent (D56). The file a build
            // reads has still changed, and the owner counts that (D133).
            Log.OpenDocumentChangedOnDisk(_logger, uri);
            OpenDocumentChangedOnDisk?.Invoke(uri);
            return;
        }

        var isProjectFile = IsProjectFile(fullPath);

        // Only a loaded workspace can say which documents its projects hold; before that the creation
        // and its nudge stand, as they always did.
        var askable = movedIntoPlace
                      && IsSourceDocument(fullPath)
                      && _channel.BackendConnected
                      && _channel.Readiness == ReadinessState.ProjectsLoaded;

        TaskCompletionSource<bool>? question = null;

        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            // A deletion of the same path already in the batch is the Windows report of a replacement,
            // which ReportReplacedAsChanged reads without asking anybody.
            if (askable
                && !_membership.ContainsKey(uri)
                && !_pending.Exists(change => change.Type == Deleted && string.Equals(change.Uri, uri, StringComparison.Ordinal)))
            {
                question = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                _membership[uri] = question.Task;
            }

            if (_pendingKeys.Add(uri + "\0" + changeType))
            {
                _pending.Add(new FileChange(uri, fullPath, changeType, isProjectFile));
            }

            _batchTimer ??= _time.CreateTimer(
                static x => ((FileWatchBridge) x!).Flush(),
                this,
                Timeout.InfiniteTimeSpan,
                Timeout.InfiniteTimeSpan);

            _batchTimer.Change(BatchWindow, Timeout.InfiniteTimeSpan);
        }

        if (question is not null)
        {
            // Asked outside the lock, because the question goes through the owner's request plumbing.
            _ = AnswerAsync(uri, question);
        }

        ChangeObserved?.Invoke(uri, changeType);
    }

    /// <summary>Asks Roslyn about a document moved into place and records the answer; never throws.</summary>
    /// <param name="uri">The document.</param>
    /// <param name="question">Completed with the answer: true when a project holds the document.</param>
    private async Task AnswerAsync(string uri, TaskCompletionSource<bool> question)
    {
        var held = false;

        try
        {
            held = await AskWhetherHeldAsync(uri).ConfigureAwait(false);
        }
        finally
        {
            question.TrySetResult(held);
        }
    }

    /// <summary>
    /// Whether one of the solution's projects holds a document now, as Roslyn's
    /// <c>textDocument/_vs_getProjectContexts</c> answers it (C83, C92).
    /// </summary>
    /// <remarks>
    /// Asked when a document is moved into place and nothing reported it deleted, which is how a Linux
    /// watcher reports a temporary file moved over it (C85). The watcher's notification has not gone
    /// out yet, so Roslyn answers from the workspace as it was before the move: a project that holds the
    /// path held it before, and the move replaced the file. That is the question C33's nudge exists for,
    /// asked of the one party that knows. No answer — an error, no backend — is "not known to be held",
    /// which keeps the creation and the nudge.
    /// </remarks>
    /// <param name="uri">The document.</param>
    private async Task<bool> AskWhetherHeldAsync(string uri)
    {
        try
        {
            var answer = await _channel
                .AskAsync(ProjectContextsMethod, BuildProjectContextsParams(uri), CancellationToken.None)
                .ConfigureAwait(false);

            return HeldByAProject(answer);
        }
        catch (Exception exception) when (exception is RoslynRequestException or IOException or OperationCanceledException)
        {
            Log.MembershipNotAnswered(_logger, uri, exception.Message);
            return false;
        }
    }

    /// <summary>
    /// Whether an answer to <c>textDocument/_vs_getProjectContexts</c> names a project of the solution:
    /// <c>null</c> is none, and Roslyn's misc-files project does not count (C28, C83).
    /// </summary>
    /// <param name="answer">The <c>result</c> Roslyn sent.</param>
    internal static bool HeldByAProject(JsonElement answer)
    {
        if (answer.ValueKind != JsonValueKind.Object
            || !answer.TryGetProperty("_vs_projectContexts"u8, out var contexts)
            || contexts.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        foreach (var context in contexts.EnumerateArray())
        {
            if (context.ValueKind == JsonValueKind.Object
                && !(context.TryGetProperty("_vs_is_miscellaneous"u8, out var miscellaneous)
                     && miscellaneous.ValueKind == JsonValueKind.True))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The parameters of <c>textDocument/_vs_getProjectContexts</c>, of which Roslyn reads the URI.</summary>
    private static byte[] BuildProjectContextsParams(string uri)
    {
        var buffer = new ArrayBufferWriter<byte>(64 + uri.Length);

        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WritePropertyName("_vs_textDocument"u8);
            writer.WriteStartObject();
            writer.WriteString("uri"u8, uri);
            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        return buffer.WrittenSpan.ToArray();
    }

    /// <summary>
    /// Sends the pending batch — the hand-over of its changed documents, then one
    /// <c>workspace/didChangeWatchedFiles</c> for the rest — now rather than when the batch window ends.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The timer calls it when the window ends, and the MCP engine at the start of every tool call
    /// (D129): an event the operating system has delivered is then in Roslyn's workspace before the
    /// tool asks anything, instead of 200 ms here and another 200 ms at Roslyn later (C80). Whatever
    /// this posts is posted before it returns, so a request the caller sends afterwards is ordered
    /// behind it.
    /// </para>
    /// <para>
    /// Cheap when nothing is pending — two uncontended locks and a count — and serialised, so a caller
    /// that finds the batch already taken by the timer waits until the timer's flush has posted it.
    /// </para>
    /// </remarks>
    internal void Flush()
    {
        bool projectFilesChanged;

        lock (_flushLock)
        {
            FileChange[] pending;
            Dictionary<string, Task<bool>>? membership = null;

            lock (_lock)
            {
                if (_pending.Count == 0)
                {
                    return;
                }

                pending = [.. _pending];
                _pending.Clear();
                _pendingKeys.Clear();

                if (_membership.Count > 0)
                {
                    membership = new Dictionary<string, Task<bool>>(_membership, StringComparer.Ordinal);
                    _membership.Clear();
                }
            }

            if (!_channel.BackendConnected)
            {
                // Nothing to tell. A relaunched Roslyn re-registers its watchers and reloads the
                // solution from disk anyway (D57), so the events are not lost, only redundant.
                return;
            }

            var batch = WithProjectNudges(ReportReplacedAsChanged(pending, membership));

            // The hand-over first, and the notification without what it handed over (C93): Roslyn holds
            // those documents' text now, and an entry for one would only reload its project.
            var handedOver = HandOver(batch);
            var notified = handedOver.Count == 0
                ? batch
                : batch.FindAll(change => !(change.Type == Changed && handedOver.Contains(change.Uri)));

            if (notified.Count > 0)
            {
                _channel.NotifyServer(BuildNotification(notified));
            }

            Log.Sent(_logger, notified.Count);

            projectFilesChanged = batch.Exists(x => x.IsProjectFile);
        }

        if (projectFilesChanged)
        {
            ProjectFilesChanged?.Invoke();
        }
    }

    /// <summary>
    /// <see cref="Flush"/>, after waiting up to <see cref="MembershipBudget"/> for Roslyn to say whether a
    /// project holds each document of the batch that was moved into place (C92).
    /// </summary>
    /// <remarks>
    /// For a caller that is about to ask Roslyn something and can wait (D129): the MCP engine before every
    /// tool. A question still open is the case where waiting pays, a file moved the moment before the
    /// call; it costs nothing when none is. The timer and the shared host's flush do not wait: a question
    /// they find open keeps its creation and the nudge.
    /// </remarks>
    /// <param name="cancellationToken">Cancels the wait; the batch is then left for the next flush.</param>
    internal async Task FlushAsync(CancellationToken cancellationToken)
    {
        Task<bool>[] open;

        lock (_lock)
        {
            open = _membership.Count == 0 ? [] : [.. _membership.Values.Where(question => !question.IsCompleted)];
        }

        if (open.Length > 0)
        {
            try
            {
                await Task.WhenAll(open).WaitAsync(MembershipBudget, _time, cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // What is still unanswered keeps its creation and the nudge.
            }
        }

        Flush();
    }

    /// <summary>
    /// Reports each file the batch replaced in place, and which is there now, as changed (C85, C92).
    /// </summary>
    /// <remarks>
    /// <para>
    /// Decided when the batch goes out rather than as the events arrive, because whether the file is
    /// there is the question, and the creation that answers it can come after the deletion by any
    /// time inside the window. A file was replaced when it was there before the batch, which shows in
    /// one of two ways:
    /// </para>
    /// <list type="bullet">
    /// <item>its first event in the batch is a deletion or a change, and it was created again — how a
    /// Windows watcher reports a temporary file moved over it, and <c>sed -i</c>;</item>
    /// <item>it was moved into place with no deletion reported, and Roslyn said a project held it when the
    /// move was reported — the same write on Linux, where the move is all the watcher sees.</item>
    /// </list>
    /// <para>
    /// A file that is new to Roslyn — created first and not held, whatever happened after — or gone at
    /// the end keeps its events, and the C33 nudge with them, as before; so does a moved file whose
    /// question is still unanswered. Roslyn never reads an entry's change type, only its path (C85), so
    /// the one <c>Changed</c> tells it what the creation would have, without the project evaluation the
    /// nudge starts; and a batch whose documents were only replaced is handed over (D129).
    /// </para>
    /// </remarks>
    /// <param name="pending">The batch, in arrival order, one entry per path and change type.</param>
    /// <param name="membership">The batch's membership questions (<see cref="AskWhetherHeldAsync"/>), or null.</param>
    private List<FileChange> ReportReplacedAsChanged(FileChange[] pending, Dictionary<string, Task<bool>>? membership)
    {
        var firstType = new Dictionary<string, int>(StringComparer.Ordinal);
        var deleted = new HashSet<string>(StringComparer.Ordinal);

        foreach (var change in pending)
        {
            firstType.TryAdd(change.Uri, change.Type);

            if (change.Type == Deleted)
            {
                deleted.Add(change.Uri);
            }
        }

        HashSet<string>? replaced = null;
        var movedOver = 0;
        var unanswered = 0;

        foreach (var change in pending)
        {
            if (change.Type != Created)
            {
                continue;
            }

            var deletedFirst = deleted.Contains(change.Uri) && firstType[change.Uri] != Created;
            var held = false;

            if (!deletedFirst && membership is not null && membership.TryGetValue(change.Uri, out var question))
            {
                if (question.IsCompletedSuccessfully)
                {
                    held = question.Result;
                }
                else
                {
                    unanswered++;
                }
            }

            if ((deletedFirst || held) && File.Exists(change.Path))
            {
                if ((replaced ??= new HashSet<string>(StringComparer.Ordinal)).Add(change.Uri) && held)
                {
                    movedOver++;
                }
            }
        }

        if (unanswered > 0)
        {
            Log.MembershipUnanswered(_logger, unanswered);
        }

        if (replaced is null)
        {
            return [.. pending];
        }

        var batch = new List<FileChange>(pending.Length);
        var reported = new HashSet<string>(StringComparer.Ordinal);

        foreach (var change in pending)
        {
            if (!replaced.Contains(change.Uri))
            {
                batch.Add(change);
            }
            else if (reported.Add(change.Uri))
            {
                batch.Add(change with { Type = Changed });
            }
        }

        if (replaced.Count > movedOver)
        {
            Log.ReportedReplacedAsChanged(_logger, replaced.Count - movedOver);
        }

        if (movedOver > 0)
        {
            Log.ReportedMovedOverAsChanged(_logger, movedOver);
        }

        return batch;
    }

    /// <summary>
    /// Adds the C33 nudge — a <c>Changed</c> for the nearest project file — for every source file the
    /// batch reports as appeared or vanished, once per project.
    /// </summary>
    /// <param name="batch">The batch, replaced files already reported as changed.</param>
    private List<FileChange> WithProjectNudges(List<FileChange> batch)
    {
        HashSet<string>? reported = null;
        Dictionary<string, string?>? projectByDirectory = null;
        var count = batch.Count;

        for (var index = 0; index < count; index++)
        {
            var change = batch[index];

            if (!NeedsProjectNudge(change.Path, change.Type))
            {
                continue;
            }

            // One walk per directory: a checkout adds hundreds of files to a handful of them.
            projectByDirectory ??= new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            var directory = Path.GetDirectoryName(change.Path) ?? change.Path;

            if (!projectByDirectory.TryGetValue(directory, out var project))
            {
                project = NearestProjectFile(change.Path, Root);
                projectByDirectory[directory] = project;
            }

            if (project is null)
            {
                Log.NoProjectFor(_logger, change.Path);
                continue;
            }

            if (UriOf(project) is not { } uri)
            {
                continue;
            }

            if (reported is null)
            {
                reported = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (var existing in batch)
                {
                    if (existing.Type == Changed)
                    {
                        reported.Add(existing.Uri);
                    }
                }
            }

            if (!reported.Add(uri))
            {
                continue;
            }

            if (_logger.IsEnabled(LogLevel.Debug))
            {
                var file = FileNameOf(change.Path);
                var name = FileNameOf(project);
                Log.Nudging(_logger, file, name);
            }

            // C33: the only thing that makes Roslyn notice a .cs file that appeared or vanished.
            batch.Add(new FileChange(uri, project, Changed, IsProjectFile: true));
        }

        return batch;
    }

    /// <summary>
    /// Opens each changed document of a batch with the text now on disk and closes it again at once
    /// (D129), so that Roslyn's workspace holds it before the next request rather than after its own
    /// 200 ms batch and the reload (C80, C81).
    /// </summary>
    /// <remarks>
    /// <para>
    /// The same hand-over D128 makes for a tool's own writes, for the writes nobody told Roslyn about:
    /// an agent's own <c>Edit</c> tool, a shell, another editor. Both notifications mutate Roslyn's
    /// solution, so its queue runs them ahead of any request sent after them, and the close gives the
    /// document a loader over the file rather than reverting it. The text is read back from the disk
    /// for that reason, and a file that cannot be read is left to the notification's entry.
    /// </para>
    /// <para>
    /// Three cases hand nothing over. A workspace that has not loaded, because it is reading the disk
    /// anyway and a document opened ahead of its project is a misc file (C28). A batch that adds or
    /// removes a document, because the rewritten file a type was moved out of would then lose the type
    /// before the project evaluation C33's nudge starts adds the file it moved into, where through the
    /// notification alone Roslyn applies the rewrite behind that evaluation (C82); a created or deleted
    /// file is the nudge's in any case. And a batch of more than <see cref="MaxHandOver"/> changed
    /// documents, which is a checkout or a formatter rather than an edit somebody is about to ask
    /// about.
    /// </para>
    /// <para>
    /// A document a client has open is excluded from the batch already; the check is made again with
    /// the mirror held, while the two notifications are posted, so a client opening the file at that
    /// moment cannot have its open closed under it (<see cref="DocumentMirror.PostWhileClosed"/>).
    /// Nothing here counts as activity (D95): the watcher reports whoever wrote the file.
    /// </para>
    /// <para>
    /// It runs before the batch's notification, which then leaves out each document handed over (C93):
    /// at the pin, Roslyn reloads a single-target project for any entry that matches its sources,
    /// whatever its type, and the entry has nothing else to tell a workspace that holds the text. What
    /// was not handed over — unreadable, or opened by a client in the meantime — keeps its entry.
    /// </para>
    /// </remarks>
    /// <param name="batch">The batch about to be sent.</param>
    /// <returns>The URIs of the documents handed over; empty when none was.</returns>
    private HashSet<string> HandOver(List<FileChange> batch)
    {
        var handed = new HashSet<string>(StringComparer.Ordinal);

        if (_channel.Readiness != ReadinessState.ProjectsLoaded)
        {
            return handed;
        }

        if (batch.Exists(change => change.Type != Changed && IsSourceDocument(change.Path)))
        {
            Log.HandOverSkippedForMembership(_logger);
            return handed;
        }

        var documents = batch.FindAll(change => change.Type == Changed && IsSourceDocument(change.Path));

        if (documents.Count == 0)
        {
            return handed;
        }

        if (documents.Count > MaxHandOver)
        {
            Log.HandOverSkippedForSize(_logger, documents.Count, MaxHandOver);
            return handed;
        }

        foreach (var change in documents)
        {
            string text;

            try
            {
                (text, _) = TextFileCodec.Read(change.Path);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Gone, or still being written: the notification's entry is all there is to say, and the
                // write that finishes it raises another event.
                continue;
            }

            var open = DocumentMirror.BuildDidOpen(new MirroredDocument(change.Uri, "csharp", 1, text));
            var close = DocumentMirror.BuildDidClose(change.Uri);

            if (_mirror.PostWhileClosed(change.Uri, () =>
                {
                    _channel.NotifyServer(open);
                    _channel.NotifyServer(close);
                }))
            {
                handed.Add(change.Uri);
            }
        }

        Log.HandedOver(_logger, handed.Count);
        return handed;
    }

    /// <summary>Renders the batch.</summary>
    private static byte[] BuildNotification(IReadOnlyList<FileChange> batch)
    {
        var buffer = new ArrayBufferWriter<byte>(64 + (batch.Count * 96));

        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WritePropertyName("changes"u8);
            writer.WriteStartArray();

            foreach (var change in batch)
            {
                writer.WriteStartObject();
                writer.WriteString("uri"u8, change.Uri);
                writer.WriteNumber("type"u8, change.Type);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        return JsonRpcErrors.Notification("workspace/didChangeWatchedFiles", buffer.WrittenSpan);
    }

    /// <summary>Everything under the root matching one pattern, skipping the excluded directories.</summary>
    /// <remarks>
    /// Materialised rather than streamed: the enumeration is lazy, so a directory that vanishes
    /// mid-walk would throw at the <c>foreach</c> in the caller rather than here, and the caller is
    /// a recovery path that must not be able to fail.
    /// </remarks>
    private static List<string> EnumerateWorkspace(string root, string pattern)
    {
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            MatchCasing = MatchCasing.CaseInsensitive,
            AttributesToSkip = FileAttributes.ReparsePoint,
        };

        var found = new List<string>();

        try
        {
            foreach (var path in Directory.EnumerateFiles(root, pattern, options))
            {
                if (!IsExcluded(path))
                {
                    found.Add(path);
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }

        return found;
    }

    /// <summary>Closes every live watcher. Called under the lock.</summary>
    private void DisposeWatchers()
    {
        foreach (var watcher in _watchers)
        {
            try
            {
                watcher.EnableRaisingEvents = false;
                watcher.Dispose();
            }
            catch (Exception exception) when (exception is ObjectDisposedException or IOException)
            {
            }
        }

        _watchers.Clear();
    }

    /// <summary>A path's URI as the notification names it, or null when it cannot be one.</summary>
    private static string? UriOf(string path)
    {
        try
        {
            return new Uri(path).AbsoluteUri;
        }
        catch (UriFormatException)
        {
            return null;
        }
    }

    /// <summary>Whether a path is a build file whose change re-evaluates a project.</summary>
    private static bool IsProjectFile(string path)
    {
        var name = FileNameOf(path);

        return string.Equals(name, RestoreResultFile, StringComparison.OrdinalIgnoreCase)
               || path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)
               || path.EndsWith(".vbproj", StringComparison.OrdinalIgnoreCase)
               || path.EndsWith(".fsproj", StringComparison.OrdinalIgnoreCase)
               || path.EndsWith(".props", StringComparison.OrdinalIgnoreCase)
               || path.EndsWith(".targets", StringComparison.OrdinalIgnoreCase)
               || path.EndsWith(".sln", StringComparison.OrdinalIgnoreCase)
               || path.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Turns a watcher's <c>baseUri</c> into a local directory, or null when it is not one.</summary>
    private static string? BaseDirectoryOf(string baseUri)
    {
        if (baseUri.Length == 0)
        {
            return null;
        }

        if (!Uri.TryCreate(baseUri, UriKind.Absolute, out var parsed) || !parsed.IsFile)
        {
            return null;
        }

        try
        {
            return Path.GetFullPath(parsed.LocalPath).TrimEnd(Path.DirectorySeparatorChar);
        }
        catch (Exception exception) when (exception is ArgumentException or PathTooLongException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>The path relative to a base directory, or null when it is not under it.</summary>
    private static string? Relative(string baseDirectory, string fullPath)
    {
        try
        {
            var relative = Path.GetRelativePath(baseDirectory, fullPath);
            return relative.StartsWith("..", StringComparison.Ordinal) ? null : relative;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    /// <summary>Whether a directory is the workspace root or below it.</summary>
    private static bool IsUnderRoot(string root, string directory) =>
        directory.StartsWith(root, StringComparison.OrdinalIgnoreCase);

    /// <summary>Expands the workspace root once, tolerating a client that sent nothing usable.</summary>
    private static string? NormaliseRoot(string? root)
    {
        if (root is not { Length: > 0 })
        {
            return null;
        }

        try
        {
            return Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar);
        }
        catch (Exception exception) when (exception is ArgumentException or PathTooLongException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>One directory and the patterns registered against it.</summary>
    private sealed record WatchTarget(string Directory, IReadOnlyList<string> Patterns, bool Recursive);

    /// <summary>One change waiting to go out.</summary>
    /// <param name="Uri">The file's URI, as the notification names it.</param>
    /// <param name="Path">The file's full path, which a hand-over reads it from.</param>
    /// <param name="Type">The LSP change type.</param>
    /// <param name="IsProjectFile">Whether it is a build file whose change re-evaluates a project.</param>
    private sealed record FileChange(string Uri, string Path, int Type, bool IsProjectFile);

    /// <summary>Source-generated log methods (CA1873).</summary>
    private static partial class Log
    {
        [LoggerMessage(
            EventId = 1400,
            Level = LogLevel.Information,
            Message = "Watching {Count} directory(ies) for Roslyn; {Outside} registration(s) were outside " +
                      "the workspace root and dropped (C32).")]
        internal static partial void Watching(ILogger logger, int count, int outside);

        [LoggerMessage(
            EventId = 1401,
            Level = LogLevel.Debug,
            Message = "Sent {Count} watched-file change(s) to Roslyn.")]
        internal static partial void Sent(ILogger logger, int count);

        [LoggerMessage(
            EventId = 1402,
            Level = LogLevel.Debug,
            Message = "{File} appeared or vanished; reporting {Project} as changed so Roslyn re-evaluates " +
                      "it (C33).")]
        internal static partial void Nudging(ILogger logger, string file, string project);

        [LoggerMessage(
            EventId = 1403,
            Level = LogLevel.Debug,
            Message = "{Path} has no project file above it inside the workspace, so nothing will pick it up.")]
        internal static partial void NoProjectFor(ILogger logger, string path);

        [LoggerMessage(
            EventId = 1404,
            Level = LogLevel.Warning,
            Message = "The filesystem watcher on {Directory} failed; every project file in the workspace " +
                      "is being reported as changed so nothing is left stale.")]
        internal static partial void WatcherError(ILogger logger, string directory, Exception exception);

        [LoggerMessage(
            EventId = 1405,
            Level = LogLevel.Warning,
            Message = "Could not watch {Directory} ({Reason}). On Linux this is usually the inotify " +
                      "instance or watch limit; raise fs.inotify.max_user_instances and " +
                      "fs.inotify.max_user_watches, or set CLAUDE_ROSLYN_LSP_FILE_WATCHER=off.")]
        internal static partial void WatcherRefused(ILogger logger, string directory, string reason);

        [LoggerMessage(
            EventId = 1406,
            Level = LogLevel.Information,
            Message = "Reported {Count} project file(s) as changed after a lost-event resynchronisation.")]
        internal static partial void Resynchronised(ILogger logger, int count);

        [LoggerMessage(
            EventId = 1407,
            Level = LogLevel.Warning,
            Message = "The client sent no workspace root, so nothing can be watched; a file created " +
                      "outside the editor will not join its project.")]
        internal static partial void NoRoot(ILogger logger);

        [LoggerMessage(
            EventId = 1410,
            Level = LogLevel.Debug,
            Message = "Roslyn registered more capabilities, but the watch set is unchanged; the " +
                      "{Count} watcher(s) already up stay up.")]
        internal static partial void WatchSetUnchanged(ILogger logger, int count);

        [LoggerMessage(
            EventId = 1409,
            Level = LogLevel.Information,
            Message = "The workspace still had not finished loading {Seconds:0} s after the watchers " +
                      "came up; reporting every project file as changed, because anything that " +
                      "happened on disk before then - a server-side restore, most likely - was never " +
                      "delivered to Roslyn and it may be waiting for exactly that (C48).")]
        internal static partial void CatchingUp(ILogger logger, double seconds);

        [LoggerMessage(
            EventId = 1408,
            Level = LogLevel.Information,
            Message = "Roslyn registered {Requested} distinct watch directories, more than the {Limit} " +
                      "this adapter opens individually; watching the workspace root recursively " +
                      "instead, which covers all of them for one handle.")]
        internal static partial void CollapsingToRoot(ILogger logger, int requested, int limit);

        [LoggerMessage(
            EventId = 1411,
            Level = LogLevel.Debug,
            Message = "Handed {Count} changed document(s) to Roslyn as text, ahead of the next request (D129).")]
        internal static partial void HandedOver(ILogger logger, int count);

        [LoggerMessage(
            EventId = 1412,
            Level = LogLevel.Debug,
            Message = "{Count} changed documents in one batch, more than the {Limit} handed to Roslyn as " +
                      "text; the watched-file notification alone carries them (D129).")]
        internal static partial void HandOverSkippedForSize(ILogger logger, int count, int limit);

        [LoggerMessage(
            EventId = 1413,
            Level = LogLevel.Debug,
            Message = "A document appeared or vanished in this batch, so its changed documents reach Roslyn " +
                      "through the watched-file notification alone, behind the project's reload (D129, C82).")]
        internal static partial void HandOverSkippedForMembership(ILogger logger);

        [LoggerMessage(
            EventId = 1414,
            Level = LogLevel.Debug,
            Message = "{Count} file(s) deleted and created again in this batch, and there now, reported to Roslyn " +
                      "as changed: replaced in place, not added or removed (C85).")]
        internal static partial void ReportedReplacedAsChanged(ILogger logger, int count);

        [LoggerMessage(
            EventId = 1416,
            Level = LogLevel.Debug,
            Message = "{Count} file(s) moved over a document a project already holds, reported to Roslyn as changed: " +
                      "replaced in place, not added (C92).")]
        internal static partial void ReportedMovedOverAsChanged(ILogger logger, int count);

        [LoggerMessage(
            EventId = 1417,
            Level = LogLevel.Debug,
            Message = "{Count} file(s) moved into place had no answer yet on whether a project holds them, so they " +
                      "are reported as created, with the project nudge (C92).")]
        internal static partial void MembershipUnanswered(ILogger logger, int count);

        [LoggerMessage(
            EventId = 1418,
            Level = LogLevel.Debug,
            Message = "Roslyn did not say whether a project holds {Uri} ({Reason}); it is reported as created (C92).")]
        internal static partial void MembershipNotAnswered(ILogger logger, string uri, string reason);

        [LoggerMessage(
            EventId = 1415,
            Level = LogLevel.Debug,
            Message = "{Uri} changed on disk while a client holds it open: not reported to Roslyn, which " +
                      "answers from the client's text (D56), and counted as a change a build reads (D133).")]
        internal static partial void OpenDocumentChangedOnDisk(ILogger logger, string uri);
    }
}
