using ClaudeRoslynLsp.Mcp;
using ClaudeRoslynLsp.Mcp.Engine;
using ClaudeRoslynLsp.Tests.Tools;

using Microsoft.Extensions.DependencyInjection;

using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

using NUnit.Framework;

namespace ClaudeRoslynLsp.Tests.Mcp;

/// <summary>
/// D76: the <c>mcp</c> verb starts its backend as soon as a client shows up, on either protocol
/// revision, and only once — through the production registration,
/// <see cref="McpServerSetup.RegisterEagerStart"/>.
/// </summary>
/// <remarks>
/// <para>
/// On 2025-06-18 the client shows up with <c>notifications/initialized</c>. On 2026-07-28 there is no
/// handshake and no such notification, so it shows up with its first request, whatever that request
/// is; 1.0.0 waited for a notification that never came, and the first tool call paid the whole
/// load.
/// </para>
/// <para>
/// An outer filter records every message before the one under test sees it, so a test can say
/// <em>which</em> message the start happened at. Most of these drive the server over raw in-memory
/// pipes rather than through <see cref="McpClient"/>, because a client library decides for itself
/// what it sends first, and the point is that the start does not depend on <c>server/discover</c> or
/// on anything else in particular arriving.
/// </para>
/// </remarks>
public class EagerStartTests
{
    private const string July2026 = "2026-07-28";

    private static CancellationToken CancellationToken => TestContext.CurrentContext.CancellationToken;

    /// <summary>The <c>params</c> a 2026-07-28 request carries in place of a handshake.</summary>
    private const string Meta =
        """
        "_meta":{"io.modelcontextprotocol/protocolVersion":"2026-07-28","io.modelcontextprotocol/clientCapabilities":{},"io.modelcontextprotocol/clientInfo":{"name":"test","version":"1"}}
        """;

    /// <summary>
    /// Whatever the first request is. (`ping` is not on the list because 2026-07-28 no longer has it:
    /// the SDK answers it -32601.)
    /// </summary>
    [TestCase("tools/list", "")]
    [TestCase("server/discover", "")]
    [TestCase("tools/call", ""","name":"getWorkspaceStatus","arguments":{}""")]
    public async Task OnJuly2026TheFirstRequestOfAnyKindStartsTheBackendBeforeItIsAnswered(string method, string arguments)
    {
        var recorder = new Recorder();
        await using var server = await recorder.StartAsync(connectClient: false);

        await server.SendAsync($$$"""{"jsonrpc":"2.0","id":1,"method":"{{{method}}}","params":{{{{Meta}}}{{{arguments}}}}}""", CancellationToken);
        var response = await server.ReadResponseAsync(1, CancellationToken);

        Assert.That(response.TryGetProperty("result", out _), Is.True, $"{method} failed: {response.GetRawText()}");

        // The start had happened by the time the answer was written, and at that request.
        Assert.That(recorder.Starts, Has.Count.EqualTo(1));
        Assert.That(recorder.Starts[0].Engine, Is.SameAs(server.Engine));
        Assert.That(recorder.Starts[0].SeenBefore, Is.EqualTo(new[] { method }));
        Assert.That(recorder.Seen, Has.No.Member("initialize"));
    }

    [Test]
    public async Task OnJuly2026TheBackendStartsOnceWhateverArrivesAfterwards()
    {
        var recorder = new Recorder();
        await using var server = await recorder.StartAsync(connectClient: false);

        // Sent together, so they are in flight at the same time.
        var methods = new[] { "tools/list", "server/discover", "tools/list", "server/discover", "tools/list" };
        for (var id = 1; id <= methods.Length; id++)
        {
            await server.SendAsync($$$"""{"jsonrpc":"2.0","id":{{{id}}},"method":"{{{methods[id - 1]}}}","params":{{{{Meta}}}}}""", CancellationToken);
        }

        for (var id = 1; id <= methods.Length; id++)
        {
            await server.ReadResponseAsync(id, CancellationToken);
        }

        Assert.That(recorder.Starts, Has.Count.EqualTo(1));
    }

    /// <summary>
    /// The same through a real client on 2026-07-28: it never sends <c>initialize</c>, and the start is
    /// at its first request and only there.
    /// </summary>
    [Test]
    public async Task ThroughARealClientOnJuly2026TheStartIsAtTheFirstRequestAndOnce()
    {
        var recorder = new Recorder();
        await using var server = await recorder.StartAsync(connectClient: true, new McpClientOptions { ProtocolVersion = July2026 });

        await server.Client.ListToolsAsync(cancellationToken: CancellationToken);
        await server.Client.ListToolsAsync(cancellationToken: CancellationToken);

        Assert.That(server.Client.NegotiatedProtocolVersion, Is.EqualTo(July2026));
        Assert.That(recorder.Seen, Has.No.Member("initialize"));
        Assert.That(recorder.Starts, Has.Count.EqualTo(1));
        Assert.That(recorder.Starts[0].SeenBefore, Has.Length.EqualTo(1), "The start belongs to the client's first request.");
    }

    /// <summary>
    /// 2025-06-18 is what D76 always did: <c>initialize</c> is answered without a start, and
    /// <c>notifications/initialized</c> starts it — once, however many requests follow.
    /// </summary>
    [Test]
    public async Task OnJune2025TheBackendStartsAtInitializedNotAtInitialize()
    {
        var recorder = new Recorder();
        await using var server = await recorder.StartAsync(connectClient: false);

        await server.SendAsync(
            """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"test","version":"1"}}}""",
            CancellationToken);
        await server.ReadResponseAsync(1, CancellationToken);

        Assert.That(recorder.Starts, Is.Empty, "initialize is not yet a client: D76 waits for initialized on this revision.");

        await server.SendAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""", CancellationToken);
        await server.SendAsync("""{"jsonrpc":"2.0","id":2,"method":"tools/list","params":{}}""", CancellationToken);
        await server.SendAsync("""{"jsonrpc":"2.0","id":3,"method":"tools/list","params":{}}""", CancellationToken);
        await server.ReadResponseAsync(2, CancellationToken);
        await server.ReadResponseAsync(3, CancellationToken);

        // A notification is not answered, so there is no response to wait for; the start is bounded.
        await recorder.WaitForStartAsync();

        Assert.That(recorder.Starts, Has.Count.EqualTo(1));
        Assert.That(recorder.Starts[0].SeenBefore[^1], Is.EqualTo("notifications/initialized"));
    }

    /// <summary>
    /// What one server under test received and started: an outer filter that records each message
    /// before anything else sees it, and the eager start's callback, registered the way the stdio
    /// server registers it.
    /// </summary>
    private sealed class Recorder
    {
        private readonly List<string> _seen = [];
        private readonly List<(IRoslynEngine Engine, string[] SeenBefore)> _starts = [];
        private readonly Lock _gate = new();

        /// <summary>The method of every message received, in arrival order.</summary>
        internal IReadOnlyList<string> Seen
        {
            get
            {
                lock (_gate)
                {
                    return [.. _seen];
                }
            }
        }

        /// <summary>Every start, with the engine it was given and the messages seen up to that moment.</summary>
        internal IReadOnlyList<(IRoslynEngine Engine, string[] SeenBefore)> Starts
        {
            get
            {
                lock (_gate)
                {
                    return [.. _starts];
                }
            }
        }

        /// <summary>Starts the shared in-memory host with this recorder's filter and start.</summary>
        /// <param name="connectClient">Whether to connect a client, or leave the wire to the test.</param>
        /// <param name="clientOptions">The client's options, when one is connected.</param>
        internal Task<InMemoryServer> StartAsync(bool connectClient, McpClientOptions? clientOptions = null) =>
            InMemoryServer.StartAsync(
                clientOptions: clientOptions,
                configure: builder => builder.WithMessageFilters(filters => filters.AddIncomingFilter(Record)),
                start: OnStart,
                connectClient: connectClient,
                cancellationToken: CancellationToken);

        internal async Task WaitForStartAsync()
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));

            while (Starts.Count == 0)
            {
                await Task.Delay(10, timeout.Token);
            }
        }

        private McpMessageHandler Record(McpMessageHandler next) => (context, cancellationToken) =>
        {
            var method = context.JsonRpcMessage switch
            {
                JsonRpcRequest request => request.Method,
                JsonRpcNotification notification => notification.Method,
                _ => null,
            };

            if (method is not null)
            {
                lock (_gate)
                {
                    _seen.Add(method);
                }
            }

            return next(context, cancellationToken);
        };

        private void OnStart(IRoslynEngine engine)
        {
            lock (_gate)
            {
                _starts.Add((engine, [.. _seen]));
            }
        }
    }
}
