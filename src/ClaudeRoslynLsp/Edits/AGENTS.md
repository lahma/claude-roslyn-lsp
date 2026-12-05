# Agent instructions: writing source files

> **Read this when:** you change how a source file is read, edited or written back — the codec, the
> offsets, the path guard, the planner and the applier, the diff, the preview cache, the
> `.editorconfig` rules `formatCode` applies, or how Roslyn is handed what was written
> (`Mcp/Tools/EditHandOver`).
>
> One of the co-located instruction files indexed from the repository-root
> [`AGENTS.md`](../../../AGENTS.md); read that first. Two guards against writing the wrong text sit
> outside this directory, where the text enters: the byte order mark a client sends is stripped by the
> mediation (D111, [`../Adapter/AGENTS.md`](../Adapter/AGENTS.md)), and an edit computed against text
> that is not on disk is refused by the tools (D112, [`../Mcp/AGENTS.md`](../Mcp/AGENTS.md)).

## The only writer of source files

**D21 — The MCP server applies its own edits.** Settled by WP5a as **D61** and **D62**. It is the
LSP *client* in that direction, so it writes files itself, preserving BOM and line endings, and then
tells Roslyn what changed — including C33's synthetic project event, which WP5b's engine owns (D75).
*Amended 2026-12-05 by D128:* telling is not enough, and the tool answers only once Roslyn's
workspace holds what was written.

**D61 — Reading and writing a source file is a component, not two `File` calls.**
`Edits/TextFileCodec` decodes bytes to a string and reports how to write them back;
`Edits/TextOffsets` turns LSP positions into UTF-16 offsets; `Edits/WorkspacePathGuard` decides what
may be written at all. A round trip through `File.ReadAllText`/`WriteAllText` silently drops a UTF-8
mark and re-encodes a UTF-16 file, which turns a one-word refactoring into a diff that touches every
line — invisibly, because the code still compiles. The guard is the other half: an edit is an
instruction from another process, and Roslyn hands out URIs outside the workspace as a matter of
course (C25's `MetadataAsSource` temp files), so the rule is `file:` scheme plus a *resolved* path
under the root, compared case-insensitively on Windows and macOS and case-sensitively elsewhere, the
way the file systems themselves do.

**D62 — `preview` runs the identical planning pass and simply never writes; the apply that follows
reuses what was previewed.** Planning and applying are separate methods over one
`WorkspaceEditPlan`, so a preview's diff is not a description of a different operation.
`Edits/EditCache` then remembers the resolved edit under a key of tool plus answer-changing
arguments — `preview` itself deliberately excluded, or the two calls would never meet — stamped with
every read file's last write time and length. If any of them moved, the entry is dropped and the
apply re-resolves: that turns "silently applied a different edit than the one that was approved"
into "slightly slower", which is the right way round. The diff is budgeted (`maxDiffLines`, 200)
because a solution-wide fix-all can rewrite two hundred files, and what is cut is **named** — "… 14
more hunks" is information, silence is not; it is budgeted in characters as well, with no hunk exempt,
because the result it travels in is (D116). Every applied result carries one fixed sentence, *Files
were changed on disk; re-read a file before editing it.*, because Claude Code's own `Edit` tool
refuses a file that changed since its last `Read` and the refusal is undiagnosable from its message.

## Handing the write to Roslyn

**D128 — An applied edit is in Roslyn's workspace before the tool answers: each rewritten document is
opened with its new text and closed again at once, and a created or deleted file is waited for, ten
seconds at most.** Decided 2026-12-05 (task 8g27). D21's watcher event reaches the workspace 0.2-0.4 s
later on the fixture and up to 1.5 s later on Quartz.NET (C80), and the skill sends an agent to
`getDiagnostics scope: "file"` straight after an edit. That call opens the caller with its new text
(D67) and compiled it against the old declaration, so it reported a real symbol missing: CS1061,
"'Calculator' does not contain a definition for 'Calculate'". Three signals were measured.
- **`workspace/diagnostic/refresh`.** It arrives about two seconds after a text change, after the
  window has closed. It does not arrive for a project change, and OrchardCore sends it with nothing
  edited (C77, C80). Waiting for it would cost two seconds and prove nothing.
- **Holding the written files open until Roslyn caught up.** It works, but leaves a trace: a workspace
  pull skips open documents (C15), the watcher ignores them (D56), and D112 compares against them. And
  there is still no signal for "caught up".
- **Opening and closing at once.** This needs neither, because the close does not revert a document
  to the text it had before: it gives it a loader over the file this process has just written. Both
  are mutating notifications, ordered ahead of any later request (C81). 29 of 29 immediate pulls were
  clean, on the fixture, a Razor component and Quartz.NET.

`Mcp/Tools/EditHandOver` does it in `RoslynToolContext.ApplyEditAsync`, after D21's notification, for
every `.cs`, `.razor` and `.cshtml` file rewritten in place, with the text read back from disk. A
document already open is somebody's (D91, D112) and is left alone; an attached engine's opens go
through the host's ledger like any other.

A created or deleted `.cs` file is another case. It joins or leaves its project only on the evaluation
C33's nudge starts (C82), and an open would only make it a misc file (C28). Handing the old file over
at once made a moved type vanish until then, where 1.2.0, by an ordering inside Roslyn, never showed it
missing. So the answer waits, for each file C33's nudge was sent for, polling every 100 ms for
`RoslynToolContext.ProjectCatchUpBudget` (10 s) at most. A file still lagging then is named in the
note rather than waited for.

*Amended 2026-12-05 (C83), after CI on Linux failed the move phase with CS0234:* the evaluation adds
a file one target framework at a time. On the fixture, a framework held a new file alone for up to
3.6 s, and `textDocument/documentSymbol`, the first signal used, answers once one framework has it.
So the wait asks `textDocument/_vs_getProjectContexts`, which lists every project — every framework
— holding the file, and is `null` when none does.
- **A created file** is in once it has every context an existing document of its project file has:
  the file the type was moved out of when the edit rewrote one, else another C# file beside it or at
  the project's root, else as many as the project file states frameworks (D78). Roslyn's misc-files
  project never counts.
- **A deleted file** is out when no project holds it.
- **A Roslyn that refuses the request** is asked `documentSymbol` instead, which is right for a project
  with one framework.

"Move type" answers in 1.3-4.8 s on the fixture instead of 0.17 s. The fixture's two frameworks hold
the new file by then; Quartz.NET's six took 3.3-27.3 s (C83), so the note is a real outcome there.

An edit made outside these tools — an agent's own `Edit`, a shell — still reaches Roslyn through the
watcher, with C80's window.

## Layout rules

**D113 — `formatCode` applies `end_of_line` and `insert_final_newline` itself, after Roslyn's
edits.** Roslyn's `textDocument/formatting` changes indentation, spacing and wrapping and never
converts a file's line endings or its final newline — `dotnet format` applies those two rules with
formatters of its own — so a repository gating CI on `dotnet format --verify-no-changes` still
failed after the tool that described itself as its replacement (issue #4). `Edits/EditorConfig`
resolves the `.editorconfig` chain for each formatted file by the specification (nearest first,
stopping at `root = true`, later sections winning, `unset`, globs without a `/` matching in any
directory, `*` `**` `?` `[seq]` `{a,b}` `{n1..n2}`, case-sensitive as Roslyn's own matching is), and
`WorkspaceEditApplier.Plan` takes the resulting `TextLayout` per file: every terminator normalised
to `end_of_line`, the final newline added or removed, the file then written in that convention. A
file Roslyn has nothing to change in is still planned when it has layout rules, and a layout change
counts as one edit so the answer reports it. Only these two: encoding and the byte order mark stay
as the file has them (D61), and nothing else `dotnet format` does is taken on. The chain is read
again on every call, the cached apply included, because the rules live in files on disk. A pure-BCL
reader (hard rules 1 and 3), with a `Regex` per section rather than `Adapter/GlobMatcher`, whose LSP
syntax is segment-wise and has no character classes or numeric ranges.
