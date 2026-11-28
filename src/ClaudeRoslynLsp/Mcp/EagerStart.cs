using ClaudeRoslynLsp.Mcp.Engine;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace ClaudeRoslynLsp.Mcp;

/// <summary>
/// Starts the backend the moment a client shows up, on either protocol revision, once per process
/// (D76).
/// </summary>
/// <remarks>
/// <para>
/// An incoming message filter, because it is the one place every message passes before its handler:
/// on 2025-06-18 the client shows up with <c>notifications/initialized</c>; on 2026-07-28, which has
/// no handshake and so no such notification, with its first request of any kind — it need not be
/// <c>server/discover</c>. The filter always passes the message on unchanged, so no answer depends on
/// it, and it fires once per process whatever arrives after.
/// </para>
/// <para>
/// Starting from the first tool call instead is what 1.0.0 did on 2026-07-28 by accident, and the
/// first tool call then paid the whole solution load (C31, C53) or answered <c>loading</c>.
/// </para>
/// </remarks>
internal sealed partial class EagerStart
{
    private readonly Action<IRoslynEngine> _start;
    private int _fired;

    /// <param name="start">What to do with the resolved engine, once.</param>
    internal EagerStart(Action<IRoslynEngine> start) => _start = start;

    /// <summary>The filter: start on the first arrival, then pass the message on.</summary>
    /// <param name="next">The rest of the pipeline.</param>
    internal McpMessageHandler Wrap(McpMessageHandler next) => (context, cancellationToken) =>
    {
        if (IsArrival(context.JsonRpcMessage) && Interlocked.Exchange(ref _fired, 1) == 0)
        {
            Fire(context);
        }

        return next(context, cancellationToken);
    };

    /// <summary>Whether <paramref name="message"/> is a client showing up.</summary>
    /// <remarks>
    /// A request's revision is the one the SDK projected from its <c>_meta</c>, which it reads,
    /// validates and stores on <see cref="JsonRpcMessage.Context"/> before any incoming filter of the
    /// application runs (<c>McpServerImpl.PrependMetaReadingFilter</c>, ModelContextProtocol.Core
    /// 2.4.0). A request on an earlier revision carries none — its revision is the session's — so it
    /// never counts, and <c>initialize</c> in particular does not: that revision's client is not there
    /// until it says <c>initialized</c>.
    /// </remarks>
    internal static bool IsArrival(JsonRpcMessage message) => message switch
    {
        JsonRpcNotification { Method: NotificationMethods.InitializedNotification } => true,
        JsonRpcRequest { Context.ProtocolVersion: { } version } => string.CompareOrdinal(version, PerRequestRevision) >= 0,
        _ => false,
    };

    /// <summary>The first revision without a handshake, where every request carries its own <c>_meta</c>.</summary>
    /// <remarks>
    /// The SDK's own test for it, <c>McpProtocolVersions.IsJuly2026OrLaterProtocolVersion</c>, is internal;
    /// it is an ordinal comparison against this string, because revisions are ISO-8601 dates and so
    /// order chronologically as text.
    /// </remarks>
    private const string PerRequestRevision = "2026-07-28";

    private void Fire(MessageContext context)
    {
        var services = context.Services ?? context.Server.Services;

        if (services?.GetService<IRoslynEngine>() is not { } engine)
        {
            return;
        }

        try
        {
            _start(engine);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // The message this rides on is answered either way: a start that failed is reported by the
            // engine's own status on the next tool call, not by an error on an unrelated request.
            var logger = services.GetService<ILoggerFactory>()?.CreateLogger("ClaudeRoslynLsp.Mcp.EagerStart")
                ?? NullLogger.Instance;
            Log.StartFailed(logger, exception);
        }
    }

    /// <summary>Source-generated log methods (CA1873).</summary>
    private static partial class Log
    {
        [LoggerMessage(
            EventId = 5210,
            Level = LogLevel.Error,
            Message = "Starting the backend when the client arrived failed; the first tool call will try again.")]
        internal static partial void StartFailed(ILogger logger, Exception exception);
    }
}
