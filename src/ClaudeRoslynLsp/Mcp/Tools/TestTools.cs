using System.ComponentModel;
using System.Globalization;

using ClaudeRoslynLsp.Edits;
using ClaudeRoslynLsp.Mcp.Engine;
using ClaudeRoslynLsp.Mcp.Models;

using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace ClaudeRoslynLsp.Mcp.Tools;

/// <summary>
/// The test tool: the tests declared in a method, a class or a file, built and run by Roslyn's own
/// <c>textDocument/runTests</c> (D132).
/// </summary>
/// <remarks>
/// <para>
/// A class of its own rather than a fifth tool in <see cref="DiagnosticTools"/>: that class answers in
/// about a second from Roslyn's analysis, and this one builds the project and runs its code, with a run
/// that outlives the call. Codex, Gemini CLI and Cursor have no other way to run a test through this
/// server (D4), and the skill teaches it as the targeted check after an edit, which
/// <c>getDiagnostics</c>'s design-time pass is not.
/// </para>
/// </remarks>
[McpServerToolType]
internal sealed class TestTools
{
    /// <summary>The tool's name, for its messages.</summary>
    private const string Tool = "runTests";

    /// <summary>How long one call waits for its run before it answers with what has arrived (D132).</summary>
    /// <remarks>
    /// <para>
    /// Forty seconds, D126's figure for the same reason: it is a judgement about the agent, not a client's
    /// limit. Codex's default tool timeout is 60 s and the configuration this repository ships raises it to
    /// 180 s, a window the readiness gate may already have spent up to 120 s of on a cold start; forty
    /// keeps the gate and the run inside it. A run that needs longer — the build of a large project, a slow
    /// suite — goes on, and the next call joins it, so the budget costs a call, never a run.
    /// </para>
    /// </remarks>
    internal static readonly TimeSpan RunBudget = TimeSpan.FromSeconds(40);

    private TestTools()
    {
    }

    /// <summary>Runs the tests declared in a symbol or a file (D132).</summary>
    /// <param name="context">The injected tool context.</param>
    /// <param name="symbol">The test method or test class.</param>
    /// <param name="path">The file, for every test in it.</param>
    /// <param name="progress">The client's progress token, bound by the SDK; reports nothing when the client sent none.</param>
    /// <param name="cancellationToken">The client's cancellation; it ends the wait, never the run.</param>
    [McpServerTool(
        Name = Tool,
        Title = "Run tests",
        ReadOnly = false,
        Destructive = true,
        Idempotent = false,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description(
        "Runs the C# tests in a test method, a test class or a file and reports passed, failed and skipped, with "
        + "each failure's message and stack; it builds the project and runs its tests, and a failed build answers "
        + "with its compiler errors. A run not done in 40 s goes on: call again with the same arguments for its result.")]
    public static async Task<TestRunResult> RunTestsAsync(
        RoslynToolContext context,
        [Description("The test method or class to run. " + ParameterDescriptions.Symbol)]
        string? symbol = null,
        [Description(ParameterDescriptions.File + " Runs every test in it, instead of symbol.")]
        string? path = null,
        IProgress<ProgressNotificationValue>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        return await ToolErrors.ExecuteAsync(Tool, async () =>
        {
            var hasSymbol = !string.IsNullOrWhiteSpace(symbol);
            var hasPath = !string.IsNullOrWhiteSpace(path);

            if (hasSymbol == hasPath)
            {
                throw new ArgumentException(
                    hasSymbol
                        ? "give symbol or path, not both"
                        : "give symbol — a test method or class — or path, a file whose tests all run",
                    hasSymbol ? nameof(path) : nameof(symbol));
            }

            var address = hasSymbol ? SymbolAddress.Parse(symbol) : null;
            var state = await context.EnsureReadyAsync(cancellationToken).ConfigureAwait(false);

            if (!state.IsReady)
            {
                return NotReadyResults.TestRun(state);
            }

            var (uri, range, target) = address is not null
                ? await SymbolTargetAsync(context, address, cancellationToken).ConfigureAwait(false)
                : await FileTargetAsync(context, path!, cancellationToken).ConfigureAwait(false);

            var reporter = new ProgressReporter(progress);

            var snapshot = await context.Engine
                .RunTestsAsync(uri, range, RunBudget, reporter.Report, cancellationToken)
                .ConfigureAwait(false);

            return TestRunReport.Build(snapshot, target, ProjectOf(context, state, uri), context.Guard);
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// A symbol's document, its declaration's outline range, and its name: the range is the one
    /// <c>getSymbolSource</c> reads (D124), so a method runs its own tests and a class every test in it.
    /// </summary>
    /// <remarks>
    /// Roslyn runs the test methods that intersect the range and, when none does, the test methods whose
    /// class does (<c>AbstractTestMethodFinder</c>). So a member that is not a test — a helper, a property —
    /// runs the tests of its class, which is Roslyn's rule and the answer's <c>total</c> shows.
    /// </remarks>
    private static async Task<(string Uri, LspRange Range, string Target)> SymbolTargetAsync(
        RoslynToolContext context,
        SymbolAddress address,
        CancellationToken cancellationToken)
    {
        var resolved = await ToolLookup
            .FindOneAsync(context, Tool, address, kind: null, cancellationToken)
            .ConfigureAwait(false);

        var match = resolved.Match;

        if (resolved.DeclarationUri is not { } uri || resolved.DeclarationPosition is not { } position)
        {
            throw new McpException(
                $"{Tool} has no tests to run in '{match.Name}': it is declared {resolved.Elsewhere ?? "outside the workspace"}.");
        }

        var symbols = await context.Engine.DocumentSymbolAsync(uri, cancellationToken).ConfigureAwait(false);

        var node = ToolLookup.NamedAt(symbols, position)
            ?? throw new McpException(
                $"{Tool} found no declaration of its own for '{match.Name}' at {match.Path}:{match.Line}:{match.Column}: "
                + "a local or a parameter declares no test. Pass the test method or its class.");

        return (uri, node.Range, match.FullName);
    }

    /// <summary>A file's document and a range over the whole of it.</summary>
    private static async Task<(string Uri, LspRange Range, string Target)> FileTargetAsync(
        RoslynToolContext context,
        string path,
        CancellationToken cancellationToken)
    {
        string full;

        try
        {
            full = context.Guard.FromModelPath(path);
        }
        catch (WorkspaceEditRefusedException)
        {
            // The guard's own words are about refusing a write, which this is not: say what is wrong with
            // the path, as a read tool would.
            throw new McpException(
                $"{Tool} runs tests in files inside the workspace, and '{path}' is outside it ('{context.Guard.Root}'). "
                + "Paths are relative to the workspace root and use forward slashes.");
        }

        if (!File.Exists(full))
        {
            throw new FileNotFoundException("No such file.", path);
        }

        var uri = WorkspacePathGuard.ToUri(full);
        var text = await context.Engine.OpenTextAsync(uri, cancellationToken).ConfigureAwait(false)
            ?? TextFileCodec.Read(full).Text;

        var lines = new TextOffsets(text);
        var last = lines.LineCount - 1;

        var range = new LspRange
        {
            Start = new LspPosition(),
            End = new LspPosition { Line = last, Character = lines.LineText(last).Length },
        };

        return (uri, range, context.Guard.ToRelative(full));
    }

    /// <summary>The project whose directory holds the file — the one Roslyn builds — by its name.</summary>
    private static string? ProjectOf(RoslynToolContext context, WorkspaceState state, string uri)
    {
        if (!context.Guard.TryResolve(uri, out var file, out _))
        {
            return null;
        }

        return (state.Projects ?? [])
            .Where(project => file.StartsWith(DiagnosticQuery.DirectoryOf(project.Path), StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(project => DiagnosticQuery.DirectoryOf(project.Path).Length)
            .FirstOrDefault()?.Name;
    }

    /// <summary>
    /// Turns a run's stream into MCP progress notifications, so a client that measures a call by its
    /// silence does not give up on one that is working (D132).
    /// </summary>
    /// <remarks>
    /// One notification per stage, per change in the counts, and per heartbeat — never one per build
    /// line, of which a large project prints hundreds. <c>progress</c> counts the notifications, because
    /// MCP requires it to increase and nothing about a run increases until its tests do; there is no
    /// <c>total</c>, because there is no honest one before discovery.
    /// </remarks>
    private sealed class ProgressReporter(IProgress<ProgressNotificationValue>? progress)
    {
        private readonly Lock _lock = new();
        private string? _stage;
        private TestRunCounts? _counts;
        private int _sent;

        internal void Report(TestRunUpdate update)
        {
            if (progress is null)
            {
                return;
            }

            ProgressNotificationValue value;

            lock (_lock)
            {
                var moved = !string.Equals(update.Stage, _stage, StringComparison.Ordinal) || update.Counts != _counts;

                if (!moved && !update.Heartbeat)
                {
                    return;
                }

                _stage = update.Stage;
                _counts = update.Counts;
                value = new ProgressNotificationValue { Progress = ++_sent, Message = Describe(update) };
            }

            progress.Report(value);
        }

        private static string Describe(TestRunUpdate update)
        {
            var seconds = Math.Round(update.Elapsed.TotalSeconds).ToString(CultureInfo.InvariantCulture);

            if (update.State == TestRunState.Queued)
            {
                return $"Waiting for another test run to finish ({seconds} s)";
            }

            return update.Counts is { } counts
                ? string.Create(
                    CultureInfo.InvariantCulture,
                    $"{update.Stage} {counts.TestsPassed + counts.TestsFailed + counts.TestsSkipped} of {counts.TotalTests} run, {counts.TestsFailed} failed ({seconds} s)")
                : $"{update.Stage ?? "Starting"} ({seconds} s)";
        }
    }
}
