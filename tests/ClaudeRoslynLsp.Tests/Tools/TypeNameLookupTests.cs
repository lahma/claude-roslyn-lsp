using ClaudeRoslynLsp.Edits;
using ClaudeRoslynLsp.Mcp.Engine;
using ClaudeRoslynLsp.Mcp.Models;
using ClaudeRoslynLsp.Mcp.Tools;
using ClaudeRoslynLsp.Tests.Mcp;

using ModelContextProtocol;

using NUnit.Framework;

namespace ClaudeRoslynLsp.Tests.Tools;

/// <summary>
/// A type addressed by its name is the type, not its own constructor (D63).
/// </summary>
/// <remarks>
/// <para>
/// <c>workspace/symbol</c> answers a query for <c>EditCache</c> with the class <b>and</b> every
/// constructor it declares, because a constructor's name is its type's name. Roslyn indexes a
/// constructor as <c>DeclaredSymbolInfoKind.Constructor</c>, reports that as
/// <c>NavigateToItemKind.Method</c>, and the LSP handler turns that into <c>SymbolKind.Method</c>
/// (6), never <c>Constructor</c> (9) — <c>AbstractNavigateToSearchService.InProcess.GetItemKind</c>
/// and <c>ProtocolConversions.NavigateToKindToSymbolKind</c> in <c>dotnet/roslyn</c>. Its container
/// is the type itself, <c>in EditCache (project …)</c>, so the D63 suffix match keeps it. The 1.0.0
/// binary therefore refused <c>getTypeMembers("EditCache")</c>, <c>findReferences</c> and
/// <c>renameSymbol</c> on it as ambiguous — for every class with an explicit constructor.
/// </para>
/// <para>
/// The payloads are shaped as Roslyn sends them: the type's container is <c>project Core
/// (net10.0)</c> (S5), a member's is <c>in &lt;declaring type with its type parameters&gt; (project
/// …)</c> (<c>RoslynNavigateToItem.ComputeAdditionalInformation</c>, and
/// <c>CSharpSyntaxFacts.GetDisplayName</c> with <c>IncludeTypeParameters</c> for the type part).
/// </para>
/// </remarks>
public class TypeNameLookupTests
{
    /// <summary>A class with a static and an instance constructor, as a real file.</summary>
    private const string EditCacheSource =
        "namespace Core;\n"
        + "\n"
        + "internal sealed class EditCache\n"
        + "{\n"
        + "    private static readonly int Default;\n"
        + "\n"
        + "    static EditCache() => Default = 8;\n"
        + "\n"
        + "    internal EditCache(int size) => Size = size;\n"
        + "\n"
        + "    internal int Size { get; }\n"
        + "}\n";

    /// <summary>What Roslyn says a top-level type in project Core is in (S5).</summary>
    private const string CoreProject = "project Core (net10.0)";

    /// <summary>What Roslyn says a member of <c>EditCache</c> is in.</summary>
    private const string InEditCache = "in EditCache (project Core (net10.0))";

    /// <summary>The test's own cancellation, so a hung tool call is cancelled rather than waited on.</summary>
    private static CancellationToken Cancellation => TestContext.CurrentContext.CancellationToken;

    [Test]
    public async Task GetTypeMembersByNameListsTheClassRatherThanRefusingOverItsConstructors()
    {
        using var workspace = TempWorkspace.Create("lookup-type-members");
        var (context, _) = EditCacheWorkspace(workspace);

        var result = await SymbolTools.GetTypeMembersAsync(context, "EditCache", cancellationToken: Cancellation);

        Assert.That(result.Status, Is.EqualTo(ToolStatus.Ok));
        Assert.That(result.Type!.Kind, Is.EqualTo("class"));
        Assert.That(result.Type.Line, Is.EqualTo(3));
        Assert.That(result.Type.Column, Is.EqualTo(23));
        Assert.That(result.Members!.Select(member => member.Name), Is.EqualTo(["Default", "EditCache", "EditCache", "Size"]));
    }

    [Test]
    public async Task FindReferencesByNameAsksAboutTheClass()
    {
        using var workspace = TempWorkspace.Create("lookup-references");
        var (context, engine) = EditCacheWorkspace(workspace);

        var result = await SymbolTools.FindReferencesAsync(context, "EditCache", cancellationToken: Cancellation);

        Assert.That(result.Status, Is.EqualTo(ToolStatus.Ok));
        Assert.That(engine.ReferencesAt!.Range.Start, Is.EqualTo(Zero(2, 22)));
    }

    [Test]
    public async Task RenameSymbolByNameRenamesTheClass()
    {
        using var workspace = TempWorkspace.Create("lookup-rename");
        var (context, engine) = EditCacheWorkspace(workspace);
        var file = workspace.Path_("Core", "EditCache.cs");

        engine.RenameEdit = new WorkspaceEdit { DocumentChanges = [Change(file, 2, 22, 2, 31, "WriteCache")] };

        var result = await EditTools.RenameSymbolAsync(context, "EditCache", "WriteCache", preview: true, cancellationToken: Cancellation);

        Assert.That(result.Status, Is.EqualTo(ToolStatus.Ok));
        Assert.That(engine.RenameAt!.Range.Start, Is.EqualTo(Zero(2, 22)));
    }

    /// <summary>
    /// <c>resolveSymbol</c> lists every candidate, and a type's own constructors are not candidates for
    /// its name: they are reached as <c>EditCache.EditCache</c> or with <c>kind: constructor</c>.
    /// </summary>
    [Test]
    public async Task ResolveSymbolByNameReportsTheClassAlone()
    {
        using var workspace = TempWorkspace.Create("lookup-resolve");
        var (context, _) = EditCacheWorkspace(workspace);

        var result = await SymbolTools.ResolveSymbolAsync(context, "EditCache", cancellationToken: Cancellation);

        Assert.That(result.TotalCount, Is.EqualTo(1));
        Assert.That(result.Matches!.Single().Kind, Is.EqualTo("class"));
    }

    /// <summary>
    /// The advertised <c>kind: constructor</c> filter has to match what Roslyn sends, which is a
    /// method named after its declaring type. A method of that name in another type is not one.
    /// </summary>
    [Test]
    public async Task ResolveSymbolWithKindConstructorFindsTheConstructors()
    {
        using var workspace = TempWorkspace.Create("lookup-kind-constructor");
        var (context, engine) = EditCacheWorkspace(workspace);
        var factory = workspace.File_("Core/Factory.cs", "namespace Core;\n\ninternal static class Factory\n{\n    internal static object EditCache() => new();\n}\n");
        engine.Symbols.Add(Symbol("EditCache", 6, factory, 4, 27, 36, "in Factory (project Core (net10.0))"));

        var result = await SymbolTools.ResolveSymbolAsync(context, "EditCache", kind: "constructor", cancellationToken: Cancellation);

        Assert.That(result.Status, Is.EqualTo(ToolStatus.Ok));
        Assert.That(result.TotalCount, Is.EqualTo(2));
        Assert.That(result.Matches!.Select(match => match.FullName), Has.All.EqualTo("EditCache.EditCache"));
        Assert.That(result.Matches!.Select(match => match.Line), Is.EqualTo([7, 9]));

        // Case-insensitive, as every other kind is.
        var upper = await SymbolTools.ResolveSymbolAsync(context, "EditCache", kind: "Constructor", cancellationToken: Cancellation);
        Assert.That(upper.TotalCount, Is.EqualTo(2));
    }

    /// <summary>
    /// The 1.0.0 behaviour of an explicit <c>kind</c> is kept: Roslyn reports a constructor as a
    /// method, so <c>kind: method</c> still finds it, and the caller's kind wins over the type.
    /// </summary>
    [Test]
    public async Task AnExplicitKindStillWins()
    {
        using var workspace = TempWorkspace.Create("lookup-kind-method");
        var (context, _) = EditCacheWorkspace(workspace);

        var methods = await SymbolTools.ResolveSymbolAsync(context, "EditCache", kind: "method", cancellationToken: Cancellation);
        Assert.That(methods.TotalCount, Is.EqualTo(2));
        Assert.That(methods.Matches!.Select(match => match.Kind), Has.All.EqualTo("method"));

        var classes = await SymbolTools.ResolveSymbolAsync(context, "EditCache", kind: "class", cancellationToken: Cancellation);
        Assert.That(classes.TotalCount, Is.EqualTo(1));
    }

    /// <summary>
    /// <c>Type.Type</c> is how a constructor is named, so it means the constructors even when the
    /// type's own container text happens to contain the qualifier too.
    /// </summary>
    [Test]
    public async Task ATypeQualifiedNameAddressesItsConstructors()
    {
        using var workspace = TempWorkspace.Create("lookup-qualified");
        var (context, _) = EditCacheWorkspace(workspace);

        var resolved = await SymbolTools.ResolveSymbolAsync(context, "EditCache.EditCache", cancellationToken: Cancellation);

        Assert.That(resolved.TotalCount, Is.EqualTo(2));
        Assert.That(resolved.Matches!.Select(match => match.Line), Is.EqualTo([7, 9]));

        // A project named after the type puts the qualifier in the type's container as well; the
        // address still says "constructor", so it is not silently answered with the type.
        using var named = TempWorkspace.Create("lookup-qualified-project");
        var file = named.File_("Widget/Widget.cs", "namespace Widget;\n\npublic sealed class Widget\n{\n    public Widget() { }\n}\n");
        var (namedContext, namedEngine) = ToolTestHost.CreateContext(named);
        namedEngine.Symbols.Add(Symbol("Widget", 5, file, 2, 20, 26, "project Widget (net10.0)"));
        namedEngine.Symbols.Add(Symbol("Widget", 6, file, 4, 11, 17, "in Widget (project Widget (net10.0))"));

        var exception = await Assert.ThrowsAsync<McpException>(
            () => SymbolTools.FindReferencesAsync(namedContext, "Widget.Widget", cancellationToken: Cancellation));

        Assert.That(exception!.Message, Contains.Substring("Widget/Widget.cs:5:12").Using(StringComparison.Ordinal));
        Assert.That(namedEngine.Calls, Does.Not.Contain(nameof(FakeRoslynEngine.ReferencesAsync)));
    }

    /// <summary>
    /// Dropping a type's constructors must not hide a real ambiguity: two types of one name in two
    /// namespaces are still two candidates, and all three tools still refuse to pick one.
    /// </summary>
    [Test]
    public async Task TwoTypesOfOneNameAreStillRefused()
    {
        using var workspace = TempWorkspace.Create("lookup-two-types");
        var core = workspace.File_("Core/Widget.cs", "namespace Core;\n\npublic sealed class Widget\n{\n    public Widget() { }\n}\n");
        var app = workspace.File_("App/Widget.cs", "namespace App;\n\npublic sealed class Widget\n{\n    public Widget() { }\n}\n");

        var (context, engine) = ToolTestHost.CreateContext(workspace);
        engine.Symbols.Add(Symbol("Widget", 5, core, 2, 20, 26, CoreProject));
        engine.Symbols.Add(Symbol("Widget", 6, core, 4, 11, 17, "in Widget (project Core (net10.0))"));
        engine.Symbols.Add(Symbol("Widget", 5, app, 2, 20, 26, "project App (net10.0)"));
        engine.Symbols.Add(Symbol("Widget", 6, app, 4, 11, 17, "in Widget (project App (net10.0))"));

        engine.RenameEdit = new WorkspaceEdit { DocumentChanges = [Change(core, 2, 20, 2, 26, "Gadget")] };

        Func<Task>[] calls =
        [
            () => SymbolTools.GetTypeMembersAsync(context, "Widget", cancellationToken: Cancellation),
            () => SymbolTools.FindReferencesAsync(context, "Widget", cancellationToken: Cancellation),
            () => EditTools.RenameSymbolAsync(context, "Widget", "Gadget", preview: true, cancellationToken: Cancellation),
        ];

        foreach (var call in calls)
        {
            var exception = await Assert.ThrowsAsync<McpException>(async () => await call());

            Assert.That(exception!.Message, Contains.Substring("matched 2 candidates").Using(StringComparison.Ordinal));
            Assert.That(exception.Message, Contains.Substring("Core/Widget.cs:3:21").Using(StringComparison.Ordinal));
            Assert.That(exception.Message, Contains.Substring("App/Widget.cs:3:21").Using(StringComparison.Ordinal));
            Assert.That(exception.Message, !Contains.Substring("(method)").Using(StringComparison.Ordinal));
        }

        Assert.That(engine.Calls, Does.Not.Contain(nameof(FakeRoslynEngine.ReferencesAsync)));
        Assert.That(engine.Calls, Does.Not.Contain(nameof(FakeRoslynEngine.RenameAsync)));
    }

    /// <summary>
    /// A position means whatever is at it, so a constructor stays reachable that way, and a type
    /// addressed by position is unaffected.
    /// </summary>
    [Test]
    public async Task APositionAddressIsUnaffected()
    {
        using var workspace = TempWorkspace.Create("lookup-position");
        var (context, engine) = EditCacheWorkspace(workspace);

        var references = await SymbolTools.FindReferencesAsync(context, "Core/EditCache.cs:9:14", cancellationToken: Cancellation);

        Assert.That(references.Status, Is.EqualTo(ToolStatus.Ok));
        Assert.That(engine.ReferencesAt!.Range.Start, Is.EqualTo(Zero(8, 13)));

        var members = await SymbolTools.GetTypeMembersAsync(context, "Core/EditCache.cs:3:23", cancellationToken: Cancellation);

        Assert.That(members.Status, Is.EqualTo(ToolStatus.Ok));
        Assert.That(members.Type!.Kind, Is.EqualTo("class"));
        Assert.That(members.Members!, Has.Exactly(4).Items);

        // Neither call asked workspace/symbol anything: a position is not a name.
        Assert.That(engine.Calls, Has.None.StartsWith(nameof(FakeRoslynEngine.WorkspaceSymbolAsync)).Using(StringComparison.Ordinal));
    }

    /// <summary>
    /// <c>getTypeMembers</c> considers types only, so a method of the same name in another type is
    /// not a rival, and a name that is no type is reported as exactly that.
    /// </summary>
    [Test]
    public async Task GetTypeMembersConsidersTypesOnly()
    {
        using var workspace = TempWorkspace.Create("lookup-types-only");
        var type = workspace.File_("Core/Run.cs", "namespace Core;\n\npublic sealed class Run\n{\n    public int Count { get; }\n}\n");
        var method = workspace.File_("Core/Job.cs", "namespace Core;\n\npublic sealed class Job\n{\n    public void Run() { }\n}\n");

        var (context, engine) = ToolTestHost.CreateContext(workspace);
        engine.Symbols.Add(Symbol("Run", 5, type, 2, 20, 23, CoreProject));
        engine.Symbols.Add(Symbol("Run", 6, method, 4, 16, 19, "in Job (project Core (net10.0))"));
        engine.Symbols.Add(Symbol("Count", 7, type, 4, 15, 20, "in Run (project Core (net10.0))"));
        engine.DocumentSymbols[WorkspacePathGuard.ToUri(type)] =
        [
            Node("Run", 5, (2, 0), (5, 1), (2, 20), (2, 23), Node("Count", 7, (4, 4), (4, 29), (4, 15), (4, 20))),
        ];

        var result = await SymbolTools.GetTypeMembersAsync(context, "Run", cancellationToken: Cancellation);

        Assert.That(result.Status, Is.EqualTo(ToolStatus.Ok));
        Assert.That(result.Type!.Path, Is.EqualTo("Core/Run.cs"));
        Assert.That(result.Members!.Select(member => member.Name), Is.EqualTo(["Count"]));

        var exception = await Assert.ThrowsAsync<McpException>(
            () => SymbolTools.GetTypeMembersAsync(context, "Count", cancellationToken: Cancellation));

        Assert.That(exception!.Message, Contains.Substring("no type named 'Count'").Using(StringComparison.Ordinal));
    }

    /// <summary>
    /// Every kind Roslyn reports a type as: a record arrives as a class and a record struct as a
    /// struct, a delegate as a function (<c>NavigateToKindToSymbolKind</c>), a Visual Basic module as
    /// a module.
    /// </summary>
    [TestCase(5)]
    [TestCase(10)]
    [TestCase(11)]
    [TestCase(12)]
    [TestCase(23)]
    [TestCase(2)]
    public async Task GetTypeMembersAcceptsEveryKindATypeArrivesAs(int kind)
    {
        using var workspace = TempWorkspace.Create("lookup-type-kinds");
        var file = workspace.File_("Core/Shape.cs", "namespace Core;\n\npublic sealed class Shape\n{\n}\n");

        var (context, engine) = ToolTestHost.CreateContext(workspace);
        engine.Symbols.Add(Symbol("Shape", kind, file, 2, 20, 25, CoreProject));
        engine.Symbols.Add(Symbol("Shape", 8, file, 0, 0, 5, "in Other (project Core (net10.0))"));
        engine.DocumentSymbols[WorkspacePathGuard.ToUri(file)] = [Node("Shape", kind, (2, 0), (4, 1), (2, 20), (2, 25))];

        var result = await SymbolTools.GetTypeMembersAsync(context, "Shape", cancellationToken: Cancellation);

        Assert.That(result.Status, Is.EqualTo(ToolStatus.Ok));
        Assert.That(result.Type!.Line, Is.EqualTo(3));
    }

    /// <summary>
    /// The declaring type is read out of the container text, which carries its type parameters and
    /// its outer types: a constructor of a nested or a generic type is still its type's.
    /// </summary>
    [TestCase("in Outer<T> (project Core (net10.0))", "in Outer<T>.Box (project Core (net10.0))", "Outer<T>.Box.Box")]
    [TestCase(CoreProject, "in Box<TKey, TValue> (project Core (net10.0))", "Box<TKey, TValue>.Box")]
    [TestCase("in Outer<TOuter> (project Core (net10.0))", "in Outer<TOuter>.Box<T> (project Core (net10.0))", "Outer<TOuter>.Box<T>.Box")]
    public async Task ANestedOrGenericTypeStillWinsOverItsConstructor(string typeContainer, string constructorContainer, string constructorFullName)
    {
        using var workspace = TempWorkspace.Create("lookup-generic");
        var file = workspace.File_("Core/Box.cs", "namespace Core;\n\npublic sealed class Box\n{\n    public Box() { }\n}\n");

        var (context, engine) = ToolTestHost.CreateContext(workspace);
        engine.Symbols.Add(Symbol("Box", 5, file, 2, 20, 23, typeContainer));
        engine.Symbols.Add(Symbol("Box", 6, file, 4, 11, 14, constructorContainer));

        await SymbolTools.FindReferencesAsync(context, "Box", cancellationToken: Cancellation);
        Assert.That(engine.ReferencesAt!.Range.Start, Is.EqualTo(Zero(2, 20)));

        var constructors = await SymbolTools.ResolveSymbolAsync(context, "Box", kind: "constructor", cancellationToken: Cancellation);
        Assert.That(constructors.Matches!.Single().FullName, Is.EqualTo(constructorFullName));
    }

    /// <summary>
    /// A constructor is dropped only for its <em>own</em> type: the constructor of <c>Outer.Box</c>
    /// is still a rival of a top-level <c>Box</c> when <c>Outer.Box</c> itself is not a candidate.
    /// </summary>
    [Test]
    public async Task AConstructorOfAnotherTypeIsNotDropped()
    {
        using var workspace = TempWorkspace.Create("lookup-other-constructor");
        var file = workspace.File_("Core/Box.cs", "namespace Core;\n\npublic sealed class Box\n{\n}\n");
        var other = workspace.File_("Core/Outer.cs", "namespace Core;\n\npublic sealed class Outer\n{\n    public sealed class Box\n    {\n        public Box() { }\n    }\n}\n");

        var (context, engine) = ToolTestHost.CreateContext(workspace);
        engine.Symbols.Add(Symbol("Box", 5, file, 2, 20, 23, CoreProject));
        engine.Symbols.Add(Symbol("Box", 6, other, 6, 15, 18, "in Outer.Box (project Core (net10.0))"));

        var resolved = await SymbolTools.ResolveSymbolAsync(context, "Box", cancellationToken: Cancellation);

        Assert.That(resolved.TotalCount, Is.EqualTo(2));
    }

    /// <summary>
    /// The class, its static constructor, its instance constructor, a static field and a property,
    /// with <c>workspace/symbol</c> and <c>textDocument/documentSymbol</c> answering as Roslyn does.
    /// </summary>
    /// <param name="workspace">The workspace to write <c>Core/EditCache.cs</c> into.</param>
    private static (RoslynToolContext Context, FakeRoslynEngine Engine) EditCacheWorkspace(TempWorkspace workspace)
    {
        var file = workspace.File_("Core/EditCache.cs", EditCacheSource);
        var (context, engine) = ToolTestHost.CreateContext(workspace);

        // The order Roslyn's search returns them in is not contractual; the type is put last so a
        // lookup that kept the first match would pick a constructor.
        engine.Symbols.Add(Symbol("EditCache", 6, file, 6, 11, 20, InEditCache));
        engine.Symbols.Add(Symbol("EditCache", 6, file, 8, 13, 22, InEditCache));
        engine.Symbols.Add(Symbol("Size", 7, file, 10, 17, 21, InEditCache));
        engine.Symbols.Add(Symbol("EditCache", 5, file, 2, 22, 31, CoreProject));

        engine.DocumentSymbols[WorkspacePathGuard.ToUri(file)] =
        [
            Node(
                "EditCache",
                5,
                (2, 0),
                (11, 1),
                (2, 22),
                (2, 31),
                Node("Default", 8, (4, 4), (4, 40), (4, 32), (4, 39)),
                Node("EditCache", 6, (6, 4), (6, 38), (6, 11), (6, 20)),
                Node("EditCache", 6, (8, 4), (8, 48), (8, 13), (8, 22)),
                Node("Size", 7, (10, 4), (10, 30), (10, 17), (10, 21))),
        ];

        return (context, engine);
    }

    private static LspPosition Zero(int line, int character) => new() { Line = line, Character = character };

    private static DocumentSymbolNode Node(
        string name,
        int kind,
        (int Line, int Character) start,
        (int Line, int Character) end,
        (int Line, int Character) selectionStart,
        (int Line, int Character) selectionEnd,
        params DocumentSymbolNode[] children) =>
        new()
        {
            Name = name,
            Kind = kind,
            Range = new LspRange { Start = Zero(start.Line, start.Character), End = Zero(end.Line, end.Character) },
            SelectionRange = new LspRange
            {
                Start = Zero(selectionStart.Line, selectionStart.Character),
                End = Zero(selectionEnd.Line, selectionEnd.Character),
            },
            Children = children.Length > 0 ? children : null,
        };

    private static SymbolInformation Symbol(
        string name,
        int kind,
        string path,
        int line,
        int character,
        int endCharacter,
        string container) =>
        new()
        {
            Name = name,
            Kind = kind,
            ContainerName = container,
            Location = new LspLocation
            {
                Uri = WorkspacePathGuard.ToUri(path),
                Range = new LspRange { Start = Zero(line, character), End = Zero(line, endCharacter) },
            },
        };

    private static DocumentChange Change(
        string path,
        int line,
        int character,
        int endLine,
        int endCharacter,
        string newText) =>
        new()
        {
            TextDocument = new OptionalVersionedTextDocumentIdentifier { Uri = WorkspacePathGuard.ToUri(path) },
            Edits =
            [
                new LspTextEdit
                {
                    Range = new LspRange { Start = Zero(line, character), End = Zero(endLine, endCharacter) },
                    NewText = newText,
                },
            ],
        };
}
