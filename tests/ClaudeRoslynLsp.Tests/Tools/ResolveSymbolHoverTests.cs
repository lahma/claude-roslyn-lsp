using ClaudeRoslynLsp.Adapter;
using ClaudeRoslynLsp.Edits;
using ClaudeRoslynLsp.Mcp.Engine;
using ClaudeRoslynLsp.Mcp.Models;
using ClaudeRoslynLsp.Mcp.Tools;
using ClaudeRoslynLsp.Protocol;
using ClaudeRoslynLsp.Tests.Mcp;

using ModelContextProtocol;

using NUnit.Framework;

namespace ClaudeRoslynLsp.Tests.Tools;

/// <summary>
/// <c>resolveSymbol</c> hovers every candidate for its signature, and a hover Roslyn refuses costs
/// that candidate its signature, not the call its answer (D63).
/// </summary>
/// <remarks>
/// Seen on Linux CI on 2026-11-28 (PR #11, <c>McpToolsLiveTests.MoveTypePhaseAsync</c>): right after
/// "Move type to Rectangle.cs", <c>workspace/symbol</c> still listed <c>Rectangle</c> at its old line
/// in <c>Square.cs</c>, which had 15 lines by then, and Roslyn refused the hover there with
/// <c>-32000</c> "requested line number 23 must be less than the number of lines 15". The whole call
/// failed with it, and so did the test's wait, which retries an answer but not an exception. Roslyn's
/// symbol index and its document text are two things that catch up with an edit separately; a tool
/// cannot close that race, and must not turn it into an error about a list it could have returned.
/// </remarks>
public class ResolveSymbolHoverTests
{
    /// <summary>What the hover answers where Roslyn can still hover.</summary>
    private const string Signature = "public sealed class Rectangle";

    /// <summary>The test's own cancellation, so a hung tool call is cancelled rather than waited on.</summary>
    private static CancellationToken Cancellation => TestContext.CurrentContext.CancellationToken;

    /// <summary>
    /// The CI failure itself: of two candidates, the one at a line its file no longer has is listed
    /// without a signature, the other with one, and the note says why one is missing.
    /// </summary>
    [Test]
    public async Task ACandidateWhoseHoverRoslynRefusesIsKeptWithoutASignature()
    {
        using var workspace = TempWorkspace.Create("hover-refused");
        var (context, engine, stale) = MovedTypeWorkspace(workspace);

        engine.HoverFailure = (uri, _) => uri == stale ? StaleLine() : null;

        var result = await SymbolTools.ResolveSymbolAsync(context, "Rectangle", cancellationToken: Cancellation);

        Assert.That(result.Status, Is.EqualTo(ToolStatus.Ok));
        Assert.That(result.TotalCount, Is.EqualTo(2));
        Assert.That(result.Matches!.Select(match => match.Path), Is.EqualTo(["Core/Square.cs", "Core/Rectangle.cs"]));
        Assert.That(result.Matches![0].Signature, Is.Null);
        Assert.That(result.Matches[1].Signature, Is.EqualTo(Signature));
        Assert.That(
            result.Note,
            Is.EqualTo(
                "Roslyn refused to hover 1 of the 2 matches, so it has no signature. One cause is Roslyn's symbol "
                + "index lagging just behind an edit, so call resolveSymbol again before using that position."));

        // Both candidates were asked about: the refusal stopped nothing after it.
        Assert.That(engine.Calls.Count(call => call == nameof(FakeRoslynEngine.HoverAsync)), Is.EqualTo(2));
    }

    /// <summary>
    /// A lone candidate whose hover is refused is still an answer: listing it without a signature is
    /// what lets the caller's next call find it again once the index has caught up.
    /// </summary>
    [Test]
    public async Task EveryCandidateRefusedIsStillAnAnswer()
    {
        using var workspace = TempWorkspace.Create("hover-all-refused");
        var (context, engine, _) = MovedTypeWorkspace(workspace);

        engine.HoverFailure = (_, _) => StaleLine();

        var result = await SymbolTools.ResolveSymbolAsync(context, "Rectangle", cancellationToken: Cancellation);

        Assert.That(result.Status, Is.EqualTo(ToolStatus.Ok));
        Assert.That(result.Matches!, Has.Exactly(2).Items);
        Assert.That(result.Matches!.Select(match => match.Signature), Has.All.Null);
        Assert.That(result.Note, Does.StartWith("Roslyn refused to hover all 2 matches, so they have no signature.").Using(StringComparison.Ordinal));
        Assert.That(result.Note, Does.EndWith("before using those positions.").Using(StringComparison.Ordinal));
    }

    /// <summary>A hover that answers, even with nothing, is not a refusal and adds no note.</summary>
    [Test]
    public async Task AHoverWithNothingToSayIsNotARefusal()
    {
        using var workspace = TempWorkspace.Create("hover-empty");
        var (context, engine, _) = MovedTypeWorkspace(workspace);

        engine.Hover = null;

        var result = await SymbolTools.ResolveSymbolAsync(context, "Rectangle", cancellationToken: Cancellation);

        Assert.That(result.Status, Is.EqualTo(ToolStatus.Ok));
        Assert.That(result.Matches!.Select(match => match.Signature), Has.All.Null);
        Assert.That(result.Note, Is.Null);
    }

    /// <summary>
    /// A refusal is the only failure a candidate absorbs: a backend that went away mid-call fails the
    /// call exactly as it did before.
    /// </summary>
    [Test]
    public async Task AHoverThatFailsForAnyOtherReasonStillFailsTheCall()
    {
        using var workspace = TempWorkspace.Create("hover-io");
        var (context, engine, stale) = MovedTypeWorkspace(workspace);

        engine.HoverFailure = (uri, _) => uri == stale
            ? new IOException("Roslyn went away while 'textDocument/hover' was waiting for an answer")
            : null;

        var exception = await Assert.ThrowsAsync<McpException>(
            () => SymbolTools.ResolveSymbolAsync(context, "Rectangle", cancellationToken: Cancellation));

        Assert.That(exception!.Message, Does.StartWith("resolveSymbol failed").Using(StringComparison.Ordinal));
        Assert.That(exception.Message, Contains.Substring("Roslyn went away").Using(StringComparison.Ordinal));
    }

    /// <summary>The client cancelling during a hover cancels the call, as it does everywhere else.</summary>
    [Test]
    public void ACancelledHoverStillCancelsTheCall()
    {
        using var workspace = TempWorkspace.Create("hover-cancelled");
        var (context, engine, _) = MovedTypeWorkspace(workspace);

        engine.HoverFailure = (_, _) => new OperationCanceledException();

        Assert.CatchAsync<OperationCanceledException>(
            () => SymbolTools.ResolveSymbolAsync(context, "Rectangle", cancellationToken: Cancellation));
    }

    /// <summary>
    /// A refusal that arrives after the client cancelled — Roslyn's own <c>-32800</c> for the request
    /// the cancellation abandoned — is the cancellation, not a candidate without a signature.
    /// </summary>
    [Test]
    public void ARefusalAfterTheClientCancelledIsTheCancellation()
    {
        using var workspace = TempWorkspace.Create("hover-cancelled-refusal");
        var (context, engine, _) = MovedTypeWorkspace(workspace);
        using var client = CancellationTokenSource.CreateLinkedTokenSource(Cancellation);

        engine.HoverFailure = (_, _) =>
        {
            client.Cancel();
            return new RoslynRequestException("textDocument/hover", JsonRpcErrors.RequestCancelled, "The request was cancelled.");
        };

        Assert.CatchAsync<OperationCanceledException>(
            () => SymbolTools.ResolveSymbolAsync(context, "Rectangle", cancellationToken: client.Token));
    }

    /// <summary>What Roslyn answered on CI, as the engine raises it (<c>RoslynResponses.Complete</c>).</summary>
    private static RoslynRequestException StaleLine() => new(
        "textDocument/hover",
        -32000,
        "requested line number 23 must be less than the number of lines 15");

    /// <summary>
    /// The moment after "Move type to Rectangle.cs": the type in its new file, and the index still
    /// listing it at line 24 of the file it left, which now has 15 lines.
    /// </summary>
    /// <param name="workspace">The workspace to write the two files into.</param>
    /// <returns>The context, its engine, and the URI of the file whose candidate is stale.</returns>
    private static (RoslynToolContext Context, FakeRoslynEngine Engine, string StaleUri) MovedTypeWorkspace(
        TempWorkspace workspace)
    {
        var square = workspace.File_("Core/Square.cs", string.Concat(Enumerable.Repeat("// line\n", 15)));
        var rectangle = workspace.File_("Core/Rectangle.cs", "namespace Core;\n\n" + Signature + " { }\n");

        var (context, engine) = ToolTestHost.CreateContext(workspace);

        engine.Hover = Signature;
        engine.Symbols.Add(Symbol(square, 23, 20, 29));
        engine.Symbols.Add(Symbol(rectangle, 2, 20, 29));

        return (context, engine, WorkspacePathGuard.ToUri(square));
    }

    private static SymbolInformation Symbol(string path, int line, int character, int endCharacter) => new()
    {
        Name = "Rectangle",
        Kind = 5,
        ContainerName = "project Core (net10.0)",
        Location = new LspLocation
        {
            Uri = WorkspacePathGuard.ToUri(path),
            Range = new LspRange
            {
                Start = new LspPosition { Line = line, Character = character },
                End = new LspPosition { Line = line, Character = endCharacter },
            },
        },
    };
}
