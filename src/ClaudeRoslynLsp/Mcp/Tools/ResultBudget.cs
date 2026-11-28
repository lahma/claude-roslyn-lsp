using System.Globalization;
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

    /// <summary>What marks the end of a text that was cut.</summary>
    private const string Ellipsis = "…";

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
    /// <para>
    /// <paramref name="cut"/> builds the cut result from what was kept, and is where the tool sets
    /// <c>hasMore</c> and appends its note — so the room the note takes is measured as part of the
    /// result rather than guessed.
    /// </para>
    /// <para>
    /// <b>Never an empty list for want of room.</b> When the first item alone is over the budget, it
    /// is kept with its <paramref name="text"/> cut to what is left, and
    /// <see cref="Kept{TItem}.Shortened"/> says so for the note: a model always gets something to act
    /// on, where an empty list would tell it there was nothing there. That is why every list names the
    /// text that can be cut. The one case this cannot help is a result whose other members already
    /// fill the budget, where cutting the item would lose it for nothing; the item is then kept whole.
    /// </para>
    /// </remarks>
    /// <typeparam name="TResult">The result record.</typeparam>
    /// <typeparam name="TItem">The list's item type.</typeparam>
    /// <param name="result">The result, with the list in full.</param>
    /// <param name="items">The list, as the result carries it.</param>
    /// <param name="text">The text of an item that is cut when the first item alone is over.</param>
    /// <param name="cut">Builds the result from what was kept.</param>
    /// <param name="budget">The characters the whole result may take.</param>
    internal static TResult Fit<TResult, TItem>(
        TResult result,
        IReadOnlyList<TItem>? items,
        ItemText<TItem> text,
        Func<TResult, Kept<TItem>, TResult> cut,
        int budget = MaxCharacters)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(cut);

        if (items is not { Count: > 0 } || Measure(result) <= budget)
        {
            return result;
        }

        // The rest of the result, measured with the note the cut adds: an empty list is "[]", which is
        // exactly the brackets CountThatFits counts, so they are added back.
        var rest = Measure(cut(result, new Kept<TItem>([]))) - 2;
        var count = CountThatFits(items, budget - rest);
        var bounded = cut(result, new Kept<TItem>(Take(items, count)));

        // The note counts what was kept, and a count has more digits than the zero measured above:
        // one item fewer until the whole result fits, which is at most a step or two.
        while (count > 1 && Measure(bounded) > budget)
        {
            count--;
            bounded = cut(result, new Kept<TItem>(Take(items, count)));
        }

        if (count > 0 && Measure(bounded) <= budget)
        {
            return bounded;
        }

        var (first, shortened) = Shorten(
            items[0],
            text,
            (candidate, clause) => Measure(cut(result, new Kept<TItem>([candidate], clause))) - budget);

        return cut(result, new Kept<TItem>([first], shortened));
    }

    /// <summary>
    /// The leading items of a list that fit, as a JSON array, in a number of characters — for a list
    /// a tool bounds on its own, apart from the rest of its result.
    /// </summary>
    /// <remarks>
    /// The same rule as <see cref="Fit"/>: when the first item alone is over, it is kept with its text
    /// cut, rather than the list coming back empty.
    /// </remarks>
    /// <typeparam name="TItem">The item type.</typeparam>
    /// <param name="items">The list, in the order the tool ranks it.</param>
    /// <param name="available">The characters the array may take, brackets included.</param>
    /// <param name="text">The text of an item that is cut when the first item alone is over.</param>
    internal static Kept<TItem> Take<TItem>(IReadOnlyList<TItem> items, int available, ItemText<TItem> text)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(text);

        var count = CountThatFits(items, available);

        if (count > 0 || items.Count == 0)
        {
            return new Kept<TItem>(Take(items, count));
        }

        var (first, shortened) = Shorten(items[0], text, (candidate, _) => Measure(candidate) + 2 - available);
        return new Kept<TItem>([first], shortened);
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
    /// <param name="shortened">What was cut of the one item kept, from <see cref="Kept{TItem}.Shortened"/>.</param>
    internal static string Note(string? note, string what, string? rest = null, string? shortened = null)
    {
        ArgumentNullException.ThrowIfNull(what);

        var cut = shortened is null ? what : $"{what}, {shortened}";
        var sentence = rest is null ? $"{cut}, {Reason}." : $"{cut}, {Reason}; {rest}.";
        return note is { Length: > 0 } ? note + " " + sentence : sentence;
    }

    /// <summary>
    /// Cuts one item's text to the longest prefix with which the item fits, and says what was cut.
    /// </summary>
    /// <remarks>
    /// Found by bisection over the prefix length, measuring each candidate, rather than computed from
    /// how far over the item is: a character takes one to six in the text block once escaped, and a
    /// surrogate pair twelve, so the overshoot in serialized characters says little about how many
    /// characters of text to drop. Seventeen measures cover a hundred thousand characters. A cut never
    /// splits a surrogate pair. When even an empty text would not fit, the rest of the result is what is
    /// over, and the item is returned whole.
    /// </remarks>
    /// <param name="item">The item that does not fit.</param>
    /// <param name="text">Its text that can be cut.</param>
    /// <param name="overBy">How many characters a candidate, with its note clause, is over by.</param>
    private static (TItem Item, string? Shortened) Shorten<TItem>(
        TItem item,
        ItemText<TItem> text,
        Func<TItem, string?, int> overBy)
    {
        var whole = text.Get(item) ?? string.Empty;

        if (overBy(Candidate(0), Clause(text, 0, whole.Length)) > 0)
        {
            return (item, null);
        }

        // The longest prefix that fits lies in [low, high]: an empty one fits, the whole text does not.
        var low = 0;
        var high = whole.Length - 1;

        while (low < high)
        {
            var middle = Unsplit(low + ((high - low + 1) / 2));

            if (middle > low && overBy(Candidate(middle), Clause(text, middle, whole.Length)) <= 0)
            {
                low = middle;
            }
            else
            {
                high = low + ((high - low + 1) / 2) - 1;
            }
        }

        return (Candidate(low), Clause(text, low, whole.Length));

        // A prefix length that does not end between the two halves of a surrogate pair.
        int Unsplit(int length) => length > 0 && char.IsHighSurrogate(whole[length - 1]) ? length - 1 : length;

        TItem Candidate(int length) => text.Set(item, string.Concat(whole.AsSpan(0, length), Ellipsis));
    }

    private static string Clause<TItem>(ItemText<TItem> text, int kept, int total) =>
        string.Create(CultureInfo.InvariantCulture, $"its {text.Name} cut to {kept:N0} of {total:N0} characters");

    private static IReadOnlyList<T> Take<T>(IReadOnlyList<T> items, int count) =>
        count >= items.Count ? items : [.. items.Take(count)];

    /// <summary>
    /// The shipped options' contract for a type. Every type a tool returns, and every list type in one,
    /// is in <c>RoslynToolJsonContext</c>'s graph; one that is not fails here, under <c>dotnet test</c>,
    /// rather than falling back to reflection after an AOT publish (D6).
    /// </summary>
    private static JsonTypeInfo<T> TypeInfo<T>() => (JsonTypeInfo<T>)Options.GetTypeInfo(typeof(T));
}

/// <summary>
/// The one text of a list's items that is cut when the first item alone is over the budget (D116).
/// </summary>
/// <typeparam name="TItem">The item type.</typeparam>
/// <param name="Name">The text as the note names it: <c>message</c>, <c>signature</c>.</param>
/// <param name="Get">Reads the text from an item.</param>
/// <param name="Set">Builds the item with a shorter text.</param>
internal sealed record ItemText<TItem>(string Name, Func<TItem, string?> Get, Func<TItem, string, TItem> Set);

/// <summary>What the budget kept of a list (D116).</summary>
/// <typeparam name="TItem">The item type.</typeparam>
/// <param name="Items">The items kept, in the order the tool ranked them.</param>
/// <param name="Shortened">
/// When the first item alone was over the budget and is kept with its text cut, what was cut —
/// <c>its message cut to 39,512 of 120,000 characters</c> — for the note; otherwise null.
/// </param>
internal sealed record Kept<TItem>(IReadOnlyList<TItem> Items, string? Shortened = null)
{
    /// <summary>How many items were kept.</summary>
    internal int Count => Items.Count;
}
