using System.Globalization;

using ClaudeRoslynLsp.Edits;
using ClaudeRoslynLsp.Mcp.Engine;
using ClaudeRoslynLsp.Mcp.Models;

using ModelContextProtocol;

namespace ClaudeRoslynLsp.Mcp.Tools;

/// <summary>
/// One declaration's text, cut out of its file the way <c>getSymbolSource</c> answers (D124).
/// </summary>
/// <remarks>
/// <para>
/// <b>The extent is Roslyn's outline, widened to whole lines and to what is written above it.</b> The
/// <c>documentSymbol</c> node whose name holds the resolved position gives the range, and for C#
/// that range is the declaration's syntax node — attributes included, the doc comment not, because a
/// doc comment is trivia — except for a field, whose node is its declarator alone, with neither its
/// modifiers, its type, its attributes nor its semicolon (C74, read off
/// <c>CSharpSolutionExplorerSymbolTreeItemProvider</c> in <c>dotnet/roslyn</c> and observed on the
/// pinned server). So the text is whole lines, which puts a field's modifiers, type and semicolon
/// back, and the range is extended upward over the <c>///</c> lines and attribute lines directly
/// above it, which puts the rest back. An attribute written over several lines above a field stops
/// that walk, and is the one shape this misses.
/// </para>
/// <para>
/// <b>The text is the text Roslyn's range was measured against</b>: the document a client holds open
/// when one does (<see cref="IRoslynEngine.OpenTextAsync"/>, as D112 asks it), the file on disk
/// otherwise, decoded as the edit applier decodes it (D61). Lines are verbatim and joined with
/// <c>\n</c>, whatever the file's own terminators, because the answer is read and not written back.
/// </para>
/// <para>
/// <b>A long declaration is cut at whole lines</b> through <see cref="ResultBudget.Fit"/> (D116), and
/// <c>offset</c> continues it: a class of two thousand lines is still a class, and an empty answer
/// would say it had no text.
/// </para>
/// </remarks>
internal static class DeclarationSource
{
    /// <summary>The tool this serves, for its messages.</summary>
    private const string Tool = "getSymbolSource";

    /// <summary>What is cut of a line that alone is over the result budget: the line itself (D116).</summary>
    private static readonly ItemText<string> LineText = new("line", line => line, (_, text) => text);

    /// <summary>Reads a resolved symbol's declaration, from <paramref name="offset"/> lines into it.</summary>
    /// <param name="context">The tool context.</param>
    /// <param name="resolved">The symbol the argument resolved to.</param>
    /// <param name="offset">How many of the declaration's lines to skip.</param>
    /// <param name="cancellationToken">The client's cancellation.</param>
    internal static async Task<SymbolSourceResult> ReadAsync(
        RoslynToolContext context,
        ResolvedSymbol resolved,
        int offset,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(resolved);

        var match = resolved.Match;

        // Metadata (C25) or a generated document (C69): there is no file in the workspace to read, and
        // inventing one would be worse than saying where the symbol is.
        if (resolved.DeclarationUri is not { } uri
            || resolved.DeclarationPosition is not { } position
            || !context.Guard.TryResolve(uri, out var path, out _))
        {
            throw new McpException(
                $"{Tool} has no source to show for '{match.Name}': it is declared {resolved.Elsewhere ?? "outside the workspace"}. "
                + "resolveSymbol on it gives its signature.");
        }

        var symbols = await context.Engine.DocumentSymbolAsync(uri, cancellationToken).ConfigureAwait(false);
        var relative = context.Guard.ToRelative(path);

        var node = ToolLookup.NamedAt(symbols, position)
            ?? throw NoDeclaration(match, relative, ToolLookup.InnermostAt(symbols, position));

        var text = await context.Engine.OpenTextAsync(uri, cancellationToken).ConfigureAwait(false)
            ?? TextFileCodec.Read(path).Text;

        var lines = new TextOffsets(text);
        var (first, last) = Extent(lines, node.Range);
        var total = last - first + 1;
        var skip = Math.Max(0, offset);

        var body = new List<string>(Math.Max(0, total - skip));

        for (var line = first + skip; line <= last; line++)
        {
            body.Add(lines.LineText(line));
        }

        var result = new SymbolSourceResult(
            ToolStatus.Ok,
            match.FullName,
            ToolLookup.KindName(node.Kind),
            relative,
            first + 1,
            last + 1,
            skip,
            string.Join('\n', body),
            Note: skip > 0 && body.Count == 0
                ? string.Create(
                    CultureInfo.InvariantCulture,
                    $"offset {skip} is past the end: the declaration is {total} lines, {first + 1}-{last + 1}.")
                : null);

        // D116: cut at whole lines, and the note says the offset the rest starts at.
        return ResultBudget.Fit(result, body, LineText, (cut, kept) => cut with
        {
            Text = string.Join('\n', kept.Items),
            HasMore = true,
            Note = ResultBudget.Note(
                cut.Note,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Cut to lines {first + 1 + skip}-{first + skip + kept.Count} of {first + 1}-{last + 1}"),
                string.Create(CultureInfo.InvariantCulture, $"call again with offset: {skip + kept.Count} for the rest"),
                kept.Shortened),
        });
    }

    /// <summary>
    /// The zero-based first and last line of a declaration: Roslyn's range in whole lines, extended
    /// upward over the doc comment and attribute lines directly above it.
    /// </summary>
    /// <param name="lines">The document's text, indexed.</param>
    /// <param name="range">The <c>documentSymbol</c> node's range.</param>
    internal static (int First, int Last) Extent(TextOffsets lines, LspRange range)
    {
        ArgumentNullException.ThrowIfNull(lines);
        ArgumentNullException.ThrowIfNull(range);

        var first = Math.Clamp(range.Start.Line, 0, lines.LineCount - 1);
        var last = Math.Clamp(range.End.Line, first, lines.LineCount - 1);

        // A range that ends at the start of a line ends with the line before it.
        if (range.End.Character == 0 && last > first)
        {
            last--;
        }

        while (first > 0 && IsWrittenAbove(lines.LineText(first - 1).Trim()))
        {
            first--;
        }

        return (first, last);
    }

    /// <summary>
    /// Whether a line directly above a declaration belongs to it: a <c>///</c> doc comment line, or a
    /// whole attribute list on a line of its own.
    /// </summary>
    /// <param name="line">The line, trimmed.</param>
    private static bool IsWrittenAbove(string line) =>
        line.StartsWith("///", StringComparison.Ordinal)
        || (line.Length > 1 && line[0] == '[' && line[^1] == ']');

    /// <summary>
    /// The error for a symbol with no declaration of its own in the outline: a local, a parameter, a
    /// lambda, a record's positional parameter.
    /// </summary>
    /// <param name="match">What the argument resolved to.</param>
    /// <param name="relative">The file it is declared in.</param>
    /// <param name="around">The declaration it sits in, if any.</param>
    private static McpException NoDeclaration(SymbolMatch match, string relative, DocumentSymbolNode? around)
    {
        var where = string.Create(CultureInfo.InvariantCulture, $"{relative}:{match.Line}:{match.Column}");

        var enclosing = around is null
            ? "."
            : string.Create(
                CultureInfo.InvariantCulture,
                $"; the declaration it is in is {relative}:{around.SelectionRange.Start.OneBasedLine}:{around.SelectionRange.Start.OneBasedColumn}, which {Tool} can read.");

        return new McpException(
            $"{Tool} found no declaration of its own for '{match.Name}' at {where}: a local, a parameter, a lambda "
            + "or a record's positional parameter has none in the document's outline. resolveSymbol says what it is "
            + "and its type, and findReferences where it is used" + enclosing);
    }
}
