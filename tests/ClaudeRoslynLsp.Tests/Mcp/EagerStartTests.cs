using System.IO.Pipelines;
using System.Text;
using System.Text.Json;

using ClaudeRoslynLsp.Configuration;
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
        await using var server = await RawServer.StartAsync();

        await server.SendAsync($$$"""{"jsonrpc":"2.0","id":1,"method":"{{{method}}}","params":{{{{Meta}}}{{{arguments}}}}}""");
        var response = await server.ReadResponseAsync(1);

        Assert.That(response.TryGetProperty("result", out _), Is.True, $"{method} failed: {response.GetRawText()}");

        // The start had happened by the time the answer was written, and at that request.
        Assert.That(server.Starts, Has.Count.EqualTo(1));
        Assert.That(server.Starts[0].Engine, Is.SameAs(server.Engine));
        Assert.That(server.Starts[0].SeenBefore, Is.EqualTo(new[] { method }));
        Assert.That(server.Seen, Has.No.Member("initialize"));
    }

    [Test]
    public async Task OnJuly2026TheBackendStartsOnceWhateverArrivesAfterwards()
    {
        await using var server = await RawServer.StartAsync();

        // Sent together, so they are in flight at the same time.
        var methods = new[] { "tools/list", "server/discover", "tools/list", "server/discover", "tools/list" };
        for (var id = 1; id <= methods.Length; id++)
        {
            await server.SendAsync($$$"""{"jsonrpc":"2.0","id":{{{id}}},"method":"{{{methods[id - 1]}}}","params":{{{{Meta}}}}}""");
        }

        for (var id = 1; id <= methods.Length; id++)
        {
            await server.ReadResponseAsync(id);
        }

        Assert.That(server.Starts, Has.Count.EqualTo(1));
    }

    /// <summary>
    /// The same through a real client on 2026-07-28: it never sends <c>initialize</c>, and the start is
    /// at its first request and only there.
    /// </summary>
    [Test]
    public async Task ThroughARealClientOnJuly2026TheStartIsAtTheFirstRequestAndOnce()
    {
        await using var server = await RawServer.StartAsync();
        await using var client = await McpClient.CreateAsync(
            new StreamClientTransport(server.ClientInput, server.ClientOutput),
            new McpClientOptions { ProtocolVersion = July2026 },
            cancellationToken: CancellationToken);

        await client.ListToolsAsync(cancellationToken: CancellationToken);
        await client.ListToolsAsync(cancellationToken: CancellationToken);

        Assert.That(client.NegotiatedProtocolVersion, Is.EqualTo(July2026));
        Assert.That(server.Seen, Has.No.Member("initialize"));
        Assert.That(server.Starts, Has.Count.EqualTo(1));
        Assert.That(server.Starts[0].SeenBefore, Has.Length.EqualTo(1), "The start belongs to the client's first request.");
    }

    /// <summary>
    /// 2025-06-18 is what D76 always did: <c>initialize</c> is answered without a start, and
    /// <c>notifications/initialized</c> starts it — once, however many requests follow.
    /// </summary>
    [Test]
    public async Task OnJune2025TheBackendStartsAtInitializedNotAtInitialize()
    {
        await using var server = await RawServer.StartAsync();

        await server.SendAsync(
            """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"test","version":"1"}}}""");
        await server.ReadResponseAsync(1);

        Assert.That(server.Starts, Is.Empty, "initialize is not yet a client: D76 waits for initialized on this revision.");

        await server.SendAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");
        await server.SendAsync("""{"jsonrpc":"2.0","id":2,"method":"tools/list","params":{}}""");
        await server.SendAsync("""{"jsonrpc":"2.0","id":3,"method":"tools/list","params":{}}""");
        await server.ReadResponseAsync(2);
        await server.ReadResponseAsync(3);

        // A notification is not answered, so there is no response to wait for; the start is bounded.
        await server.WaitForStartAsync();

        Assert.That(server.Starts, Has.Count.EqualTo(1));
        Assert.That(server.Starts[0].SeenBefore[^1], Is.EqualTo("notifications/initialized"));
    }

    /// <summary>
    /// The production tool registration and the eager start, served over two in-memory pipes, with an
    /// outer filter that records each message before anything else sees it.
    /// </summary>
    private sealed class RawServer : IAsyncDisposable
    {
        private readonly Pipe _toServer = new();
        private readonly Pipe _toClient = new();
        private readonly List<string> _seen = [];
        private readonly List<(IRoslynEngine Engine, string[] SeenBefore)> _starts = [];
        private readonly Dictionary<int, JsonElement> _responses = [];
        private readonly Lock _gate = new();
        private ServiceProvider? _provider;
        private CancellationTokenSource? _stop;
        private Task? _server;
        private StreamReader? _reader;

        internal FakeRoslynEngine Engine { get; } = new();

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

        /// <summary>The client's ends of the pipes, for a test that connects a real client instead.</summary>
        internal Stream ClientInput => _toServer.Writer.AsStream();

        /// <inheritdoc cref="ClientInput"/>
        internal Stream ClientOutput => _toClient.Reader.AsStream();

        internal static Task<RawServer> StartAsync()
        {
            var server = new RawServer();
            server.Run();
            return Task.FromResult(server);
        }

        internal async Task SendAsync(string line)
        {
            await _toServer.Writer.WriteAsync(Encoding.UTF8.GetBytes(line + "\n"), CancellationToken);
        }

        internal async Task<JsonElement> ReadResponseAsync(int id)
        {
            _reader ??= new StreamReader(_toClient.Reader.AsStream(), Encoding.UTF8);

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));

            // Responses come back in completion order, not request order, so every one read is kept.
            while (!_responses.ContainsKey(id) && await _reader.ReadLineAsync(timeout.Token) is { } line)
            {
                using var document = JsonDocument.Parse(line);

                if (document.RootElement.TryGetProperty("id", out var value) && value.ValueKind == JsonValueKind.Number)
                {
                    _responses[value.GetInt32()] = document.RootElement.Clone();
                }
            }

            if (_responses.TryGetValue(id, out var response))
            {
                return response;
            }

            throw new EndOfStreamException($"The server closed its output before answering request {id}.");
        }

        internal async Task WaitForStartAsync()
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));

            while (Starts.Count == 0)
            {
                await Task.Delay(10, timeout.Token);
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _stop!.CancelAsync();

            try
            {
                await _server!;
            }
            catch (OperationCanceledException)
            {
                // The cancellation above is how the server is stopped.
            }

            await _toServer.Writer.CompleteAsync();
            await _toClient.Writer.CompleteAsync();
            _reader?.Dispose();
            await _provider!.DisposeAsync();
            _stop.Dispose();
        }

        private void Run()
        {
            var options = ClaudeRoslynLspOptions.FromEnvironment(static _ => null);

            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton(options);
            McpServerSetup.RegisterToolServices(services, options, _ => Engine);

            var builder = services
                .AddMcpServer(serverOptions => serverOptions.ServerInfo = new Implementation
                {
                    Name = "claude-roslyn-lsp",
                    Version = "test",
                })
                .WithStreamServerTransport(_toServer.Reader.AsStream(), _toClient.Writer.AsStream())

                // Registered first, so it is the outermost filter and sees each message first.
                .WithMessageFilters(filters => filters.AddIncomingFilter(next => (context, cancellationToken) =>
                {
                    if (context.JsonRpcMessage is JsonRpcRequest { Method: var request })
                    {
                        Record(request);
                    }
                    else if (context.JsonRpcMessage is JsonRpcNotification { Method: var notification })
                    {
                        Record(notification);
                    }

                    return next(context, cancellationToken);
                }));

            McpServerSetup.RegisterTools(builder, ToolTestHost.SerializerOptions, options);
            McpServerSetup.RegisterEagerStart(builder, engine =>
            {
                lock (_gate)
                {
                    _starts.Add((engine, [.. _seen]));
                }
            });

            _provider = services.BuildServiceProvider();
            _stop = new CancellationTokenSource();
            _server = _provider.GetRequiredService<McpServer>().RunAsync(_stop.Token);
        }

        private void Record(string method)
        {
            lock (_gate)
            {
                _seen.Add(method);
            }
        }
    }
}
