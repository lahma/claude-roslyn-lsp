using System.ComponentModel;
using System.Globalization;

using ClaudeRoslynLsp.Adapter;
using ClaudeRoslynLsp.Mcp.Models;

using ModelContextProtocol.Server;

namespace ClaudeRoslynLsp.Mcp.Tools;

/// <summary>
/// The six read-only tools that answer questions about symbols: where one is, what a type
/// contains, who uses it, what implements it, what its source says, and who calls it or what it
/// calls.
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
/// <para>
/// <c>findImplementations</c> is here although the <c>LSP</c> tool has the same operation, because
/// most clients that attach this server have no <c>LSP</c> tool at all (D4), and changing an
/// interface or a virtual member safely starts with the list of what implements it (D119). The two
/// <c>find</c> tools share <see cref="WorkspaceLocations"/>, so a reference and an implementation are
/// filtered, de-duplicated, sorted and quoted the same way.
/// </para>
/// <para>
/// <c>getSymbolSource</c> and <c>getCallHierarchy</c> are here for the same clients: reading one
/// member instead of a whole file (D124), and walking callers or callees one level at a time (D125),
/// are what those clients otherwise do with a file read and a grep. Their work is in
/// <see cref="DeclarationSource"/> and <see cref="CallHierarchyQuery"/>.
/// </para>
/// </remarks>
[McpServerToolType]
internal sealed class SymbolTools
{
    /// <summary>The default and maximum number of matches <c>resolveSymbol</c> reports.</summary>
    private const int DefaultSymbolResults = 20;

    /// <summary>The default page size for <c>findReferences</c> and <c>findImplementations</c>.</summary>
    private const int DefaultPageResults = 100;

    /// <summary>The largest page either <c>find</c> tool returns.</summary>
    private const int MaximumPageResults = 1000;

    /// <summary>What is cut of a match that alone is over the result budget: its hover signature (D116).</summary>
    private static readonly ItemText<SymbolMatch> MatchSignature =
        new("signature", match => match.Signature, (match, text) => match with { Signature = text });

    /// <summary>What is cut of a member that alone is over the result budget: its detail, or its name when it has none.</summary>
    private static readonly ItemText<TypeMember> MemberSignature = new(
        "signature",
        member => member.Detail ?? member.Name,
        (member, text) => member.Detail is null ? member with { Name = text } : member with { Detail = text });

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
        [Description(ParameterDescriptions.SymbolKind)]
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
            var refused = 0;

            foreach (var candidate in found.Take(cap))
            {
                var signature = candidate.Match.Signature;

                if (signature is null)
                {
                    // A refused hover costs this candidate its signature, never the call: the signature is
                    // a courtesy beside the position, and a candidate without one is an answer (D63). Right
                    // after "Move type to Rectangle.cs", workspace/symbol listed Rectangle at its old line
                    // of a file that had 15 lines by then, and Roslyn refused the hover there with -32000
                    // "requested line number 23 must be less than the number of lines 15" (Linux CI,
                    // 2026-11-28, PR #11): its symbol index and its document text catch up with an edit
                    // separately. The candidate is kept rather than dropped as stale, because the refusal
                    // cannot say why without parsing Roslyn's message — the decision RoslynRequestException
                    // exists to avoid making twice — and an index that is behind catches up. Only an error
                    // response is absorbed: a backend that went away is an IOException and still fails the
                    // call, and a refusal that arrives because the client cancelled is the cancellation.
                    try
                    {
                        signature = await context.Engine
                            .HoverAsync(candidate.Uri, candidate.Position, cancellationToken)
                            .ConfigureAwait(false);
                    }
                    catch (RoslynRequestException)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        refused++;
                    }
                }

                matches.Add(candidate.Match with { Signature = signature });
            }

            // D123: a position on a usage of something declared outside the workspace has no declaration
            // here to point at, so the match is the caller's own position, and the note says why.
            var elsewhere = found is [{ Elsewhere: { } where } outside]
                ? $"{outside.Match.Name} is declared {where}, so the match is the position you gave, and its signature is "
                  + "Roslyn's hover there."
                : null;

            var result = new SymbolResolveResult(
                ToolStatus.Ok,
                address.Text,
                found.Count,
                matches,
                found.Count > matches.Count,
                found.Count == 0
                    ? "Nothing matched. Try the simple name on its own, check the spelling, or call getWorkspaceStatus "
                        + "— a project that failed to load contributes no symbols."
                    : Sentences(elsewhere, refused > 0 ? RefusedHoverNote(refused, matches.Count) : null));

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
        [Description("A type name (IScheduler) or a 1-based path:line:col.")]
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
                .FindOneTypeAsync(context, "getTypeMembers", address, cancellationToken)
                .ConfigureAwait(false);

            // The declaration, not the usage: on a usage of a type the two are different files (D123).
            if (resolved.DeclarationUri is not { } declarationUri || resolved.DeclarationPosition is not { } declaration)
            {
                throw ToolErrors.NotFound(
                    "getTypeMembers",
                    $"type declaration for '{address.Text}': {resolved.Match.Name} is declared {resolved.Elsewhere}, and only "
                    + "a type declared in the workspace has members to list here");
            }

            var symbols = await context.Engine
                .DocumentSymbolAsync(declarationUri, cancellationToken)
                .ConfigureAwait(false);

            var node = ToolLookup.InnermostAt(symbols, declaration)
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
        [Description(ParameterDescriptions.PageSize)]
        int? maxResults = null,
        [Description(ParameterDescriptions.PageOffset)]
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

            var locations = WorkspaceLocations.Collect(
                context.Guard,
                await context.Engine
                    .ReferencesAsync(resolved.Uri, resolved.Position, includeDeclaration, cancellationToken)
                    .ConfigureAwait(false));

            var all = locations.All;

            var byFile = all
                .GroupBy(reference => reference.Path, StringComparer.Ordinal)
                .Select(group => new ReferenceFileSummary(group.Key, group.Count()))
                .OrderByDescending(summary => summary.Count)
                .ThenBy(summary => summary.Path, StringComparer.Ordinal)
                .ToArray();

            var skip = Math.Max(0, offset ?? 0);
            var page = locations.Page(skip, Math.Clamp(maxResults ?? DefaultPageResults, 1, MaximumPageResults));

            var result = new ReferencesResult(
                ToolStatus.Ok,
                address.Text,
                all.Count,
                skip,
                skip + page.Count < all.Count,
                byFile,
                page,
                all.Count == 0
                    ? "No references. For a public API that may be correct; for anything else, check that the symbol "
                        + "resolved to what you meant with resolveSymbol."
                    : null);

            return Bound(result, skip);
        }).ConfigureAwait(false);
    }

    /// <summary>Finds what implements, overrides or derives from a symbol (D119).</summary>
    /// <param name="context">The injected tool context.</param>
    /// <param name="symbol">The symbol to search from.</param>
    /// <param name="maxResults">The page size.</param>
    /// <param name="offset">Where the page starts.</param>
    /// <param name="cancellationToken">The client's cancellation.</param>
    [McpServerTool(
        Name = "findImplementations",
        Title = "Find implementations",
        ReadOnly = true,
        Idempotent = true,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description(
        "Finds the types and members that implement, override or derive from a C# interface, class or member, "
        + "across the solution, each with its declaration line. Use it before changing an interface or a virtual "
        + "member, instead of picking the implementations out of findReferences.")]
    public static async Task<ImplementationsResult> FindImplementationsAsync(
        RoslynToolContext context,
        [Description(ParameterDescriptions.Symbol)]
        string symbol,
        [Description(ParameterDescriptions.PageSize)]
        int? maxResults = null,
        [Description(ParameterDescriptions.PageOffset)]
        int? offset = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        return await ToolErrors.ExecuteAsync("findImplementations", async () =>
        {
            var address = SymbolAddress.Parse(symbol);
            var state = await context.EnsureReadyAsync(cancellationToken).ConfigureAwait(false);

            if (!state.IsReady)
            {
                return NotReadyResults.Implementations(state);
            }

            var resolved = await ToolLookup
                .FindOneAsync(context, "findImplementations", address, kind: null, cancellationToken)
                .ConfigureAwait(false);

            var locations = WorkspaceLocations.Collect(
                context.Guard,
                await context.Engine
                    .ImplementationsAsync(resolved.Uri, resolved.Position, cancellationToken)
                    .ConfigureAwait(false));

            var skip = Math.Max(0, offset ?? 0);
            var page = locations.Page(skip, Math.Clamp(maxResults ?? DefaultPageResults, 1, MaximumPageResults));

            var result = new ImplementationsResult(
                ToolStatus.Ok,
                resolved.Match,
                locations.All.Count,
                skip,
                skip + page.Count < locations.All.Count,
                page,
                ImplementationsNote(resolved.Match, locations));

            // D116: no summary to bound first, so the page is the one list to cut, and a cut page is a
            // page like any other.
            return ResultBudget.Fit(result, result.Implementations, WorkspaceLocations.LineText, (cut, kept) => cut with
            {
                Implementations = kept.Items,
                HasMore = true,
                Note = ResultBudget.Note(
                    cut.Note,
                    string.Create(CultureInfo.InvariantCulture, $"This page was cut to {kept.Count} implementations"),
                    string.Create(CultureInfo.InvariantCulture, $"call again with offset: {skip + kept.Count} for the next page"),
                    kept.Shortened),
            });
        }).ConfigureAwait(false);
    }

    /// <summary>Returns the source text of one declaration (D124).</summary>
    /// <param name="context">The injected tool context.</param>
    /// <param name="symbol">The symbol whose declaration to read.</param>
    /// <param name="kind">An optional kind filter.</param>
    /// <param name="offset">How many of the declaration's lines to skip.</param>
    /// <param name="cancellationToken">The client's cancellation.</param>
    [McpServerTool(
        Name = "getSymbolSource",
        Title = "Get symbol source",
        ReadOnly = true,
        Idempotent = true,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description(
        "Returns the source of one C# declaration — a method, property, field, type or enum member — with its doc "
        + "comment and attributes, and the lines it spans. Use it to read one member instead of reading the whole "
        + "file. A long declaration is cut at whole lines; offset reads on.")]
    public static async Task<SymbolSourceResult> GetSymbolSourceAsync(
        RoslynToolContext context,
        [Description(ParameterDescriptions.Symbol)]
        string symbol,
        [Description(ParameterDescriptions.SymbolKind)]
        string? kind = null,
        [Description("How many lines of the declaration to skip, to read on after a cut. Default 0.")]
        int? offset = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        return await ToolErrors.ExecuteAsync("getSymbolSource", async () =>
        {
            var address = SymbolAddress.Parse(symbol);
            var state = await context.EnsureReadyAsync(cancellationToken).ConfigureAwait(false);

            if (!state.IsReady)
            {
                return NotReadyResults.SymbolSource(state);
            }

            var resolved = await ToolLookup
                .FindOneAsync(context, "getSymbolSource", address, kind, cancellationToken)
                .ConfigureAwait(false);

            return await DeclarationSource
                .ReadAsync(context, resolved, offset ?? 0, cancellationToken)
                .ConfigureAwait(false);
        }).ConfigureAwait(false);
    }

    /// <summary>Lists who calls a member, or what it calls, one level deep (D125).</summary>
    /// <param name="context">The injected tool context.</param>
    /// <param name="symbol">The member to start from.</param>
    /// <param name="direction">callers or callees.</param>
    /// <param name="maxResults">The page size.</param>
    /// <param name="offset">Where the page starts.</param>
    /// <param name="cancellationToken">The client's cancellation.</param>
    [McpServerTool(
        Name = "getCallHierarchy",
        Title = "Get call hierarchy",
        ReadOnly = true,
        Idempotent = true,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description(
        "Lists the members that call a C# method, constructor, property or field, or the members it calls, one "
        + "level deep, each with the lines the calls are on and a 1-based position to pass back as symbol to go a "
        + "level further. Use it to work out what a change affects, instead of grepping for call sites. A call "
        + "through an interface is listed under the interface member.")]
    public static async Task<CallHierarchyResult> GetCallHierarchyAsync(
        RoslynToolContext context,
        [Description(ParameterDescriptions.Symbol)]
        string symbol,
        [Description("callers (default): who calls it. callees: what it calls.")]
        string? direction = null,
        [Description(ParameterDescriptions.PageSize)]
        int? maxResults = null,
        [Description(ParameterDescriptions.PageOffset)]
        int? offset = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        return await ToolErrors.ExecuteAsync("getCallHierarchy", async () =>
        {
            var address = SymbolAddress.Parse(symbol);
            var way = CallHierarchyQuery.ParseDirection(direction);
            var state = await context.EnsureReadyAsync(cancellationToken).ConfigureAwait(false);

            if (!state.IsReady)
            {
                return NotReadyResults.CallHierarchy(state, way);
            }

            var resolved = await ToolLookup
                .FindOneAsync(context, "getCallHierarchy", address, kind: null, cancellationToken)
                .ConfigureAwait(false);

            return await CallHierarchyQuery
                .RunAsync(
                    context,
                    resolved,
                    way,
                    Math.Max(0, offset ?? 0),
                    Math.Clamp(maxResults ?? DefaultPageResults, 1, MaximumPageResults),
                    cancellationToken)
                .ConfigureAwait(false);
        }).ConfigureAwait(false);
    }

    /// <summary>Two optional sentences as one note, or null when there is neither.</summary>
    /// <param name="first">The first sentence, if any.</param>
    /// <param name="second">The second sentence, if any.</param>
    private static string? Sentences(string? first, string? second) =>
        first is null ? second : second is null ? first : first + " " + second;

    /// <summary>Says which matches have no signature because Roslyn refused to hover them, and what to do.</summary>
    /// <param name="refused">How many hovers Roslyn refused.</param>
    /// <param name="matches">How many matches are listed.</param>
    private static string RefusedHoverNote(int refused, int matches)
    {
        var which = refused == matches
            ? matches == 1
                ? "the match"
                : string.Create(CultureInfo.InvariantCulture, $"all {matches} matches")
            : string.Create(CultureInfo.InvariantCulture, $"{refused} of the {matches} matches");

        var one = refused == 1;

        return $"Roslyn refused to hover {which}, so {(one ? "it has" : "they have")} no signature. One cause is "
            + "Roslyn's symbol index lagging just behind an edit, so call resolveSymbol again before using "
            + (one ? "that position." : "those positions.");
    }

    /// <summary>
    /// What an answer means when the list alone would mislead: nothing at all, everything outside the
    /// workspace, or the symbol's own declaration.
    /// </summary>
    /// <remarks>
    /// Roslyn answers a symbol that nothing implements, overrides or derives from with the symbol
    /// itself (C70) — an override in a sealed class, a class nobody derives from, an interface nobody
    /// implements yet — so a list of one that is the declaration the argument resolved to is that
    /// answer, and saying so is what stops a model reading it as one implementation. A partial type's
    /// own answer lists each of its declarations and is not recognised; the resolved symbol beside the
    /// list shows it.
    /// </remarks>
    /// <param name="symbol">The declaration the argument resolved to.</param>
    /// <param name="locations">Everything Roslyn answered with.</param>
    private static string? ImplementationsNote(SymbolMatch symbol, WorkspaceLocations locations)
    {
        if (locations.All.Count == 0)
        {
            return locations.Outside > 0
                ? "Everything Roslyn found is outside the workspace, in a referenced assembly or in generated source, "
                    + "so nothing is listed."
                : "Nothing was found. Check with resolveSymbol that the symbol resolved to what you meant.";
        }

        return locations.All is [var only]
            && string.Equals(only.Path, symbol.Path, StringComparison.Ordinal)
            && only.Line == symbol.Line
            && only.Column == symbol.Column
                ? "That is the symbol's own declaration: Roslyn answers with it when nothing in the solution implements, "
                    + "overrides or derives from the symbol."
                : null;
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

        return ResultBudget.Fit(result, result.References, WorkspaceLocations.LineText, (cut, kept) => cut with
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
}
