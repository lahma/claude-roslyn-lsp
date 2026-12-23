using System.ComponentModel;
using System.Globalization;

using ClaudeRoslynLsp.Mcp.Engine;
using ClaudeRoslynLsp.Mcp.Models;

using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace ClaudeRoslynLsp.Mcp.Tools;

/// <summary>
/// The on-demand diagnostics tool: what an IDE would be showing, in about a second, without a build.
/// </summary>
[McpServerToolType]
internal sealed class DiagnosticTools
{
    /// <summary>How many diagnostics one call reports by default.</summary>
    private const int DefaultMaxResults = 100;

    /// <summary>What is cut of a diagnostic that alone is over the result budget: its message (D116).</summary>
    private static readonly ItemText<DiagnosticEntry> DiagnosticMessage =
        new("message", entry => entry.Message, (entry, text) => entry with { Message = text });

    private DiagnosticTools()
    {
    }

    /// <summary>Reports diagnostics for a file, a project or the solution.</summary>
    /// <param name="context">The injected tool context.</param>
    /// <param name="scope">file, project or solution.</param>
    /// <param name="path">The file, for file scope.</param>
    /// <param name="project">The project, for project scope.</param>
    /// <param name="minSeverity">The severity floor; by default a warning, or a hint for an <paramref name="ids"/> list.</param>
    /// <param name="includeAnalyzers">Whether to include IDE/CA style and quality rules.</param>
    /// <param name="ids">Only report these diagnostic ids.</param>
    /// <param name="maxResults">The cap.</param>
    /// <param name="cancellationToken">The client's cancellation.</param>
    [McpServerTool(
        Name = "getDiagnostics",
        Title = "Get diagnostics",
        ReadOnly = true,
        Idempotent = true,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description(
        "Reports C# compiler errors and warnings — and, on request, IDE and CA analyzer diagnostics — for one file, "
        + "one project or the whole solution, with 1-based positions. Call this after editing C# instead of running "
        + "`dotnet build` to see whether it still compiles: a Roslyn design-time pass takes about a second where a "
        + "build takes ten to sixty. It is not a build, though — it does not run source generators the way a build "
        + "does, has no MSBuild errors in it and runs no tests — so run the real build before you claim the solution "
        + "is green. Defaults to compiler diagnostics at warning and above; for IDE0005, CA1822 or another rule, name "
        + "it in ids. The one-second figure is for scope: \"file\". Project and solution scope read one "
        + "analysis pass over the whole solution, whose first run compiles every project (35 s for 21 projects, 90 s for "
        + "239): a call waits up to 40 s, then says how much it covers while the pass carries on; call again for the rest.")]
    public static async Task<DiagnosticsResult> GetDiagnosticsAsync(
        RoslynToolContext context,
        [Description("How much to look at: " + ParameterDescriptions.Scope)]
        string? scope = null,
        [Description(ParameterDescriptions.ScopedFile)]
        string? path = null,
        [Description(ParameterDescriptions.ScopedProject)]
        string? project = null,
        [Description("The lowest severity to report: error, warning, information or hint. Default warning, or hint when ids is set.")]
        string? minSeverity = null,
        [Description("Include analyzer diagnostics (IDE*, CA*, and any analyzers the project references) alongside compiler ones. Most are information or hint, so add minSeverity: \"hint\" to list them all. Default false, because they are numerous and rarely what you are checking after an edit.")]
        bool includeAnalyzers = false,
        [Description("Only report these diagnostic ids, e.g. [\"CS0029\", \"IDE0005\"], at any severity unless minSeverity is set. Setting this overrides includeAnalyzers.")]
        string[]? ids = null,
        [Description("How many diagnostics to report. Default 100.")]
        int? maxResults = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        return await ToolErrors.ExecuteAsync("getDiagnostics", async () =>
        {
            var requested = DiagnosticQuery.ParseScope(scope);
            var scopeName = requested.ToString().ToLowerInvariant();

            var state = await context.EnsureReadyAsync(cancellationToken).ConfigureAwait(false);

            if (!state.IsReady)
            {
                return NotReadyResults.Diagnostics(state, scopeName);
            }

            IReadOnlyList<(string Path, RawDiagnostic Diagnostic)> pulled;
            string note;
            WorkspacePull? workspace = null;
            WorkspaceProject? scoped = null;

            if (requested == DiagnosticScope.File)
            {
                if (string.IsNullOrWhiteSpace(path))
                {
                    throw new ArgumentException("scope: \"file\" needs a path", nameof(path));
                }

                pulled = await DiagnosticQuery
                    .ForFileAsync(context, context.Guard.FromModelPath(path), cancellationToken)
                    .ConfigureAwait(false);

                note = DiagnosticQuery.DesignTimeNote;
            }
            else
            {
                scoped = requested == DiagnosticScope.Project
                    ? ProjectOf(context, state, project, path)
                    : null;

                // An explicit `ids` list overrides includeAnalyzers (D67), so it also decides whether
                // the analyzer scope has to be raised: `ids: ["IDE0005"]` is a caller asking for an
                // analyzer diagnostic by name, and D82 is what makes a closed file answer for one.
                workspace = await DiagnosticQuery
                    .ForWorkspaceAsync(
                        context,
                        state.Projects ?? [],
                        scoped,
                        includeAnalyzers || ids is { Length: > 0 },
                        cancellationToken)
                    .ConfigureAwait(false);

                pulled = workspace.Diagnostics;
                note = DiagnosticQuery.DesignTimeNote + DiagnosticQuery.OpenDocumentsNote;

                if (scoped is not null && workspace.Coverage.Complete && !workspace.Coverage.ProjectReported)
                {
                    // A pass that covered everything and never mentioned the project has nothing to say
                    // about it, and an empty list would read as "it is clean" (C77).
                    throw new McpException(
                        $"Roslyn's analysis pass finished without reporting {scoped.Name}, so nothing is known about "
                        + "it; it usually failed to load, and getWorkspaceStatus lists the load errors.");
                }
            }

            var (entries, total, counts, belowDefaultFloor) = DiagnosticQuery.Reduce(
                pulled,
                minSeverity,
                includeAnalyzers,
                ids,
                Math.Clamp(maxResults ?? DefaultMaxResults, 1, 1000));

            // D126: a partial answer says what it covers before anything else, and one that has found
            // nothing yet is "loading" rather than an ok with nothing in it.
            var incomplete = workspace is { Complete: false };
            var coverageNote = workspace is null ? null : DiagnosticQuery.CoverageNote(workspace, scoped, total);
            var floorNote = DiagnosticQuery.FloorNote(belowDefaultFloor);

            var result = new DiagnosticsResult(
                incomplete && total == 0 ? ToolStatus.Loading : ToolStatus.Ok,
                scopeName,
                total,
                counts,
                entries,
                total > entries.Count || incomplete,
                string.Join(' ', new[] { coverageNote, floorNote, note }.OfType<string>()))
            {
                Incomplete = incomplete,
            };

            // D116: a diagnostic is about 300 characters and an analyzer message can be several times
            // that, so the cap alone does not bound the result. What was cut goes after the caveat.
            return ResultBudget.Fit(result, result.Diagnostics, DiagnosticMessage, (cut, kept) => cut with
            {
                Diagnostics = kept.Items,
                HasMore = true,
                Note = ResultBudget.Note(
                    cut.Note,
                    string.Create(CultureInfo.InvariantCulture, $"Cut to {kept.Count} of {cut.TotalCount} diagnostics"),
                    "narrow it with ids, minSeverity or a smaller scope",
                    kept.Shortened),
            });
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// Finds the project a query is scoped to: the one named, or the one that owns the file that was
    /// given.
    /// </summary>
    /// <remarks>
    /// Inferring from <c>path</c> is not a convenience feature. The commonest project-scoped question
    /// is "did my change break anything else in this project", which a model asks holding a file
    /// path and not a project name — and requiring it to find the name first is another reason to
    /// reach for a directory listing.
    /// </remarks>
    private static WorkspaceProject ProjectOf(
        RoslynToolContext context,
        WorkspaceState state,
        string? project,
        string? path)
    {
        var projects = state.Projects ?? [];

        if (!string.IsNullOrWhiteSpace(project))
        {
            return ToolLookup.FindProject(context, state, "getDiagnostics", project);
        }

        if (string.IsNullOrWhiteSpace(path))
        {
            throw new ArgumentException(
                "scope: \"project\" needs either a project name or a path inside the project",
                nameof(project));
        }

        var full = context.Guard.FromModelPath(path);

        var owner = projects
            .Where(candidate => full.StartsWith(DiagnosticQuery.DirectoryOf(candidate.Path), StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(candidate => DiagnosticQuery.DirectoryOf(candidate.Path).Length)
            .FirstOrDefault();

        return owner ?? throw ToolErrors.NotFound("getDiagnostics", $"project owning '{path}'");
    }
}