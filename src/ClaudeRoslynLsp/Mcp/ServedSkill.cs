using Microsoft.Extensions.DependencyInjection;

using ModelContextProtocol.Extensions.Skills;

namespace ClaudeRoslynLsp.Mcp;

/// <summary>
/// The shipped Agent Skill, served over MCP through the Skills extension (D117): <c>skills/list</c>
/// and <c>skills/get</c> describe it, and <c>resources/read</c> serves it.
/// </summary>
/// <remarks>
/// <para>
/// The file is <c>.claude/skills/claude-roslyn-lsp/SKILL.md</c>, embedded from where it lives — the
/// project file links it rather than copying it — so the repository still holds exactly one copy
/// (D72). The binary serves the bytes it was built with, which makes the served playbook always the
/// one for this binary's tools: the pairing the plugin otherwise gets only by pinning its <c>dnx</c>
/// version.
/// </para>
/// <para>
/// The file goes to the SDK as raw bytes rather than through <c>McpServerSkillFile.FromText</c>: the
/// manifest's digest and size are computed from exactly what is served, and with bytes that is the
/// repository file itself rather than a decoding and re-encoding of it. The SDK reads the frontmatter
/// out of those bytes and derives <see cref="Uri"/> from its <c>name</c>; the URI is stated anyway, so
/// that a renamed skill fails at startup instead of moving the address a host's approval binds to.
/// </para>
/// </remarks>
internal static class ServedSkill
{
    /// <summary>The skill's frontmatter <c>name</c>, which is also its directory's name.</summary>
    internal const string Name = "claude-roslyn-lsp";

    /// <summary>Where a host reads <c>SKILL.md</c>, and what its approval of the skill binds to.</summary>
    internal const string Uri = "skill://" + Name + "/SKILL.md";

    /// <summary>The manifest resource name the project file gives the embedded file.</summary>
    private const string ResourceName = Name + "/SKILL.md";

    // MCPEXP005: the SDK marks the Skills extension experimental, an error under this repository's
    // warnings-as-errors. Opting in is the API's designed acknowledgement, made here at its one call
    // site rather than for the project, so that any other experimental API still fails the build.
#pragma warning disable MCPEXP005

    /// <summary>
    /// Declares the Skills extension and the resources capability, and serves the skill.
    /// </summary>
    /// <param name="builder">The MCP server builder.</param>
    internal static IMcpServerBuilder WithServedSkill(this IMcpServerBuilder builder) =>
        builder.WithSkillPackages(
        [
            McpServerSkillPackage.Create(
                [new McpServerSkillFile { Path = "SKILL.md", Content = ReadEmbeddedFile(), MimeType = "text/markdown" }],
                new McpServerSkillPackageCreateOptions { Uri = Uri }),
        ]);

#pragma warning restore MCPEXP005

    /// <summary>The embedded <c>SKILL.md</c>, byte for byte.</summary>
    internal static byte[] ReadEmbeddedFile()
    {
        using var stream = typeof(ServedSkill).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException(
                $"The embedded resource '{ResourceName}' is missing; the project file embeds it from .claude/skills/.");
        using var buffer = new MemoryStream();

        stream.CopyTo(buffer);
        return buffer.ToArray();
    }
}
