using System.IO.Pipelines;
using System.Text;
using System.Text.Json;

using ClaudeRoslynLsp.Configuration;
using ClaudeRoslynLsp.Edits;
using ClaudeRoslynLsp.Mcp;
using ClaudeRoslynLsp.Mcp.Engine;
using ClaudeRoslynLsp.Tests.Mcp;

using Microsoft.Extensions.DependencyInjection;

using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace ClaudeRoslynLsp.Tests.Tools;

/// <summary>
/// The production tool registration served over a pair of in-memory pipes, with a real
/// <see cref="McpClient"/> on the other end.
/// </summary>
/// <remarks>
/// <para>
/// This is the host for every assertion about what a client <em>receives</em> rather than what a tool
/// method returns: the call filter (D109), the text block the SDK writes from a structured result
/// (D115), the size of that text (D116), the skill served over the Skills extension (D117) and the
/// backend's start when a client arrives (D76). Each of those happens between the tool method and the
/// wire, where calling the method directly cannot see.
/// </para>
/// <para>
/// The tools are registered by <see cref="McpServerSetup.RegisterTools"/> with the shipped serializer
/// options, the services by <see cref="McpServerSetup.RegisterToolServices"/> and the eager start, when
/// a test asks for it, by <see cref="McpServerSetup.RegisterEagerStart"/>, so the two hosts — this one
/// and the stdio server — cannot differ on any of them. The substitutions are the engine, which is a
/// <see cref="FakeRoslynEngine"/>, the options, and optionally the workspace root: the stdio server
/// bounds paths by its working directory (D68), which for a test process is the build output rather
/// than a workspace a test has written files into.
/// </para>
/// <para>
/// A test that speaks the wire itself starts it without a client and writes and reads JSON-RPC lines
/// (<see cref="SendAsync"/>, <see cref="ReadResponseAsync"/>), because a client library decides for
/// itself what it sends first — and what arrives first is sometimes the thing under test.
/// </para>
/// </remarks>
internal sealed class InMemoryServer : IAsyncDisposable
{
    private readonly Pipe _toServer;
    private readonly Pipe _toClient;
    private readonly ServiceProvider _provider;
    private readonly CancellationTokenSource _stop;
    private readonly Task _running;
    private readonly McpClient? _client;
    private readonly Dictionary<int, JsonElement> _responses = [];
    private StreamReader? _reader;

    private InMemoryServer(
        Pipe toServer,
        Pipe toClient,
        ServiceProvider provider,
        CancellationTokenSource stop,
        Task running,
        McpClient? client,
        FakeRoslynEngine engine)
    {
        _toServer = toServer;
        _toClient = toClient;
        _provider = provider;
        _stop = stop;
        _running = running;
        _client = client;
        Engine = engine;
    }

    /// <summary>The client connected to the server.</summary>
    internal McpClient Client =>
        _client ?? throw new InvalidOperationException("This server was started without a client; speak the wire with SendAsync.");

    /// <summary>The engine every tool runs against, for arranging answers and reading what was asked.</summary>
    internal FakeRoslynEngine Engine { get; }

    /// <summary>Starts a server and, unless told not to, connects a client to it.</summary>
    /// <param name="engine">The engine, or a fresh <see cref="FakeRoslynEngine"/>.</param>
    /// <param name="workspaceRoot">
    /// The directory paths are bounded by, or <see langword="null"/> for the process's working
    /// directory, as the stdio server has it.
    /// </param>
    /// <param name="options">The server's configuration, or the defaults of an empty environment.</param>
    /// <param name="clientOptions">The client's, such as the protocol revision it asks for.</param>
    /// <param name="configure">
    /// Registered on the server before the tools, so a message filter added here is the outermost and
    /// sees every message first.
    /// </param>
    /// <param name="start">
    /// The eager start (D76), registered as the stdio server registers it, or <see langword="null"/> for
    /// none — the stdio server's own start launches a backend, which a test of the tool layer does not want.
    /// </param>
    /// <param name="connectClient">Whether to connect a client, or leave the wire to the test.</param>
    /// <param name="cancellationToken">Bounds the handshake.</param>
    internal static async Task<InMemoryServer> StartAsync(
        FakeRoslynEngine? engine = null,
        string? workspaceRoot = null,
        ClaudeRoslynLspOptions? options = null,
        McpClientOptions? clientOptions = null,
        Action<IMcpServerBuilder>? configure = null,
        Action<IRoslynEngine>? start = null,
        bool connectClient = true,
        CancellationToken cancellationToken = default)
    {
        var toServer = new Pipe();
        var toClient = new Pipe();
        var actual = engine ?? new FakeRoslynEngine();
        options ??= ClaudeRoslynLspOptions.FromEnvironment(static _ => null);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(options);
        McpServerSetup.RegisterToolServices(services, options, _ => actual);

        if (workspaceRoot is not null)
        {
            // The last registration of a service is the one the container resolves, so this replaces
            // the working-directory guard for the applier and the tool context alike.
            services.AddSingleton(_ => new WorkspacePathGuard(workspaceRoot));
        }

        var builder = services
            .AddMcpServer(serverOptions => serverOptions.ServerInfo = new Implementation
            {
                Name = "claude-roslyn-lsp",
                Version = "test",
            })
            .WithStreamServerTransport(toServer.Reader.AsStream(), toClient.Writer.AsStream());

        configure?.Invoke(builder);
        McpServerSetup.RegisterTools(builder, ToolTestHost.SerializerOptions, options);

        if (start is not null)
        {
            McpServerSetup.RegisterEagerStart(builder, start);
        }

        var provider = services.BuildServiceProvider();
        var stop = new CancellationTokenSource();
        var running = provider.GetRequiredService<McpServer>().RunAsync(stop.Token);

        var client = connectClient
            ? await McpClient.CreateAsync(
                new StreamClientTransport(toServer.Writer.AsStream(), toClient.Reader.AsStream()),
                clientOptions,
                cancellationToken: cancellationToken)
            : null;

        return new InMemoryServer(toServer, toClient, provider, stop, running, client, actual);
    }

    /// <summary>The text a client reads from a result: every text block, in order.</summary>
    /// <param name="result">The call's result.</param>
    internal static string Text(CallToolResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        return string.Concat(result.Content.OfType<TextContentBlock>().Select(block => block.Text));
    }

    /// <summary>Writes one JSON-RPC line to the server, for a test started without a client.</summary>
    /// <param name="line">The message, without its newline.</param>
    /// <param name="cancellationToken">Bounds the write.</param>
    internal async Task SendAsync(string line, CancellationToken cancellationToken)
    {
        await _toServer.Writer.WriteAsync(Encoding.UTF8.GetBytes(line + "\n"), cancellationToken);
    }

    /// <summary>Reads until the response to <paramref name="id"/> has arrived, keeping every other one.</summary>
    /// <remarks>Responses come back in completion order, not request order, so none read is thrown away.</remarks>
    /// <param name="id">The request's id.</param>
    /// <param name="cancellationToken">Bounds the wait, together with a ten-second limit of its own.</param>
    internal async Task<JsonElement> ReadResponseAsync(int id, CancellationToken cancellationToken)
    {
        _reader ??= new StreamReader(_toClient.Reader.AsStream(), Encoding.UTF8);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));

        while (!_responses.ContainsKey(id) && await _reader.ReadLineAsync(timeout.Token) is { } line)
        {
            using var document = JsonDocument.Parse(line);

            if (document.RootElement.TryGetProperty("id", out var value) && value.ValueKind == JsonValueKind.Number)
            {
                _responses[value.GetInt32()] = document.RootElement.Clone();
            }
        }

        return _responses.TryGetValue(id, out var response)
            ? response
            : throw new EndOfStreamException($"The server closed its output before answering request {id}.");
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (_client is not null)
        {
            await _client.DisposeAsync();
        }

        await _stop.CancelAsync();

        try
        {
            await _running;
        }
        catch (OperationCanceledException)
        {
            // The cancellation above is how the server is stopped.
        }

        await _toServer.Writer.CompleteAsync();
        await _toClient.Writer.CompleteAsync();
        _reader?.Dispose();
        await _provider.DisposeAsync();
        _stop.Dispose();
    }
}
