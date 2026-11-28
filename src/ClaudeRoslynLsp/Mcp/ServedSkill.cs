using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

using Microsoft.Extensions.DependencyInjection;

using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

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
/// Written against the core SDK's raw handlers rather than the SDK's Skills package: one fixed file
/// needs two JSON answers and one read, while the package serves its files through the SDK's
/// function-based resource path (<c>AIFunctionMcpServerResource</c>), which grew the Native AOT
/// binary by 2.2 MB against tens of kilobytes for these handlers. The manifest's digest and size are
/// computed from exactly the bytes served. The package stays as the tests' client and verifier.
/// </para>
/// </remarks>
internal static class ServedSkill
{
    /// <summary>The skill's frontmatter <c>name</c>, which is also its directory's name.</summary>
    internal const string Name = "claude-roslyn-lsp";

    /// <summary>Where a host reads <c>SKILL.md</c>, and what its approval of the skill binds to.</summary>
    internal const string Uri = "skill://" + Name + "/SKILL.md";

    /// <summary>The extension's identifier in the server's capabilities.</summary>
    internal const string ExtensionId = "io.modelcontextprotocol/skills";

    private const string MimeType = "text/markdown";

    /// <summary>The manifest resource name the project file gives the embedded file.</summary>
    private const string ResourceName = Name + "/SKILL.md";

    /// <summary>
    /// Declares the Skills extension and the resources capability, and serves the skill.
    /// </summary>
    /// <param name="builder">The MCP server builder.</param>
    internal static IMcpServerBuilder WithServedSkill(this IMcpServerBuilder builder)
    {
        var bytes = ReadEmbeddedFile();
        var text = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetString(bytes);

        // What skills/list and skills/get both answer with: the frontmatter as JSON, and a manifest of
        // the one file with the digest and size a host checks the bytes it reads against.
        var frontmatter = ReadFrontmatter(text);
        var entry = new JsonObject
        {
            ["uri"] = Uri,
            ["frontmatter"] = frontmatter,
            ["resources"] = new JsonArray(new JsonObject
            {
                ["uri"] = Uri,
                ["digest"] = "sha256:" + Convert.ToHexStringLower(SHA256.HashData(bytes)),
                ["size"] = bytes.Length,
            }),
        };

        builder.Services.Configure<McpServerOptions>(options =>
        {
            options.Capabilities ??= new ServerCapabilities();
            options.Capabilities.Resources ??= new ResourcesCapability();
            (options.Capabilities.Extensions ??= new Dictionary<string, object>())[ExtensionId] = new JsonObject();

            // MCPEXP002: the SDK marks handlers for methods it does not know experimental, an error
            // under this repository's warnings-as-errors. Opted into here, at its one use, rather than
            // for the project, so that any other experimental API still fails the build.
#pragma warning disable MCPEXP002
            options.RequestHandlers ??= [];
            options.RequestHandlers.Add(new McpServerRequestHandler
            {
                Method = "skills/list",
                Handler = (_, _) => Complete(new JsonObject { ["skills"] = new JsonArray(entry.DeepClone()) }),
            });
            options.RequestHandlers.Add(new McpServerRequestHandler
            {
                Method = "skills/get",
                Handler = (request, _) => request.Params?["uri"]?.GetValue<string>() is var uri && uri == Uri
                    ? Complete(new JsonObject { ["skill"] = entry.DeepClone() })
                    : throw Unknown("skill", uri),
            });
#pragma warning restore MCPEXP002
        });

        return builder
            .WithListResourcesHandler((_, _) => ValueTask.FromResult(new ListResourcesResult
            {
                Resources = [new Resource { Uri = Uri, Name = Name, Description = (string?)frontmatter["description"], MimeType = MimeType }],
            }))
            .WithReadResourceHandler((request, _) => request.Params?.Uri == Uri
                ? ValueTask.FromResult(new ReadResourceResult { Contents = [new TextResourceContents { Uri = Uri, MimeType = MimeType, Text = text }] })
                : throw Unknown("resource", request.Params?.Uri));
    }

    /// <summary>
    /// Reads the frontmatter into the JSON object an entry carries, field for field as a host parses it.
    /// </summary>
    /// <remarks>
    /// Only what this one file uses: <c>key: value</c> lines with plain scalars, and <c>key: &gt;-</c>
    /// followed by indented lines, folded with single spaces. Anything else is refused rather than
    /// guessed at, so an edit to the file that needs a real YAML reader fails every test that starts
    /// the server; <c>ServedSkillTests</c> also holds the result to the Skills package's own reader.
    /// </remarks>
    /// <param name="text">The whole of <c>SKILL.md</c>.</param>
    internal static JsonObject ReadFrontmatter(string text)
    {
        var lines = text.Split('\n');
        var end = Array.IndexOf(lines, "---", 1);

        if (lines[0] != "---" || end < 0)
        {
            throw new InvalidOperationException("SKILL.md does not start with a '---' frontmatter block.");
        }

        var frontmatter = new JsonObject();

        for (var index = 1; index < end; index++)
        {
            var line = lines[index];
            var colon = line.IndexOf(": ", StringComparison.Ordinal);
            var value = colon > 0 ? line[(colon + 2)..] : "";

            if (colon <= 0 || line[0] == ' ' || value.Length == 0 || value.Contains(" #", StringComparison.Ordinal)
                || ("\"'[{&*!|>%@`".Contains(value[0], StringComparison.Ordinal) && value != ">-"))
            {
                throw new InvalidOperationException($"SKILL.md frontmatter line {index + 1} is outside the YAML ServedSkill reads: '{line}'.");
            }

            if (value == ">-")
            {
                var folded = new List<string>();

                for (; index + 1 < end && lines[index + 1].StartsWith("  ", StringComparison.Ordinal); index++)
                {
                    folded.Add(lines[index + 1].Trim());
                }

                value = string.Join(' ', folded);
            }

            frontmatter[line[..colon]] = value;
        }

        return frontmatter;
    }

    /// <summary>List and get results say they are complete, and how long they may be cached.</summary>
    private static ValueTask<JsonNode?> Complete(JsonObject result)
    {
        result["resultType"] = "complete";
        result["ttlMs"] = 0;
        result["cacheScope"] = "private";

        return ValueTask.FromResult<JsonNode?>(result);
    }

    /// <summary>The extension's answer to a URI the server does not serve: -32602, invalid params.</summary>
    private static McpProtocolException Unknown(string what, string? uri) =>
        new($"Unknown {what} '{uri}'; this server serves {Uri}.", McpErrorCode.InvalidParams);

    /// <summary>The embedded <c>SKILL.md</c>, byte for byte.</summary>
    private static byte[] ReadEmbeddedFile()
    {
        using var stream = typeof(ServedSkill).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException(
                $"The embedded resource '{ResourceName}' is missing; the project file embeds it from .claude/skills/.");
        using var buffer = new MemoryStream();

        stream.CopyTo(buffer);
        return buffer.ToArray();
    }
}
