using System.Text;

using ClaudeRoslynLsp.Protocol;
using ClaudeRoslynLsp.Testing;

namespace ClaudeRoslynLsp.Tests.Testing;

/// <summary>
/// A <c>workspace/diagnostic</c> responder for the scripted backend that streams its reports the way
/// the pinned Roslyn does (C76): one <c>$/progress</c> per report, with <em>positional</em> parameters
/// <c>[token, { items: [report] }]</c>, and then either an empty answer or none at all — the hold a
/// warm pull gets (C58, C77).
/// </summary>
/// <remarks>
/// Each pull is decided by <see cref="Plan"/> when it arrives and recorded, so a test can stream more
/// into a held pull later with <see cref="Continue"/> and see what was cancelled.
/// </remarks>
internal sealed class ScriptedWorkspacePass
{
    private readonly Lock _lock = new();
    private readonly List<Pull> _pulls = [];

    /// <summary>What each pull streams, and whether it is answered: given the pull's index from zero.</summary>
    internal Func<int, (IReadOnlyList<string> Reports, bool Answer)> Plan { get; set; } =
        static _ => ([], true);

    /// <summary>The pulls that have arrived, in order.</summary>
    internal IReadOnlyList<Pull> Pulls
    {
        get
        {
            lock (_lock)
            {
                return [.. _pulls];
            }
        }
    }

    /// <summary>The responder to put in a script's <c>Responders</c> under <c>workspace/diagnostic</c>.</summary>
    internal ReadOnlyMemory<byte> Respond(FakeRoslynServer server, byte[] body)
    {
        var token = PartialResults.TryReadRequestToken(body, out var read) ? read : string.Empty;
        var id = LspMessageScanner.Scan(body).IdToken(body).ToArray();

        Pull pull;
        int index;

        lock (_lock)
        {
            index = _pulls.Count;
            pull = new Pull(server, id, token);
            _pulls.Add(pull);
        }

        var (reports, answer) = Plan(index);

        foreach (var report in reports)
        {
            server.Send(Progress(token, report));
        }

        return answer ? """{"items":[]}"""u8.ToArray() : FakeRoslynScript.Deferred;
    }

    /// <summary>Streams more into a pull that was not answered, and answers it if asked to.</summary>
    /// <param name="index">Which pull.</param>
    /// <param name="reports">The reports to stream.</param>
    /// <param name="answer">Whether to answer it afterwards.</param>
    internal void Continue(int index, IReadOnlyList<string> reports, bool answer)
    {
        var pull = Pulls[index];

        foreach (var report in reports)
        {
            pull.Server.Send(Progress(pull.Token, report));
        }

        if (answer)
        {
            pull.Server.Answer(pull.Id, """{"items":[]}"""u8.ToArray());
        }
    }

    /// <summary>A streamed report in the form the pinned server sends it (C76).</summary>
    internal static byte[] Progress(string token, string report) =>
        Encoding.UTF8.GetBytes(
            $$"""{"jsonrpc":"2.0","method":"$/progress","params":["{{token}}",{"items":[{{report}}]}]}""");

    /// <summary>One document's report.</summary>
    /// <param name="path">The file it is about.</param>
    /// <param name="diagnostics">Its diagnostics, from <see cref="Diagnostic"/>.</param>
    internal static string Report(string path, params string[] diagnostics) =>
        $$"""{"uri":"{{new Uri(path).AbsoluteUri}}","version":null,"kind":"full","resultId":"r","items":[{{string.Join(",", diagnostics)}}]}""";

    /// <summary>One error diagnostic on a zero-based line.</summary>
    internal static string Diagnostic(string code, int line, string message) =>
        $$$"""{"range":{"start":{"line":{{{line}}},"character":4},"end":{"line":{{{line}}},"character":9}},"severity":1,"code":"{{{code}}}","message":"{{{message}}}"}""";

    /// <summary>One pull as it arrived.</summary>
    /// <param name="Server">The backend it arrived at.</param>
    /// <param name="Id">Its id token.</param>
    /// <param name="Token">Its partial result token.</param>
    internal sealed record Pull(FakeRoslynServer Server, byte[] Id, string Token);
}
