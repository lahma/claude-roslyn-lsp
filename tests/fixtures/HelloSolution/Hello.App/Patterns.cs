using System.Text.RegularExpressions;

namespace Hello.App;

/// <summary>
/// The fixture's one source-generated member.
/// </summary>
/// <remarks>
/// <b><c>Digits()</c> must stay a <c>[GeneratedRegex]</c> partial method.</b> The regular-expression
/// generator ships with the SDK, so it needs no package, and its implementing half exists only as a
/// generated document. Navigation into it answers a <c>roslyn-source-generated:</c> location (C69),
/// which the adapter has to turn into a file its client can read (D120); a fixture with no generated
/// code cannot show whether that happens.
/// </remarks>
public static partial class Patterns
{
    /// <summary>Matches a run of ASCII digits and nothing else.</summary>
    [GeneratedRegex("^[0-9]+$")]
    public static partial Regex Digits();

    /// <summary>A call site, so navigation has somewhere to start that is not the declaration.</summary>
    /// <param name="text">The text to test.</param>
    public static bool IsNumber(string text) => Digits().IsMatch(text);
}
