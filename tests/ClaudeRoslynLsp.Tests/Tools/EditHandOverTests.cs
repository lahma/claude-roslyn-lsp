using ClaudeRoslynLsp.Adapter;
using ClaudeRoslynLsp.Configuration;
using ClaudeRoslynLsp.Edits;
using ClaudeRoslynLsp.Mcp.Engine;
using ClaudeRoslynLsp.Mcp.Models;
using ClaudeRoslynLsp.Mcp.Tools;
using ClaudeRoslynLsp.Protocol;
using ClaudeRoslynLsp.Tests.Mcp;

using NUnit.Framework;

namespace ClaudeRoslynLsp.Tests.Tools;

/// <summary>
/// An applied edit is in Roslyn's workspace before the tool answers (D128), against a scriptable
/// engine: what is opened, with which text, what is left alone, and what is waited for.
/// </summary>
/// <remarks>
/// That the real server then answers the next request from the written text is C81 and C82, and the
/// live tests hold the pin to it; these hold the tool layer to the sequence those facts need.
/// </remarks>
public class EditHandOverTests
{
    /// <summary>The test's own cancellation, so a hung tool call is cancelled rather than waited on.</summary>
    private static CancellationToken Cancellation => TestContext.CurrentContext.CancellationToken;

    [Test]
    public async Task EveryRewrittenDocumentIsOpenedWithItsTextOnDiskAndClosedAgain()
    {
        using var workspace = TempWorkspace.Create("handover-rename");
        var declaration = workspace.File_("Core/Greeter.cs", "class Greeter { string Greet() => \"\"; }\n");
        var component = workspace.File_("Web/Hello.razor", "<p>@greeter.Greet()</p>\n");
        var (context, engine) = Create(workspace);

        var result = await context.ApplyEditAsync(
            "renameSymbol",
            "key",
            new WorkspaceEdit
            {
                DocumentChanges =
                [
                    Change(declaration, 0, 23, 28, "SayHello"),
                    Change(component, 0, 12, 17, "SayHello"),
                ],
            },
            preview: false,
            Cancellation);

        Assert.That(result.Applied, Is.True);
        Assert.That(result.Note, Is.EqualTo(EditResult.AppliedNote));

        // Each document opened and closed at once, in Roslyn's queue (C81), then the notification, which
        // counts both writes and names neither to Roslyn (C93).
        Assert.That(
            engine.Calls.Where(call => call is nameof(FakeRoslynEngine.NotifyFilesChangedAsync)
                or nameof(FakeRoslynEngine.OpenDocumentAsync) or nameof(FakeRoslynEngine.CloseDocumentAsync)),
            Is.EqualTo(new[]
            {
                nameof(FakeRoslynEngine.OpenDocumentAsync),
                nameof(FakeRoslynEngine.CloseDocumentAsync),
                nameof(FakeRoslynEngine.OpenDocumentAsync),
                nameof(FakeRoslynEngine.CloseDocumentAsync),
                nameof(FakeRoslynEngine.NotifyFilesChangedAsync),
            }));

        Assert.That(
            engine.NotifiedChanges,
            Is.EquivalentTo(new[]
            {
                new FileChange(WorkspacePathGuard.ToUri(declaration), FileChangeType.Changed, HandedOver: true),
                new FileChange(WorkspacePathGuard.ToUri(component), FileChangeType.Changed, HandedOver: true),
            }));

        Assert.That(
            engine.OpenedTexts,
            Is.EqualTo(new[]
            {
                (WorkspacePathGuard.ToUri(declaration), File.ReadAllText(declaration)),
                (WorkspacePathGuard.ToUri(component), File.ReadAllText(component)),
            }));

        Assert.That(File.ReadAllText(declaration), Contains.Substring("SayHello()").Using(StringComparison.Ordinal));
        Assert.That(engine.OpenDocuments, Is.Empty, "a handed-over document was left open");

        // Nothing was created or deleted, so nothing is waited for.
        Assert.That(engine.Calls, Does.Not.Contain(nameof(FakeRoslynEngine.DocumentSymbolAsync)));
    }

    [Test]
    public async Task TheTextHandedOverIsTheDecodedFileWithItsOwnLineEndings()
    {
        using var workspace = TempWorkspace.Create("handover-crlf");
        var file = workspace.Path_("a.cs");
        File.WriteAllBytes(file, [0xEF, 0xBB, 0xBF, .. "class A;\r\nclass C;\r\n"u8]);
        var (context, engine) = Create(workspace);

        await context.ApplyEditAsync(
            "renameSymbol",
            "key",
            new WorkspaceEdit { DocumentChanges = [Change(file, 0, 6, 7, "B")] },
            preview: false,
            Cancellation);

        // What Roslyn would read from the file itself: no byte order mark, the file's own terminators.
        Assert.That(engine.OpenedTexts.Single().Text, Is.EqualTo("class B;\r\nclass C;\r\n"));
    }

    [Test]
    public async Task ADocumentAClientHasOpenIsLeftToThatClient()
    {
        using var workspace = TempWorkspace.Create("handover-open");
        var held = workspace.File_("a.cs", "class A;\n");
        var other = workspace.File_("b.cs", "class X : A;\n");
        var (context, engine) = Create(workspace);
        engine.OpenDocuments.Add(WorkspacePathGuard.ToUri(held));

        await context.ApplyEditAsync(
            "renameSymbol",
            "key",
            new WorkspaceEdit { DocumentChanges = [Change(held, 0, 6, 7, "B"), Change(other, 0, 10, 11, "B")] },
            preview: false,
            Cancellation);

        // D91, D112: its text is the client's, and closing it would revert the client's buffer.
        Assert.That(engine.OpenedTexts.Select(opened => opened.Uri), Is.EqualTo(new[] { WorkspacePathGuard.ToUri(other) }));
        Assert.That(engine.OpenDocuments, Is.EqualTo(new[] { WorkspacePathGuard.ToUri(held) }));

        // What was not handed over is still named to Roslyn (C93).
        Assert.That(
            engine.NotifiedChanges,
            Is.EquivalentTo(new[]
            {
                new FileChange(WorkspacePathGuard.ToUri(held), FileChangeType.Changed),
                new FileChange(WorkspacePathGuard.ToUri(other), FileChangeType.Changed, HandedOver: true),
            }));
    }

    [Test]
    public async Task APreviewHandsNothingOver()
    {
        using var workspace = TempWorkspace.Create("handover-preview");
        var file = workspace.File_("a.cs", "class A;\n");
        var (context, engine) = Create(workspace);

        await context.ApplyEditAsync(
            "renameSymbol",
            "key",
            new WorkspaceEdit { DocumentChanges = [Change(file, 0, 6, 7, "B")] },
            preview: true,
            Cancellation);

        Assert.That(engine.OpenedTexts, Is.Empty);
        Assert.That(engine.Calls, Does.Not.Contain(nameof(FakeRoslynEngine.CloseDocumentAsync)));
    }

    [Test]
    public async Task AFileRoslynDoesNotHoldAsADocumentIsNotOpened()
    {
        using var workspace = TempWorkspace.Create("handover-text");
        var notes = workspace.File_("notes.txt", "class A;\n");
        var (context, engine) = Create(workspace);

        var result = await context.ApplyEditAsync(
            "applyCodeAction",
            "key",
            new WorkspaceEdit { DocumentChanges = [Change(notes, 0, 6, 7, "B")] },
            preview: false,
            Cancellation);

        // Opened as "csharp", it would become a misc-files document of its own (C28); so it is named to
        // Roslyn as before (C93).
        Assert.That(result.Applied, Is.True);
        Assert.That(engine.OpenedTexts, Is.Empty);
        Assert.That(engine.NotifiedChanges, Is.EqualTo(new[] { new FileChange(WorkspacePathGuard.ToUri(notes), FileChangeType.Changed) }));
    }

    [Test]
    public async Task ACreatedFileIsWaitedForUntilEveryFrameworkHasIt()
    {
        using var workspace = TempWorkspace.Create("handover-create");
        workspace.File_("Core/Core.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        var source = workspace.File_("Core/Shapes.cs", "class Square;\nclass Rectangle;\n");
        var created = workspace.Path_("Core", "Rectangle.cs");
        var (context, engine) = Create(workspace);

        // The evaluation adds it to one framework's project and then to the other's (C83); the file
        // the type was moved out of says which two to expect.
        var answers = Script(engine, new()
        {
            [source] = [[Net10, NetStandard]],
            [created] = [null, [NetStandard], [NetStandard, Net10]],
        });

        var result = await context.ApplyEditAsync("applyCodeAction", "key", MoveRectangle(source, created), preview: false, Cancellation);

        Assert.That(result.Applied, Is.True);
        Assert.That(result.Note, Is.EqualTo(EditResult.AppliedNote));
        Assert.That(answers[created], Is.EqualTo(3), "one framework's project holding it was taken for all of them");

        // The file it was moved out of is handed over; the new one only joins through its project.
        Assert.That(engine.OpenedTexts.Select(opened => opened.Uri), Is.EqualTo(new[] { WorkspacePathGuard.ToUri(source) }));
        Assert.That(engine.Calls, Does.Not.Contain(nameof(FakeRoslynEngine.DocumentSymbolAsync)));
    }

    [Test]
    public async Task RoslynsMiscFilesProjectDoesNotCountAsAFramework()
    {
        using var workspace = TempWorkspace.Create("handover-misc");
        workspace.File_("Core/Core.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        var source = workspace.File_("Core/Shapes.cs", "class Square;\nclass Rectangle;\n");
        var created = workspace.Path_("Core", "Rectangle.cs");
        var (context, engine) = Create(workspace);

        // A client that opened the new file before its project had it put it in misc files (C28).
        var answers = Script(engine, new()
        {
            [source] = [[Net10, NetStandard]],
            [created] = [[Misc, Net10], [Misc, Net10], [Net10, NetStandard]],
        });

        var result = await context.ApplyEditAsync("applyCodeAction", "key", MoveRectangle(source, created), preview: false, Cancellation);

        Assert.That(result.Note, Is.EqualTo(EditResult.AppliedNote));
        Assert.That(answers[created], Is.EqualTo(3));
    }

    [Test]
    public async Task WithNoRewrittenFileAnotherFileOfTheProjectSaysWhichFrameworksToExpect()
    {
        using var workspace = TempWorkspace.Create("handover-beside");
        workspace.File_("Core/Core.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        var beside = workspace.File_("Core/Circle.cs", "class Circle;\n");
        var created = workspace.Path_("Core", "Square.cs");
        var (context, engine) = Create(workspace);

        var answers = Script(engine, new()
        {
            [beside] = [[Net10, NetStandard]],
            [created] = [[Net10], [Net10], [Net10, NetStandard]],
        });

        var result = await context.ApplyEditAsync("applyCodeAction", "key", CreateFile(created, "class Square;\n"), preview: false, Cancellation);

        Assert.That(result.Note, Is.EqualTo(EditResult.AppliedNote));
        Assert.That(answers[beside], Is.EqualTo(1), "an existing document's contexts are asked for once");
        Assert.That(answers[created], Is.EqualTo(3));
    }

    [Test]
    public async Task WithNoDocumentToCompareTheProjectFilesFrameworksAreCounted()
    {
        using var workspace = TempWorkspace.Create("handover-frameworks");
        workspace.File_("Core/Core.csproj", "<Project><PropertyGroup><TargetFrameworks>net10.0;netstandard2.0</TargetFrameworks></PropertyGroup></Project>");
        var excluded = workspace.File_("Core/Excluded.cs", "class Excluded;\n");
        var created = workspace.Path_("Core", "Square.cs");
        var (context, engine) = Create(workspace);

        // The only other C# file is in no project, so the project file's two frameworks decide (D78).
        var answers = Script(engine, new()
        {
            [excluded] = [null],
            [created] = [[Net10], [Net10, NetStandard]],
        });

        var result = await context.ApplyEditAsync("applyCodeAction", "key", CreateFile(created, "class Square;\n"), preview: false, Cancellation);

        Assert.That(result.Note, Is.EqualTo(EditResult.AppliedNote));
        Assert.That(answers[created], Is.EqualTo(2));
    }

    [Test]
    public async Task ACreatedFileRoslynNeverFinishesAddingIsNamedOnceTheBudgetIsSpent()
    {
        using var workspace = TempWorkspace.Create("handover-lagging");
        workspace.File_("Core/Core.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        var source = workspace.File_("Core/Shapes.cs", "class Square;\nclass Rectangle;\n");
        var created = workspace.Path_("Core", "Rectangle.cs");
        var (context, engine) = Create(workspace, TimeSpan.FromMilliseconds(250));

        Script(engine, new()
        {
            [source] = [[Net10, NetStandard]],
            [created] = [[NetStandard]],
        });

        var result = await context.ApplyEditAsync("applyCodeAction", "key", MoveRectangle(source, created), preview: false, Cancellation);

        Assert.That(result.Applied, Is.True);
        Assert.That(result.Note, Does.StartWith(EditResult.AppliedNote + " ").Using(StringComparison.Ordinal));
        Assert.That(result.Note, Contains.Substring("Core/Rectangle.cs").Using(StringComparison.Ordinal));
        Assert.That(File.Exists(created), Is.True);
    }

    [Test]
    public async Task ADeletedFileIsWaitedForUntilNoProjectHoldsIt()
    {
        using var workspace = TempWorkspace.Create("handover-delete");
        workspace.File_("Core/Core.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        var doomed = workspace.File_("Core/Old.cs", "class Old;\n");
        var (context, engine) = Create(workspace);

        // Both frameworks, then one, then a "content modified" that says nothing either way, then none.
        var asked = 0;
        engine.ProjectContexts = _ => ++asked switch
        {
            1 => [Net10, NetStandard],
            2 => [NetStandard],
            3 => throw new RoslynRequestException("textDocument/_vs_getProjectContexts", JsonRpcErrors.ContentModified, "Content modified"),
            _ => null,
        };

        var result = await context.ApplyEditAsync(
            "applyCodeAction",
            "key",
            new WorkspaceEdit { DocumentChanges = [new DocumentChange { Kind = "delete", Uri = WorkspacePathGuard.ToUri(doomed) }] },
            preview: false,
            Cancellation);

        Assert.That(result.Applied, Is.True);
        Assert.That(result.Note, Is.EqualTo(EditResult.AppliedNote));
        Assert.That(asked, Is.EqualTo(4));
        Assert.That(File.Exists(doomed), Is.False);
        Assert.That(engine.OpenedTexts, Is.Empty);
    }

    [Test]
    public async Task ARoslynWithoutProjectContextsIsAskedForTheDocumentInstead()
    {
        using var workspace = TempWorkspace.Create("handover-fallback");
        workspace.File_("Core/Core.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        var source = workspace.File_("Core/Shapes.cs", "class Square;\nclass Rectangle;\n");
        var created = workspace.Path_("Core", "Rectangle.cs");
        var (context, engine) = Create(workspace);

        // The fake refuses _vs_getProjectContexts as an unknown method unless a test scripts it.
        var refusals = 2;
        engine.DocumentSymbolFailure = uri =>
            uri == WorkspacePathGuard.ToUri(created) && refusals-- > 0 ? NoDocument() : null;

        var result = await context.ApplyEditAsync("applyCodeAction", "key", MoveRectangle(source, created), preview: false, Cancellation);

        Assert.That(result.Note, Is.EqualTo(EditResult.AppliedNote));

        // Asked once, refused, and not asked again; then the document itself: refused twice (C82), answered.
        Assert.That(engine.Calls.Count(call => call == nameof(FakeRoslynEngine.ProjectContextsAsync)), Is.EqualTo(1));
        Assert.That(engine.Calls.Count(call => call == nameof(FakeRoslynEngine.DocumentSymbolAsync)), Is.EqualTo(3));
    }

    [Test]
    public async Task ACreatedFileNoProjectFileIsAboveIsNotWaitedFor()
    {
        using var workspace = TempWorkspace.Create("handover-loose");
        var source = workspace.File_("Shapes.cs", "class Square;\nclass Rectangle;\n");
        var created = workspace.Path_("Rectangle.cs");
        var (context, engine) = Create(workspace);
        engine.DocumentSymbolFailure = _ => NoDocument();

        var result = await context.ApplyEditAsync("applyCodeAction", "key", MoveRectangle(source, created), preview: false, Cancellation);

        // No project evaluation will ever add it, so there is nothing to wait for (C33's nudge is not sent).
        Assert.That(result.Note, Is.EqualTo(EditResult.AppliedNote));
        Assert.That(engine.Calls, Does.Not.Contain(nameof(FakeRoslynEngine.DocumentSymbolAsync)));
        Assert.That(engine.Calls, Does.Not.Contain(nameof(FakeRoslynEngine.ProjectContextsAsync)));
    }

    /// <summary>A context over a scriptable engine, with the project budget a test chooses.</summary>
    private static (RoslynToolContext Context, FakeRoslynEngine Engine) Create(TempWorkspace workspace, TimeSpan? budget = null)
    {
        var guard = new WorkspacePathGuard(workspace.Root);
        var engine = new FakeRoslynEngine();

        var context = new RoslynToolContext(
            engine,
            ClaudeRoslynLspOptions.FromEnvironment(static _ => null),
            guard,
            new WorkspaceEditApplier(guard),
            new EditCache())
        {
            ProjectCatchUpBudget = budget ?? TimeSpan.FromSeconds(10),
        };

        return (context, engine);
    }

    /// <summary>The fixture's two-framework project, as the pin names its contexts (C83).</summary>
    private static readonly ProjectContext Net10 = new() { Label = "Core (net10.0)", Id = "a|Core.csproj ($net10.0)" };

    private static readonly ProjectContext NetStandard = new() { Label = "Core (netstandard2.0)", Id = "b|Core.csproj ($netstandard2.0)" };

    private static readonly ProjectContext Misc = new() { Label = "Miscellaneous Files", Id = "c|misc", IsMiscellaneous = true };

    /// <summary>
    /// Scripts <c>textDocument/_vs_getProjectContexts</c> per file: each call takes the next answer, and
    /// the last one repeats. Returns how many times each file was asked about.
    /// </summary>
    private static Dictionary<string, int> Script(FakeRoslynEngine engine, Dictionary<string, ProjectContext[]?[]> answers)
    {
        var asked = answers.Keys.ToDictionary(path => path, _ => 0, StringComparer.Ordinal);
        var byUri = answers.ToDictionary(entry => WorkspacePathGuard.ToUri(entry.Key), entry => entry.Key, StringComparer.Ordinal);

        engine.ProjectContexts = uri =>
        {
            if (!byUri.TryGetValue(uri, out var path))
            {
                return null;
            }

            var index = asked[path]++;
            var script = answers[path];
            return script[Math.Min(index, script.Length - 1)];
        };

        return asked;
    }

    /// <summary>A code action that creates one file with some text in it (C21).</summary>
    private static WorkspaceEdit CreateFile(string created, string text) => new()
    {
        DocumentChanges =
        [
            new DocumentChange { Kind = "create", Uri = WorkspacePathGuard.ToUri(created) },
            new DocumentChange
            {
                TextDocument = new OptionalVersionedTextDocumentIdentifier { Uri = WorkspacePathGuard.ToUri(created) },
                Edits = [new LspTextEdit { Range = Range(0, 0, 0, 0), NewText = text }],
            },
        ],
    };

    /// <summary>What the pin answers for a closed file no project holds (C82).</summary>
    private static RoslynRequestException NoDocument() =>
        new(
            "textDocument/documentSymbol",
            -32000,
            "Value cannot be null. (Parameter 'Document is null when it was required for textDocument/documentSymbol')");

    /// <summary>"Move type to Rectangle.cs": a create, the type written into it, and the type taken out of its old file (C21).</summary>
    private static WorkspaceEdit MoveRectangle(string source, string created) => new()
    {
        DocumentChanges =
        [
            new DocumentChange { Kind = "create", Uri = WorkspacePathGuard.ToUri(created) },
            new DocumentChange
            {
                TextDocument = new OptionalVersionedTextDocumentIdentifier { Uri = WorkspacePathGuard.ToUri(created) },
                Edits = [new LspTextEdit { Range = Range(0, 0, 0, 0), NewText = "class Rectangle;\n" }],
            },
            new DocumentChange
            {
                TextDocument = new OptionalVersionedTextDocumentIdentifier { Uri = WorkspacePathGuard.ToUri(source) },
                Edits = [new LspTextEdit { Range = Range(1, 0, 2, 0), NewText = string.Empty }],
            },
        ],
    };

    private static DocumentChange Change(string path, int line, int character, int endCharacter, string newText) => new()
    {
        TextDocument = new OptionalVersionedTextDocumentIdentifier { Uri = WorkspacePathGuard.ToUri(path) },
        Edits = [new LspTextEdit { Range = Range(line, character, line, endCharacter), NewText = newText }],
    };

    private static LspRange Range(int line, int character, int endLine, int endCharacter) => new()
    {
        Start = new LspPosition { Line = line, Character = character },
        End = new LspPosition { Line = endLine, Character = endCharacter },
    };
}
