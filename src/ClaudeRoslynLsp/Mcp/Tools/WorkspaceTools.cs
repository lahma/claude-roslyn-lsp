using System.ComponentModel;
using System.Globalization;

using ClaudeRoslynLsp.Mcp.Models;

using ModelContextProtocol.Server;

namespace ClaudeRoslynLsp.Mcp.Tools;

/// <summary>
/// The tool that answers "is this thing working, and what is it looking at".
/// </summary>
/// <remarks>
/// Its own class because it is the one tool that is <em>useful</em> when the workspace is not ready:
/// every other tool answers a not-ready call with a status object and a note, and this is the tool
/// that note tells the caller to call.
/// </remarks>
[McpServerToolType]
internal sealed class WorkspaceTools
{
    /// <summary>What is cut of a load error that alone is over its share of the budget: its text (D116).</summary>
    private static readonly ItemText<string> LoadErrorText = new("text", error => error, (_, text) => text);

    /// <summary>What is cut of a project that alone is over the result budget: its path.</summary>
    private static readonly ItemText<ProjectSummary> ProjectPath =
        new("path", project => project.Path, (project, text) => project with { Path = text });

    private WorkspaceTools()
    {
    }

    /// <summary>Reports what solution is open, how far it has loaded, and what it cost.</summary>
    /// <param name="context">The injected tool context.</param>
    /// <param name="cancellationToken">The client's cancellation.</param>
    [McpServerTool(
        Name = "getWorkspaceStatus",
        Title = "Get workspace status",
        ReadOnly = true,
        Idempotent = true,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description(
        "Reports which solution this server has open, how many of its projects have loaded, any load errors, "
        + "the Roslyn build in use, and the language server's process id and memory. Call this first when another "
        + "tool answers with status 'loading' or 'failed', and when a repository has more than one solution and you "
        + "need to know which one the answers are about. A large solution takes a few seconds to load and can take "
        + "up to two minutes; until it has, every other tool reports 'loading' rather than answering emptily. "
        + "A language server left idle long enough is stopped to give its memory back ('recycles' counts how often) "
        + "and the next call reloads the solution, which takes as long as the first load did.")]
    public static async Task<WorkspaceStatusResult> GetWorkspaceStatusAsync(
        RoslynToolContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        return await ToolErrors.ExecuteAsync("getWorkspaceStatus", async () =>
        {
            var state = await context.EnsureReadyAsync(cancellationToken).ConfigureAwait(false);

            var solution = state.SolutionPath is { } path ? context.RelativeFromPath(path) : null;

            var projects = state.Projects?
                .Select(project => new ProjectSummary(
                    project.Name,
                    context.RelativeFromPath(project.Path),
                    project.TargetFrameworks))
                .ToArray();

            if (!state.IsReady)
            {
                return Bound(NotReadyResults.Workspace(state, solution, projects));
            }

            return Bound(new WorkspaceStatusResult(
                ToolStatus.Ok,
                solution,
                state.ProjectsLoaded,
                state.ProjectsTotal,
                projects,
                state.LoadErrors is { Count: > 0 } errors ? errors : null,
                state.RoslynVersion,
                state.ProcessId,
                state.WorkingSetBytes is { } bytes ? (int) (bytes / 1024 / 1024) : null,
                state.LoadErrors is { Count: > 0 }
                    ? "Some projects did not load. Symbols in them will be missing from every answer; "
                        + "a `dotnet restore` or a build often fixes it."
                    : null,
                state.Engine,
                state.HostProcessId,
                state.PrivateBytes is { } privateBytes ? (int) (privateBytes / 1024 / 1024) : null,
                state.Recycles,
                state.BaselineBytes is { } baseline ? (int) (baseline / 1024 / 1024) : null,
                NotReadyResults.Iso8601(state.LastRecycleAt)));
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// Keeps the status inside the result budget (D116): a project is about 110 characters and a
    /// solution may list 500, and a failed restore can produce hundreds of load errors.
    /// </summary>
    /// <remarks>
    /// Load errors are kept ahead of projects, and to half the budget, because they are why the other
    /// tools' answers are missing things — the one part of this result a caller cannot learn anywhere
    /// else. <c>projectsTotal</c> already counts every project, so a cut list only has to say it was cut.
    /// </remarks>
    /// <param name="result">The status, with both lists in full.</param>
    private static WorkspaceStatusResult Bound(WorkspaceStatusResult result)
    {
        if (result.LoadErrors is { Count: > 0 } errors && ResultBudget.Measure(result) > ResultBudget.MaxCharacters)
        {
            var kept = ResultBudget.Take(errors, ResultBudget.MaxCharacters / 2, LoadErrorText);

            if (kept.Count < errors.Count || kept.Shortened is not null)
            {
                result = result with
                {
                    LoadErrors = kept.Items,
                    Note = ResultBudget.Note(
                        result.Note,
                        string.Create(CultureInfo.InvariantCulture, $"Cut to {kept.Count} of {errors.Count} load errors"),
                        shortened: kept.Shortened),
                };
            }
        }

        var projects = result.Projects?.Count ?? 0;

        return ResultBudget.Fit(result, result.Projects, ProjectPath, (cut, kept) => cut with
        {
            Projects = kept.Items,
            Note = ResultBudget.Note(
                cut.Note,
                string.Create(CultureInfo.InvariantCulture, $"Cut to {kept.Count} of {projects} projects"),
                "projectsTotal counts them all",
                kept.Shortened),
        });
    }
}
