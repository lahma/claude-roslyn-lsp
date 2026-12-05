using System.Globalization;

using ClaudeRoslynLsp.Edits;
using ClaudeRoslynLsp.Mcp.Engine;
using ClaudeRoslynLsp.Mcp.Models;

namespace ClaudeRoslynLsp.Mcp.Tools;

/// <summary>
/// The locations Roslyn answered a navigation request with, made into what a model reads: only the
/// ones in the workspace, each once, in file and position order, with the source line beside each.
/// </summary>
/// <remarks>
/// <para>
/// One helper behind <c>findReferences</c> and <c>findImplementations</c> (D119), because both turn
/// the same LSP <c>Location[]</c> into the same <see cref="ReferenceMatch"/> list and every step is a
/// judgement worth making once. A location outside the workspace — a decompiled metadata file (C25),
/// the part of a partial class a source generator wrote — is nothing the model can open and nothing
/// this server may write. A multi-targeted project answers once per target framework (C24). And the
/// order is the one a person reads a list of places in.
/// </para>
/// <para>
/// <b>Each file of a page is read once.</b> The line beside a location is read from disk and decoded
/// the way the edit applier decodes it (D61), and a page of a hundred references in one file used to
/// decode that file a hundred times. Only the page's own files are read, so a later page costs its
/// files and not the first page's.
/// </para>
/// <para>
/// <b>A zero-length range is widened to the name that starts there.</b> Roslyn answers
/// <c>textDocument/implementation</c> with an empty range at the start of each declaration's name,
/// because its handler navigates to a position rather than selecting a span (C70), where every other
/// answer here covers the name. Reading the end off the line, which is being read anyway, gives both
/// tools one shape. A reference's range is never empty, so <c>findReferences</c> reports what it
/// reported before.
/// </para>
/// </remarks>
internal sealed class WorkspaceLocations
{
    /// <summary>How much of a source line is reported (D116).</summary>
    /// <remarks>
    /// A generated file or a long literal can put tens of thousands of characters on one line, and a
    /// location carrying it would leave a page room for nothing else — and the next page, which starts
    /// at the same location, the same. The line is there so the caller need not open the file; its
    /// first few hundred characters do that.
    /// </remarks>
    internal const int MaximumLineText = 500;

    /// <summary>What is cut of a location that alone is over the result budget: its source line (D116).</summary>
    internal static readonly ItemText<ReferenceMatch> LineText =
        new("lineText", location => location.LineText, (location, text) => location with { LineText = text });

    /// <summary>The absolute path behind each workspace-relative one, so a page can read its files.</summary>
    private readonly Dictionary<string, string> _files;

    private WorkspaceLocations(List<ReferenceMatch> all, Dictionary<string, string> files, int outside)
    {
        All = all;
        _files = files;
        Outside = outside;
    }

    /// <summary>Every location in the workspace, once each, sorted by path, then line, then column.</summary>
    internal IReadOnlyList<ReferenceMatch> All { get; }

    /// <summary>
    /// How many locations were outside the workspace and are not listed: an answer made only of such
    /// places is not the same answer as no answer, and a tool says so.
    /// </summary>
    internal int Outside { get; }

    /// <summary>Keeps the locations in the workspace, once each, in order.</summary>
    /// <param name="guard">The workspace boundary, which also turns a URI into a relative path.</param>
    /// <param name="locations">Roslyn's answer, in the order it sent it.</param>
    internal static WorkspaceLocations Collect(WorkspacePathGuard guard, IReadOnlyList<LspLocation> locations)
    {
        ArgumentNullException.ThrowIfNull(guard);
        ArgumentNullException.ThrowIfNull(locations);

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var all = new List<ReferenceMatch>(locations.Count);
        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        var outside = 0;

        foreach (var location in locations)
        {
            if (!guard.TryResolve(location.Uri, out var full, out _))
            {
                outside++;
                continue;
            }

            var relative = guard.ToRelative(full);
            var start = location.Range.Start;
            var end = location.Range.End;

            // C24: the same location arrives once per target framework of a multi-targeted project.
            if (!seen.Add(string.Create(CultureInfo.InvariantCulture, $"{relative}:{start.Line}:{start.Character}")))
            {
                continue;
            }

            files[relative] = full;
            all.Add(new ReferenceMatch(relative, start.OneBasedLine, start.OneBasedColumn, end.OneBasedLine, end.OneBasedColumn));
        }

        all.Sort(static (left, right) =>
        {
            var byPath = string.CompareOrdinal(left.Path, right.Path);

            if (byPath != 0)
            {
                return byPath;
            }

            var byLine = left.Line.CompareTo(right.Line);
            return byLine != 0 ? byLine : left.Column.CompareTo(right.Column);
        });

        return new WorkspaceLocations(all, files, outside);
    }

    /// <summary>One page of the locations, each with its source line, reading each of its files once.</summary>
    /// <param name="skip">How many locations come before the page.</param>
    /// <param name="take">How many the page holds at most.</param>
    internal IReadOnlyList<ReferenceMatch> Page(int skip, int take) => Page(skip, take, ReadText);

    /// <summary>One page of the locations, with the files read through <paramref name="read"/>.</summary>
    /// <param name="skip">How many locations come before the page.</param>
    /// <param name="take">How many the page holds at most.</param>
    /// <param name="read">Reads a file's text by its absolute path, or answers null when it cannot.</param>
    internal IReadOnlyList<ReferenceMatch> Page(int skip, int take, Func<string, string?> read)
    {
        ArgumentNullException.ThrowIfNull(read);

        var texts = new Dictionary<string, TextOffsets?>(StringComparer.Ordinal);
        var page = new List<ReferenceMatch>();

        foreach (var location in All.Skip(skip).Take(take))
        {
            if (!texts.TryGetValue(location.Path, out var offsets))
            {
                offsets = _files.TryGetValue(location.Path, out var full) && read(full) is { } text
                    ? new TextOffsets(text)
                    : null;

                texts[location.Path] = offsets;
            }

            page.Add(offsets is null ? location : WithLine(location, offsets.LineText(location.Line - 1)));
        }

        return page;
    }

    /// <summary>A location with its source line beside it, and its empty range widened to the name.</summary>
    /// <param name="location">The location, as Roslyn's range described it.</param>
    /// <param name="line">The whole source line it is on, untrimmed.</param>
    private static ReferenceMatch WithLine(ReferenceMatch location, string line)
    {
        if (location.Line == location.EndLine && location.Column == location.EndColumn)
        {
            location = location with { EndColumn = location.Column + NameLength(line, location.Column - 1) };
        }

        return location with { LineText = Quote(line) };
    }

    /// <summary>
    /// A source line as a result quotes it: trimmed, cut at <see cref="MaximumLineText"/> characters,
    /// or null when it is blank — the same for a reference, an implementation and a call site (D125).
    /// </summary>
    /// <param name="line">The whole source line, untrimmed.</param>
    internal static string? Quote(string line)
    {
        ArgumentNullException.ThrowIfNull(line);

        var trimmed = line.Trim();

        return trimmed.Length == 0
            ? null
            : trimmed.Length > MaximumLineText
                ? string.Concat(trimmed.AsSpan(0, MaximumLineText), "…")
                : trimmed;
    }

    /// <summary>
    /// The length of the name that starts at a UTF-16 index of a line, its verbatim <c>@</c>
    /// included, or zero when no name starts there.
    /// </summary>
    /// <param name="line">The source line.</param>
    /// <param name="index">The zero-based index the range starts at.</param>
    private static int NameLength(string line, int index)
    {
        if (index < 0 || index >= line.Length)
        {
            return 0;
        }

        var start = line[index] == '@' ? index + 1 : index;
        var end = start;

        while (end < line.Length && ToolLookup.IsIdentifier(line[end]))
        {
            end++;
        }

        return end > start ? end - index : 0;
    }

    /// <summary>A file's text as the edit applier decodes it, or null when it cannot be read right now.</summary>
    /// <remarks>
    /// The line is a convenience: a file that cannot be read must not turn a successful search into a
    /// failure.
    /// </remarks>
    /// <param name="path">The absolute path.</param>
    internal static string? ReadText(string path)
    {
        try
        {
            return TextFileCodec.Read(path).Text;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }
}
