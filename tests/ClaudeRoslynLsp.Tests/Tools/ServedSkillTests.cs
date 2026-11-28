using System.Text;
using System.Text.Json.Nodes;

using ClaudeRoslynLsp.Configuration;
using ClaudeRoslynLsp.Mcp;

using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Extensions.Skills;
using ModelContextProtocol.Protocol;

using NUnit.Framework;

namespace ClaudeRoslynLsp.Tests.Tools;

// The Skills extension is experimental in the SDK (MCPEXP005, D117); this file is its client.
#pragma warning disable MCPEXP005

/// <summary>
/// D117: the shipped skill, served over MCP through the Skills extension — read the way a host reads
/// it, by a real <see cref="McpClient"/> on the revision Claude Code loads MCP skills over, against
/// the production registration (<see cref="McpServerSetup.RegisterTools"/>) in the shared
/// <see cref="InMemoryServer"/>.
/// </summary>
/// <remarks>
/// The repository file stays the reference: <see cref="AgentSkillTests"/> holds it to the tool
/// inventory, and these hold what the binary serves to that file, byte for byte. The served copy is
/// embedded at build time, so a skill edited without a rebuild is the one thing that could tell the
/// two apart — and a test run always rebuilds.
/// </remarks>
public class ServedSkillTests
{
    /// <summary>The revision Claude Code loads MCP skills over, and only over.</summary>
    private const string SkillsProtocolVersion = "2026-07-28";

    private static CancellationToken CancellationToken => TestContext.CurrentContext.CancellationToken;

    [Test]
    public async Task TheServerDeclaresTheSkillsExtensionAndResources()
    {
        await using var server = await StartAsync(serveSkills: true);

        Assert.That(server.Client.NegotiatedProtocolVersion, Is.EqualTo(SkillsProtocolVersion));
        Assert.That(server.Client.ServerCapabilities.SupportsSkills(), Is.True);
        Assert.That(server.Client.ServerCapabilities.Resources, Is.Not.Null, "The extension requires the resources capability.");
    }

    [Test]
    public async Task SkillsListReturnsExactlyTheShippedSkill()
    {
        await using var server = await StartAsync(serveSkills: true);

        var skills = await server.Client.ListSkillsAsync(cancellationToken: CancellationToken);

        Assert.That(skills, Has.Count.EqualTo(1));
        var skill = skills[0];

        Assert.That(skill.Uri, Is.EqualTo("skill://claude-roslyn-lsp/SKILL.md"));
        Assert.That(skill.Uri, Is.EqualTo(ServedSkill.Uri));
        Assert.That(skill.Name, Is.EqualTo("claude-roslyn-lsp"));
        Assert.That(skill.Name, Is.EqualTo(AgentSkillTests.FrontmatterValue("name")));
        Assert.That(skill.Description, Is.EqualTo(AgentSkillTests.FrontmatterValue("description")));
        Assert.That(skill.License, Is.EqualTo(AgentSkillTests.FrontmatterValue("license")));
        Assert.That(skill.Compatibility, Is.EqualTo(AgentSkillTests.FrontmatterValue("compatibility")));
    }

    /// <summary>
    /// The binary serves the repository's one copy (D72), not a re-encoding of it: the manifest's
    /// digest and size are computed from these bytes, so a host's check is a check against the file.
    /// </summary>
    [Test]
    public async Task ResourcesReadServesTheRepositoryFileByteForByte()
    {
        await using var server = await StartAsync(serveSkills: true);

        var result = await server.Client.ReadResourceAsync(ServedSkill.Uri, cancellationToken: CancellationToken);

        Assert.That(result.Contents, Has.Count.EqualTo(1));
        var contents = result.Contents[0];

        Assert.That(contents, Is.InstanceOf<TextResourceContents>());
        Assert.That(contents.MimeType, Is.EqualTo("text/markdown"));
        Assert.That(
            Encoding.UTF8.GetBytes(((TextResourceContents)contents).Text),
            Is.EqualTo(File.ReadAllBytes(AgentSkillTests.SkillFile())));
    }

    /// <summary>
    /// What a host checks before the skill reaches a model: the manifest's digest and size against the
    /// bytes read, by the listed entry and by the one <c>skills/get</c> answers for a host that has
    /// only the URI — and the SDK's own verifying read, which throws on any mismatch.
    /// </summary>
    [Test]
    public async Task TheServedSkillPassesTheHostsVerification()
    {
        await using var server = await StartAsync(serveSkills: true);

        var listed = (await server.Client.ListSkillsAsync(cancellationToken: CancellationToken))[0];
        var fetched = await server.Client.GetSkillAsync(ServedSkill.Uri, cancellationToken: CancellationToken);
        var read = await server.Client.ReadResourceAsync(ServedSkill.Uri, cancellationToken: CancellationToken);

        Assert.DoesNotThrow(() => SkillVerifier.Verify(listed, ServedSkill.Uri, read));
        Assert.DoesNotThrow(() => SkillVerifier.Verify(fetched, ServedSkill.Uri, read));

        var verified = await server.Client.ReadSkillResourceAsync(listed, ServedSkill.Uri, cancellationToken: CancellationToken);
        Assert.That(verified, Is.Not.Null);
    }

    /// <summary>
    /// <c>CLAUDE_ROSLYN_LSP_SKILLS=off</c>, which the Claude Code plugin sets: the server then serves its
    /// tools and nothing else — no extension, no resources capability, and a <c>skills/list</c> that
    /// finds no method — so a client that has the plugin skill does not list it twice.
    /// </summary>
    [Test]
    public async Task WithServingOffNoSkillIsListedAndNeitherTheExtensionNorResourcesIsDeclared()
    {
        await using var server = await StartAsync(serveSkills: false);

        var capabilities = server.Client.ServerCapabilities;

        Assert.That(capabilities.SupportsSkills(), Is.False);
        Assert.That(capabilities.Extensions?.ContainsKey(SkillsProtocol.ExtensionId) ?? false, Is.False);
        Assert.That(capabilities.Resources, Is.Null);
        Assert.That(capabilities.Tools, Is.Not.Null);
        Assert.That(await server.Client.ListToolsAsync(cancellationToken: CancellationToken), Has.Count.EqualTo(ToolTestHost.Tools.Count));

        var refusal = await Assert.ThrowsAsync<McpProtocolException>(async () =>
            await server.Client.SendRequestAsync(new JsonRpcRequest { Method = SkillsProtocol.MethodSkillsList }, CancellationToken));

        Assert.That(refusal!.ErrorCode, Is.EqualTo(McpErrorCode.MethodNotFound));
    }

    /// <summary>
    /// A host re-parses SKILL.md and compares its frontmatter with the entry's, field for field. The
    /// server's reader handles only what the file uses, so it is held to the Skills package's own.
    /// </summary>
    [Test]
    public void TheServedFrontmatterIsTheOneTheSkillsPackageReads()
    {
        var bytes = File.ReadAllBytes(AgentSkillTests.SkillFile());
        var package = McpServerSkillPackage.Create([new McpServerSkillFile { Path = "SKILL.md", Content = bytes }]);
        var expected = package.Skill.ProtocolSkill?.Frontmatter;

        Assert.That(expected, Is.Not.Null);
        Assert.That(JsonNode.DeepEquals(ServedSkill.ReadFrontmatter(Encoding.UTF8.GetString(bytes)), expected), Is.True);
    }

    /// <summary>The extension's answer to a skill or a file the server does not serve: -32602.</summary>
    [Test]
    public async Task AnUnknownSkillOrFileIsInvalidParams()
    {
        await using var server = await StartAsync(serveSkills: true);

        var read = await Assert.ThrowsAsync<McpProtocolException>(async () =>
            await server.Client.ReadResourceAsync("skill://other/SKILL.md", cancellationToken: CancellationToken));
        var get = await Assert.ThrowsAsync<McpProtocolException>(async () =>
            await server.Client.GetSkillAsync("skill://other/SKILL.md", cancellationToken: CancellationToken));

        Assert.That(read!.ErrorCode, Is.EqualTo(McpErrorCode.InvalidParams));
        Assert.That(get!.ErrorCode, Is.EqualTo(McpErrorCode.InvalidParams));
    }

    /// <summary>
    /// The shared in-memory host (<see cref="InMemoryServer"/>), with the switch as the test sets it and
    /// a real client that asks for the 2026-07-28 revision.
    /// </summary>
    private static Task<InMemoryServer> StartAsync(bool serveSkills) =>
        InMemoryServer.StartAsync(
            options: ClaudeRoslynLspOptions.FromEnvironment(static _ => null) with { ServeSkills = serveSkills },
            clientOptions: new McpClientOptions { ProtocolVersion = SkillsProtocolVersion },
            cancellationToken: CancellationToken);
}
