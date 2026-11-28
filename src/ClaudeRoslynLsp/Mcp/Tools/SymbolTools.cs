using System.ComponentModel;
using System.Globalization;

using ClaudeRoslynLsp.Mcp.Models;

using ModelContextProtocol.Server;

namespace ClaudeRoslynLsp.Mcp.Tools;

/// <summary>
/// The three read-only tools that answer questions about symbols: where one is, what a type
/// contains, and who uses it.
/// </summary>
/// <remarks>
/// <para>
/// These are the tools that exist to replace a grep. Claude Code's built-in <c>LSP</c> tool already
/// does hover, definition and implementation, but every one of its operations wants a file, a line
/// and a character — which a model does not have until it has searched for one, and searching for
/// one is exactly the text-tool habit this product is trying to break. So the pairing to teach is
/// <c>resolveSymbol</c> first, then the <c>LSP</c> tool from the position it reports.
/// </para>
/// <para>
/// <c>findReferences</c> is here rather than left to the <c>LSP</c> tool for two reasons the protocol
/// makes unavoidable: Roslyn duplicates results once per target framework of a multi-targeted project
/// (C24), and a bare list of positions is unreadable without the source line beside it.
/// </para>
/// </remarks>
[McpServerToolType]
internal sealed class SymbolTools
{
    /// <summary>The default and maximum number of matches <c>resolveSymbol</c> reports.</summary>
    private const int DefaultSymbolResults = 20;

    /// <summary>The default page size for <c>findReferences</c>.</summary>
    private const int DefaultReferenceResults = 100;

    /// <summary>How much of a reference's source line is reported (D116).</summary>
    private const int MaximumLineText = 500;

    /// <summary>What is cut of a match that alone is over the result budget: its hover signature (D116).</summary>
    private static readonly ItemText<SymbolMatch> MatchSignature =
        new("signature", match => match.Signature, (match, text) => match with { Signature = text });

    /// <summary>What is cut of a member that alone is over the result budget: its detail, or its name when it has none.</summary>
    private static readonly ItemText<TypeMember> MemberSignature = new(
        "signature",
        member => member.Detail ?? member.Name,
        (member, text) => member.Detail is null ? member with { Name = text } : member with { Detail = text });

    /// <summary>What is cut of a reference that alone is over the result budget: its source line.</summary>
    private static readonly ItemText<ReferenceMatch> ReferenceLine =
        new("lineText", reference => reference.LineText, (reference, text) => reference with { LineText = text });

    /// <summary>What is cut of a file summary that alone is over its share of the budget: its path.</summary>
    private static readonly ItemText<ReferenceFileSummary> SummaryPath =
        new("path", summary => summary.Path, (summary, text) => summary with { Path = text });

    private SymbolTools()
    {
    }

    /// <summary>Finds where a symbol is declared.</summary>
    /// <param name="context">The injected tool context.</param>
    /// <param name="symbol">The symbol to find.</param>
    /// <param name="kind">An optional kind filter.</param>
    /// <param name="maxResults">How many matches to report.</param>
    /// <param name="cancellationToken">The client's cancellation.</param>
    [McpServerTool(
        Name = "resolveSymbol",
        Title = "Resolve symbol",
        ReadOnly = true,
        Idempotent = true,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description(
        "Finds where a C# symbol is declared, semantically, and reports 1-based line and column positions you can "
        + "pass straight to the LSP tool's hover, definition, implementation and callHierarchy operations. Use this "
        + "instead of grepping for a declaration: it understands partial classes, overloads, generics and multi-target "
        + "projects, and it never matches a comment or a string. The symbol may be a simple name (Calculator), a "
        + "partially qualified name (IScheduler.Start — matched as a dot-segment suffix), or a position you already "
        + "have (src/Core/Calculator.cs:7:15). Ambiguous names return every candidate rather than guessing.")]
    public static async Task<SymbolResolveResult> ResolveSymbolAsync(
        RoslynToolContext context,
        [Description(ParameterDescriptions.Symbol)]
        string symbol,
        [Description("Only return symbols of this kind: class, interface, struct, enum, method, property, field, event, constructor, namespace.")]
        string? kind = null,
        [Description("How many matches to report. Default 20.")]
        int? maxResults = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        return await ToolErrors.ExecuteAsync("resolveSymbol", async () =>
        {
            var address = SymbolAddress.Parse(symbol);
            var state = await context.EnsureReadyAsync(cancellationToken).ConfigureAwait(false);

            if (!state.IsReady)
            {
                return NotReadyResults.Symbols(state, address.Text);
            }

            var found = await ToolLookup.FindAsync(context, address, kind, cancellationToken).ConfigureAwait(false);
            var cap = Math.Clamp(maxResults ?? DefaultSymbolResults, 1, 500);

            var matches = new List<SymbolMatch>(Math.Min(found.Count, cap));

            foreach (var candidate in found.Take(cap))
            {
                var signature = candidate.Match.Signature
                    ?? await context.Engine
                        .HoverAsync(candidate.Uri, candidate.Position, cancellationToken)
                        .ConfigureAwait(false);

                matches.Add(candidate.Match with { Signature = signature });
            }

            var result = new SymbolResolveResult(
                ToolStatus.Ok,
                address.Text,
                found.Count,
                matches,
                found.Count > matches.Count,
                found.Count == 0
                    ? "Nothing matched. Try the simple name on its own, check the spelling, or call getWorkspaceStatus "
                        + "— a project that failed to load contributes no symbols."
                    : null);

            // D116: a match with its container and hover signature is about 300 characters, and
            // maxResults allows 500 of them.
            return ResultBudget.Fit(result, result.Matches, MatchSignature, (cut, kept) => cut with
            {
                Matches = kept.Items,
                HasMore = true,
                Note = ResultBudget.Note(
                    cut.Note,
                    string.Create(CultureInfo.InvariantCulture, $"Cut to {kept.Count} of {cut.TotalCount} matches"),
                    "qualify the name (IScheduler.Start) or pass kind to narrow it",
                    kept.Shortened),
            });
        }).ConfigureAwait(false);
    }

    /// <summary>Lists a type's members.</summary>
    /// <param name="context">The injected tool context.</param>
    /// <param name="type">The type to list.</param>
    /// <param name="maxResults">How many members to report.</param>
    /// <param name="cancellationToken">The client's cancellation.</param>
    [McpServerTool(
        Name = "getTypeMembers",
        Title = "Get type members",
        ReadOnly = true,
        Idempotent = true,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description(
        "Lists the members a C# type declares — methods, properties, fields, events, nested types — with their "
        + "signatures and 1-based positions, without reading the file. Use it to learn a type's shape before calling "
        + "it, instead of reading the whole source file into context. Only the members declared in the file the type "
        + "is resolved to are listed: a partial class declared in two files reports the half you addressed, so pass a "
        + "path:line:col to pick which one.")]
    public static async Task<TypeMembersResult> GetTypeMembersAsync(
        RoslynToolContext context,
        [Description("A type name (Quartz.IScheduler) or a 1-based path:line:col.")]
        string type,
        [Description("How many members to report. Default 200.")]
        int? maxResults = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        return await ToolErrors.ExecuteAsync("getTypeMembers", async () =>
        {
            var address = SymbolAddress.Parse(type);
            var state = await context.EnsureReadyAsync(cancellationToken).ConfigureAwait(false);

            if (!state.IsReady)
            {
                return NotReadyResults.TypeMembers(state);
            }

            var resolved = await ToolLookup
                .FindOneAsync(context, "getTypeMembers", address, kind: null, cancellationToken)
                .ConfigureAwait(false);

            var symbols = await context.Engine
                .DocumentSymbolAsync(resolved.Uri, cancellationToken)
                .ConfigureAwait(false);

            var node = ToolLookup.InnermostAt(symbols, resolved.Position)
                ?? throw ToolErrors.NotFound(
                    "getTypeMembers",
                    $"type declaration at {resolved.Match.Path}:{resolved.Match.Line}:{resolved.Match.Column}");

            var children = node.Children ?? [];
            var cap = Math.Clamp(maxResults ?? 200, 1, 1000);

            var members = children
                .Take(cap)
                .Select(child => new TypeMember(
                    child.Name,
                    ToolLookup.KindName(child.Kind),
                    child.SelectionRange.Start.OneBasedLine,
                    child.SelectionRange.Start.OneBasedColumn,

                    // Roslyn names a member by its signature and gives the same text again as its
                    // detail, so writing both doubled every member; a detail that says more is kept.
                    string.Equals(child.Detail, child.Name, StringComparison.Ordinal) ? null : child.Detail))
                .ToArray();

            var result = new TypeMembersResult(
                ToolStatus.Ok,
                resolved.Match,
                members,
                children.Length,
                children.Length > members.Length);

            // D116: getTypeMembers takes no offset, and its members come in declaration order, so the
            // note says where the ones that were cut begin.
            return ResultBudget.Fit(result, result.Members, MemberSignature, (cut, kept) => cut with
            {
                Members = kept.Items,
                HasMore = true,
                Note = ResultBudget.Note(
                    cut.Note,
                    string.Create(CultureInfo.InvariantCulture, $"Cut to {kept.Count} of {cut.TotalCount} members"),
                    kept.Count > 0
                        ? string.Create(
                            CultureInfo.InvariantCulture,
                            $"the rest are declared after line {kept.Items[^1].Line} of {resolved.Match.Path}")
                        : $"they are declared in {resolved.Match.Path}",
                    kept.Shortened),
            });
        }).ConfigureAwait(false);
    }

    /// <summary>Finds every use of a symbol.</summary>
    /// <param name="context">The injected tool context.</param>
    /// <param name="symbol">The symbol to search for.</param>
    /// <param name="includeDeclaration">Whether the declaration counts as a reference.</param>
    /// <param name="maxResults">The page size.</param>
    /// <param name="offset">Where the page starts.</param>
    /// <param name="cancellationToken">The client's cancellation.</param>
    [McpServerTool(
        Name = "findReferences",
        Title = "Find references",
        ReadOnly = true,
        Idempotent = true,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description(
        "Finds every semantic reference to a C# symbol across the whole solution, with the source line beside each "
        + "one and a per-file summary. Use it instead of grepping for a name: it crosses projects, follows overrides "
        + "and interface implementations, ignores identically named symbols in other types, and never matches a "
        + "comment or a string literal. Results are de-duplicated across the target frameworks of a multi-targeted "
        + "project, and paged — read byFile first to decide whether you need every page.")]
    public static async Task<ReferencesResult> FindReferencesAsync(
        RoslynToolContext context,
        [Description(ParameterDescriptions.Symbol)]
        string symbol,
        [Description("Include the declaration itself in the results. Default true.")]
        bool includeDeclaration = true,
        [Description("How many references to report in this page. Default 100.")]
        int? maxResults = null,
        [Description("How many references to skip, for paging. Default 0.")]
        int? offset = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        return await ToolErrors.ExecuteAsync("findReferences", async () =>
        {
            var address = SymbolAddress.Parse(symbol);
            var state = await context.EnsureReadyAsync(cancellationToken).ConfigureAwait(false);

            if (!state.IsReady)
            {
                return NotReadyResults.References(state, address.Text);
            }

            var resolved = await ToolLookup
                .FindOneAsync(context, "findReferences", address, kind: null, cancellationToken)
                .ConfigureAwait(false);

            var locations = await context.Engine
                .ReferencesAsync(resolved.Uri, resolved.Position, includeDeclaration, cancellationToken)
                .ConfigureAwait(false);

            var seen = new HashSet<string>(StringComparer.Ordinal);
            var all = new List<ReferenceMatch>(locations.Count);
            var paths = new Dictionary<string, string>(StringComparer.Ordinal);

            foreach (var location in locations)
            {
                if (!context.Guard.TryResolve(location.Uri, out var full, out _))
                {
                    continue;
                }

                var relative = context.Guard.ToRelative(full);

                // C24 again: the same reference arrives once per target framework.
                var key = string.Create(
                    CultureInfo.InvariantCulture,
                    $"{relative}:{location.Range.Start.Line}:{location.Range.Start.Character}");

                if (!seen.Add(key))
                {
                    continue;
                }

                paths[relative] = full;

                all.Add(new ReferenceMatch(
                    relative,
                    location.Range.Start.OneBasedLine,
                    location.Range.Start.OneBasedColumn,
                    location.Range.End.OneBasedLine,
                    location.Range.End.OneBasedColumn));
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

            var byFile = all
                .GroupBy(reference => reference.Path, StringComparer.Ordinal)
                .Select(group => new ReferenceFileSummary(group.Key, group.Count()))
                .OrderByDescending(summary => summary.Count)
                .ThenBy(summary => summary.Path, StringComparer.Ordinal)
                .ToArray();

            var skip = Math.Max(0, offset ?? 0);
            var take = Math.Clamp(maxResults ?? DefaultReferenceResults, 1, 1000);

            var page = all
                .Skip(skip)
                .Take(take)
                .Select(reference => reference with
                {
                    LineText = paths.TryGetValue(reference.Path, out var full)
                        ? Shorten(ToolLookup.ReadLineText(full, reference.Line))
                        : null,
                })
                .ToArray();

            var result = new ReferencesResult(
                ToolStatus.Ok,
                address.Text,
                all.Count,
                skip,
                skip + page.Length < all.Count,
                byFile,
                page,
                all.Count == 0
                    ? "No references. For a public API that may be correct; for anything else, check that the symbol "
                        + "resolved to what you meant with resolveSymbol."
                    : null);

            return Bound(result, skip);
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// Keeps a page of references inside the result budget (D116), cutting the file summary first
    /// when the whole result does not fit.
    /// </summary>
    /// <remarks>
    /// <c>byFile</c> covers the whole result and cannot be paged, so it gets half the budget at most:
    /// allowed all of it, a page would have no room for a single reference and the next page none
    /// either. It is sorted by count, so what is kept is the files holding the most. The page is then
    /// cut to what remains, and a cut page is a page like any other — the note names the offset the
    /// next one starts at.
    /// </remarks>
    /// <param name="result">The result, with the summary and the page in full.</param>
    /// <param name="skip">The offset this page starts at.</param>
    private static ReferencesResult Bound(ReferencesResult result, int skip)
    {
        if (result.ByFile is { Count: > 0 } byFile && ResultBudget.Measure(result) > ResultBudget.MaxCharacters)
        {
            var files = ResultBudget.Take(byFile, ResultBudget.MaxCharacters / 2, SummaryPath);

            if (files.Count < byFile.Count || files.Shortened is not null)
            {
                result = result with
                {
                    ByFile = files.Items,
                    Note = ResultBudget.Note(
                        result.Note,
                        string.Create(
                            CultureInfo.InvariantCulture,
                            $"byFile lists {files.Count} of the {byFile.Count} files, those with the most references"),
                        shortened: files.Shortened),
                };
            }
        }

        return ResultBudget.Fit(result, result.References, ReferenceLine, (cut, kept) => cut with
        {
            References = kept.Items,
            HasMore = true,
            Note = ResultBudget.Note(
                cut.Note,
                string.Create(CultureInfo.InvariantCulture, $"This page was cut to {kept.Count} references"),
                string.Create(CultureInfo.InvariantCulture, $"call again with offset: {skip + kept.Count} for the next page"),
                kept.Shortened),
        });
    }

    /// <summary>
    /// Bounds a reference's source line, so that no single reference can take a page's whole budget.
    /// </summary>
    /// <remarks>
    /// A generated file or a long literal can put tens of thousands of characters on one line, and a
    /// reference carrying it would leave a page room for nothing else — and the next page, which starts
    /// at the same reference, the same. The line is there so the caller need not open the file; its
    /// first few hundred characters do that.
    /// </remarks>
    /// <param name="line">The trimmed source line, or <see langword="null"/>.</param>
    private static string? Shorten(string? line) =>
        line is { Length: > MaximumLineText } ? string.Concat(line.AsSpan(0, MaximumLineText), "…") : line;
}
