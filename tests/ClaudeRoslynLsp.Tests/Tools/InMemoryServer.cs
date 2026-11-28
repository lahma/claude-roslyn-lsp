using System.IO.Pipelines;

using ClaudeRoslynLsp.Configuration;
using ClaudeRoslynLsp.Edits;
using ClaudeRoslynLsp.Mcp;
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
/// (D115), and the size of that text (D116). Each of those happens between the tool method and the
/// wire, where calling the method directly cannot see.
/// </para>
/// <para>
/// The tools are registered by <see cref="McpServerSetup.RegisterTools"/> with the shipped serializer
/// options, and the services by <see cref="McpServerSetup.RegisterToolServices"/>, so the two hosts —
/// this one and the stdio server — cannot differ on either. The one substitution is the engine, which
/// is a <see cref="FakeRoslynEngine"/>, and optionally the workspace root: the stdio server bounds paths
/// by its working directory (D68), which for a test process is the build output rather than a
/// workspace a test has written files into.
/// </para>
/// </remarks>
internal sealed class InMemoryServer : IAsyncDisposable
{
    private readonly Pipe _toServer;
    private readonly Pipe _toClient;
    private readonly ServiceProvider _provider;
    private readonly CancellationTokenSource _stop;
    private readonly Task _running;

    private InMemoryServer(
        Pipe toServer,
        Pipe toClient,
        ServiceProvider provider,
        CancellationTokenSource stop,
        Task running,
        McpClient client,
        FakeRoslynEngine engine)
    {
        _toServer = toServer;
        _toClient = toClient;
        _provider = provider;
        _stop = stop;
        _running = running;
        Client = client;
        Engine = engine;
    }

    /// <summary>The client connected to the server.</summary>
    internal McpClient Client { get; }

    /// <summary>The engine every tool runs against, for arranging answers and reading what was asked.</summary>
    internal FakeRoslynEngine Engine { get; }

    /// <summary>Starts a server and connects a client to it.</summary>
    /// <param name="engine">The engine, or a fresh <see cref="FakeRoslynEngine"/>.</param>
    /// <param name="workspaceRoot">
    /// The directory paths are bounded by, or <see langword="null"/> for the process's working
    /// directory, as the stdio server has it.
    /// </param>
    /// <param name="cancellationToken">Bounds the handshake.</param>
    internal static async Task<InMemoryServer> StartAsync(
        FakeRoslynEngine? engine = null,
        string? workspaceRoot = null,
        CancellationToken cancellationToken = default)
    {
        var toServer = new Pipe();
        var toClient = new Pipe();
        var actual = engine ?? new FakeRoslynEngine();
        var options = ClaudeRoslynLspOptions.FromEnvironment(static _ => null);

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

        McpServerSetup.RegisterTools(builder, ToolTestHost.SerializerOptions);

        var provider = services.BuildServiceProvider();
        var stop = new CancellationTokenSource();
        var running = provider.GetRequiredService<McpServer>().RunAsync(stop.Token);

        var client = await McpClient.CreateAsync(
            new StreamClientTransport(toServer.Writer.AsStream(), toClient.Reader.AsStream()),
            cancellationToken: cancellationToken);

        return new InMemoryServer(toServer, toClient, provider, stop, running, client, actual);
    }

    /// <summary>The text a client reads from a result: every text block, in order.</summary>
    /// <param name="result">The call's result.</param>
    internal static string Text(CallToolResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        return string.Concat(result.Content.OfType<TextContentBlock>().Select(block => block.Text));
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await Client.DisposeAsync();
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
        await _provider.DisposeAsync();
        _stop.Dispose();
    }
}
