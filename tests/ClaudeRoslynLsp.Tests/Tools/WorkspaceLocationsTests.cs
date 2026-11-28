using ClaudeRoslynLsp.Edits;
using ClaudeRoslynLsp.Mcp.Engine;
using ClaudeRoslynLsp.Mcp.Models;
using ClaudeRoslynLsp.Mcp.Tools;

using NUnit.Framework;

namespace ClaudeRoslynLsp.Tests.Tools;

/// <summary>
/// The helper <c>findReferences</c> and <c>findImplementations</c> share: Roslyn's locations made into
/// what a model reads, once each, in order, with the source line beside each (D119).
/// </summary>
public class WorkspaceLocationsTests
{
    /// <summary>
    /// A page of a hundred references in one file used to read and decode that file a hundred times,
    /// once per line it quoted. A page now reads each of its files once, and only its own files.
    /// </summary>
    [Test]
    public void EachFileOfAPageIsReadOnce()
    {
        using var workspace = TempWorkspace.Create("locations-read-once");
        var first = workspace.File_("Core/A.cs", "class A\n{\n    void One() { }\n    void Two() { }\n}\n");
        var second = workspace.File_("Core/B.cs", "class B\n{\n    void Three() { }\n}\n");
        var guard = new WorkspacePathGuard(workspace.Root);

        var locations = WorkspaceLocations.Collect(
            guard,
            [Reference(first, 2, 9, 12), Reference(second, 2, 9, 14), Reference(first, 3, 9, 12), Reference(first, 0, 6, 7)]);

        var reads = new List<string>();
        var page = locations.Page(0, 100, path =>
        {
            reads.Add(path);
            return File.ReadAllText(path);
        });

        Assert.That(reads, Has.Count.EqualTo(2));
        Assert.That(reads, Is.Unique);
        Assert.That(page.Select(item => item.LineText), Is.EqualTo(["class A", "void One() { }", "void Two() { }", "void Three() { }"]));

        reads.Clear();
        locations.Page(3, 1, path =>
        {
            reads.Add(path);
            return File.ReadAllText(path);
        });

        Assert.That(reads.Select(Path.GetFileName), Is.EqualTo(["B.cs"]));
    }

    /// <summary>
    /// Roslyn sends an implementation as a zero-length range at the start of the declaration's name
    /// (C68), so the end is read off the line: the name that starts there, a verbatim one included.
    /// Where no name starts at the position the range is left as Roslyn sent it.
    /// </summary>
    [Test]
    public void AZeroLengthRangeIsWidenedToTheNameThatStartsThere()
    {
        using var workspace = TempWorkspace.Create("locations-widen");
        var file = workspace.File_("Core/Event.cs", "public sealed class @event : IShape\n{\n    public double Area() => 1;\n}\n");
        var guard = new WorkspacePathGuard(workspace.Root);

        var page = WorkspaceLocations
            .Collect(guard, [Point(file, 0, 20), Point(file, 2, 18), Point(file, 2, 22)])
            .Page(0, 100);

        Assert.That(page.Select(item => (item.Line, item.Column, item.EndLine, item.EndColumn)), Is.EqualTo(new[]
        {
            (1, 21, 1, 27),
            (3, 19, 3, 23),
            (3, 23, 3, 23),
        }));
    }

    /// <summary>A reference's range already covers its name, and is reported as Roslyn sent it.</summary>
    [Test]
    public void ARangeThatIsNotEmptyIsKept()
    {
        using var workspace = TempWorkspace.Create("locations-kept");
        var file = workspace.File_("Core/A.cs", "var total = Compute(left, right);\n");
        var guard = new WorkspacePathGuard(workspace.Root);

        var page = WorkspaceLocations.Collect(guard, [Reference(file, 0, 12, 15)]).Page(0, 100);

        Assert.That(page.Single(), Is.EqualTo(new ReferenceMatch("Core/A.cs", 1, 13, 1, 16, "var total = Compute(left, right);")));
    }

    /// <summary>
    /// The line is a convenience: a file that cannot be read leaves it out, and the range as Roslyn
    /// sent it, rather than failing a search that succeeded.
    /// </summary>
    [Test]
    public void AFileThatCannotBeReadLeavesTheLineOut()
    {
        using var workspace = TempWorkspace.Create("locations-unreadable");
        var guard = new WorkspacePathGuard(workspace.Root);

        var page = WorkspaceLocations
            .Collect(guard, [Point(workspace.Path_("Core", "Missing.cs"), 4, 20)])
            .Page(0, 100);

        Assert.That(page.Single(), Is.EqualTo(new ReferenceMatch("Core/Missing.cs", 5, 21, 5, 21)));
    }

    /// <summary>
    /// What is outside the workspace is not listed and not counted, but the count of it is kept: an
    /// answer made only of such places is not the same answer as no answer.
    /// </summary>
    [Test]
    public void WhatIsOutsideTheWorkspaceIsCountedButNotListed()
    {
        using var workspace = TempWorkspace.Create("locations-outside");
        var file = workspace.File_("Core/A.cs", "class A;\n");
        var guard = new WorkspacePathGuard(workspace.Root);

        var locations = WorkspaceLocations.Collect(
            guard,
            [
                Point(file, 0, 6),
                new LspLocation { Uri = "roslyn-source-generated://1/A.g.cs?hintName=A.g.cs", Range = new LspRange() },
                Point(Path.Combine(Path.GetTempPath(), "MetadataAsSource", "Stream.cs"), 3, 4),
            ]);

        Assert.That(locations.All, Has.Count.EqualTo(1));
        Assert.That(locations.Outside, Is.EqualTo(2));
    }

    private static LspLocation Reference(string path, int line, int character, int endCharacter) => new()
    {
        Uri = WorkspacePathGuard.ToUri(path),
        Range = new LspRange
        {
            Start = new LspPosition { Line = line, Character = character },
            End = new LspPosition { Line = line, Character = endCharacter },
        },
    };

    private static LspLocation Point(string path, int line, int character) => new()
    {
        Uri = WorkspacePathGuard.ToUri(path),
        Range = LspRange.At(new LspPosition { Line = line, Character = character }),
    };
}
