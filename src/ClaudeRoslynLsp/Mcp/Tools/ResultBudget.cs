using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace ClaudeRoslynLsp.Mcp.Tools;

/// <summary>
/// Keeps a tool result under the size a client will put in front of a model whole (D116).
/// </summary>
/// <remarks>
/// <para>
/// Claude Code saves a text result over 50,000 characters (or 25,000 tokens) to a file and gives the
/// model its path instead. Every result here is one line of JSON, so that file has no lines to page
/// through: the model gets a path to something it cannot usefully read. The defaults stay well under
/// the limit, but an explicit large <c>maxResults</c>, long analyzer messages or a large solution do
/// not, and the limit is not raised with <c>_meta["anthropic/maxResultSizeChars"]</c> instead,
/// because a bigger result is a bigger bill for the context it lands in.
/// </para>
/// <para>
/// One helper rather than ten cut-offs, because the measure has to be the serialized form and the
/// serialized form has to be the one a client receives: <see cref="Measure{T}"/> serializes with the
/// shipped tool options (<see cref="McpServerSetup.CreateToolSerializerOptions"/>), the options the SDK
/// writes the text block with, so a count of items or a guess per item cannot drift from what is sent.
/// A list is cut from the end, so what is kept is what the tool ranked first, and the tool that cut it
/// says so in its <c>note</c>, with how to get the rest.
/// </para>
/// </remarks>
internal static class ResultBudget
{
    /// <summary>
    /// The largest result, in UTF-16 characters of its text block, that a tool returns.
    /// </summary>
    /// <remarks>
    /// A fifth below Claude Code's 50,000. The headroom is for a client that renders the structured
    /// content rather than the text, whose re-serialization can spell a string differently, and for
    /// token-dense text: 40,000 characters stay under the 25,000-token limit down to 1.6 characters a
    /// token, where JSON made of paths, identifiers and numbers runs at two to three, and source lines
    /// or messages in a non-Latin script come nearer one.
    /// </remarks>
    internal const int MaxCharacters = 40_000;

    /// <summary>The sentence every cut ends with, after what was cut and before how to get the rest.</summary>
    private const string Reason = "to fit a client's limit on the size of one tool result";

    /// <summary>
    /// The options a result is measured with: the shipped ones, built by the same factory the server
    /// calls, so the measure is the text block a client receives.
    /// </summary>
    private static readonly JsonSerializerOptions Options = McpServerSetup.CreateToolSerializerOptions();

    /// <summary>The serialized length of a value, as a client receives it.</summary>
    /// <typeparam name="T">The value's type, which the tool serializer context has to know.</typeparam>
    /// <param name="value">The value.</param>
    internal static int Measure<T>(T value) => JsonSerializer.Serialize(value, TypeInfo<T>()).Length;

    /// <summary>
    /// How many leading items of a list fit, as a JSON array, in a number of characters.
    /// </summary>
    /// <remarks>
    /// Exact: the shipped options write no whitespace, so an array of <c>n</c> items is its items,
    /// <c>n - 1</c> commas and two brackets.
    /// </remarks>
    /// <typeparam name="T">The item type.</typeparam>
    /// <param name="items">The list, in the order the tool ranks it.</param>
    /// <param name="available">The characters the array may take, brackets included.</param>
    internal static int CountThatFits<T>(IReadOnlyList<T> items, int available)
    {
        ArgumentNullException.ThrowIfNull(items);

        var info = TypeInfo<T>();
        var used = 2;
        var count = 0;

        foreach (var item in items)
        {
            used += JsonSerializer.Serialize(item, info).Length + (count == 0 ? 0 : 1);

            if (used > available)
            {
                break;
            }

            count++;
        }

        return count;
    }

    /// <summary>
    /// Cuts the list a result carries to what fits in the budget, or returns the result itself when
    /// it already fits.
    /// </summary>
    /// <remarks>
    /// <paramref name="cut"/> builds the cut result from the items kept, and is where the tool sets
    /// <c>hasMore</c> and appends its note — so the room the note takes is measured as part of the
    /// result rather than guessed. Whatever else the result carries is not cut here: a result whose
    /// other members already fill the budget comes back with an empty list, and is still as small as
    /// this list can make it.
    /// </remarks>
    /// <typeparam name="TResult">The result record.</typeparam>
    /// <typeparam name="TItem">The list's item type.</typeparam>
    /// <param name="result">The result, with the list in full.</param>
    /// <param name="items">The list, as the result carries it.</param>
    /// <param name="cut">Builds the result from a shorter list.</param>
    /// <param name="budget">The characters the whole result may take.</param>
    internal static TResult Fit<TResult, TItem>(
        TResult result,
        IReadOnlyList<TItem>? items,
        Func<TResult, IReadOnlyList<TItem>, TResult> cut,
        int budget = MaxCharacters)
    {
        ArgumentNullException.ThrowIfNull(cut);

        if (items is not { Count: > 0 } || Measure(result) <= budget)
        {
            return result;
        }

        // The rest of the result, measured with the note the cut adds: an empty list is "[]", which is
        // exactly the brackets CountThatFits counts, so they are added back.
        var rest = Measure(cut(result, [])) - 2;
        var count = CountThatFits(items, budget - rest);
        var bounded = cut(result, Take(items, count));

        // The note counts what was kept, and a count has more digits than the zero measured above:
        // one item fewer until the whole result fits, which is at most a step or two.
        while (count > 0 && Measure(bounded) > budget)
        {
            count--;
            bounded = cut(result, Take(items, count));
        }

        return bounded;
    }

    /// <summary>
    /// Appends what the budget cut to a result's note, with how to get the rest.
    /// </summary>
    /// <remarks>
    /// One wording for every tool, so the sentence is recognisable wherever it appears; what was cut
    /// and how to get the rest are each tool's own, because they are different for each.
    /// </remarks>
    /// <param name="note">The note the result already carries, if any; the sentence goes after it.</param>
    /// <param name="what">What was cut: <c>Cut to 130 of 1000 diagnostics</c>.</param>
    /// <param name="rest">How to get the rest, as a clause after a semicolon, or nothing.</param>
    internal static string Note(string? note, string what, string? rest = null)
    {
        ArgumentNullException.ThrowIfNull(what);

        var sentence = rest is null ? $"{what} {Reason}." : $"{what} {Reason}; {rest}.";
        return note is { Length: > 0 } ? note + " " + sentence : sentence;
    }

    private static IReadOnlyList<T> Take<T>(IReadOnlyList<T> items, int count) =>
        count >= items.Count ? items : [.. items.Take(count)];

    /// <summary>
    /// The shipped options' contract for a type. Every type a tool returns, and every list type in one,
    /// is in <c>RoslynToolJsonContext</c>'s graph; one that is not fails here, under <c>dotnet test</c>,
    /// rather than falling back to reflection after an AOT publish (D6).
    /// </summary>
    private static JsonTypeInfo<T> TypeInfo<T>() => (JsonTypeInfo<T>)Options.GetTypeInfo(typeof(T));
}
