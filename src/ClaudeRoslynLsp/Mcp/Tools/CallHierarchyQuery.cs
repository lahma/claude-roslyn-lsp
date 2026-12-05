using System.Globalization;

using ClaudeRoslynLsp.Edits;
using ClaudeRoslynLsp.Mcp.Engine;
using ClaudeRoslynLsp.Mcp.Models;

namespace ClaudeRoslynLsp.Mcp.Tools;

/// <summary>
/// One level of a call hierarchy, made into what <c>getCallHierarchy</c> answers (D125).
/// </summary>
/// <remarks>
/// <para>
/// <b>Grouped by the calling or called member, with the lines the calls are on.</b> That is the shape
/// impact analysis walks: each entry carries the 1-based position of its own name, which the next call
/// passes back as its <c>symbol</c>. The lines come from where LSP 3.17 says the <c>fromRanges</c> are —
/// a caller's own file for <c>incomingCalls</c>, the file of the item asked about for
/// <c>outgoingCalls</c> — and are quoted the way a reference's line is (<see cref="WorkspaceLocations.Quote"/>).
/// </para>
/// <para>
/// <b>Once per member, not once per target framework.</b> A multi-targeted project answers
/// <c>prepareCallHierarchy</c> with one item per framework and each of those with every call again
/// (C24); D58 removes that on the LSP side by (uri, selectionRange), and so does this, merging the
/// call lines of the copies. Only the distinct items are asked about, because each already answers
/// for every framework the symbol is compiled for.
/// </para>
/// <para>
/// <b>The workspace boundary is drawn as the find tools draw it.</b> A caller outside the workspace —
/// generated or decompiled source — is dropped and counted, as <c>findReferences</c> drops one. A
/// callee outside it is kept, marked <c>external</c> and without a path, because what a member calls
/// is part of what it does. The pinned server reports only callees declared in source (C75) — a call
/// into the base class library is not among them, and a <c>[GeneratedRegex]</c> partial is reported
/// at its declaration in the workspace — so <c>external</c> is the rare callee in a file outside the
/// root, kept rather than dropped for the day a build reports more.
/// </para>
/// <para>
/// <b>Prepared at the declaration.</b> Roslyn prepares a hierarchy only at a declaration's name and
/// answers null at a call (C75), so an address on a usage (D123) is prepared at the declaration it
/// resolved to rather than where it points, which every other tool asks at.
/// </para>
/// </remarks>
internal static class CallHierarchyQuery
{
    /// <summary>Who calls the symbol: <c>callHierarchy/incomingCalls</c>.</summary>
    internal const string Callers = "callers";

    /// <summary>What the symbol calls: <c>callHierarchy/outgoingCalls</c>.</summary>
    internal const string Callees = "callees";

    /// <summary>What is cut of an entry that alone is over the result budget: its name (D116).</summary>
    private static readonly ItemText<CallHierarchyEntry> EntryName =
        new("name", entry => entry.Name, (entry, text) => entry with { Name = text });

    /// <summary>The direction a <c>direction</c> argument names.</summary>
    /// <remarks>LSP's own words, <c>incoming</c> and <c>outgoing</c>, are understood as well.</remarks>
    /// <param name="direction">callers (the default) or callees.</param>
    internal static string ParseDirection(string? direction) => direction?.Trim().ToLowerInvariant() switch
    {
        null or "" or Callers or "incoming" => Callers,
        Callees or "outgoing" => Callees,
        _ => throw new ArgumentException($"direction must be callers or callees, not '{direction}'", nameof(direction)),
    };

    /// <summary>Asks Roslyn one level of the hierarchy and answers one page of it.</summary>
    /// <param name="context">The tool context.</param>
    /// <param name="resolved">The symbol the argument resolved to.</param>
    /// <param name="direction"><see cref="Callers"/> or <see cref="Callees"/>.</param>
    /// <param name="skip">Where the page starts.</param>
    /// <param name="take">How long the page is at most.</param>
    /// <param name="cancellationToken">The client's cancellation.</param>
    internal static async Task<CallHierarchyResult> RunAsync(
        RoslynToolContext context,
        ResolvedSymbol resolved,
        string direction,
        int skip,
        int take,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(resolved);

        // C75: Roslyn prepares a hierarchy only at a declaration's name and answers null at a call, so
        // a usage address (D123) is asked about at the declaration it resolved to. One declared outside
        // the workspace has nowhere else to be asked, and is asked where the address points.
        var (uri, position) = resolved is { DeclarationUri: { } declarationUri, DeclarationPosition: { } declaration }
            ? (declarationUri, declaration)
            : (resolved.Uri, resolved.Position);

        var prepared = await context.Engine
            .PrepareCallHierarchyAsync(uri, position, cancellationToken)
            .ConfigureAwait(false);

        var items = Distinct(prepared);

        if (items.Count == 0)
        {
            return new CallHierarchyResult(
                ToolStatus.Ok,
                resolved.Match,
                direction,
                Calls: [],
                Note: $"Roslyn has no call hierarchy for {resolved.Match.Name} ({resolved.Match.Kind}): it has one for a "
                      + "method, a constructor, a property or a field, not for a type or a local (C75). findReferences lists "
                      + "every use of anything.");
        }

        var collected = new Collected(context.Guard);

        foreach (var item in items)
        {
            if (direction == Callers)
            {
                foreach (var call in await context.Engine.IncomingCallsAsync(item, cancellationToken).ConfigureAwait(false))
                {
                    collected.Add(call.From, call.From.Uri, call.FromRanges, keepOutside: false);
                }
            }
            else
            {
                foreach (var call in await context.Engine.OutgoingCallsAsync(item, cancellationToken).ConfigureAwait(false))
                {
                    collected.Add(call.To, item.Uri, call.FromRanges, keepOutside: true);
                }
            }
        }

        var all = collected.Sorted(direction);
        var page = Entries(context.Guard, all.Skip(skip).Take(take));

        var result = new CallHierarchyResult(
            ToolStatus.Ok,
            resolved.Match,
            direction,
            all.Count,
            skip,
            skip + page.Count < all.Count,
            page,
            NoteFor(direction, all.Count, collected.Outside));

        // D116: a page cut for size is a page like any other.
        return ResultBudget.Fit(result, result.Calls, EntryName, (cut, kept) => cut with
        {
            Calls = kept.Items,
            HasMore = true,
            Note = ResultBudget.Note(
                cut.Note,
                string.Create(CultureInfo.InvariantCulture, $"This page was cut to {kept.Count} {direction}"),
                string.Create(CultureInfo.InvariantCulture, $"call again with offset: {skip + kept.Count} for the next page"),
                kept.Shortened),
        });
    }

    /// <summary>The items once each, by (uri, selectionRange), in the order Roslyn sent them (C24, D58).</summary>
    /// <param name="items">What <c>prepareCallHierarchy</c> answered.</param>
    private static List<CallHierarchyItem> Distinct(IReadOnlyList<CallHierarchyItem> items)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var distinct = new List<CallHierarchyItem>(items.Count);

        foreach (var item in items)
        {
            if (seen.Add(KeyOf(item)))
            {
                distinct.Add(item);
            }
        }

        return distinct;
    }

    /// <summary>An item's identity: its document and its name's range, never its <c>data</c>, which is what differs (D58).</summary>
    /// <param name="item">The item.</param>
    private static string KeyOf(CallHierarchyItem item) =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"{item.Uri}\0{item.SelectionRange.Start.Line}:{item.SelectionRange.Start.Character}-{item.SelectionRange.End.Line}:{item.SelectionRange.End.Character}");

    /// <summary>One page of members, each with its call lines quoted, reading each file of the page once.</summary>
    /// <param name="guard">The workspace boundary.</param>
    /// <param name="page">The page's members.</param>
    private static List<CallHierarchyEntry> Entries(WorkspacePathGuard guard, IEnumerable<Member> page)
    {
        var texts = new Dictionary<string, TextOffsets?>(guard.PathComparer);
        var entries = new List<CallHierarchyEntry>();

        foreach (var member in page)
        {
            TextOffsets? lines = null;

            if (member.SitesPath is { } sitesPath && !texts.TryGetValue(sitesPath, out lines))
            {
                lines = WorkspaceLocations.ReadText(sitesPath) is { } text ? new TextOffsets(text) : null;
                texts[sitesPath] = lines;
            }

            var sites = member.Lines
                .Select(line => new CallSite(line + 1, lines is null ? null : WorkspaceLocations.Quote(lines.LineText(line))))
                .ToArray();

            var item = member.Item;
            var start = item.SelectionRange.Start;

            entries.Add(new CallHierarchyEntry(
                item.Name,
                ToolLookup.KindName(item.Kind),
                string.IsNullOrWhiteSpace(item.Detail) ? null : item.Detail,
                member.Path,
                member.Path is null ? null : start.OneBasedLine,
                member.Path is null ? null : start.OneBasedColumn,
                member.Path is null ? true : null,
                sites));
        }

        return entries;
    }

    /// <summary>What an answer means when the list alone would not say it.</summary>
    /// <param name="direction">callers or callees.</param>
    /// <param name="count">How many members were found.</param>
    /// <param name="outside">How many callers outside the workspace were dropped.</param>
    private static string? NoteFor(string direction, int count, int outside)
    {
        var dropped = outside == 0
            ? null
            : string.Create(
                CultureInfo.InvariantCulture,
                $"{outside} {(outside == 1 ? "caller" : "callers")} outside the workspace, in generated or decompiled source, "
                + $"{(outside == 1 ? "is" : "are")} not listed.");

        if (count > 0)
        {
            return dropped;
        }

        if (direction == Callees)
        {
            return "It calls nothing Roslyn counts as a call: no method, constructor or property is called in its body.";
        }

        var none = "Nothing in the workspace calls it. A call made through an interface or a base member is reported "
                   + "for that member, so ask about it too, or use findReferences, which lists every use.";

        return dropped is null ? none : none + " " + dropped;
    }

    /// <summary>A calling or called member, with the zero-based lines its calls are on.</summary>
    /// <param name="item">Roslyn's item, the first of its copies.</param>
    /// <param name="path">Its workspace-relative file, or null when it is outside the workspace.</param>
    /// <param name="sitesPath">The absolute file the call lines are in, or null when that is outside the workspace.</param>
    private sealed class Member(CallHierarchyItem item, string? path, string? sitesPath)
    {
        /// <summary>Roslyn's item, the first of its copies.</summary>
        internal CallHierarchyItem Item { get; } = item;

        /// <summary>Its workspace-relative file, or null when it is outside the workspace.</summary>
        internal string? Path { get; } = path;

        /// <summary>The absolute file the call lines are in, or null when that is outside the workspace.</summary>
        internal string? SitesPath { get; } = sitesPath;

        /// <summary>The call lines, once each, in order.</summary>
        internal SortedSet<int> Lines { get; } = [];

        /// <summary>Where its first call starts, which orders callees as the body makes the calls.</summary>
        internal (int Line, int Character) FirstCall { get; private set; } = (int.MaxValue, int.MaxValue);

        /// <summary>Adds one call.</summary>
        /// <param name="range">The call's range.</param>
        internal void Add(LspRange range)
        {
            Lines.Add(range.Start.Line);

            if ((range.Start.Line, range.Start.Character).CompareTo(FirstCall) < 0)
            {
                FirstCall = (range.Start.Line, range.Start.Character);
            }
        }
    }

    /// <summary>The members found across every item asked about, merged by identity.</summary>
    /// <param name="guard">The workspace boundary.</param>
    private sealed class Collected(WorkspacePathGuard guard)
    {
        private readonly Dictionary<string, Member> _members = new(StringComparer.Ordinal);

        /// <summary>How many members outside the workspace were dropped.</summary>
        internal int Outside { get; private set; }

        /// <summary>Adds one call answer.</summary>
        /// <param name="item">The calling or called member.</param>
        /// <param name="sitesUri">The document the call ranges are in.</param>
        /// <param name="ranges">The call ranges.</param>
        /// <param name="keepOutside">Whether a member outside the workspace is kept (a callee) or dropped (a caller).</param>
        internal void Add(CallHierarchyItem item, string sitesUri, LspRange[] ranges, bool keepOutside)
        {
            var key = KeyOf(item);

            if (!_members.TryGetValue(key, out var member))
            {
                string? path = guard.TryResolve(item.Uri, out var full, out _) ? guard.ToRelative(full) : null;

                if (path is null && !keepOutside)
                {
                    Outside++;
                    return;
                }

                var sitesPath = guard.TryResolve(sitesUri, out var sitesFull, out _) ? sitesFull : null;
                member = new Member(item, path, sitesPath);
                _members[key] = member;
            }

            foreach (var range in ranges)
            {
                member.Add(range);
            }
        }

        /// <summary>
        /// The members in reading order: callers by file and position, callees in the order the body
        /// calls them.
        /// </summary>
        /// <param name="direction">callers or callees.</param>
        internal List<Member> Sorted(string direction)
        {
            var members = _members.Values.ToList();

            if (direction == Callers)
            {
                members.Sort(static (left, right) =>
                {
                    var byPath = string.CompareOrdinal(left.Path, right.Path);

                    if (byPath != 0)
                    {
                        return byPath;
                    }

                    var byLine = left.Item.SelectionRange.Start.Line.CompareTo(right.Item.SelectionRange.Start.Line);
                    return byLine != 0 ? byLine : left.Item.SelectionRange.Start.Character.CompareTo(right.Item.SelectionRange.Start.Character);
                });
            }
            else
            {
                members.Sort(static (left, right) =>
                {
                    var bySite = left.FirstCall.CompareTo(right.FirstCall);
                    return bySite != 0 ? bySite : string.CompareOrdinal(left.Item.Name, right.Item.Name);
                });
            }

            return members;
        }
    }
}
