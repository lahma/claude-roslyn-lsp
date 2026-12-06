using System.Globalization;

using ClaudeRoslynLsp.Edits;
using ClaudeRoslynLsp.Mcp.Engine;
using ClaudeRoslynLsp.Mcp.Models;

using ModelContextProtocol;

namespace ClaudeRoslynLsp.Mcp.Tools;

/// <summary>
/// What <c>runTests</c> makes of a run's stream: the counts, each failed test with its message and its
/// stack, a failed build's errors, and what the outcome means (D132).
/// </summary>
/// <remarks>
/// <para>
/// <b>The stream is read by its shape, not its words.</b> Roslyn names its stages with localized
/// resources and formats each test result with localized labels (C87); what does not move is the order
/// — the build's lines first, then discovery's, then the run's, the only ones that carry counts — the
/// <c>[Outcome] Name</c> header of a result, which is a <c>TestOutcome</c> enum's name, and the
/// indentation under it: labels at four spaces, their text at eight
/// (<c>TestRunner.TestRunHandler.CreateTestCaseReportMessage</c> in dotnet/roslyn). The English labels
/// and messages are matched where they make an answer more precise, and an answer is still right
/// without them.
/// </para>
/// <para>
/// <b>Hand-parsed, not by regular expression.</b> Nothing else in the product uses
/// <c>System.Text.RegularExpressions</c>, and the Native AOT binary would carry the engine for four
/// small patterns.
/// </para>
/// </remarks>
internal static class TestRunReport
{
    /// <summary>
    /// The start of the one error Roslyn's build step throws: a literal in <c>RunTestsHandler.BuildAsync</c>,
    /// not a localized resource (C88).
    /// </summary>
    internal const string BuildFailedMessage = "Failed to run build";

    /// <summary>The most stack frames a failure keeps.</summary>
    private const int MaxFrames = 10;

    /// <summary>The longest failure message kept; a longer one is cut, and says so.</summary>
    private const int MaxMessage = 2000;

    /// <summary>What is cut of a failure that alone is over the result budget: its message (D116).</summary>
    private static readonly ItemText<TestFailure> FailureMessage =
        new("message", failure => failure.Message, (failure, text) => failure with { Message = text });

    /// <summary>What is cut of a build error that alone is over the result budget: its message (D116).</summary>
    private static readonly ItemText<BuildError> BuildErrorMessage =
        new("message", error => error.Message, (error, text) => error with { Message = text });

    /// <summary>Turns what a run streamed into the tool's answer.</summary>
    /// <param name="snapshot">The run, as the engine answered.</param>
    /// <param name="target">What was run, as the answer names it.</param>
    /// <param name="project">The project that was built, when known.</param>
    /// <param name="guard">The workspace root, for the paths in errors and stacks.</param>
    /// <exception cref="McpException">The run stopped, or Roslyn refused it for a reason other than the build.</exception>
    internal static TestRunResult Build(
        TestRunSnapshot snapshot,
        string target,
        string? project,
        WorkspacePathGuard guard)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(guard);

        var stream = RunStream.Split(snapshot.Partials);
        var counts = stream.Counts;
        var seconds = Seconds(snapshot.Elapsed);

        var result = new TestRunResult(
            ToolStatus.Ok,
            Target: target,
            Project: project,
            Passed: (int) (counts?.TestsPassed ?? 0),
            Failed: (int) (counts?.TestsFailed ?? 0),
            Skipped: (int) (counts?.TestsSkipped ?? 0),
            Total: (int) (counts?.TotalTests ?? 0));

        var caveat = Caveat(snapshot);

        switch (snapshot.State)
        {
            case TestRunState.Queued:
                return result with
                {
                    Outcome = "running",
                    Note = caveat + "Waiting for another test run to finish first: runs go one at a time, because two "
                        + "builds of one project collide. Call runTests again with the same arguments to wait for it.",
                };

            case TestRunState.Running:
                return Fit(result with
                {
                    Outcome = "running",
                    Failures = FailuresOf(stream.Run, guard),
                    Note = caveat + RunningNote(stream, counts, seconds),
                });

            case TestRunState.Stopped:
                throw new McpException(
                    $"The test run stopped before it ended: {snapshot.StopReason ?? "this server let it go"}. "
                    + "Call runTests again to start another." + Tail(snapshot.Partials));

            case TestRunState.Failed when IsBuildFailure(snapshot, stream):
                return Fit(result with
                {
                    Outcome = "buildFailed",
                    BuildErrors = BuildErrorsOf(stream.Build, guard),
                    Note = caveat + string.Create(
                        CultureInfo.InvariantCulture,
                        $"The build failed after {seconds} s, so no test ran. Fix these errors and call runTests again."),
                });

            case TestRunState.Failed:
                throw new McpException(
                    $"Roslyn could not run the tests: {snapshot.ErrorMessage}" + Tail(snapshot.Partials));

            default:
                break;
        }

        if (stream.Run.Count == 0)
        {
            return result with { Outcome = "noTests", Note = caveat + NoTestsNote(stream) };
        }

        var failures = FailuresOf(stream.Run, guard);
        var reported = result.Passed + result.Failed + result.Skipped;

        if (result.Failed > 0 || reported < result.Total)
        {
            var unreported = reported < result.Total
                ? string.Create(
                    CultureInfo.InvariantCulture,
                    $" {result.Total - reported} of the {result.Total} tests reported no result, so the run ended early; "
                    + $"its last message: {Last(stream.Run)}")
                : string.Empty;

            return Fit(result with
            {
                Outcome = "failed",
                Failures = failures,
                Note = caveat + string.Create(
                    CultureInfo.InvariantCulture,
                    $"{result.Failed} of {result.Total} tests failed, in {seconds} s with the build.{unreported}"),
            });
        }

        return result with
        {
            Outcome = "passed",
            Note = caveat + string.Create(
                CultureInfo.InvariantCulture,
                $"All {result.Total} tests passed ({result.Skipped} skipped), in {seconds} s with the build."),
        };
    }

    /// <summary>The failed tests in the run's messages, in the order they were reported.</summary>
    /// <param name="run">The run stage's messages.</param>
    /// <param name="guard">The workspace root, for the paths in the stacks.</param>
    internal static IReadOnlyList<TestFailure> FailuresOf(IReadOnlyList<string> run, WorkspacePathGuard guard)
    {
        ArgumentNullException.ThrowIfNull(run);
        ArgumentNullException.ThrowIfNull(guard);

        var failures = new List<TestFailure>();

        foreach (var block in Blocks(run))
        {
            if (!string.Equals(block.Outcome, "Failed", StringComparison.Ordinal))
            {
                continue;
            }

            var (message, stack) = Sections(block.Lines);

            failures.Add(new TestFailure(
                block.Name,
                Bounded(string.Join('\n', message).Trim()),
                TrimStack(stack, guard)));
        }

        return failures;
    }

    /// <summary>The errors in a build's output lines, each once, in the order they were first printed.</summary>
    /// <remarks>
    /// MSBuild's canonical form, <c>origin(line,col): error CODE: text [project]</c>, which is how
    /// <c>dotnet build</c> prints a compiler error and how it repeats every error in its summary (C88). The
    /// category is matched as <c>error</c> because MSBuild only recognises that spelling. A build that
    /// failed without one line of that form answers with its last lines instead, because "the build
    /// failed" with nothing to act on is the answer this tool exists to replace.
    /// </remarks>
    /// <param name="build">The build stage's lines.</param>
    /// <param name="guard">The workspace root, for the paths.</param>
    internal static IReadOnlyList<BuildError> BuildErrorsOf(IReadOnlyList<string> build, WorkspacePathGuard guard)
    {
        ArgumentNullException.ThrowIfNull(build);
        ArgumentNullException.ThrowIfNull(guard);

        var errors = new List<BuildError>();
        var seen = new HashSet<BuildError>();

        foreach (var line in build.SelectMany(Lines))
        {
            if (ParseError(line, guard) is { } error && seen.Add(error))
            {
                errors.Add(error);
            }
        }

        if (errors.Count > 0)
        {
            return errors;
        }

        var tail = build.SelectMany(Lines).Where(static line => line.Trim().Length > 0).TakeLast(10);
        return [.. tail.Select(static line => new BuildError(line.Trim()))];
    }

    /// <summary>Whether a refused run is a build that failed, rather than anything else Roslyn refused.</summary>
    private static bool IsBuildFailure(TestRunSnapshot snapshot, RunStream stream) =>
        (snapshot.ErrorMessage?.StartsWith(BuildFailedMessage, StringComparison.Ordinal) ?? false)
        || (stream.Discovery.Count == 0 && stream.Run.Count == 0 && stream.Build.Count > 0);

    /// <summary>What an answer that is not the whole truth says first.</summary>
    private static string Caveat(TestRunSnapshot snapshot) =>
        snapshot.ChangedSinceStart
            ? "Files changed after this run was asked for, so it may not include the latest edit; once it has ended, "
              + "call runTests again for a run of the current code. "
            : string.Empty;

    /// <summary>The note of a run that has not ended: where it is, and how to wait for it.</summary>
    private static string RunningNote(RunStream stream, TestRunCounts? counts, string seconds)
    {
        var where = counts is not null
            ? string.Create(
                CultureInfo.InvariantCulture,
                $"{counts.TestsPassed + counts.TestsFailed + counts.TestsSkipped} of {counts.TotalTests} tests have run")
            : stream.Discovery.Count > 0
                ? "discovering tests"
                : "building";

        return string.Create(
                CultureInfo.InvariantCulture,
                $"The run continues after {seconds} s, {where}; the counts and failures here are so far, not the result. ")
            + "Call runTests again with the same arguments to wait for the result: that joins this run rather than "
            + "starting another.";
    }

    /// <summary>Why no test ran, as precisely as the discovery stage says.</summary>
    /// <remarks>
    /// C91: at the pin a test method is found by its attribute's name alone
    /// (<c>XUnitTestFrameworkMetadata</c>, <c>NUnitTestFrameworkMetadata</c>, <c>MSTestTestFrameworkMetadata</c>),
    /// and run through VSTest alone; Microsoft.Testing.Platform support (dotnet/roslyn#85271) and
    /// discovery by attribute type (#85255) came after it.
    /// </remarks>
    private static string NoTestsNote(RunStream stream)
    {
        const string NoMethod =
            "Roslyn found no test method in that range. This version recognises a test by its attribute's name — "
            + "[Fact], [Theory], [Test], [TestCase], [TestCaseSource] or [TestMethod] — so a method whose attribute "
            + "derives from one under another name is not found.";

        const string NoneDiscovered =
            "VSTest discovered none of the test methods in that range. This version of Roslyn runs tests through VSTest "
            + "only, so a project on Microsoft.Testing.Platform without its VSTest bridge is not discovered; run it "
            + "with dotnet test instead.";

        var discovery = string.Join('\n', stream.Discovery);

        if (discovery.Contains("No test methods found", StringComparison.Ordinal))
        {
            return NoMethod;
        }

        return discovery.Contains("Found 0 tests", StringComparison.Ordinal)
            ? NoneDiscovered
            : "No test ran. " + NoMethod + " Or: " + NoneDiscovered;
    }

    /// <summary>Cuts a list that is over D116's budget, saying how much and why.</summary>
    private static TestRunResult Fit(TestRunResult result)
    {
        if (result.BuildErrors is { Count: > 0 } errors)
        {
            return ResultBudget.Fit(result, errors, BuildErrorMessage, (cut, kept) => cut with
            {
                BuildErrors = kept.Items,
                HasMore = true,
                Note = ResultBudget.Note(
                    cut.Note,
                    string.Create(CultureInfo.InvariantCulture, $"Cut to {kept.Count} of {errors.Count} build errors"),
                    "fix these and build again for the rest",
                    kept.Shortened),
            });
        }

        if (result.Failures is { Count: > 0 } failures)
        {
            return ResultBudget.Fit(result, failures, FailureMessage, (cut, kept) => cut with
            {
                Failures = kept.Items,
                HasMore = true,
                Note = ResultBudget.Note(
                    cut.Note,
                    string.Create(CultureInfo.InvariantCulture, $"Cut to {kept.Count} of {failures.Count} failures"),
                    "run one test class or method as symbol for the rest",
                    kept.Shortened),
            });
        }

        return result;
    }

    /// <summary>One test result: its header and the lines under it.</summary>
    private sealed record Block(string Outcome, string Name, List<string> Lines);

    /// <summary>Splits the run's messages into one block per <c>[Outcome] Name</c> header.</summary>
    /// <remarks>
    /// A block is its header and the indented lines under it, and nothing else: it ends at the end of its
    /// message, because Roslyn writes whole results into each one, and at the first line that is neither
    /// indented nor a header — the <c>==== Summary ====</c> and its <c>Failed!</c> line that close a run, which
    /// would otherwise be read as the last failure's message or as its stack.
    /// </remarks>
    private static IEnumerable<Block> Blocks(IReadOnlyList<string> run)
    {
        foreach (var message in run)
        {
            Block? current = null;

            foreach (var line in Lines(message))
            {
                if (Header(line) is { } header)
                {
                    if (current is not null)
                    {
                        yield return current;
                    }

                    current = new Block(header.Outcome, header.Name, []);
                }
                else if (line.Length > 0 && !char.IsWhiteSpace(line[0]))
                {
                    if (current is not null)
                    {
                        yield return current;
                    }

                    current = null;
                }
                else
                {
                    current?.Lines.Add(line);
                }
            }

            if (current is not null)
            {
                yield return current;
            }
        }
    }

    /// <summary>Reads <c>[Outcome] Name</c> at the start of a line: the outcome a <c>TestOutcome</c> name, never indented.</summary>
    private static (string Outcome, string Name)? Header(string line)
    {
        if (line.Length < 4 || line[0] != '[')
        {
            return null;
        }

        var close = line.IndexOf(']', StringComparison.Ordinal);

        if (close < 2 || close + 2 > line.Length - 1 || line[close + 1] != ' ')
        {
            return null;
        }

        var outcome = line[1..close];

        return outcome.All(char.IsAsciiLetter) ? (outcome, line[(close + 2)..].Trim()) : null;
    }

    /// <summary>The message and stack sections of a block: labels at four spaces, their text at eight.</summary>
    private static (List<string> Message, List<string> Stack) Sections(List<string> lines)
    {
        var message = new List<string>();
        var stack = new List<string>();
        List<string>? into = null;
        var labels = 0;

        foreach (var line in lines)
        {
            if (IsLabel(line))
            {
                var label = line.Trim();

                // English first, because it says which section this is; position otherwise — a message
                // comes before a stack trace, and the standard output and the rest come after both.
                into = label switch
                {
                    "Message:" => message,
                    "Stack Trace:" => stack,
                    _ when label.EndsWith(" Messages:", StringComparison.Ordinal) => null,
                    _ => labels switch
                    {
                        0 => message,
                        1 => stack,
                        _ => null,
                    },
                };

                labels++;
                continue;
            }

            if (line.Length >= 8 && line.AsSpan(0, 8).IsWhiteSpace())
            {
                into?.Add(line[8..]);
            }
            else if (line.Trim().Length > 0)
            {
                // A line indented less than its section's text still belongs to that section.
                into?.Add(line.Trim());
            }
        }

        return (message, stack);
    }

    /// <summary>A section label: four spaces, text, and a colon.</summary>
    private static bool IsLabel(string line) =>
        line.Length > 5
        && line.AsSpan(0, 4).IsWhiteSpace()
        && line[4] != ' '
        && line.TrimEnd().EndsWith(':');

    /// <summary>
    /// The frames of a stack that are in workspace files, with their paths workspace-relative, or the first
    /// three frames when none of them is.
    /// </summary>
    /// <remarks>
    /// A frame is recognised by the workspace root appearing in it, not by the runtime's <c>at</c>, <c>in</c>
    /// and <c>line</c>, which are localized; the root is the one part of the line this server wrote.
    /// </remarks>
    private static string? TrimStack(List<string> stack, WorkspacePathGuard guard)
    {
        var frames = stack.Select(static line => line.Trim()).Where(static line => line.Length > 0).ToList();

        if (frames.Count == 0)
        {
            return null;
        }

        var root = guard.Root.TrimEnd('/', '\\');
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var kept = new List<string>();

        foreach (var frame in frames)
        {
            var at = frame.IndexOf(root, comparison);

            if (at < 0 || frame.Length <= at + root.Length || frame[at + root.Length] is not ('/' or '\\'))
            {
                continue;
            }

            var tail = frame[(at + root.Length + 1)..].Replace('\\', '/');
            kept.Add(frame[..at] + tail);

            if (kept.Count == MaxFrames)
            {
                break;
            }
        }

        return string.Join('\n', kept.Count > 0 ? kept : frames.Take(3));
    }

    /// <summary>Reads one line of build output as an MSBuild canonical error, or nothing.</summary>
    private static BuildError? ParseError(string line, WorkspacePathGuard guard)
    {
        const string Marker = ": error ";

        var text = line.Trim();
        var at = text.IndexOf(Marker, StringComparison.Ordinal);

        if (at < 0)
        {
            return null;
        }

        var origin = text[..at].Trim();
        var rest = text[(at + Marker.Length)..].TrimStart();

        string? id = null;
        var colon = rest.IndexOf(':', StringComparison.Ordinal);

        if (colon > 0 && rest[..colon].All(char.IsAsciiLetterOrDigit))
        {
            id = rest[..colon];
            rest = rest[(colon + 1)..].Trim();
        }

        // The project MSBuild appends in brackets says nothing the path does not.
        if (rest.EndsWith(']') && rest.LastIndexOf(" [", StringComparison.Ordinal) is var open and > 0)
        {
            rest = rest[..open].TrimEnd();
        }

        int? lineNumber = null;
        int? column = null;

        if (origin.EndsWith(')') && origin.LastIndexOf('(') is var paren and > 0)
        {
            var numbers = origin[(paren + 1)..^1].Split(',');

            if (numbers.Length >= 1 && int.TryParse(numbers[0], NumberStyles.None, CultureInfo.InvariantCulture, out var parsedLine))
            {
                lineNumber = parsedLine;
                column = numbers.Length >= 2
                    && int.TryParse(numbers[1], NumberStyles.None, CultureInfo.InvariantCulture, out var parsedColumn)
                        ? parsedColumn
                        : null;
                origin = origin[..paren];
            }
        }

        string? path = null;

        if (Path.IsPathFullyQualified(origin))
        {
            var full = Path.GetFullPath(origin);
            path = guard.IsInsideRoot(full) ? guard.ToRelative(full) : origin;
        }
        else if (origin.Contains('/', StringComparison.Ordinal) || origin.Contains('\\', StringComparison.Ordinal))
        {
            // A relative origin, which MSBuild prints for a file under the project it is building; a bare
            // tool name — CSC, MSBUILD — is not a place.
            path = origin.Replace('\\', '/');
        }

        return new BuildError(rest.Length > 0 ? rest : text, id, path, lineNumber, column);
    }

    /// <summary>A message's lines, whatever line terminators the server's platform wrote.</summary>
    private static IEnumerable<string> Lines(string message) =>
        message.Split('\n').Select(static line => line.TrimEnd('\r'));

    /// <summary>The last line with text in a stage, for a note.</summary>
    private static string Last(IReadOnlyList<string> messages) =>
        messages.SelectMany(Lines).LastOrDefault(static line => line.Trim().Length > 0)?.Trim() ?? "(none)";

    /// <summary>The last few lines a run streamed, for an error that would otherwise say nothing about why.</summary>
    private static string Tail(IReadOnlyList<TestRunPartial> partials)
    {
        var lines = partials
            .SelectMany(static partial => Lines(partial.Message))
            .Where(static line => line.Trim().Length > 0)
            .TakeLast(5)
            .Select(static line => line.Trim())
            .ToArray();

        return lines.Length == 0 ? string.Empty : " Its last output: " + string.Join(" | ", lines);
    }

    /// <summary>A message no longer than <see cref="MaxMessage"/>.</summary>
    private static string Bounded(string message) =>
        message.Length <= MaxMessage
            ? message
            : string.Concat(
                message.AsSpan(0, char.IsHighSurrogate(message[MaxMessage - 1]) ? MaxMessage - 1 : MaxMessage),
                "…");

    /// <summary>Whole seconds, as a note says them.</summary>
    private static string Seconds(TimeSpan elapsed) =>
        Math.Round(elapsed.TotalSeconds, MidpointRounding.AwayFromZero).ToString(CultureInfo.InvariantCulture);

    /// <summary>A run's messages, by stage.</summary>
    /// <param name="Build">The build's output: the messages of the first stage, which carry no counts.</param>
    /// <param name="Discovery">Discovery's messages: every later message without counts.</param>
    /// <param name="Run">The run's messages: those with counts.</param>
    /// <param name="Counts">The latest counts.</param>
    private sealed record RunStream(
        IReadOnlyList<string> Build,
        IReadOnlyList<string> Discovery,
        IReadOnlyList<string> Run,
        TestRunCounts? Counts)
    {
        /// <summary>Sorts a run's messages by the order their stages appeared in (C87).</summary>
        internal static RunStream Split(IReadOnlyList<TestRunPartial> partials)
        {
            var build = new List<string>();
            var discovery = new List<string>();
            var run = new List<string>();
            string? first = null;
            TestRunCounts? counts = null;

            foreach (var partial in partials)
            {
                first ??= partial.Stage;

                if (partial.Progress is { } progress)
                {
                    counts = progress;
                    run.Add(partial.Message);
                }
                else if (string.Equals(partial.Stage, first, StringComparison.Ordinal) && discovery.Count == 0)
                {
                    build.Add(partial.Message);
                }
                else
                {
                    discovery.Add(partial.Message);
                }
            }

            return new RunStream(build, discovery, run, counts);
        }
    }
}
