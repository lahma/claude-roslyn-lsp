using ClaudeRoslynLsp.Edits;
using ClaudeRoslynLsp.Mcp.Engine;
using ClaudeRoslynLsp.Mcp.Models;
using ClaudeRoslynLsp.Mcp.Tools;

using NUnit.Framework;

namespace ClaudeRoslynLsp.Tests.Tools;

/// <summary>
/// <c>findImplementations</c> (D119), against a scriptable engine that answers the way the pinned
/// server does.
/// </summary>
/// <remarks>
/// <para>
/// Every implementation payload here has Roslyn's shape, which is not a reference's: a zero-length
/// range at the start of each declaration's name, one location per declaration of a partial type, a
/// source-generated part under a URI that is not a file at all, one copy per target framework of a
/// multi-targeted project, and — when nothing implements, overrides or derives from the symbol — the
/// symbol's own declaration instead of an empty list (C68, read off <c>FindImplementationsHandler.cs</c>
/// and <c>AbstractFindUsagesService_FindImplementations.cs</c> in <c>dotnet/roslyn</c>).
/// </para>
/// <para>
/// The names and lines are this repository's own evidence from 2026-11-28 (task srn3), cut down:
/// <c>IRoslynEngine</c> answered with its three implementing types and a
/// <c>roslyn-source-generated</c> part of one of them, and <c>IShape</c> in the fixture with its two.
/// </para>
/// </remarks>
public class FindImplementationsTests
{
    private const string IShapeSource = "namespace Core;\n\npublic interface IShape\n{\n    double Area();\n}\n";

    private const string SquareSource =
        "namespace Core;\n\npublic sealed class Square : IShape\n{\n    public double Area() => 4;\n}\n";

    private const string CircleSource =
        "using System;\n\nnamespace Core;\n\npublic sealed class Circle : IShape\n{\n    public double Area() => Math.PI;\n}\n";

    /// <summary>
    /// The part of a partial class a source generator wrote, as Roslyn addresses it: not a file, and
    /// nothing a model can open or this server may write.
    /// </summary>
    private const string SourceGeneratedUri =
        "roslyn-source-generated://7c9e6679-7425-40de-944b-e07fc1f90ae7/LoggerMessage.g.cs"
        + "?assemblyName=ClaudeRoslynLsp&typeName=Microsoft.Gen.Logging.LoggerMessageGenerator&hintName=LoggerMessage.g.cs";

    /// <summary>A decompiled metadata file (C25): a real path, outside the workspace.</summary>
    private const string MetadataUri =
        "file:///C:/Users/someone/AppData/Local/Temp/MetadataAsSource/5f0e/DecompilationMetadataAsSourceFileProvider/9a1b/Stream.cs";

    private static CancellationToken Cancellation => TestContext.CurrentContext.CancellationToken;

    /// <summary>
    /// An interface answers with the types that implement it, in path order, each with the line that
    /// shows the base list and a range that covers the type's name rather than none of it.
    /// </summary>
    [Test]
    public async Task AnInterfaceAnswersWithTheTypesThatImplementIt()
    {
        using var workspace = TempWorkspace.Create("impl-interface");
        var shape = workspace.File_("Core/IShape.cs", IShapeSource);
        var square = workspace.File_("Core/Square.cs", SquareSource);
        var circle = workspace.File_("Core/Circle.cs", CircleSource);

        var (context, engine) = ToolTestHost.CreateContext(workspace);
        engine.Symbols.Add(Symbol("IShape", 11, shape, line: 2, character: 17, "project Core (net10.0)"));

        // In the order the fixture's Roslyn sent them, Square first.
        engine.Implementations.Add(At(square, line: 2, character: 20));
        engine.Implementations.Add(At(circle, line: 4, character: 20));

        var result = await SymbolTools.FindImplementationsAsync(context, "IShape", cancellationToken: Cancellation);

        Assert.That(result.Status, Is.EqualTo(ToolStatus.Ok));
        Assert.That(result.Symbol!.Kind, Is.EqualTo("interface"));
        Assert.That(result.Symbol.Path, Is.EqualTo("Core/IShape.cs"));
        Assert.That(result.TotalCount, Is.EqualTo(2));
        Assert.That(result.Offset, Is.Zero);
        Assert.That(result.HasMore, Is.False);
        Assert.That(result.Note, Is.Null);

        // Asked at the interface's own name, where the name lookup put it.
        Assert.That(engine.ImplementationsAt!.Uri, Is.EqualTo(WorkspacePathGuard.ToUri(shape)));
        Assert.That(engine.ImplementationsAt.Range.Start, Is.EqualTo(new LspPosition { Line = 2, Character = 17 }));

        Assert.That(
            result.Implementations,
            Is.EqualTo(new[]
            {
                new ReferenceMatch("Core/Circle.cs", 5, 21, 5, 27, "public sealed class Circle : IShape"),
                new ReferenceMatch("Core/Square.cs", 3, 21, 3, 27, "public sealed class Square : IShape"),
            }));
    }

    /// <summary>
    /// An interface member answers with the members that implement it — the three a change to it has
    /// to touch, rather than the twenty-nine places <c>findReferences</c> lists them among.
    /// </summary>
    [Test]
    public async Task AnInterfaceMemberAnswersWithTheMembersThatImplementIt()
    {
        using var workspace = TempWorkspace.Create("impl-member");
        var shape = workspace.File_("Core/IShape.cs", IShapeSource);
        var square = workspace.File_("Core/Square.cs", SquareSource);
        var circle = workspace.File_("Core/Circle.cs", CircleSource);

        var (context, engine) = ToolTestHost.CreateContext(workspace);
        engine.Symbols.Add(Symbol("Area", 6, shape, line: 4, character: 11, "in IShape (project Core (net10.0))"));
        engine.Symbols.Add(Symbol("Area", 6, square, line: 4, character: 18, "in Square (project Core (net10.0))"));
        engine.Symbols.Add(Symbol("Area", 6, circle, line: 6, character: 18, "in Circle (project Core (net10.0))"));

        engine.Implementations.Add(At(square, line: 4, character: 18));
        engine.Implementations.Add(At(circle, line: 6, character: 18));

        var result = await SymbolTools.FindImplementationsAsync(context, "IShape.Area", cancellationToken: Cancellation);

        Assert.That(result.Symbol!.FullName, Is.EqualTo("IShape.Area"));
        Assert.That(engine.ImplementationsAt!.Range.Start, Is.EqualTo(new LspPosition { Line = 4, Character = 11 }));

        Assert.That(
            result.Implementations,
            Is.EqualTo(new[]
            {
                new ReferenceMatch("Core/Circle.cs", 7, 19, 7, 23, "public double Area() => Math.PI;"),
                new ReferenceMatch("Core/Square.cs", 5, 19, 5, 23, "public double Area() => 4;"),
            }));
    }

    /// <summary>
    /// A class answers with every class derived from it, transitively — the grandchild too, because a
    /// change to a virtual member reaches it as well.
    /// </summary>
    [Test]
    public async Task AClassAnswersWithTheClassesDerivedFromIt()
    {
        using var workspace = TempWorkspace.Create("impl-derived");
        var shape = workspace.File_("Core/Shape.cs", "namespace Core;\n\npublic abstract class Shape\n{\n}\n");
        var circle = workspace.File_(
            "Core/Circle.cs",
            "namespace Core;\n\npublic class Circle : Shape\n{\n}\n\npublic sealed class Disc : Circle\n{\n}\n");

        var (context, engine) = ToolTestHost.CreateContext(workspace);
        engine.Symbols.Add(Symbol("Shape", 5, shape, line: 2, character: 22, "project Core (net10.0)"));

        engine.Implementations.Add(At(circle, line: 6, character: 20));
        engine.Implementations.Add(At(circle, line: 2, character: 13));

        var result = await SymbolTools.FindImplementationsAsync(context, "Shape", cancellationToken: Cancellation);

        Assert.That(result.Symbol!.Kind, Is.EqualTo("class"));
        Assert.That(
            result.Implementations,
            Is.EqualTo(new[]
            {
                new ReferenceMatch("Core/Circle.cs", 3, 14, 3, 20, "public class Circle : Shape"),
                new ReferenceMatch("Core/Circle.cs", 7, 21, 7, 25, "public sealed class Disc : Circle"),
            }));
    }

    /// <summary>
    /// A part a source generator wrote and a type in a referenced assembly are not places in the
    /// workspace: neither can be opened by the model nor written by this server, so neither is
    /// listed, and neither is counted.
    /// </summary>
    [Test]
    public async Task ALocationOutsideTheWorkspaceIsDropped()
    {
        using var workspace = TempWorkspace.Create("impl-outside");
        var engineFile = workspace.File_("Mcp/IRoslynEngine.cs", "namespace Mcp;\n\ninternal interface IRoslynEngine\n{\n}\n");
        var owned = workspace.File_("Mcp/OwnedRoslynEngine.cs", "namespace Mcp;\n\ninternal sealed partial class OwnedRoslynEngine : IRoslynEngine\n{\n}\n");
        var notWired = workspace.File_("Mcp/NotWiredRoslynEngine.cs", "namespace Mcp;\n\ninternal sealed class NotWiredRoslynEngine : IRoslynEngine\n{\n}\n");

        var (context, engine) = ToolTestHost.CreateContext(workspace);
        engine.Symbols.Add(Symbol("IRoslynEngine", 11, engineFile, line: 2, character: 19, "project Core (net10.0)"));

        engine.Implementations.Add(At(notWired, line: 2, character: 22));
        engine.Implementations.Add(new LspLocation { Uri = SourceGeneratedUri, Range = LspRange.At(new LspPosition { Line = 9, Character = 25 }) });
        engine.Implementations.Add(At(owned, line: 2, character: 30));
        engine.Implementations.Add(new LspLocation { Uri = MetadataUri, Range = LspRange.At(new LspPosition { Line = 12, Character = 22 }) });

        var result = await SymbolTools.FindImplementationsAsync(context, "IRoslynEngine", cancellationToken: Cancellation);

        Assert.That(result.TotalCount, Is.EqualTo(2));
        Assert.That(
            result.Implementations!.Select(implementation => implementation.Path),
            Is.EqualTo(["Mcp/NotWiredRoslynEngine.cs", "Mcp/OwnedRoslynEngine.cs"]));
        Assert.That(result.Note, Is.Null);
    }

    /// <summary>
    /// When everything Roslyn found is outside the workspace, an empty list on its own would say that
    /// nothing implements the symbol — which is the confidently-wrong answer this product exists to
    /// remove — so the note says where they all were.
    /// </summary>
    [Test]
    public async Task AnAnswerEntirelyOutsideTheWorkspaceSaysSo()
    {
        using var workspace = TempWorkspace.Create("impl-all-outside");
        var file = workspace.File_("Core/Disposer.cs", "namespace Core;\n\npublic interface IDisposer\n{\n}\n");

        var (context, engine) = ToolTestHost.CreateContext(workspace);
        engine.Symbols.Add(Symbol("IDisposer", 11, file, line: 2, character: 17, "project Core (net10.0)"));
        engine.Implementations.Add(new LspLocation { Uri = MetadataUri, Range = LspRange.At(new LspPosition { Line = 12, Character = 22 }) });

        var result = await SymbolTools.FindImplementationsAsync(context, "IDisposer", cancellationToken: Cancellation);

        Assert.That(result.Status, Is.EqualTo(ToolStatus.Ok));
        Assert.That(result.TotalCount, Is.Zero);
        Assert.That(result.Implementations, Is.Empty);
        Assert.That(result.Note, Contains.Substring("outside the workspace").Using(StringComparison.Ordinal));
    }

    /// <summary>
    /// C24's duplicates, on this request too: a multi-targeted project answers once per target
    /// framework, and a list that showed each implementation twice would double the work a model
    /// believes a change costs.
    /// </summary>
    [Test]
    public async Task TargetFrameworkDuplicatesAreFolded()
    {
        using var workspace = TempWorkspace.Create("impl-tfm");
        var shape = workspace.File_("Core/IShape.cs", IShapeSource);
        var square = workspace.File_("Core/Square.cs", SquareSource);
        var circle = workspace.File_("Core/Circle.cs", CircleSource);

        var (context, engine) = ToolTestHost.CreateContext(workspace);
        engine.Symbols.Add(Symbol("IShape", 11, shape, line: 2, character: 17, "project Core (net10.0, netstandard2.0)"));

        engine.Implementations.Add(At(square, line: 2, character: 20));
        engine.Implementations.Add(At(circle, line: 4, character: 20));
        engine.Implementations.Add(At(square, line: 2, character: 20));
        engine.Implementations.Add(At(circle, line: 4, character: 20));

        var result = await SymbolTools.FindImplementationsAsync(context, "IShape", cancellationToken: Cancellation);

        Assert.That(result.TotalCount, Is.EqualTo(2));
        Assert.That(
            result.Implementations!.Select(implementation => implementation.Path),
            Is.EqualTo(["Core/Circle.cs", "Core/Square.cs"]));
    }

    /// <summary>
    /// Paged with the same two words and the same meaning as <c>findReferences</c>: the total is the
    /// whole answer, the offset is where this page starts, and <c>hasMore</c> says whether to ask again.
    /// </summary>
    [Test]
    public async Task ImplementationsArePagedLikeReferences()
    {
        using var workspace = TempWorkspace.Create("impl-paging");
        var shape = workspace.File_("Core/IShape.cs", IShapeSource);

        var (context, engine) = ToolTestHost.CreateContext(workspace);
        engine.Symbols.Add(Symbol("IShape", 11, shape, line: 2, character: 17, "project Core (net10.0)"));

        foreach (var name in new[] { "E", "C", "A", "D", "B" })
        {
            var file = workspace.File_($"Core/{name}.cs", $"namespace Core;\n\npublic sealed class {name} : IShape\n{{\n}}\n");
            engine.Implementations.Add(At(file, line: 2, character: 20));
        }

        var page = await SymbolTools.FindImplementationsAsync(
            context, "IShape", maxResults: 2, offset: 2, cancellationToken: Cancellation);

        Assert.That(page.TotalCount, Is.EqualTo(5));
        Assert.That(page.Offset, Is.EqualTo(2));
        Assert.That(page.HasMore, Is.True);
        Assert.That(page.Implementations!.Select(implementation => implementation.Path), Is.EqualTo(["Core/C.cs", "Core/D.cs"]));

        var last = await SymbolTools.FindImplementationsAsync(
            context, "IShape", maxResults: 2, offset: 4, cancellationToken: Cancellation);

        Assert.That(last.HasMore, Is.False);
        Assert.That(last.Implementations!.Select(implementation => implementation.Path), Is.EqualTo(["Core/E.cs"]));
    }

    /// <summary>
    /// Roslyn answers a symbol nothing implements, overrides or derives from with the symbol's own
    /// declaration — an override in a sealed class, a class nobody derives from — and a model reading
    /// one "implementation" would believe there was one. The note says which it is.
    /// </summary>
    [Test]
    public async Task TheSymbolsOwnDeclarationAloneIsCalledThat()
    {
        using var workspace = TempWorkspace.Create("impl-itself");
        var circle = workspace.File_("Core/Circle.cs", CircleSource);

        var (context, engine) = ToolTestHost.CreateContext(workspace);
        engine.Symbols.Add(Symbol("Area", 6, circle, line: 6, character: 18, "in Circle (project Core (net10.0))"));
        engine.Implementations.Add(At(circle, line: 6, character: 18));

        var result = await SymbolTools.FindImplementationsAsync(context, "Circle.Area", cancellationToken: Cancellation);

        Assert.That(result.TotalCount, Is.EqualTo(1));
        Assert.That(result.Implementations![0].Path, Is.EqualTo("Core/Circle.cs"));
        Assert.That(result.Implementations[0].Line, Is.EqualTo(7));
        Assert.That(result.Note, Contains.Substring("own declaration").Using(StringComparison.Ordinal));
    }

    /// <summary>An answer that names somewhere else is not the symbol's own, and carries no such note.</summary>
    [Test]
    public async Task AnImplementationElsewhereIsNotCalledTheSymbolsOwn()
    {
        using var workspace = TempWorkspace.Create("impl-not-itself");
        var shape = workspace.File_("Core/IShape.cs", IShapeSource);
        var circle = workspace.File_("Core/Circle.cs", CircleSource);

        var (context, engine) = ToolTestHost.CreateContext(workspace);
        engine.Symbols.Add(Symbol("Area", 6, shape, line: 4, character: 11, "in IShape (project Core (net10.0))"));

        // On the same line and column of another file: the path is part of the identity.
        engine.Implementations.Add(At(circle, line: 4, character: 11));

        var result = await SymbolTools.FindImplementationsAsync(context, "IShape.Area", cancellationToken: Cancellation);

        Assert.That(result.TotalCount, Is.EqualTo(1));
        Assert.That(result.Note, Is.Null);
    }

    private static SymbolInformation Symbol(string name, int kind, string path, int line, int character, string container) => new()
    {
        Name = name,
        Kind = kind,
        ContainerName = container,
        Location = new LspLocation
        {
            Uri = WorkspacePathGuard.ToUri(path),
            Range = new LspRange
            {
                Start = new LspPosition { Line = line, Character = character },
                End = new LspPosition { Line = line, Character = character + name.Length },
            },
        },
    };

    /// <summary>
    /// An implementation as Roslyn sends one: a zero-length range at the start of the declaration's
    /// name, because the handler navigates to a position rather than selecting a span
    /// (dotnet/roslyn#75418, <c>FindImplementationsHandler.cs</c>).
    /// </summary>
    private static LspLocation At(string path, int line, int character) => new()
    {
        Uri = WorkspacePathGuard.ToUri(path),
        Range = LspRange.At(new LspPosition { Line = line, Character = character }),
    };
}
