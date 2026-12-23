# Agent instructions: writing source files

> **Read this when:** you change how a source file is read, edited or written back — the codec, the
> offsets, the path guard, the planner and the applier, the diff, the preview cache, the
> `.editorconfig` rules `formatCode` applies, or how Roslyn is handed what was written
> (`Mcp/Tools/EditHandOver`, and the watcher's hand-over in `Adapter/FileWatchBridge`).
>
> One of the co-located instruction files indexed from the repository-root
> [`AGENTS.md`](../../../AGENTS.md); read that first. Two guards against writing the wrong text sit
> outside this directory, where the text enters: the byte order mark a client sends is stripped by the
> mediation (D111, [`../Adapter/AGENTS.md`](../Adapter/AGENTS.md)), and an edit computed against text
> that is not on disk is refused by the tools (D112, [`../Mcp/Tools/AGENTS.md`](../Mcp/Tools/AGENTS.md)).

## The only writer of source files

**D21 — The MCP server applies its own edits.** Settled as **D61** and **D62**. It is the LSP
*client* in that direction, so it writes files itself, preserving BOM and line endings, and then
tells Roslyn what changed — including C33's synthetic project event, which the MCP engine owns
(D75). *Amended 2026-12-05 by D128:* telling is not enough, and the tool answers only once Roslyn's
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

`Mcp/Tools/EditHandOver` does it in `RoslynToolContext.ApplyEditAsync`, before D21's notification, for
every `.cs`, `.razor` and `.cshtml` file rewritten in place, with the text read back from disk. A
document already open is somebody's (D91, D112) and is left alone; an attached engine's opens go
through the host's ledger like any other. *Amended 2026-12-07 (C93):* the notification still counts
each document handed over (`FileChange.HandedOver`) but does not name it to Roslyn, which at the pin
would only reload a single-target project for it. It goes out even with nothing left in it, because
through a shared host it is how the write is counted (D133), and Roslyn does nothing with an empty list.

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
watcher, with C80's window. *Amended 2026-12-06 by D129:* the watcher hands it over too, and every tool
flushes the watcher before it asks anything.

**D129 — An edit made outside the tools is handed over the D128 way: the file-watch bridge follows each
batch with an open and a close of every changed document, and every MCP tool flushes the bridge before
it asks Roslyn anything.** Decided 2026-12-06. Through the watcher alone, an edit sat for up to 200 ms
in the bridge's batch and then 200 ms or more at Roslyn (C80). An MCP-only agent — Codex, Gemini CLI,
Cursor, writing with its own `Edit` tool or a shell — that pulled a caller straight after could be told
that a symbol it had just added was missing. On Quartz.NET that happened to every first outside edit
after a load pulled within 250 ms, and on the fixture to half of ten back-to-back renames (C84).
- **The hand-over.** `Adapter/FileWatchBridge.Flush` sends, for each changed `.cs`, `.razor` and
  `.cshtml` file, a `didOpen` with the text read back from disk and a `didClose` at once (C81), then
  `workspace/didChangeWatchedFiles` for the rest of the batch. The pair is posted with the document mirror
  held (`DocumentMirror.PostWhileClosed`), so a client that opens the file then is either seen and the
  file skipped, or posts its open after the close. Nothing in it counts as activity (D95). *Amended
  2026-12-07 (C93):* a document handed over is left out of the notification, since Roslyn holds its text
  and at the pin an entry would only reload its project if it has one target framework; one that was not
  handed over, unreadable or opened meanwhile, keeps its entry, and a notification left empty is not
  sent. An MCP rename and an outside write then stopped reloading the single-target projects they
  touched, 1.2-1.4 s of design-time build each, with no first pull slower or staler (C93).
- **What it skips.** A workspace that has not loaded, which reads the disk anyway and would put a
  document opened early in misc files (C28). A batch that adds or removes a document: handing over the
  file a type left would lose the type before C33's nudge adds the file it moved into, where the
  notification alone lets Roslyn apply the rewrite behind that evaluation (C82). And a batch of more
  than `FileWatchBridge.MaxHandOver` changed documents.
- **A file replaced in place** (amended 2026-12-06, C85). A temporary file moved over its target — this
  product's applier, `sed -i` — reaches a Windows watcher as the target deleted and created. Reported so,
  it drew C33's nudge, and every MCP edit reloaded each project it touched, 1.5-2.6 s (C84); and it
  kept the batch from being handed over. So `FileWatchBridge.Flush` reports a path the batch deleted and
  created again as changed, once, when it was there before (its first event is not a creation) and is
  there now: no nudge, and handed over. Roslyn reads an entry's path, never its type (C85), so it loses
  nothing. A path created first or gone at the end keeps its events. Measured: an MCP rename no longer
  draws a reload of the projects it touched (Quartz.NET's core project, 1.9-2.2 s a rename), and a
  caller pulled straight after `sed -i` was clean 12 times of 12 where it had been stale every time.
  Roslyn's own watch still reloaded the fixture's single-target projects for any entry (C85), until a
  handed-over document was left out of the notification (C93). One cost stays: an MCP edit is handed
  over twice, by D128 and then by the watcher, which made the first Quartz.NET pull after a rename
  437-1,109 ms against 328-750 ms.
- **On Linux** (amended 2026-12-07, C92) the same move reaches the watcher as the target created and
  nothing deleted (C85), which alone cannot be told from a new file. So when a document is moved into
  place with no deletion of it in the batch, the bridge asks Roslyn at once whether a project holds it
  (`textDocument/_vs_getProjectContexts`, C83). The notification has not gone out, so Roslyn answers from
  the workspace before the move. A project that holds the path held it before, the move replaced the
  file, and it is reported as changed. That is the question C33's nudge stands for, asked of the one
  party that knows; the engine's own writes need no other plumbing. `null` or only the misc-files project
  (C28) is a new file. An answer that has not arrived, or failed, keeps the creation and the nudge: a
  reload, never a new file left out of its project. The timer's flush and the shared host's do not wait;
  a tool's waits up to `FileWatchBridge.MembershipBudget` (1 s). Measured in WSL2: every question was
  answered before its batch went out, a caller pulled straight after `sed -i` was clean 12 times of 12
  where it had been stale every time, and an MCP rename no longer reloads Quartz.NET's core project.
- **Sixty-four.** An agent edits one file per call, and a scripted edit a few dozen; Quartz.NET's widest
  rename is 38 files. On Quartz.NET 64 files cost 12-13 ms in the bridge, and Roslyn's compiling them
  made the next pull 0.6-0.7 s slower than a settled one, a price a correct answer pays anyway (C84). A
  checkout or a formatter reports hundreds of files, and nobody asks for diagnostics in the middle of
  one; that batch goes through the notification alone.
- **The flush.** `OwnedRoslynEngine.EnsureReadyAsync`, which every tool calls first, ends with
  `FileWatchBridge.FlushAsync`. That includes the mutating tools, whose edit Roslyn computes against the
  text it holds, a closed file D112 cannot check. With nothing pending it costs two uncontended locks,
  and it waits only for an unanswered question about a document moved into place (below). A flush taken by
  the timer finishes posting before a tool's flush returns. An event the operating system has not
  delivered when a tool starts, 0.2-0.6 ms after a write here, goes out with the timer 200 ms later.
- **An attached engine.** It has no watcher of its own (D88), so it sends
  `claude-roslyn-lsp/flushFileChanges` to the host. The host flushes its own bridge before it reads
  that client's next message (`ISharedEngineHost.FlushFileChanges`), so the tool's request on the same
  pipe is behind the hand-over. The host's mirror holds every client's documents (D91), so none of
  theirs is handed over. An `lsp` host with `CLAUDE_ROSLYN_LSP_FILE_WATCHER=off` has nothing to flush.
- **The `lsp` half** shares the bridge, so its batches hand over too. Its window went from 438-484 ms to
  234-281 ms, the client's open documents untouched (C84). That is right there: the client sends
  `didChange` for what it has open, and the rest is somebody else's write. It has no flush before a
  request, so the 200 ms batch remains.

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
