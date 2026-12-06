using ClaudeRoslynLsp.Protocol;
using ClaudeRoslynLsp.Testing;

namespace ClaudeRoslynLsp.Tests.Testing;

/// <summary>
/// A <c>textDocument/runTests</c> responder for the scripted backend that streams a run the way the pinned
/// server does (C87): one <c>$/progress</c> per message, with positional parameters
/// <c>[token, {stage, message, progress?}]</c>, and then an empty answer, the failed build's error (C88),
/// or nothing yet.
/// </summary>
/// <remarks>
/// Each run is decided by <see cref="Plan"/> when it arrives and recorded, so a test can stream more into
/// one it held and end it later with <see cref="Continue"/>.
/// </remarks>
internal sealed class ScriptedTestRun
{
    /// <summary>Roslyn's answer to a build that failed, verbatim (C88).</summary>
    internal const string BuildFailed = "Failed to run build, see test output for details";

    private readonly Lock _lock = new();
    private readonly List<Run> _runs = [];

    /// <summary>How a scripted run ends.</summary>
    internal enum End
    {
        /// <summary>Answered <c>[]</c>, as a run that streamed everything is.</summary>
        Answer,

        /// <summary>Answered -32000, as a failed build is (C88).</summary>
        FailBuild,

        /// <summary>Not answered yet.</summary>
        Hold,
    }

    /// <summary>What each run streams and how it ends, given the run's index from zero.</summary>
    internal Func<int, (IReadOnlyList<string> Partials, End End)> Plan { get; set; } =
        static _ => ([], End.Answer);

    /// <summary>The runs that have arrived, in order.</summary>
    internal IReadOnlyList<Run> Runs
    {
        get
        {
            lock (_lock)
            {
                return [.. _runs];
            }
        }
    }

    /// <summary>The responder to put in a script's <c>Responders</c> under <c>textDocument/runTests</c>.</summary>
    internal ReadOnlyMemory<byte> Respond(FakeRoslynServer server, byte[] body)
    {
        var token = PartialResults.TryReadRequestToken(body, out var read) ? read : string.Empty;
        var id = LspMessageScanner.Scan(body).IdToken(body).ToArray();

        Run run;
        int index;

        lock (_lock)
        {
            index = _runs.Count;
            run = new Run(server, id, token, System.Text.Encoding.UTF8.GetString(body));
            _runs.Add(run);
        }

        var (partials, end) = Plan(index);
        return Finish(run, partials, end);
    }

    /// <summary>Streams more into a run that was held, and ends it as asked.</summary>
    internal void Continue(int index, IReadOnlyList<string> partials, End end)
    {
        var run = Runs[index];
        var answer = Finish(run, partials, end);

        if (!answer.Equals(FakeRoslynScript.Deferred))
        {
            run.Server.Answer(run.Id, answer);
        }
    }

    /// <summary>One stage message, as the pinned server words it.</summary>
    internal static string Partial(string stage, string message) =>
        $$"""{"stage":"{{stage}}","message":"{{message}}"}""";

    private static ReadOnlyMemory<byte> Finish(Run run, IReadOnlyList<string> partials, End end)
    {
        foreach (var partial in partials)
        {
            run.Server.Send(FakeRoslynScript.TestRunProgress(run.Token, partial));
        }

        switch (end)
        {
            case End.Answer:
                return "[]"u8.ToArray();

            case End.FailBuild:
                run.Server.Send(JsonRpcErrors.Error(run.Id, -32000, BuildFailed));
                return FakeRoslynScript.Deferred;

            default:
                return FakeRoslynScript.Deferred;
        }
    }

    /// <summary>One run as it arrived.</summary>
    /// <param name="Server">The backend it arrived at.</param>
    /// <param name="Id">Its id token.</param>
    /// <param name="Token">Its partial result token.</param>
    /// <param name="Request">The whole request, as text.</param>
    internal sealed record Run(FakeRoslynServer Server, byte[] Id, string Token, string Request);
}
