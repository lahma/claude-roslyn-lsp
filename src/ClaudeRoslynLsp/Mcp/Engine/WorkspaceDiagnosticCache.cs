namespace ClaudeRoslynLsp.Mcp.Engine;

/// <summary>Where the workspace diagnostic pass a call looked at had got to.</summary>
internal enum WorkspacePassState
{
    /// <summary>No pass has run on this backend and scope yet.</summary>
    NotStarted,

    /// <summary>A pass is running, in the background of whichever call started it.</summary>
    Running,

    /// <summary>The pass covered every project: Roslyn answered it, or a held pass matched the last answered one.</summary>
    Complete,

    /// <summary>The pass ended without covering everything: cancelled, capped, held, or failed.</summary>
    Stopped,
}

/// <summary>
/// How much of what a workspace diagnostic query asked about the answer covers (D126).
/// </summary>
/// <param name="State">Where the current pass is.</param>
/// <param name="Complete">Whether the scope asked about is covered: the solution, or the one project.</param>
/// <param name="ProjectsAnalysed">How many of the solution's projects have reported every target framework in this pass.</param>
/// <param name="ProjectsTotal">How many projects the solution lists (D78), C# and Visual Basic ones.</param>
/// <param name="Elapsed">How long the current pass has been running, or ran.</param>
/// <param name="ProjectReported">For a project query: whether that project has reported at all, in any pass.</param>
/// <param name="Unreported">Listed projects a complete pass never reported, which is what a failed load looks like (C77).</param>
/// <param name="StopReason">Why a stopped pass stopped.</param>
internal sealed record WorkspaceDiagnosticCoverage(
    WorkspacePassState State,
    bool Complete,
    int ProjectsAnalysed,
    int ProjectsTotal,
    TimeSpan Elapsed,
    bool ProjectReported = false,
    IReadOnlyList<string>? Unreported = null,
    string? StopReason = null)
{
    /// <summary>The coverage of an answer nothing has been asked for yet.</summary>
    internal static WorkspaceDiagnosticCoverage None { get; } =
        new(WorkspacePassState.NotStarted, Complete: false, 0, 0, TimeSpan.Zero);

    /// <summary>The coverage of an answer that is the whole of it, for engines that do not stream.</summary>
    internal static WorkspaceDiagnosticCoverage Whole { get; } =
        new(WorkspacePassState.Complete, Complete: true, 0, 0, TimeSpan.Zero, ProjectReported: true);
}

/// <summary>What a workspace diagnostic query answers: every document report so far, and how much that covers.</summary>
/// <param name="Items">One entry per report, a multi-targeted document once per target framework (C15).</param>
/// <param name="Coverage">How far the pass behind it had got.</param>
internal sealed record WorkspaceDiagnosticAnswer(
    IReadOnlyList<WorkspaceDocumentDiagnosticReport> Items,
    WorkspaceDiagnosticCoverage Coverage);

/// <summary>What one batch of streamed reports changed.</summary>
/// <param name="Accepted">The reports belonged to the current pass; false for a pass that has been replaced.</param>
/// <param name="ProjectArrived">One of them was a project file's report, which is what completes a project (C76).</param>
/// <param name="MatchesReference">
/// The pass has now reported every project file as often as the last pass Roslyn answered did, so it has
/// said everything it is going to say and anything after this is the hold (C58, C77).
/// </param>
internal readonly record struct WorkspacePassProgress(bool Accepted, bool ProjectArrived, bool MatchesReference);

/// <summary>
/// The per-document cache of the streamed <c>workspace/diagnostic</c> pull, and the bookkeeping of the
/// pass that is filling it (D126).
/// </summary>
/// <remarks>
/// <para>
/// <b>Why a cache at all.</b> Roslyn processes a workspace pull one diagnostic source at a time and, given
/// a partial result token, sends each document's report as its own <c>$/progress</c> the moment it is
/// computed (C76); the final response then carries nothing. A pass on a large solution outlives any one
/// tool call (C61), so what it has said has to be kept somewhere a later call can read it — here, owned by
/// the engine and forgotten whenever the backend changes, as the single cached report it replaces was
/// (D98).
/// </para>
/// <para>
/// <b>The merge.</b> The first report a pass sends for a URI replaces that URI's set from every earlier
/// pass; a second one in the same pass is the same document under another target framework (C15) and is
/// added beside it, so a diagnostic only one framework sees survives; an <c>unchanged</c> report keeps
/// what is there. A pass that covers everything then drops every URI it did not report, which is how a
/// deleted document leaves: Roslyn only says "removed" for a URI the client named in
/// <c>previousResultIds</c>, and the engine sends none.
/// </para>
/// <para>
/// <b>Completion is counted in project files.</b> A project's sources arrive documents first and its
/// project-file report last, once per target framework (C76), so a project is analysed in this pass when
/// its project file has reported as often as it has frameworks. How often that is comes from the last
/// pass Roslyn answered on this backend when there is one — the exact count, failed loads included — and
/// from the project file's own <c>TargetFramework(s)</c> (D78) until then.
/// </para>
/// </remarks>
internal sealed class WorkspaceDiagnosticCache
{
    /// <summary>How file paths compare: as the file system does on the platforms this ships for.</summary>
    internal static readonly StringComparer PathComparer =
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private static readonly string[] ProjectExtensions = [".csproj", ".vbproj"];

    private readonly Lock _lock = new();
    private readonly Dictionary<string, Entry> _documents = new(StringComparer.Ordinal);
    private readonly TimeProvider _time;

    private Pass? _current;
    private Dictionary<string, int>? _reference;
    private int _nextPass;

    /// <summary>Creates an empty cache.</summary>
    /// <param name="time">The clock a pass's elapsed time is read from.</param>
    internal WorkspaceDiagnosticCache(TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(time);
        _time = time;
    }

    /// <summary>
    /// Whether a pass has covered the workspace on this backend and scope, which is what makes a later one
    /// warm: Roslyn holds it once it has streamed everything (C58, C77).
    /// </summary>
    internal bool HasReference
    {
        get
        {
            lock (_lock)
            {
                return _reference is not null;
            }
        }
    }

    /// <summary>The token of the pass being filled, or null.</summary>
    internal string? CurrentToken
    {
        get
        {
            lock (_lock)
            {
                return _current is { Outcome: null } current ? current.Token : null;
            }
        }
    }

    /// <summary>How many diagnostics the cache holds across every document, or -1 when it holds nothing.</summary>
    /// <remarks>The baseline D83's confirmation compares a pass after a scope change against.</remarks>
    internal int DiagnosticCount
    {
        get
        {
            lock (_lock)
            {
                if (_documents.Count == 0)
                {
                    return -1;
                }

                var total = 0;

                foreach (var entry in _documents.Values)
                {
                    foreach (var report in entry.Reports)
                    {
                        total += report.Items.Length;
                    }
                }

                return total;
            }
        }
    }

    /// <summary>How many project-file reports the current pass has seen, for D83's confirmation.</summary>
    internal int ProjectReportCount
    {
        get
        {
            lock (_lock)
            {
                return _current?.ProjectReports.Values.Sum() ?? 0;
            }
        }
    }

    /// <summary>Starts filling a new pass; reports for any earlier token are dropped from now on.</summary>
    /// <param name="token">The partial result token the pass was asked with.</param>
    internal void Begin(string token)
    {
        ArgumentNullException.ThrowIfNull(token);

        lock (_lock)
        {
            _current = new Pass(++_nextPass, token, _time.GetTimestamp());
        }
    }

    /// <summary>Merges one streamed batch (C76) into the cache.</summary>
    /// <param name="token">The token it arrived under.</param>
    /// <param name="reports">The reports, normally one.</param>
    internal WorkspacePassProgress Accept(string token, IReadOnlyList<WorkspaceDocumentDiagnosticReport> reports)
    {
        ArgumentNullException.ThrowIfNull(token);
        ArgumentNullException.ThrowIfNull(reports);

        lock (_lock)
        {
            if (_current is not { Outcome: null } current || !string.Equals(current.Token, token, StringComparison.Ordinal))
            {
                return default;
            }

            var projectArrived = MergeLocked(current, reports);
            current.LastReportAt = _time.GetTimestamp();

            return new WorkspacePassProgress(
                Accepted: true,
                projectArrived,
                MatchesReference: projectArrived && MatchesReferenceLocked(current));
        }
    }

    /// <summary>
    /// Roslyn answered the pass: merge what the response itself carried, and remember which project files
    /// a whole pass reports, and how often, as the measure of every later one.
    /// </summary>
    /// <param name="token">The pass's token.</param>
    /// <param name="reports">The response's items; empty when everything was streamed (C76).</param>
    internal void Answer(string token, IReadOnlyList<WorkspaceDocumentDiagnosticReport> reports)
    {
        ArgumentNullException.ThrowIfNull(token);
        ArgumentNullException.ThrowIfNull(reports);

        lock (_lock)
        {
            if (_current is not { Outcome: null } current || !string.Equals(current.Token, token, StringComparison.Ordinal))
            {
                return;
            }

            MergeLocked(current, reports);
            current.Outcome = WorkspacePassState.Complete;
            current.EndedAt = _time.GetTimestamp();
            _reference = new Dictionary<string, int>(current.ProjectReports, PathComparer);
            PruneLocked(current);
        }
    }

    /// <summary>
    /// A pass has streamed every project file a whole pass reports, and Roslyn is holding it (C77): it is
    /// complete, and the engine is about to cancel the request.
    /// </summary>
    /// <remarks>
    /// "A whole pass" is the last one Roslyn answered on this backend when there is one. Without one it is
    /// the solution's own project list with its stated frameworks (D78), which the engine only accepts
    /// once the pass has also gone quiet: that list is a text scan, and a project it undercounts would
    /// otherwise end the pass a framework early.
    /// </remarks>
    /// <param name="token">The pass's token.</param>
    /// <param name="listed">The solution's projects, to measure by when no pass has been answered; null to require one.</param>
    /// <returns>True when the pass was the current one and is now complete.</returns>
    internal bool CompleteHeld(string token, IReadOnlyList<WorkspaceProject>? listed = null)
    {
        ArgumentNullException.ThrowIfNull(token);

        lock (_lock)
        {
            if (_current is not { Outcome: null } current
                || !string.Equals(current.Token, token, StringComparison.Ordinal)
                || !(_reference is not null
                    ? MatchesReferenceLocked(current)
                    : listed is not null && MatchesListLocked(current, listed)))
            {
                return false;
            }

            current.Outcome = WorkspacePassState.Complete;
            current.EndedAt = _time.GetTimestamp();
            PruneLocked(current);
            return true;
        }
    }

    /// <summary>Ends the pass without completing it, unless it already ended.</summary>
    /// <param name="token">The pass's token.</param>
    /// <param name="reason">Why, in words a note can carry.</param>
    internal void Stop(string token, string reason)
    {
        ArgumentNullException.ThrowIfNull(token);
        ArgumentNullException.ThrowIfNull(reason);

        lock (_lock)
        {
            if (_current is not { Outcome: null } current || !string.Equals(current.Token, token, StringComparison.Ordinal))
            {
                return;
            }

            current.Outcome = WorkspacePassState.Stopped;
            current.StopReason = reason;
            current.EndedAt = _time.GetTimestamp();
        }
    }

    /// <summary>
    /// Forgets everything: the backend changed, or a scope change made every report the wrong shape
    /// (D98, C57).
    /// </summary>
    internal void Forget()
    {
        lock (_lock)
        {
            _documents.Clear();
            _current = null;
            _reference = null;
        }
    }

    /// <summary>When the current pass last delivered a report, or started; null when there is none running.</summary>
    internal long? LastActivity
    {
        get
        {
            lock (_lock)
            {
                return _current is { Outcome: null } current ? current.LastReportAt ?? current.StartedAt : null;
            }
        }
    }

    /// <summary>Every report held, flattened, and how much of a query they cover.</summary>
    /// <param name="projects">The solution's projects (D78).</param>
    /// <param name="projectPath">The project a project-scoped query asks about, or null for the solution.</param>
    internal WorkspaceDiagnosticAnswer Snapshot(IReadOnlyList<WorkspaceProject> projects, string? projectPath)
    {
        ArgumentNullException.ThrowIfNull(projects);

        lock (_lock)
        {
            var items = new List<WorkspaceDocumentDiagnosticReport>(_documents.Count + 4);

            foreach (var entry in _documents.Values)
            {
                items.AddRange(entry.Reports);
            }

            return new WorkspaceDiagnosticAnswer(items, MeasureLocked(projects, projectPath));
        }
    }

    /// <summary>Whether a query is answered: its project has finished in this pass, or the pass has.</summary>
    /// <param name="projects">The solution's projects.</param>
    /// <param name="projectPath">The project asked about, or null for the solution.</param>
    internal bool IsAnswered(IReadOnlyList<WorkspaceProject> projects, string? projectPath)
    {
        ArgumentNullException.ThrowIfNull(projects);

        lock (_lock)
        {
            return MeasureLocked(projects, projectPath).Complete;
        }
    }

    /// <summary>Whether the current pass has ended, one way or the other.</summary>
    internal bool PassEnded
    {
        get
        {
            lock (_lock)
            {
                return _current is null || _current.Outcome is not null;
            }
        }
    }

    /// <summary>Whether a report URI names a project file rather than a document (C15, C76).</summary>
    /// <param name="path">The local path the URI names.</param>
    internal static bool IsProjectFile(string path) =>
        ProjectExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    /// <summary>Turns a <c>file:</c> URI into a full local path, or null for anything else.</summary>
    /// <param name="uri">The report's URI; a source-generated document's is not a file (C69).</param>
    internal static string? LocalPathOf(string uri)
    {
        if (!Uri.TryCreate(uri, UriKind.Absolute, out var parsed) || !parsed.IsFile)
        {
            return null;
        }

        try
        {
            return Path.GetFullPath(parsed.LocalPath);
        }
        catch (Exception exception) when (exception is ArgumentException or PathTooLongException or NotSupportedException)
        {
            return null;
        }
    }

    private bool MergeLocked(Pass current, IReadOnlyList<WorkspaceDocumentDiagnosticReport> reports)
    {
        var projectArrived = false;

        foreach (var report in reports)
        {
            if (report.Uri is not { Length: > 0 } uri)
            {
                continue;
            }

            var unchanged = string.Equals(report.Kind, "unchanged", StringComparison.Ordinal);

            if (_documents.TryGetValue(uri, out var entry))
            {
                if (entry.Pass != current.Id)
                {
                    // The first word from this pass about the document: it replaces every earlier pass's,
                    // unless it says nothing changed.
                    entry.Pass = current.Id;

                    if (!unchanged)
                    {
                        entry.Reports.Clear();
                        entry.Reports.Add(report);
                    }
                }
                else if (!unchanged)
                {
                    // The same document under another target framework (C15).
                    entry.Reports.Add(report);
                }
            }
            else if (!unchanged)
            {
                _documents[uri] = new Entry(current.Id, report);
            }

            if (LocalPathOf(uri) is { } path && IsProjectFile(path))
            {
                current.ProjectReports[path] = current.ProjectReports.GetValueOrDefault(path) + 1;
                projectArrived = true;
            }
        }

        return projectArrived;
    }

    private bool MatchesReferenceLocked(Pass current)
    {
        if (_reference is not { Count: > 0 } reference)
        {
            return false;
        }

        foreach (var (path, count) in reference)
        {
            if (current.ProjectReports.GetValueOrDefault(path) < count)
            {
                return false;
            }
        }

        return true;
    }

    private bool MatchesListLocked(Pass current, IReadOnlyList<WorkspaceProject> listed)
    {
        var any = false;

        foreach (var project in listed)
        {
            if (!IsProjectFile(project.Path))
            {
                continue;
            }

            var path = Path.GetFullPath(project.Path);

            if (current.ProjectReports.GetValueOrDefault(path) < Required(path, project))
            {
                return false;
            }

            any = true;
        }

        return any;
    }

    private void PruneLocked(Pass current)
    {
        List<string>? gone = null;

        foreach (var (uri, entry) in _documents)
        {
            if (entry.Pass != current.Id)
            {
                (gone ??= []).Add(uri);
            }
        }

        foreach (var uri in gone ?? [])
        {
            _documents.Remove(uri);
        }
    }

    private WorkspaceDiagnosticCoverage MeasureLocked(IReadOnlyList<WorkspaceProject> projects, string? projectPath)
    {
        if (_current is not { } current)
        {
            return WorkspaceDiagnosticCoverage.None with
            {
                ProjectsTotal = projects.Count(project => IsProjectFile(project.Path)),
                ProjectReported = projectPath is not null && ReportedEverLocked(projectPath),
            };
        }

        var state = current.Outcome ?? WorkspacePassState.Running;
        var complete = state == WorkspacePassState.Complete;
        var analysed = 0;
        var total = 0;
        List<string>? unreported = null;

        foreach (var project in projects)
        {
            if (!IsProjectFile(project.Path))
            {
                continue;
            }

            total++;

            var path = Path.GetFullPath(project.Path);
            var reported = current.ProjectReports.GetValueOrDefault(path);

            if (reported >= Required(path, project))
            {
                analysed++;
            }
            else if (complete && reported == 0)
            {
                (unreported ??= []).Add(project.Name);
            }
        }

        var projectComplete = complete;

        if (projectPath is not null && !projectComplete)
        {
            var path = Path.GetFullPath(projectPath);
            var project = projects.FirstOrDefault(candidate => PathComparer.Equals(Path.GetFullPath(candidate.Path), path));
            projectComplete = current.ProjectReports.GetValueOrDefault(path) >= Required(path, project);
        }

        var end = current.EndedAt ?? _time.GetTimestamp();

        return new WorkspaceDiagnosticCoverage(
            state,
            projectPath is null ? complete : projectComplete,
            analysed,
            total,
            _time.GetElapsedTime(current.StartedAt, end),
            projectPath is not null && ReportedEverLocked(projectPath),
            unreported,
            current.StopReason);
    }

    /// <summary>How often a project's file reports in a whole pass: as last time, else once per framework it states.</summary>
    private int Required(string path, WorkspaceProject? project) =>
        _reference is not null && _reference.TryGetValue(path, out var counted)
            ? counted
            : Math.Max(1, project?.TargetFrameworks.Count ?? 1);

    /// <summary>Whether anything has ever been held for a project: its file's report, in any pass not forgotten.</summary>
    private bool ReportedEverLocked(string projectPath)
    {
        var path = Path.GetFullPath(projectPath);

        if (_current?.ProjectReports.ContainsKey(path) == true || _reference?.ContainsKey(path) == true)
        {
            return true;
        }

        foreach (var uri in _documents.Keys)
        {
            if (LocalPathOf(uri) is { } local && PathComparer.Equals(local, path))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>One document's reports, and the pass that last said anything about it.</summary>
    private sealed class Entry(int pass, WorkspaceDocumentDiagnosticReport first)
    {
        internal int Pass { get; set; } = pass;

        internal List<WorkspaceDocumentDiagnosticReport> Reports { get; } = [first];
    }

    /// <summary>One pass: its token, when it started, and how often each project file has reported in it.</summary>
    private sealed class Pass(int id, string token, long startedAt)
    {
        internal int Id { get; } = id;

        internal string Token { get; } = token;

        internal long StartedAt { get; } = startedAt;

        internal long? LastReportAt { get; set; }

        internal long? EndedAt { get; set; }

        internal WorkspacePassState? Outcome { get; set; }

        internal string? StopReason { get; set; }

        internal Dictionary<string, int> ProjectReports { get; } = new(PathComparer);
    }
}