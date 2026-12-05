using System.Text.Json;

namespace ClaudeRoslynLsp.Protocol;

/// <summary>
/// Reading LSP partial results: the <c>partialResultToken</c> a request carries, and the
/// <c>$/progress</c> notifications that stream a result under it.
/// </summary>
/// <remarks>
/// <para>
/// LSP 3.17 (<em>Partial Result Progress</em>) sends a partial result as <c>$/progress</c> with named
/// parameters, <c>{ "token": …, "value": … }</c>. The pinned Roslyn sends it <b>positionally</b>,
/// <c>[token, value]</c> — StreamJsonRpc's array form — for its workspace diagnostic stream (C76), while
/// its work-done progress arrives named. Both shapes are read here, so neither the engine that consumes
/// its own stream nor the shared host that routes another process's has to know which one a build
/// happens to send.
/// </para>
/// <para>
/// A token is an <c>integer | string</c> (<c>ProgressToken</c>); a number is keyed by its JSON text after
/// a <c>#</c>, so <c>7</c> and <c>"7"</c> stay the distinct tokens the specification has them as.
/// </para>
/// </remarks>
internal static class PartialResults
{
    /// <summary>Reads the <c>partialResultToken</c> out of a request's <c>params</c>.</summary>
    /// <param name="body">The whole JSON-RPC request.</param>
    /// <param name="token">The token, keyed as described on the class.</param>
    /// <returns>True when the request asked for partial results.</returns>
    internal static bool TryReadRequestToken(ReadOnlyMemory<byte> body, out string token)
    {
        token = string.Empty;

        try
        {
            using var document = JsonDocument.Parse(body);

            return document.RootElement.ValueKind == JsonValueKind.Object
                   && document.RootElement.TryGetProperty("params", out var parameters)
                   && parameters.ValueKind == JsonValueKind.Object
                   && parameters.TryGetProperty("partialResultToken", out var value)
                   && TryKey(value, out token);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>Reads a <c>$/progress</c> notification's token and value, in either parameter shape.</summary>
    /// <param name="body">The whole notification.</param>
    /// <param name="token">The token.</param>
    /// <param name="value">The value, cloned so it outlives the parse.</param>
    /// <returns>True when the message was a <c>$/progress</c> with a readable token.</returns>
    internal static bool TryReadProgress(ReadOnlyMemory<byte> body, out string token, out JsonElement value)
    {
        token = string.Empty;
        value = default;

        try
        {
            using var document = JsonDocument.Parse(body);

            if (!TryProgressParameters(document.RootElement, out var tokenElement, out var valueElement)
                || !TryKey(tokenElement, out token))
            {
                return false;
            }

            value = valueElement.Clone();
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>Reads only a <c>$/progress</c> notification's token: what the shared host routes on.</summary>
    /// <param name="body">The whole notification.</param>
    /// <param name="token">The token.</param>
    internal static bool TryReadProgressToken(ReadOnlyMemory<byte> body, out string token)
    {
        token = string.Empty;

        try
        {
            using var document = JsonDocument.Parse(body);

            return TryProgressParameters(document.RootElement, out var tokenElement, out _)
                   && TryKey(tokenElement, out token);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool TryProgressParameters(JsonElement root, out JsonElement token, out JsonElement value)
    {
        token = default;
        value = default;

        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("method", out var method)
            || method.ValueKind != JsonValueKind.String
            || !method.ValueEquals("$/progress"u8)
            || !root.TryGetProperty("params", out var parameters))
        {
            return false;
        }

        switch (parameters.ValueKind)
        {
            case JsonValueKind.Object:
                if (!parameters.TryGetProperty("token", out token))
                {
                    return false;
                }

                parameters.TryGetProperty("value", out value);
                return true;

            // C76: the positional form, [token, value].
            case JsonValueKind.Array when parameters.GetArrayLength() >= 1:
                token = parameters[0];
                value = parameters.GetArrayLength() >= 2 ? parameters[1] : default;
                return true;

            default:
                return false;
        }
    }

    private static bool TryKey(JsonElement value, out string key)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.String:
                key = value.GetString() ?? string.Empty;
                return key.Length > 0;

            case JsonValueKind.Number:
                key = "#" + value.GetRawText();
                return true;

            default:
                key = string.Empty;
                return false;
        }
    }
}
