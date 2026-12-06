using System.Text;

using ClaudeRoslynLsp.Adapter.Sharing;

using NUnit.Framework;

namespace ClaudeRoslynLsp.Tests.Adapter.Sharing;

/// <summary>
/// What counts as a change to the code Roslyn answers about (D133), one notification at a time, against
/// files on disk.
/// </summary>
public class WorkspaceChangeTests
{
    private const string Open = "textDocument/didOpen";

    private const string Close = "textDocument/didClose";

    /// <summary>New text, and a save a build will read, count whatever they carry.</summary>
    [TestCase("textDocument/didChange")]
    [TestCase("textDocument/didSave")]
    public void AnEditAndASaveAlwaysCount(string method)
    {
        using var workspace = TempWorkspace.Create("workspace-change-edit");
        var uri = new Uri(workspace.File_("Calculator.cs", "class Calculator { }\n")).AbsoluteUri;

        Assert.That(WorkspaceChange.Counts(method, uri, null), Is.True);
        Assert.That(WorkspaceChange.Counts(method, uri, "class Calculator { }\n"), Is.True);
    }

    /// <summary>
    /// Opening a file as it is on disk changes nothing Roslyn answers — Claude Code opens every file it reads —
    /// and neither does closing one whose text was the disk's; other terminators for the same lines are the
    /// same text, as D112 has it.
    /// </summary>
    [TestCase(Open)]
    [TestCase(Close)]
    public void TheDisksTextDoesNotCount(string method)
    {
        using var workspace = TempWorkspace.Create("workspace-change-disk");
        var path = workspace.Path_("Calculator.cs");
        File.WriteAllBytes(path, [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes("class Calculator\r\n{\r\n}\r\n")]);
        var uri = new Uri(path).AbsoluteUri;

        Assert.That(WorkspaceChange.Counts(method, uri, "class Calculator\n{\n}\n"), Is.False);
        Assert.That(WorkspaceChange.Counts(method, uri, "class Calculator\r\n{\r\n}\r\n"), Is.False);
    }

    /// <summary>An open with unsaved text is an edit Roslyn now answers from; a close of one goes back to the disk.</summary>
    [TestCase(Open)]
    [TestCase(Close)]
    public void TextThatIsNotTheDisksCounts(string method)
    {
        using var workspace = TempWorkspace.Create("workspace-change-unsaved");
        var uri = new Uri(workspace.File_("Calculator.cs", "class Calculator { }\n")).AbsoluteUri;

        Assert.That(WorkspaceChange.Counts(method, uri, "class Calculator { int x; }\n"), Is.True);
    }

    /// <summary>A check that cannot judge counts: a missing file, a document that is not a file, unreadable text.</summary>
    [TestCase(Open)]
    [TestCase(Close)]
    public void WhatCannotBeComparedCounts(string method)
    {
        using var workspace = TempWorkspace.Create("workspace-change-unknown");
        var missing = new Uri(workspace.Path_("Missing.cs")).AbsoluteUri;
        var present = new Uri(workspace.File_("Calculator.cs", "class Calculator { }\n")).AbsoluteUri;

        Assert.That(WorkspaceChange.Counts(method, missing, "class Missing { }\n"), Is.True);
        Assert.That(WorkspaceChange.Counts(method, "untitled:Untitled-1", "class Untitled { }\n"), Is.True);
        Assert.That(WorkspaceChange.Counts(method, present, null), Is.True);
        Assert.That(WorkspaceChange.Counts(method, null, "class Calculator { }\n"), Is.True);
    }

    /// <summary>Anything else a client sends is not a document's text.</summary>
    [TestCase("workspace/didChangeConfiguration")]
    [TestCase("$/cancelRequest")]
    public void OtherNotificationsDoNotCount(string method) =>
        Assert.That(WorkspaceChange.Counts(method, "file:///w/Calculator.cs", "class Calculator { }\n"), Is.False);

    /// <summary>The announcement carries the host's count, and reads back.</summary>
    [Test]
    public void TheAnnouncementCarriesTheHostsCount()
    {
        var body = WorkspaceChange.Build(42, WorkspaceChangeKind.Text);

        Assert.That(
            Encoding.UTF8.GetString(body),
            Is.EqualTo("""{"jsonrpc":"2.0","method":"claude-roslyn-lsp/workspaceChanged","params":{"changes":42}}"""));
        Assert.That(WorkspaceChange.Read(body).Changes, Is.EqualTo(42));
        Assert.That(WorkspaceChange.Read("""{"jsonrpc":"2.0","method":"claude-roslyn-lsp/workspaceChanged"}"""u8).Changes, Is.Null);
        Assert.That(WorkspaceChange.Read("not json"u8).Changes, Is.Null);
    }

    /// <summary>
    /// A disk-only announcement says so, and reads back as one; anything that does not say so — a text change,
    /// an older shape, an unreadable message — reads as a change to the text, which moves every count (D133).
    /// </summary>
    [Test]
    public void TheAnnouncementSaysWhenItCarriesOnlyWritesToOpenDocuments()
    {
        var disk = WorkspaceChange.Build(7, WorkspaceChangeKind.Disk);

        Assert.That(
            Encoding.UTF8.GetString(disk),
            Is.EqualTo("""{"jsonrpc":"2.0","method":"claude-roslyn-lsp/workspaceChanged","params":{"changes":7,"disk":true}}"""));
        Assert.That(WorkspaceChange.Read(disk), Is.EqualTo(((int?) 7, WorkspaceChangeKind.Disk)));
        Assert.That(WorkspaceChange.Read(WorkspaceChange.Build(8, WorkspaceChangeKind.Text)).Kind, Is.EqualTo(WorkspaceChangeKind.Text));
        Assert.That(
            WorkspaceChange.Read("""{"jsonrpc":"2.0","method":"claude-roslyn-lsp/workspaceChanged","params":{"changes":9,"disk":false}}"""u8).Kind,
            Is.EqualTo(WorkspaceChangeKind.Text));
        Assert.That(WorkspaceChange.Read("not json"u8).Kind, Is.EqualTo(WorkspaceChangeKind.Text));
    }

    /// <summary>Changes announced together are a change to the text when any of them was one.</summary>
    [Test]
    public void ChangesAnnouncedTogetherAreTextWhenAnyWas()
    {
        Assert.That(WorkspaceChange.Merge(WorkspaceChangeKind.Disk, WorkspaceChangeKind.Disk), Is.EqualTo(WorkspaceChangeKind.Disk));
        Assert.That(WorkspaceChange.Merge(WorkspaceChangeKind.Disk, WorkspaceChangeKind.Text), Is.EqualTo(WorkspaceChangeKind.Text));
        Assert.That(WorkspaceChange.Merge(WorkspaceChangeKind.Text, WorkspaceChangeKind.Disk), Is.EqualTo(WorkspaceChangeKind.Text));
    }
}
