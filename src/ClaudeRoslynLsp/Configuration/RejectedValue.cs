using Microsoft.Extensions.Logging;

namespace ClaudeRoslynLsp.Configuration;

/// <summary>
/// A variable whose value this adapter could not use: what it was set to, what it takes, and what is
/// used instead (D10).
/// </summary>
/// <remarks>
/// <para>
/// <see cref="ClaudeRoslynLspOptions.FromEnvironment()"/> records these rather than logging them,
/// because the options exist before any logger does: each verb reports them through
/// <see cref="Report"/> as soon as its logger exists, and <c>doctor</c> lists them. A fallback that
/// leaves no trace is the report "my setting does nothing" with nothing to look up.
/// </para>
/// <para>
/// Only the numbers, the flags and the log levels are rejected here. The free strings - the solution,
/// the paths, the JSON options - are checked where they are used, and so are the words
/// <c>CLAUDE_ROSLYN_LSP_TRANSPORT</c>, <c>CLAUDE_ROSLYN_LSP_GC</c> and
/// <c>CLAUDE_ROSLYN_LSP_DIAGNOSTIC_MIN_SEVERITY</c>, which warn where they are parsed. No credential
/// is read through this surface, so a rejected value is echoed as it was set.
/// </para>
/// </remarks>
/// <param name="Variable">
/// The variable the value was read from: the <c>CLAUDE_PLUGIN_OPTION_</c> name when the plugin
/// supplied it, because that is the one to change.
/// </param>
/// <param name="Value">The value as read, trimmed.</param>
/// <param name="Expected">What the variable takes, phrased to follow "which is not".</param>
/// <param name="Fallback">What is used instead, phrased to precede "is used instead".</param>
internal sealed partial record RejectedValue(string Variable, string Value, string Expected, string Fallback)
{
    /// <summary>The one sentence the log and <c>doctor</c> both print.</summary>
    internal string Message =>
        $"{Variable} was set to '{Value}', which is not {Expected}; it was ignored, and {Fallback} is used instead.";

    /// <summary>Logs one warning for each value the configuration could not use.</summary>
    /// <param name="logger">The stderr logger of the verb that read the configuration.</param>
    /// <param name="rejected">What <see cref="ClaudeRoslynLspOptions.RejectedValues"/> recorded.</param>
    internal static void Report(ILogger logger, IReadOnlyList<RejectedValue> rejected)
    {
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(rejected);

        foreach (var value in rejected)
        {
            Log.Rejected(logger, value.Message);
        }
    }

    /// <summary>Source-generated log records, as everywhere in this project (CA1873).</summary>
    private static partial class Log
    {
        [LoggerMessage(EventId = 10, Level = LogLevel.Warning, Message = "{Message}")]
        internal static partial void Rejected(ILogger logger, string message);
    }
}
