using System.Text.Json;
using System.Text.Json.Nodes;

using ClaudeRoslynLsp.Adapter;
using ClaudeRoslynLsp.Configuration;
using ClaudeRoslynLsp.Mcp;
using ClaudeRoslynLsp.Mcp.Engine;
using ClaudeRoslynLsp.Tests.Mcp;
using ClaudeRoslynLsp.Testing;

using Microsoft.Extensions.Logging.Abstractions;

using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

using NUnit.Framework;

namespace ClaudeRoslynLsp.Tests.Tools;

/// <summary>
/// The two entry tools ask Claude Code to load them upfront exactly when the session has C# to open,
/// and the mark changes nothing else about them (D131).
/// </summary>
/// <remarks>
/// Through a real client, on both protocol revisions, because the SDK lists its own tool instances on
/// 2026-07-28 and builds copies sharing their <c>_meta</c> on 2025-06-18: the filter runs after either.
/// </remarks>
public class UpfrontToolsTests
{
    private static readonly string[] Revisions = ["2025-06-18", "2026-07-28"];

    private readonly TextWriter _output = TestContext.Out;

    private static CancellationToken Cancellation => TestContext.CurrentContext.CancellationToken;

    /// <summary>With a solution or a project to open, <c>resolveSymbol</c> and <c>findReferences</c> are marked, and only they.</summary>
    /// <param name="revision">The protocol revision the client asks for.</param>
    [TestCaseSource(nameof(Revisions))]
    public async Task InASessionWithCSharpTheEntryToolsAskToBeLoadedUpfront(string revision)
    {
        var tools = await ListAsync(opensWorkspace: true, revision);

        Assert.That(tools.Where(IsMarked).Select(static tool => tool.Name), Is.EquivalentTo(UpfrontTools.Names));

        foreach (var tool in tools.Where(IsMarked))
        {
            var characters = JsonSerializer.Serialize(tool, McpJsonUtilities.DefaultOptions.GetTypeInfo(typeof(Tool))).Length;
            _output.WriteLine($"{revision} {tool.Name}: {characters} characters in tools/list");
        }
    }

    /// <summary>Without one, no tool is marked: a session with no C# in it keeps every tool deferred.</summary>
    /// <param name="revision">The protocol revision the client asks for.</param>
    [TestCaseSource(nameof(Revisions))]
    public async Task InASessionWithNoCSharpNothingIsMarked(string revision)
    {
        var tools = await ListAsync(opensWorkspace: false, revision);

        Assert.That(tools.Where(IsMarked).Select(static tool => tool.Name), Is.Empty);
    }

    /// <summary>A marked tool is the tool it was, with one key more in its <c>_meta</c>, every time it is listed.</summary>
    /// <param name="revision">The protocol revision the client asks for.</param>
    [TestCaseSource(nameof(Revisions))]
    public async Task TheMarkIsTheOnlyDifference(string revision)
    {
        var plain = await ListAsync(opensWorkspace: false, revision);
        var marked = await ListAsync(opensWorkspace: true, revision, times: 2);

        Assert.That(marked.Select(static tool => tool.Name), Is.EqualTo(plain.Select(static tool => tool.Name)));

        for (var index = 0; index < plain.Count; index++)
        {
            Assert.That(
                JsonNode.DeepEquals(WithoutMark(marked[index]), WithoutMark(plain[index])),
                Is.True,
                $"{plain[index].Name} differs in more than its mark");
        }
    }

    /// <summary>The copy carries the tool's own <c>_meta</c> as well, and the tool it was made from is not touched.</summary>
    [Test]
    public void MarkingCopiesAndKeepsWhatTheToolAlreadyCarried()
    {
        var tool = new Tool
        {
            Name = "resolveSymbol",
            Description = "d",
            Meta = new JsonObject { ["other"] = 1 },
        };

        var copy = UpfrontTools.Marked(tool);

        Assert.That(copy, Is.Not.SameAs(tool));
        Assert.That(copy.Meta!["other"]!.GetValue<int>(), Is.EqualTo(1));
        Assert.That(copy.Meta![UpfrontTools.MetaKey]!.GetValue<bool>(), Is.True);
        Assert.That(tool.Meta!.ContainsKey(UpfrontTools.MetaKey), Is.False);
    }

    /// <summary>The real engine says it opens a workspace exactly when discovery chose something that is there.</summary>
    /// <param name="file">The configured file, or empty for none.</param>
    /// <param name="exists">Whether the file is written before the engine asks.</param>
    /// <param name="expected">What <see cref="IRoslynEngine.OpensWorkspace"/> answers.</param>
    [TestCase("Fixture.slnx", true, true)]
    [TestCase("App/App.csproj", true, true)]
    [TestCase("", false, false)]
    public async Task TheOwnedEngineOpensAWorkspaceWhenDiscoveryChoseOne(string file, bool exists, bool expected)
    {
        using var workspace = TempWorkspace.Create("upfront-tools");
        var path = file.Length == 0 ? null : Path.Combine(workspace.Root, file);

        if (exists && path is not null)
        {
            workspace.File_(file, "<Project />");
        }

        await using var engine = new OwnedRoslynEngine(
            new InProcessFakeRoslynFactory(NullLogger.Instance),
            ClaudeRoslynLspOptions.FromEnvironment(static _ => null),
            () => WorkspaceSelection.FromPath(path),
            workspace.Root,
            TimeProvider.System,
            NullLogger.Instance);

        Assert.That(engine.OpensWorkspace, Is.EqualTo(expected));
    }

    /// <summary>A setting that names a file which is not there opens nothing (D39), so nothing is marked.</summary>
    [Test]
    public async Task AFailedSelectionOpensNothing()
    {
        using var workspace = TempWorkspace.Create("upfront-tools-failed");

        await using var engine = new OwnedRoslynEngine(
            new InProcessFakeRoslynFactory(NullLogger.Instance),
            ClaudeRoslynLspOptions.FromEnvironment(static _ => null),
            () => new WorkspaceSelection(Path.Combine(workspace.Root, "Missing.slnx"), [], "not there", Failed: true),
            workspace.Root,
            TimeProvider.System,
            NullLogger.Instance);

        Assert.That(engine.OpensWorkspace, Is.False);
    }

    private static async Task<IList<Tool>> ListAsync(bool opensWorkspace, string revision, int times = 1)
    {
        await using var server = await InMemoryServer.StartAsync(
            new FakeRoslynEngine { OpensWorkspace = opensWorkspace },
            clientOptions: new McpClientOptions { ProtocolVersion = revision },
            cancellationToken: Cancellation);

        Assert.That(server.Client.NegotiatedProtocolVersion, Is.EqualTo(revision));

        IList<McpClientTool> listed = [];

        for (var round = 0; round < times; round++)
        {
            listed = await server.Client.ListToolsAsync(cancellationToken: Cancellation);
        }

        return [.. listed.Select(static tool => tool.ProtocolTool)];
    }

    private static bool IsMarked(Tool tool) =>
        tool.Meta?[UpfrontTools.MetaKey] is JsonValue value && value.GetValue<bool>();

    private static JsonObject WithoutMark(Tool tool)
    {
        var node = JsonSerializer.SerializeToNode(tool, McpJsonUtilities.DefaultOptions.GetTypeInfo(typeof(Tool)))!.AsObject();

        if (node["_meta"] is JsonObject meta)
        {
            meta.Remove(UpfrontTools.MetaKey);

            if (meta.Count == 0)
            {
                node.Remove("_meta");
            }
        }

        return node;
    }
}
