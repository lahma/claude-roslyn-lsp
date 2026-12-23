using System.Globalization;

using ClaudeRoslynLsp.Mcp.Engine;
using ClaudeRoslynLsp.Mcp.Models;

namespace ClaudeRoslynLsp.Mcp.Tools;

/// <summary>Which documents a diagnostic query covers.</summary>
internal enum DiagnosticScope
{
    /// <summary>One file, which has to be opened for Roslyn to say anything about it (C13).</summary>
    File,

    /// <summary>Every file of one project.</summary>
    Project,

    /// <summary>Every file of the solution.</summary>
    Solution,
}

/// <summary>What a project- or solution-scoped pull found, and how much of the scope it covers (D126).</summary>
/// <param name="Diagnostics">Every diagnostic kept, workspace-relative, C15's corrections applied.</param>
/// <param name="Coverage">How far the workspace pass behind it had got.</param>
/// <param name="Razor">What the Razor document pulls found (C78).</param>
/// <param name="Documents">How many source documents in scope have reported, in this pass or an earlier one.</param>
internal sealed record WorkspacePull(
    IReadOnlyList<(string Path, RawDiagnostic Diagnostic)> Diagnostics,
    WorkspaceDiagnosticCoverage Coverage,
    RazorPull Razor,
    int Documents)
{
    /// <summary>Whether this is the whole answer: the workspace scope covered, and every Razor file pulled.</summary>
    internal bool Complete => Coverage.Complete && Razor.Checked == Razor.Total;
}

/// <summary>
/// Pulling diagnostics out of Roslyn and reducing them to what a model asked for.
/// </summary>
/// <remarks>
/// <para>
/// <b>Two completely different requests wear one name (D67).</b> A file's diagnostics come from
/// <c>textDocument/diagnostic</c>, which returns zero items for a file that is not open — whatever
/// the configured scope, every time (C13). So a file-scoped query opens the document with the bytes
/// on disk, pulls, and closes it again <em>unless it was already open</em>, because closing a
/// document the LSP half is mirroring would take it away from the editor session.
/// </para>
/// <para>
/// A project's or a solution's diagnostics come from <c>workspace/diagnostic</c>, which reports
/// closed files only under a <c>fullSolution</c> compiler scope (C14) — the expensive setting the
/// adapter deliberately does not run with by default (D48). So this raises the scope, which stays raised for the session.
/// The answer then needs three filters that are not options but corrections: it includes generated
/// <c>obj/**/*.cs</c> files and <c>.csproj</c> entries, and it lists a multi-targeted project once
/// per target framework (C15). All three are removed here, because none of them is something a model
/// asked about.
/// </para>
/// <para>
/// <b>It skips open documents.</b> That is C15 as well, and it is the one gap this design cannot
/// close from inside a single request: a solution-scoped pull says nothing about a file the LSP half
/// currently has open. The result's note says so rather than letting it look like a clean file.
/// </para>
/// <para>
/// <b>It skips Razor documents, and it can take minutes (D126).</b> The Razor files of the projects in
/// scope are pulled one document at a time beside it (C78, <see cref="RazorDocuments"/>), and the
/// workspace pull is a streamed pass the engine keeps running after the call has answered: a call
/// waits <see cref="WorkspaceBudget"/> and then reports what has arrived together with how much of the
/// scope that covers — never a partial list as if it were the whole one.
/// </para>
/// </remarks>
internal static class DiagnosticQuery
{
    /// <summary>
    /// The caveat on every diagnostic answer. A design-time pass is not a build, and a model that
    /// treats it as one will ship code that does not compile.
    /// </summary>
    internal const string DesignTimeNote =
        "These are Roslyn design-time diagnostics, not a build. They are ~1s where a build is 10-60s and they are "
        + "what an IDE shows you — but they do not run source generators the way a build does, do not include "
        + "MSBuild errors, and do not run tests. Run `dotnet build` before claiming the solution compiles.";

    /// <summary>
    /// How long a project- or solution-scoped call waits for its scope to be covered before it answers
    /// with what it has (D126).
    /// </summary>
    /// <remarks>
    /// <para>
    /// Forty seconds, which is a judgement about the agent rather than any client's limit — Codex gives
    /// a tool call 300 s by default (<c>DEFAULT_TOOL_TIMEOUT</c>, <c>codex-rs/codex-mcp/src/rmcp_client.rs</c>).
    /// Long enough that a solution the size of Quartz.NET (21 projects) answers whole on its first
    /// call: its first pass took 35 s (C76), and a call spends up to another 3.5 s before the wait
    /// starts after a scope change (C57). Short enough that no call stands for a minute: past that an
    /// agent is better served by a coverage it can act on — fix what has arrived, ask again — than by
    /// more of the same wait, and the 120 s the first pull used to get, which ended in a refusal on
    /// OrchardCore (C61), showed that waiting does not scale with the solution.
    /// </para>
    /// <para>
    /// OrchardCore's 239 projects, whose first pass took 92 s and sent nothing for the first 39 (C76),
    /// answer "nothing yet", then a partial list with its coverage, then whole. Every later call is
    /// warm and answers as soon as the pass has re-streamed what it already knew (C77).
    /// </para>
    /// </remarks>
    internal static readonly TimeSpan WorkspaceBudget = TimeSpan.FromSeconds(40);

    /// <summary>The extra caveat a workspace-scoped pull carries (C15).</summary>
    internal const string OpenDocumentsNote =
        " Files this server currently has open are omitted from a project or solution pull; ask for them with "
        + "scope: \"file\".";

    /// <summary>Parses the <c>scope</c> argument.</summary>
    /// <param name="scope">file, project or solution.</param>
    internal static DiagnosticScope ParseScope(string? scope) => scope?.Trim().ToLowerInvariant() switch
    {
        null or "" or "file" => DiagnosticScope.File,
        "project" => DiagnosticScope.Project,
        "solution" => DiagnosticScope.Solution,
        _ => throw new ArgumentException(
            $"scope must be file, project or solution, not '{scope}'",
            nameof(scope)),
    };

    /// <summary>
    /// Whether a diagnostic id is the compiler's rather than an analyzer's.
    /// </summary>
    /// <remarks>
    /// <c>CS</c> or <c>RZ</c> followed by digits, and nothing else. The compiler's ids are the ones that
    /// mean "this does not build" — the C# compiler's, and the Razor compiler's, which a Razor document
    /// pull reports beside them (C78); IDE, CA, SA and everything else are style and quality rules whose
    /// volume would drown them (C16 — IDE0005 arrives as a Hint over the whole using block, CA1822 as
    /// Information on every method that could be static). So they are opt-in, per call.
    /// </remarks>
    /// <param name="id">The diagnostic id.</param>
    internal static bool IsCompilerDiagnostic(string id)
    {
        ArgumentNullException.ThrowIfNull(id);

        if (id.Length < 3 || !(id.StartsWith("CS", StringComparison.Ordinal) || id.StartsWith("RZ", StringComparison.Ordinal)))
        {
            return false;
        }

        for (var index = 2; index < id.Length; index++)
        {
            if (!char.IsAsciiDigit(id[index]))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Runs one file's pull, opening and closing the document around it when it is not already open.
    /// </summary>
    /// <param name="context">The tool context.</param>
    /// <param name="path">The absolute file path.</param>
    /// <param name="cancellationToken">The client's cancellation.</param>
    internal static async Task<IReadOnlyList<(string Path, RawDiagnostic Diagnostic)>> ForFileAsync(
        RoslynToolContext context,
        string path,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(path);

        await using var session = await DocumentSession
            .OpenAsync(context, "getDiagnostics", path, cancellationToken)
            .ConfigureAwait(false);

        var report = await context.Engine.DocumentDiagnosticAsync(session.Uri, cancellationToken).ConfigureAwait(false);
        var relative = context.Guard.ToRelative(path);

        return [.. report.Items.Select(item => (relative, item))];
    }

    /// <summary>
    /// Runs a workspace-wide pull, raising the compiler scope first and applying C15's three
    /// corrections to the answer, with the scope's Razor files pulled beside it (C78).
    /// </summary>
    /// <param name="context">The tool context.</param>
    /// <param name="projects">The solution's projects (D78).</param>
    /// <param name="project">When set, the one project asked about: only files under its directory are kept.</param>
    /// <param name="includeAnalyzers">
    /// Whether the caller wants IDE/CA rules as well. C14 has two halves and this is the second
    /// (D82): the compiler scope makes a closed file's <em>compiler</em> errors reachable, and its
    /// analyzer diagnostics need the analyzer scope raised too. Raised only when asked for, because
    /// running every analyzer over every file is the expensive half.
    /// </param>
    /// <param name="cancellationToken">The client's cancellation.</param>
    internal static async Task<WorkspacePull> ForWorkspaceAsync(
        RoslynToolContext context,
        IReadOnlyList<WorkspaceProject> projects,
        WorkspaceProject? project,
        bool includeAnalyzers,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(projects);

        // Started first and run beside everything else, inside the same budget: a Razor file needs no
        // scope raised, and the workspace pass is mostly waiting.
        using var razorBudget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        razorBudget.CancelAfter(WorkspaceBudget);

        var razor = RazorDocuments.PullAsync(
            context,
            RazorDocuments.Find(context, projects, project),
            razorBudget.Token,
            cancellationToken);

        await context.Engine
            .SetCompilerDiagnosticsScopeAsync(CompilerDiagnosticsScope.FullSolution, cancellationToken)
            .ConfigureAwait(false);

        if (includeAnalyzers)
        {
            await context.Engine
                .SetAnalyzerDiagnosticsScopeAsync(CompilerDiagnosticsScope.FullSolution, cancellationToken)
                .ConfigureAwait(false);
        }

        var answer = await context.Engine
            .WorkspaceDiagnosticAsync(project?.Path, WorkspaceBudget, cancellationToken)
            .ConfigureAwait(false);

        var projectDirectory = project is null ? null : DirectoryOf(project.Path);
        var comparison = context.Guard.PathComparer == StringComparer.OrdinalIgnoreCase
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var documents = new HashSet<string>(StringComparer.Ordinal);
        var results = new List<(string Path, RawDiagnostic Diagnostic)>();

        foreach (var document in answer.Items)
        {
            if (!context.Guard.TryResolve(document.Uri, out var full, out _))
            {
                continue;
            }

            var relative = context.Guard.ToRelative(full);

            if (!IsSourceFile(relative))
            {
                continue;
            }

            if (projectDirectory is not null && !full.StartsWith(projectDirectory, comparison))
            {
                continue;
            }

            documents.Add(relative);

            foreach (var diagnostic in document.Items)
            {
                // C15: a multi-targeted project is listed once per TFM, so the same diagnostic on the
                // same line arrives two or three times.
                var key = string.Create(
                    CultureInfo.InvariantCulture,
                    $"{relative}:{diagnostic.Range.Start.Line}:{diagnostic.Range.Start.Character}:{diagnostic.CodeText}");

                if (seen.Add(key))
                {
                    results.Add((relative, diagnostic));
                }
            }
        }

        var razorPull = await razor.ConfigureAwait(false);
        results.AddRange(razorPull.Diagnostics);

        return new WorkspacePull(results, answer.Coverage, razorPull, documents.Count);
    }

    /// <summary>The directory of a project file, with a trailing separator, for prefix matching.</summary>
    /// <param name="projectPath">The project file.</param>
    internal static string DirectoryOf(string projectPath)
    {
        ArgumentNullException.ThrowIfNull(projectPath);

        var directory = Path.GetDirectoryName(Path.GetFullPath(projectPath)) ?? projectPath;
        return directory.EndsWith(Path.DirectorySeparatorChar) ? directory : directory + Path.DirectorySeparatorChar;
    }

    /// <summary>
    /// What a workspace-scoped answer says about its own coverage, first, before the design-time
    /// caveat (D126); null when it covers everything it was asked about.
    /// </summary>
    /// <remarks>
    /// Never a scope that is not faster: project and solution scope read the same pass, so the only
    /// cheaper question is one file's (D67), and that is what "nothing yet" points at.
    /// </remarks>
    /// <param name="pull">The pull.</param>
    /// <param name="project">The project asked about, or null for the solution.</param>
    /// <param name="found">How many diagnostics matched the caller's filters.</param>
    internal static string? CoverageNote(WorkspacePull pull, WorkspaceProject? project, int found)
    {
        ArgumentNullException.ThrowIfNull(pull);

        var coverage = pull.Coverage;
        var notes = new List<string>(3);
        var seconds = coverage.Elapsed.TotalSeconds.ToString("0", CultureInfo.InvariantCulture);
        var progress = coverage.ProjectsTotal > 0
            ? string.Create(
                CultureInfo.InvariantCulture,
                $"{coverage.ProjectsAnalysed} of {coverage.ProjectsTotal} projects analysed after {seconds} s")
            : $"{seconds} s in";
        var what = project is null ? "the solution" : project.Name;

        if (!coverage.Complete)
        {
            var stopped = coverage.State == WorkspacePassState.Stopped
                ? $" That pass stopped ({coverage.StopReason}); calling again starts another, which re-uses what Roslyn has already computed."
                : " It continues in the background.";

            const string AskAgain =
                "Call getDiagnostics again in a minute; for one file, scope: \"file\" answers in about a second.";

            notes.Add((found, project, coverage.ProjectsAnalysed) switch
            {
                (> 0, _, _) =>
                    $"Partial answer for {what}: Roslyn's analysis pass over the solution has not finished ({progress}).{stopped} "
                    + "These are the diagnostics that have arrived; projects not analysed yet may have errors that are not listed. "
                    + "Call getDiagnostics again in a minute for the rest.",
                (_, null, > 0) =>
                    $"Nothing found so far for {what}, but Roslyn's analysis pass over it has not finished ({progress}).{stopped} "
                    + "Projects not analysed yet may have errors, so this is not a clean result. " + AskAgain,
                _ =>
                    $"No answer yet for {what}: Roslyn's analysis pass over the solution has not reached it ({progress}).{stopped} "
                    + "This is not a clean result — what has not been analysed has not been looked at. " + AskAgain,
            });
        }
        else if (project is null && coverage.Unreported is { Count: > 0 } unreported)
        {
            var names = string.Join(", ", unreported.Take(3)) + (unreported.Count > 3 ? ", …" : string.Empty);

            notes.Add(string.Create(
                CultureInfo.InvariantCulture,
                $"Roslyn's pass did not report {unreported.Count} of the solution's projects ({names}), so nothing is known about them; they usually failed to load, and getWorkspaceStatus lists the load errors."));
        }

        if (pull.Razor.Checked < pull.Razor.Total)
        {
            notes.Add(string.Create(
                CultureInfo.InvariantCulture,
                $"Checked {pull.Razor.Checked} of {pull.Razor.Total} Razor files before the time ran out; the others were not looked at."));
        }

        return notes.Count == 0 ? null : string.Join(" ", notes);
    }

    /// <summary>
    /// What an <c>includeAnalyzers</c> answer says about the diagnostics the default floor left out of it
    /// (D67); null when it left none out.
    /// </summary>
    /// <param name="belowDefaultFloor">How many the default floor left out.</param>
    internal static string? FloorNote(int belowDefaultFloor) => belowDefaultFloor == 0
        ? null
        : string.Create(
            CultureInfo.InvariantCulture,
            $"Left out: {belowDefaultFloor} at information or hint severity, below the default floor of warning; pass minSeverity: \"hint\" to list them too.");

    /// <summary>
    /// Reduces a pull to what the caller asked for, and reports what it counted on the way.
    /// </summary>
    /// <remarks>
    /// The floor is the caller's when it gave one. Without one it is <c>warning</c>, except for an
    /// <paramref name="ids"/> list, which reports its rules at any severity: <c>IDE0005</c> is a hint and
    /// <c>CA1822</c> information (C16), and an empty answer about a rule asked for by name reads as clean
    /// (D67). <c>BelowDefaultFloor</c> counts what the default floor alone left out of an
    /// <paramref name="includeAnalyzers"/> answer, for <see cref="FloorNote"/>.
    /// </remarks>
    /// <param name="pulled">Everything the pull returned.</param>
    /// <param name="minSeverity">The severity floor, or nothing for the default one.</param>
    /// <param name="includeAnalyzers">Whether IDE/CA/SA rules are wanted alongside compiler errors.</param>
    /// <param name="ids">An optional list of diagnostic ids to keep.</param>
    /// <param name="maxResults">The cap.</param>
    internal static (IReadOnlyList<DiagnosticEntry> Entries, int TotalCount, DiagnosticCounts Counts, int BelowDefaultFloor) Reduce(
        IReadOnlyList<(string Path, RawDiagnostic Diagnostic)> pulled,
        string? minSeverity,
        bool includeAnalyzers,
        string[]? ids,
        int maxResults)
    {
        ArgumentNullException.ThrowIfNull(pulled);

        var wanted = ids is { Length: > 0 }
            ? ids.Where(id => !string.IsNullOrWhiteSpace(id))
                .Select(id => id.Trim())
                .ToHashSet(StringComparer.OrdinalIgnoreCase)
            : null;

        const int Warning = 2;
        const int Hint = 4;

        var asked = ToolLookup.SeverityFloor(minSeverity);
        var floor = asked ?? (wanted is null ? Warning : Hint);
        var belowDefaultFloor = 0;

        var kept = new List<DiagnosticEntry>();
        var error = 0;
        var warning = 0;
        var information = 0;
        var hint = 0;

        foreach (var (path, diagnostic) in pulled)
        {
            var id = diagnostic.CodeText;
            var severity = diagnostic.Severity ?? 3;

            if (wanted is not null && !wanted.Contains(id))
            {
                continue;
            }

            if (!includeAnalyzers && wanted is null && !IsCompilerDiagnostic(id))
            {
                continue;
            }

            if (severity > floor)
            {
                if (includeAnalyzers && asked is null)
                {
                    belowDefaultFloor++;
                }

                continue;
            }

            switch (severity)
            {
                case 1:
                    error++;
                    break;

                case 2:
                    warning++;
                    break;

                case 4:
                    hint++;
                    break;

                default:
                    information++;
                    break;
            }

            kept.Add(new DiagnosticEntry(
                id,
                ToolLookup.SeverityName(severity),
                diagnostic.Message,
                path,
                diagnostic.Range.Start.OneBasedLine,
                diagnostic.Range.Start.OneBasedColumn,
                diagnostic.Range.End.OneBasedLine,
                diagnostic.Range.End.OneBasedColumn,
                ToolLookup.TagNames(diagnostic.Tags),
                diagnostic.CodeDescription?.Href));
        }

        kept.Sort(static (left, right) =>
        {
            var bySeverity = SeverityRank(left.Severity).CompareTo(SeverityRank(right.Severity));

            if (bySeverity != 0)
            {
                return bySeverity;
            }

            var byPath = string.CompareOrdinal(left.Path, right.Path);

            if (byPath != 0)
            {
                return byPath;
            }

            var byLine = left.Line.CompareTo(right.Line);
            return byLine != 0 ? byLine : left.Column.CompareTo(right.Column);
        });

        var total = kept.Count;
        var page = kept.Count > maxResults ? kept.GetRange(0, maxResults) : kept;

        return (page, total, new DiagnosticCounts(error, warning, information, hint), belowDefaultFloor);
    }

    /// <summary>
    /// Whether a path the workspace pull reported is a source file rather than a project file or
    /// generated output (C15).
    /// </summary>
    /// <param name="relativePath">The workspace-relative, forward-slashed path.</param>
    internal static bool IsSourceFile(string relativePath)
    {
        ArgumentNullException.ThrowIfNull(relativePath);

        if (!relativePath.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return !relativePath.StartsWith("obj/", StringComparison.OrdinalIgnoreCase)
            && !relativePath.Contains("/obj/", StringComparison.OrdinalIgnoreCase)
            && !relativePath.StartsWith("bin/", StringComparison.OrdinalIgnoreCase)
            && !relativePath.Contains("/bin/", StringComparison.OrdinalIgnoreCase);
    }

    private static int SeverityRank(string severity) => severity switch
    {
        "error" => 0,
        "warning" => 1,
        "information" => 2,
        _ => 3,
    };
}