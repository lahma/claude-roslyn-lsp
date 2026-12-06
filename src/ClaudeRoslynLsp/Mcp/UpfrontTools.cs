using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;

using ClaudeRoslynLsp.Mcp.Engine;

using Microsoft.Extensions.DependencyInjection;

using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace ClaudeRoslynLsp.Mcp;

/// <summary>
/// Marks the two entry tools to load upfront in Claude Code, in a session that has C# to open (D131).
/// </summary>
/// <remarks>
/// <para>
/// Claude Code defers every MCP tool behind its tool search by default, so a model sees these tools'
/// names and nothing else until it thinks to look one up — at which point it has usually reached for
/// <c>Grep</c> already. <c>_meta["anthropic/alwaysLoad"]: true</c> on a tool puts its schema in context
/// from the start (code.claude.com/docs/en/mcp, "Mark a tool to load upfront or stay deferred"); other
/// clients ignore the key. Only <c>resolveSymbol</c> and <c>findReferences</c>, the questions a C# task
/// opens with, and only when <see cref="IRoslynEngine.OpensWorkspace"/> says there is a solution or a
/// project, so a session with no C# in it pays nothing.
/// </para>
/// <para>
/// A filter rather than a <c>[McpMeta]</c> attribute, because the answer depends on the workspace, and
/// it never edits a tool in place: the list holds the SDK's own <see cref="Tool"/> instances, or copies
/// that share their <c>_meta</c> object (<c>BuildLegacyWireProtocolTool</c>, ModelContextProtocol.Core
/// 2.4.0). Each marked tool is a copy made by a round trip through the SDK's serializer, so a field the
/// SDK adds later is carried over rather than dropped.
/// </para>
/// </remarks>
internal static class UpfrontTools
{
    /// <summary>The <c>_meta</c> key Claude Code reads.</summary>
    internal const string MetaKey = "anthropic/alwaysLoad";

    /// <summary>The tools marked: the two a C# task starts from.</summary>
    internal static IReadOnlyList<string> Names { get; } = ["resolveSymbol", "findReferences"];

    private static JsonTypeInfo<Tool> ToolInfo =>
        (JsonTypeInfo<Tool>) McpJsonUtilities.DefaultOptions.GetTypeInfo(typeof(Tool));

    /// <summary>The <c>tools/list</c> filter that marks <see cref="Names"/> when the engine opens a workspace.</summary>
    /// <param name="next">The SDK's handler, which lists every registered tool.</param>
    internal static McpRequestHandler<ListToolsRequestParams, ListToolsResult> Filter(
        McpRequestHandler<ListToolsRequestParams, ListToolsResult> next) =>
        async (context, cancellationToken) =>
        {
            var result = await next(context, cancellationToken).ConfigureAwait(false);

            if (context.Services?.GetService<IRoslynEngine>() is not { OpensWorkspace: true })
            {
                return result;
            }

            var tools = result.Tools;

            for (var index = 0; index < tools.Count; index++)
            {
                if (Names.Contains(tools[index].Name, StringComparer.Ordinal))
                {
                    tools[index] = Marked(tools[index]);
                }
            }

            return result;
        };

    /// <summary>A copy of <paramref name="tool"/> whose <c>_meta</c> asks to be loaded upfront.</summary>
    /// <param name="tool">The tool as the SDK listed it, which is not touched.</param>
    internal static Tool Marked(Tool tool)
    {
        var copy = JsonSerializer.SerializeToNode(tool, ToolInfo)!.AsObject();

        if (copy["_meta"] is not JsonObject meta)
        {
            meta = [];
            copy["_meta"] = meta;
        }

        meta[MetaKey] = true;

        return copy.Deserialize(ToolInfo)!;
    }
}
