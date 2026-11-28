using System.Globalization;
using System.Text;

using ClaudeRoslynLsp.Edits;
using ClaudeRoslynLsp.Mcp.Engine;
using ClaudeRoslynLsp.Mcp.Models;

namespace ClaudeRoslynLsp.Mcp.Tools;

/// <summary>
/// A symbol that has been located: everything a tool needs to ask Roslyn the next question, plus the
/// model-facing description of it.
/// </summary>
/// <param name="Uri">The document's <c>file:</c> URI.</param>
/// <param name="Position">The zero-based position to send.</param>
/// <param name="Match">The 1-based, workspace-relative description.</param>
internal sealed record ResolvedSymbol(string Uri, LspPosition Position, SymbolMatch Match);

/// <summary>
/// Turning a <c>symbol</c> argument into a place in a file, and the small translations every tool
/// shares.
/// </summary>
/// <remarks>
/// The name path goes through <c>workspace/symbol</c>, which matches <em>simple</em> names and
/// answers with a container string rather than a namespace — <c>in Circle (project Fixture.Core
/// (net10.0, netstandard2.0))</c> for a member, <c>project Fixture.Core (...)</c> for a type (S5). So
/// a dotted argument is matched by querying the last segment and requiring the container text to
/// name the segment before it. That is a heuristic and is documented as one; it is also the only
/// thing this protocol makes possible, and it is what makes <c>IScheduler.Start</c> mean something
/// different from <c>Trigger.Start</c>.
/// <para>
/// A constructor is named after its type, so the same search answers <c>EditCache</c> with the class
/// and each of its constructors, and every class that declares one would be ambiguous with itself.
/// A name lookup therefore drops a constructor whose own type is among the candidates (D63): the
/// type's name means the type, and the constructor stays reachable as <c>EditCache.EditCache</c>,
/// with <c>kind: constructor</c>, or by position.
/// </para>
/// </remarks>
internal static class ToolLookup
{
    /// <summary>LSP <c>SymbolKind.Method</c>, which is what Roslyn reports a constructor as.</summary>
    private const int MethodKind = 6;

    /// <summary>
    /// LSP <c>SymbolKind.Constructor</c>, which the specification has and Roslyn's
    /// <c>workspace/symbol</c> never sends.
    /// </summary>
    private const int ConstructorKind = 9;

    /// <summary>The <c>kind</c> word <c>resolveSymbol</c> advertises for a constructor.</summary>
    private const string ConstructorKindName = "constructor";

    /// <summary>
    /// Every <c>SymbolKind</c> a type arrives as from <c>workspace/symbol</c>: a class or a record as
    /// Class (5), a struct or a record struct as Struct (23), an enum (10), an interface (11), a
    /// delegate as Function (12) and a Visual Basic module as Module (2).
    /// </summary>
    /// <remarks>
    /// Read off <c>dotnet/roslyn</c> on 2026-11-28: <c>GetItemKind</c> in
    /// <c>src/Features/Core/Portable/NavigateTo/AbstractNavigateToSearchService.InProcess.cs</c> maps the
    /// declaration to a <c>NavigateToItemKind</c>, and <c>NavigateToKindToSymbolKind</c> in
    /// <c>src/LanguageServer/Protocol/Extensions/ProtocolConversions.cs</c> maps that to the wire,
    /// parsing the names it shares with <c>SymbolKind</c> and sending <c>Delegate</c> as
    /// <c>Function</c>. Nothing else in C# arrives as Function: local functions are not indexed.
    /// </remarks>
    private static readonly HashSet<int> TypeKinds = [2, 5, 10, 11, 12, 23];

    /// <summary>
    /// Finds the project a <c>project</c> argument names: by name first, then by the end of its
    /// workspace-relative project-file path.
    /// </summary>
    /// <remarks>
    /// One lookup for every tool that takes a project, so they agree on what a name matches and on
    /// what they say when it matches nothing — which is "not found, and here is what there is", not a
    /// list of candidates to choose between when there were none.
    /// </remarks>
    /// <param name="context">The tool context.</param>
    /// <param name="state">The workspace, whose project list is searched.</param>
    /// <param name="tool">The calling tool's MCP name, for the message.</param>
    /// <param name="project">The argument: a project name or a <c>.csproj</c> path.</param>
    internal static WorkspaceProject FindProject(
        RoslynToolContext context,
        WorkspaceState state,
        string tool,
        string project)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(project);

        var wanted = project.Trim();
        var projects = state.Projects ?? [];

        return projects.FirstOrDefault(candidate =>
                   string.Equals(candidate.Name, wanted, StringComparison.OrdinalIgnoreCase))
               ?? projects.FirstOrDefault(candidate =>
                   context.RelativeFromPath(candidate.Path)
                       .EndsWith(wanted.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase))
               ?? throw ToolErrors.NotFound(
                   tool,
                   projects.Count == 0
                       ? $"project '{wanted}': the workspace lists no projects, so name the files or a path instead"
                       : $"project '{wanted}' among the workspace's {projects.Count.ToString(CultureInfo.InvariantCulture)} "
                         + $"({string.Join(", ", projects.Take(20).Select(candidate => candidate.Name))}); "
                         + "pass one of those names or its .csproj path");
    }

    /// <summary>The container prefix Roslyn uses for a member's declaring type (S5).</summary>
    private const string MemberContainerPrefix = "in ";

    /// <summary>
    /// Finds every symbol an address could mean, most useful first.
    /// </summary>
    /// <param name="context">The tool context.</param>
    /// <param name="address">The parsed <c>symbol</c> argument.</param>
    /// <param name="kind">An optional kind filter, e.g. <c>class</c> or <c>method</c>.</param>
    /// <param name="cancellationToken">The client's cancellation.</param>
    internal static Task<IReadOnlyList<ResolvedSymbol>> FindAsync(
        RoslynToolContext context,
        SymbolAddress address,
        string? kind,
        CancellationToken cancellationToken) =>
        FindAsync(context, address, kind, kinds: null, cancellationToken);

    /// <summary>
    /// Finds the one symbol an address means, or fails with a message that lists what it matched.
    /// </summary>
    /// <param name="context">The tool context.</param>
    /// <param name="tool">The calling tool's MCP name, for the error text.</param>
    /// <param name="address">The parsed <c>symbol</c> argument.</param>
    /// <param name="kind">An optional kind filter.</param>
    /// <param name="cancellationToken">The client's cancellation.</param>
    internal static Task<ResolvedSymbol> FindOneAsync(
        RoslynToolContext context,
        string tool,
        SymbolAddress address,
        string? kind,
        CancellationToken cancellationToken) =>
        FindOneAsync(context, tool, address, kind, kinds: null, $"symbol named '{address?.Text}'", cancellationToken);

    /// <summary>
    /// Finds the one <em>type</em> an address means, or fails with a message that lists what it
    /// matched.
    /// </summary>
    /// <remarks>
    /// <c>getTypeMembers</c> lists what a type declares, so a method or a property of the same name is
    /// not a rival worth refusing over: by name, only the kinds in <see cref="TypeKinds"/> are
    /// candidates. A position still means whatever is at it.
    /// </remarks>
    /// <param name="context">The tool context.</param>
    /// <param name="tool">The calling tool's MCP name, for the error text.</param>
    /// <param name="address">The parsed <c>type</c> argument.</param>
    /// <param name="cancellationToken">The client's cancellation.</param>
    internal static Task<ResolvedSymbol> FindOneTypeAsync(
        RoslynToolContext context,
        string tool,
        SymbolAddress address,
        CancellationToken cancellationToken) =>
        FindOneAsync(
            context,
            tool,
            address,
            kind: null,
            TypeKinds,
            $"type named '{address?.Text}' (resolveSymbol finds a symbol of any kind)",
            cancellationToken);

    private static async Task<IReadOnlyList<ResolvedSymbol>> FindAsync(
        RoslynToolContext context,
        SymbolAddress address,
        string? kind,
        IReadOnlySet<int>? kinds,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(address);

        return address.IsPosition
            ? [await AtPositionAsync(context, address, cancellationToken).ConfigureAwait(false)]
            : await ByNameAsync(context, address, kind, kinds, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<ResolvedSymbol> FindOneAsync(
        RoslynToolContext context,
        string tool,
        SymbolAddress address,
        string? kind,
        IReadOnlySet<int>? kinds,
        string notFound,
        CancellationToken cancellationToken)
    {
        var matches = await FindAsync(context, address, kind, kinds, cancellationToken).ConfigureAwait(false);

        return matches.Count switch
        {
            0 => throw ToolErrors.NotFound(tool, notFound),
            1 => matches[0],
            _ => throw ToolErrors.Ambiguous(
                tool,
                $"'{address.Text}'",
                matches.Select(match => string.Create(
                    CultureInfo.InvariantCulture,
                    $"{match.Match.FullName} ({match.Match.Kind}) at {match.Match.Path}:{match.Match.Line}:{match.Match.Column}"))),
        };
    }

    private static async Task<ResolvedSymbol> AtPositionAsync(
        RoslynToolContext context,
        SymbolAddress address,
        CancellationToken cancellationToken)
    {
        var path = context.Guard.FromModelPath(address.Path);

        if (!File.Exists(path))
        {
            throw ToolErrors.NotFound("resolveSymbol", $"file at '{address.Path}'");
        }

        var uri = WorkspacePathGuard.ToUri(path);
        var position = address.ToPosition();
        var relative = context.Guard.ToRelative(path);

        var symbols = await context.Engine.DocumentSymbolAsync(uri, cancellationToken).ConfigureAwait(false);
        var node = InnermostAt(symbols, position);

        if (node is not null)
        {
            return new ResolvedSymbol(
                uri,
                node.SelectionRange.Start,
                new SymbolMatch(
                    node.Name,
                    node.Name,
                    KindName(node.Kind),
                    relative,
                    node.SelectionRange.Start.OneBasedLine,
                    node.SelectionRange.Start.OneBasedColumn,
                    node.SelectionRange.End.OneBasedLine,
                    node.SelectionRange.End.OneBasedColumn,
                    Signature: node.Detail));
        }

        // A local variable, a parameter or a lambda has no documentSymbol node, and a position
        // address must still work for it — that is most of what a caller coming from the LSP tool is
        // pointing at. The name is read off the line, which is textual and therefore always available.
        var name = IdentifierAt(path, address.Line, address.Column);

        return new ResolvedSymbol(
            uri,
            position,
            new SymbolMatch(
                name,
                name,
                "unknown",
                relative,
                address.Line,
                address.Column,
                address.Line,
                address.Column + Math.Max(name.Length, 1)));
    }

    private static async Task<IReadOnlyList<ResolvedSymbol>> ByNameAsync(
        RoslynToolContext context,
        SymbolAddress address,
        string? kind,
        IReadOnlySet<int>? kinds,
        CancellationToken cancellationToken)
    {
        var simple = address.SimpleName;
        var symbols = await context.Engine.WorkspaceSymbolAsync(simple, cancellationToken).ConfigureAwait(false);

        var parent = ParentSegment(address.Name!);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var matches = new List<(SymbolInformation Symbol, ResolvedSymbol Resolved)>();

        foreach (var symbol in symbols)
        {
            // workspace/symbol is a fuzzy search: asking for Circle also offers CircleBuffer.
            if (!string.Equals(symbol.Name, simple, StringComparison.Ordinal))
            {
                continue;
            }

            if (parent is not null && !ContainerNames(symbol.ContainerName, parent))
            {
                continue;
            }

            if (!KindMatches(symbol, kind, kinds))
            {
                continue;
            }

            if (context.RelativeOrNull(symbol.Location.Uri) is not { } relative)
            {
                // Outside the workspace: a decompiled metadata source (C25), which nothing here can
                // navigate to usefully and nothing here may write to.
                continue;
            }

            // C24: a multi-targeted project answers once per TFM for some requests. De-duplicate by
            // where the symbol actually is, which is the only thing that differs between them.
            var key = string.Create(
                CultureInfo.InvariantCulture,
                $"{relative}:{symbol.Location.Range.Start.Line}:{symbol.Location.Range.Start.Character}");

            if (!seen.Add(key))
            {
                continue;
            }

            matches.Add((symbol, new ResolvedSymbol(
                symbol.Location.Uri,
                symbol.Location.Range.Start,
                new SymbolMatch(
                    symbol.Name,
                    FullNameOf(symbol),
                    KindName(symbol.Kind),
                    relative,
                    symbol.Location.Range.Start.OneBasedLine,
                    symbol.Location.Range.Start.OneBasedColumn,
                    symbol.Location.Range.End.OneBasedLine,
                    symbol.Location.Range.End.OneBasedColumn,
                    symbol.ContainerName))));
        }

        // Type.Type is how a constructor is written, so an address spelled that way asked for the
        // constructors — even when the type's own container text also contains the qualifier, as it
        // does in a project named after the type.
        if (!string.Equals(parent, simple, StringComparison.Ordinal))
        {
            DropOwnConstructors(matches);
        }

        return matches.ConvertAll(static match => match.Resolved);
    }

    /// <summary>
    /// Whether a <c>workspace/symbol</c> entry passes a tool's kind filters.
    /// </summary>
    /// <param name="symbol">The entry.</param>
    /// <param name="kind">The caller's <c>kind</c> word, if any; <c>constructor</c> is recognised
    /// by <see cref="IsConstructor"/>, because Roslyn never sends the kind the word names.</param>
    /// <param name="kinds">The wire kinds a tool accepts at all, if it restricts them.</param>
    private static bool KindMatches(SymbolInformation symbol, string? kind, IReadOnlySet<int>? kinds)
    {
        if (kinds is not null && !kinds.Contains(symbol.Kind))
        {
            return false;
        }

        if (kind is null)
        {
            return true;
        }

        return string.Equals(kind, ConstructorKindName, StringComparison.OrdinalIgnoreCase)
            ? IsConstructor(symbol)
            : string.Equals(KindName(symbol.Kind), kind, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Removes every constructor whose own type is also a candidate, so that a type's name means the
    /// type (D63).
    /// </summary>
    /// <remarks>
    /// A constructor is linked to its type by name and outer types, the only identity the container
    /// text carries — <c>in Outer&lt;T&gt;.Box (project …)</c> for a constructor of the nested
    /// <c>Box</c>, whose own container is <c>in Outer&lt;T&gt; (project …)</c>. Namespaces are in
    /// neither, so two types of one name in two namespaces both survive, and the caller is still asked
    /// to pick one. A constructor of a type that is not a candidate is a rival like any other symbol.
    /// </remarks>
    /// <param name="matches">The candidates, in the order they were found.</param>
    private static void DropOwnConstructors(List<(SymbolInformation Symbol, ResolvedSymbol Resolved)> matches)
    {
        HashSet<string>? types = null;

        foreach (var (symbol, _) in matches)
        {
            if (TypeKinds.Contains(symbol.Kind))
            {
                (types ??= new HashSet<string>(StringComparer.Ordinal)).Add(QualifiedTypeName(symbol));
            }
        }

        if (types is null)
        {
            return;
        }

        matches.RemoveAll(match =>
            IsConstructor(match.Symbol)
            && DeclaringTypeOf(match.Symbol.ContainerName) is { } declaring
            && types.Contains(WithoutTypeParameters(declaring)));
    }

    /// <summary>
    /// Whether a <c>workspace/symbol</c> entry is a constructor, static ones included.
    /// </summary>
    /// <remarks>
    /// Roslyn indexes a constructor as <c>DeclaredSymbolInfoKind.Constructor</c> under its type's
    /// name (<c>CSharpDeclaredSymbolInfoFactoryService</c>), and <c>GetItemKind</c> reports that as a
    /// <c>Method</c>, so it reaches the wire as <c>SymbolKind.Method</c> (6) and never as
    /// <c>Constructor</c> (9) — see <see cref="TypeKinds"/> for the files. It is recognised by what C#
    /// guarantees instead: a method named after its declaring type is a constructor, because any other
    /// member of that name is CS0542. A finalizer is never a candidate: the index has no entry for one.
    /// </remarks>
    /// <param name="symbol">The entry.</param>
    private static bool IsConstructor(SymbolInformation symbol)
    {
        if (symbol.Kind == ConstructorKind)
        {
            return true;
        }

        if (symbol.Kind != MethodKind || DeclaringTypeOf(symbol.ContainerName) is not { } declaring)
        {
            return false;
        }

        var plain = WithoutTypeParameters(declaring);
        var lastDot = plain.LastIndexOf('.');
        return string.Equals(lastDot >= 0 ? plain[(lastDot + 1)..] : plain, symbol.Name, StringComparison.Ordinal);
    }

    /// <summary>
    /// A type's name with its outer types, spelled the way its constructor's container spells its
    /// declaring type: <c>Outer.Box</c> for a nested type, <c>Box</c> for a top-level one.
    /// </summary>
    /// <param name="type">A type's entry.</param>
    private static string QualifiedTypeName(SymbolInformation type) =>
        DeclaringTypeOf(type.ContainerName) is { } outer
            ? WithoutTypeParameters(outer) + "." + type.Name
            : type.Name;

    /// <summary>
    /// The declaring type a member's container text names, as Roslyn wrote it, or
    /// <see langword="null"/> when the container names none.
    /// </summary>
    /// <remarks>
    /// <c>Outer&lt;T&gt;.Box</c> out of <c>in Outer&lt;T&gt;.Box (project Core (net10.0))</c>. The
    /// text is Roslyn's <c>in {0} (project {1})</c> around <c>CSharpSyntaxFacts.GetDisplayName</c>
    /// with <c>IncludeTypeParameters</c> (<c>RoslynNavigateToItem.ComputeAdditionalInformation</c>),
    /// so a type parameter list can hold a space — <c>Pair&lt;TKey, TValue&gt;</c> — and the name ends
    /// at the first space outside angle brackets. A top-level type's container, <c>project …</c> or a
    /// partial one's <c>File.cs - …</c>, names no type.
    /// </remarks>
    /// <param name="container">Roslyn's container text.</param>
    private static string? DeclaringTypeOf(string? container)
    {
        if (container is null || !container.StartsWith(MemberContainerPrefix, StringComparison.Ordinal))
        {
            return null;
        }

        var start = MemberContainerPrefix.Length;
        var end = container.Length;
        var depth = 0;

        for (var index = start; index < container.Length; index++)
        {
            var character = container[index];

            if (character == '<')
            {
                depth++;
            }
            else if (character == '>')
            {
                depth--;
            }
            else if (character == ' ' && depth == 0)
            {
                end = index;
                break;
            }
        }

        return end > start ? container[start..end] : null;
    }

    /// <summary>
    /// A display name without its type parameter lists: <c>Outer.Box</c> for
    /// <c>Outer&lt;T&gt;.Box&lt;U&gt;</c>, because a type's own name never carries them.
    /// </summary>
    /// <param name="name">The display name.</param>
    private static string WithoutTypeParameters(string name)
    {
        if (!name.Contains('<', StringComparison.Ordinal))
        {
            return name;
        }

        var builder = new StringBuilder(name.Length);
        var depth = 0;

        foreach (var character in name)
        {
            if (character == '<')
            {
                depth++;
            }
            else if (character == '>')
            {
                depth--;
            }
            else if (depth == 0)
            {
                builder.Append(character);
            }
        }

        return builder.ToString();
    }

    /// <summary>
    /// The innermost document symbol whose whole range contains a position, or <see langword="null"/>
    /// when none does.
    /// </summary>
    /// <param name="symbols">The document's symbol tree.</param>
    /// <param name="position">The zero-based position.</param>
    internal static DocumentSymbolNode? InnermostAt(IReadOnlyList<DocumentSymbolNode> symbols, LspPosition position)
    {
        ArgumentNullException.ThrowIfNull(symbols);
        ArgumentNullException.ThrowIfNull(position);

        DocumentSymbolNode? best = null;

        foreach (var symbol in symbols)
        {
            if (!Contains(symbol.Range, position))
            {
                continue;
            }

            best = symbol;

            if (symbol.Children is { Length: > 0 } children && InnermostAt(children, position) is { } deeper)
            {
                best = deeper;
            }

            break;
        }

        return best;
    }

    /// <summary>Whether a range contains a position, with the end treated as inclusive.</summary>
    /// <param name="range">The range.</param>
    /// <param name="position">The position.</param>
    internal static bool Contains(LspRange range, LspPosition position)
    {
        ArgumentNullException.ThrowIfNull(range);
        ArgumentNullException.ThrowIfNull(position);

        var afterStart = position.Line > range.Start.Line
            || (position.Line == range.Start.Line && position.Character >= range.Start.Character);

        var beforeEnd = position.Line < range.End.Line
            || (position.Line == range.End.Line && position.Character <= range.End.Character);

        return afterStart && beforeEnd;
    }

    /// <summary>
    /// The LSP <c>SymbolKind</c> number as the word a model reads and can filter on.
    /// </summary>
    /// <param name="kind">The wire number.</param>
    internal static string KindName(int kind) => kind switch
    {
        1 => "file",
        2 => "module",
        3 => "namespace",
        4 => "package",
        5 => "class",
        6 => "method",
        7 => "property",
        8 => "field",
        9 => "constructor",
        10 => "enum",
        11 => "interface",
        12 => "function",
        13 => "variable",
        14 => "constant",
        15 => "string",
        16 => "number",
        17 => "boolean",
        18 => "array",
        19 => "object",
        20 => "key",
        21 => "null",
        22 => "enumMember",
        23 => "struct",
        24 => "event",
        25 => "operator",
        26 => "typeParameter",
        _ => "unknown",
    };

    /// <summary>The LSP severity number as the word a model reads.</summary>
    /// <param name="severity">The wire number, 1-4.</param>
    internal static string SeverityName(int? severity) => severity switch
    {
        1 => "error",
        2 => "warning",
        3 => "information",
        4 => "hint",
        _ => "information",
    };

    /// <summary>The severity floor a <c>minSeverity</c> argument names, as an LSP number.</summary>
    /// <param name="minSeverity">error, warning, information or hint.</param>
    internal static int SeverityFloor(string? minSeverity) => minSeverity?.Trim().ToLowerInvariant() switch
    {
        "error" => 1,
        "warning" or null or "" => 2,
        "information" or "info" => 3,
        "hint" => 4,
        _ => throw new ArgumentException(
            $"minSeverity must be error, warning, information or hint, not '{minSeverity}'",
            nameof(minSeverity)),
    };

    /// <summary>
    /// The LSP tags on a diagnostic, with Roslyn's VS-private ones removed.
    /// </summary>
    /// <remarks>
    /// C16: the <c>tags</c> array mixes the specification's <c>Unnecessary</c> (1) and
    /// <c>Deprecated</c> (2) with values in the 2147483640-2147483645 range that mean something only
    /// inside Visual Studio. Forwarding those would put numbers with no meaning into a model's
    /// context.
    /// </remarks>
    /// <param name="tags">The wire tags.</param>
    internal static IReadOnlyList<string>? TagNames(int[]? tags)
    {
        if (tags is not { Length: > 0 })
        {
            return null;
        }

        var names = new List<string>(2);

        foreach (var tag in tags)
        {
            switch (tag)
            {
                case 1:
                    names.Add("unnecessary");
                    break;

                case 2:
                    names.Add("deprecated");
                    break;

                default:
                    break;
            }
        }

        return names.Count > 0 ? names : null;
    }

    /// <summary>
    /// One line of a file, trimmed, so a reference list is readable without opening anything.
    /// </summary>
    /// <param name="path">The absolute path.</param>
    /// <param name="oneBasedLine">The 1-based line number.</param>
    internal static string? ReadLineText(string path, int oneBasedLine)
    {
        try
        {
            var (text, _) = TextFileCodec.Read(path);
            var line = new TextOffsets(text).LineText(oneBasedLine - 1).Trim();
            return line.Length == 0 ? null : line;
        }
        catch (IOException)
        {
            // The line text is a convenience; a file that cannot be read right now must not turn a
            // successful search into a failure.
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string? ParentSegment(string name)
    {
        var lastDot = name.LastIndexOf('.');

        if (lastDot <= 0)
        {
            return null;
        }

        var head = name[..lastDot];
        var previousDot = head.LastIndexOf('.');
        return previousDot >= 0 ? head[(previousDot + 1)..] : head;
    }

    private static bool ContainerNames(string? container, string parent) =>
        container is not null && container.Contains(parent, StringComparison.Ordinal);

    private static string FullNameOf(SymbolInformation symbol) =>
        DeclaringTypeOf(symbol.ContainerName) is { } declaring ? declaring + "." + symbol.Name : symbol.Name;

    private static string IdentifierAt(string path, int oneBasedLine, int oneBasedColumn)
    {
        var line = ReadLineTextRaw(path, oneBasedLine);

        if (line is null)
        {
            return string.Empty;
        }

        var index = Math.Clamp(oneBasedColumn - 1, 0, Math.Max(0, line.Length - 1));

        if (line.Length == 0 || !IsIdentifier(line[index]))
        {
            return string.Empty;
        }

        var start = index;

        while (start > 0 && IsIdentifier(line[start - 1]))
        {
            start--;
        }

        var end = index;

        while (end + 1 < line.Length && IsIdentifier(line[end + 1]))
        {
            end++;
        }

        return line[start..(end + 1)];
    }

    private static string? ReadLineTextRaw(string path, int oneBasedLine)
    {
        try
        {
            var (text, _) = TextFileCodec.Read(path);
            return new TextOffsets(text).LineText(oneBasedLine - 1);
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

    private static bool IsIdentifier(char character) => char.IsLetterOrDigit(character) || character == '_';
}
