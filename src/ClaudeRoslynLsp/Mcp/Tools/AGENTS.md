# Agent instructions: what each tool makes of Roslyn's answers

> **Read this when:** you change what a `path:line:col` address names; what `findImplementations`,
> `getSymbolSource`, `getCallHierarchy`, `getDiagnostics`, `getCodeActions`, `applyCodeAction`,
> `fixDiagnostics` or `runTests` make of what Roslyn answers; or when an edit is refused because Roslyn
> computed it against other text.
>
> One of the co-located instruction files indexed from the repository-root
> [`AGENTS.md`](../../../../AGENTS.md); read that first. What every tool shares — the tool table,
> adding a tool, symbol addressing, statuses, the result budget and the agent skill — is in
> [`../AGENTS.md`](../AGENTS.md), and the engine the tools ask through in
> [`../Engine/AGENTS.md`](../Engine/AGENTS.md).

## What a position names

**D123 — A `path:line:col` address names the symbol at that position: on a usage, the symbol used
there.** A bug fix, decided 2026-12-05 (task pns7). `ToolLookup` used to snap every position to the
innermost `documentSymbol` node around it and ask Roslyn at that node's name, so the call to
`Compute()` inside `CallOnce()` meant `CallOnce`: `findReferences` listed CallOnce's references and
`renameSymbol` renamed CallOnce and wrote it to disk. No test pointed at a usage. Now a position on a
declaration's name is that declaration, as before, and so is the start of its range, where the `LSP`
tool's `documentSymbol` points, which on an interface member with no modifier is its return type.
Anywhere else the lookup asks `textDocument/definition` at the exact position
(`IRoslynEngine.DefinitionAsync`). It expects `Location[]`, because D14 declares no link support, and
reads links as well. An answer means the address names what is used there. References,
implementations, rename and hover are asked at the caller's own position, where Roslyn resolves the
symbol under it (C73). The match is described from the definition:
- by its `documentSymbol` node when it has one, so a usage and its declaration resolve alike;
- by the name off its own line when it has none, as for a local or a parameter;
- by the name off the caller's line when it is outside the workspace (C25, C69), with a note saying
  where rather than an invented path.

What reads the declaration itself goes to `ResolvedSymbol.DeclarationUri`: `getTypeMembers`,
`getSymbolSource`, and `getCallHierarchy`, which Roslyn prepares only at a declaration (C75). Only an
answer of nothing — whitespace, a keyword, a modifier — falls back to the declaration around the
position. The hover `resolveSymbol` reports for a usage is taken where the caller pointed, so a
`var` or a local reports its type. That makes `resolveSymbol(path:line:col)` the "what is this, and
what type is it" question for clients without the `LSP` tool, which is why no type-at-position tool
was added (task pns7's third item). `ServerInstructions` is unchanged, because "a position" always
read as the symbol at it; this makes the behaviour match the reading.

## Implementations

**D119 — `findImplementations` is an eleventh tool, not an argument of `findReferences`.** Decided
2026-11-28 (task srn3) on this repository's own solution, through Claude Code's `LSP` tool:
`IRoslynEngine.EnsureReadyAsync` answers `textDocument/implementation` with exactly its three
implementing members, `Stream` in `DuplexStream.cs` with the four classes here that derive from it,
`IRoslynEngine` with its three types and a source-generated part, and an override in a sealed class
with itself — where `findReferences` on the same member lists 29 locations, the three
implementations among the call sites and the doc comments. Changing an interface or a virtual member
starts with that list; Codex, Gemini CLI and Cursor have no `LSP` tool to ask (D4), and Claude Code
makes one call instead of two. An option on `findReferences` was refused because it hides a
different question inside a tool named for another; supertypes stay out, because the base list is
on the declaration line `resolveSymbol` and `findReferences` already show, and so did call
hierarchy, because `findReferences` answers who calls — until D125. The cost is `tools/list`: 1,970
characters, 666 of them the description and input schema a model reads and the rest the output
schema, so `ToolSchemaTests`' ceiling rose from 23,000 to 25,000 for this tool and nothing else. What
the tool makes of Roslyn's answer follows C70. An empty range at a name is widened to the name, read
off the line that is read anyway. A location outside the workspace is dropped, as `findReferences`
drops one, and an answer made only of those says so. An answer that is only the symbol's own
declaration — Roslyn's answer when nothing implements, overrides or derives from it — says that too,
because a list of one reads as one implementation. The two `find` tools share
`Mcp/Tools/WorkspaceLocations` for the guard, the per-framework de-duplication (C24), the order and
the line, and it reads each file of a page once where `findReferences` used to read a file once per
reference.

## One declaration's source

**D124 — `getSymbolSource` returns one declaration's lines, so a model reads a member instead of a
file.** Decided 2026-12-05 (task pns7). Codex, Gemini CLI and Cursor have no other way to see one
method than reading its whole file, and Claude Code's `LSP` tool has no source operation either. The
`symbol` resolves as every one does, `kind` narrowing a name, and each part of a partial type is a
candidate in the usual ambiguity. The extent is the `documentSymbol` node whose name holds the
declaration (`ToolLookup.NamedAt`). It is read in whole lines and extended upward over the `///`
lines and whole-line attribute lists directly above, because a C# outline range is the syntax node,
attributes in and doc comment out, and a field's is its declarator alone (C74). A local function has
a node and works. A local, a parameter, a lambda or a record's positional parameter has none; that is
an error naming `resolveSymbol` and `findReferences`, with the enclosing declaration's position. A
symbol in metadata or a generated document is an error saying where it is. The text is what Roslyn
holds when a client has the document open (`OpenTextAsync`, D112's question), and the decoded file
otherwise: lines verbatim, joined with `\n`. A declaration over D116's budget is cut at whole lines
by `ResultBudget.Fit`, and `hasMore` and the note give the `offset` to read on from. `startLine` and
`endLine` always describe the whole declaration. The tool costs 1,471 characters of `tools/list`, 768
of them description and input schema.

## Callers and callees

**D125 — `getCallHierarchy` answers one level of callers or callees, grouped by member; there is
still no type-hierarchy tool.** Decided 2026-12-05 (task pns7), superseding D119's "call hierarchy
stays out, because `findReferences` answers who calls". It does not answer in the shape impact
analysis walks: references are places, callers are members, and the next step of "what does this
change affect" starts from a member's name, so each entry carries the 1-based position of its own to
pass back as `symbol`. Callees have no other source short of reading the body, and Codex, Gemini CLI
and Cursor have no `LSP` tool to ask (D4).

- **The requests.** `direction` is `callers` (the default) or `callees`. `prepareCallHierarchy` is
  asked at the declaration the address resolved to, because Roslyn prepares only there and answers
  null at a call (C75). Then `incomingCalls` or `outgoingCalls` once per distinct item, `data` handed
  back verbatim.
- **De-duplication.** Items and calls are de-duplicated by (uri, selectionRange), their call lines
  merged, as D58 does on the LSP side (C24).
- **An entry.** Its name, kind, the containing type Roslyn gives as `detail`, path, line and column,
  and the call lines quoted as a reference's are. They are read from the caller's file for a caller
  and from the symbol's for a callee, where LSP 3.17 puts `fromRanges`.
- **The workspace boundary.** A caller outside the workspace is dropped and counted, as
  `findReferences` drops one. A callee outside it is kept and marked `external`, although the pin
  reports only callees declared in source (C75).
- **Paging and size.** Paged as `findReferences` is and cut by D116. An empty answer says nothing in
  the workspace calls it, and that a call through an interface is reported for the interface member.
- **Cost.** 2,500 characters of `tools/list`, 886 of them description and input schema. With
  D124's, `ToolSchemaTests`' ceiling rose from 25,000 to 29,000 for these two tools and nothing else.

A type-hierarchy tool stays out although Roslyn has answered `prepareTypeHierarchy` since
dotnet/roslyn#83011 (C75), for D119's reason: supertypes are on the declaration line `resolveSymbol`
and `getSymbolSource` show, and subtypes are `findImplementations`.

## Diagnostics

**D67 — `getDiagnostics` is two completely different requests wearing one name, and it corrects what
comes back.** File scope goes through `textDocument/diagnostic` with no `identifier` (C9), which
needs the document *open* — a closed file answers zero items whatever the scope (C13) — so it opens
it with the bytes on disk and closes it again **unless it was already open**, because closing a
document the LSP half is mirroring would revert Roslyn's view to disk. Project and solution scope go
through `workspace/diagnostic`, which reports closed files only under a `fullSolution` compiler
scope (C14), so the first such call raises the scope, which stays raised for the session, and the
answer is cleaned of the three things C15 says arrive uninvited: `obj/**` and `bin/**` sources,
`.csproj` entries, and one copy per target framework. How long such a call waits, what a partial
answer says and how Razor files are added is D126, in [`../Engine/AGENTS.md`](../Engine/AGENTS.md).
Analyzer diagnostics are opt-in and the floor is `warning`, so the default answer is "what stops this
compiling" rather than everything an IDE would underline. An explicit `ids` list is the caller being
specific: it overrides the opt-in, and its rules are reported at any severity. `IDE0005` is a hint and
`CA1822` information (C16), and until 2026-12-23 (task n3zd) asking for either by name answered `ok` with
nothing in it, which reads as clean. `includeAnalyzers: true` names no rule, so the floor stays: three
files of this repository have 5, 6 and 14 diagnostics below it, so a project's can fill `maxResults`
with style. The note counts what that floor left out and names `minSeverity: "hint"`. A `minSeverity` the
caller gives always wins, without a note. Every answer carries the design-time caveat, and a
workspace-scoped one also says that open files were skipped.

## Code actions and fix-all

**D64 — A code action's id is derived, and the `Fix All:` entries are folded away.** An action has
no identity on the wire — opaque `data`, a title in a natural language, a list regenerated per
request — but `getCodeActions` and `applyCodeAction` have to be two calls about the same thing. So
the id is eight hex characters over `UniqueIdentifier` and `CodeActionPath` (C18), the two members
that say *which fix* rather than *where*: stable across calls and processes, distinct between
siblings that differ only in path, short enough for a model to retype. Roslyn also offers `Fix All: <title>`
as a *separate* action carrying `FixAllFlavors`, so three real choices arrive as five rows; since
`codeAction/resolveFixAll` accepts the plain action's own `data` (C20, S4b), the fix-all entry
becomes `fixAllScopes` on the plain action and disappears. An orphan `Fix All:` entry with no plain
twin is kept, so nothing is ever silently dropped. Nested actions are read out of
`NestedCodeActions` in the action's `data`, or in `command.arguments[0]` when it carries a marker
command instead (C18, C19), and each child gets its own id.

**D65 — Fix-all goes through `codeAction/resolveFixAll`, never through the marker command.**
`executeCommandProvider.commands` is empty (C19) — `roslyn.client.fixAllCodeAction` is a client-side
marker, not something to execute — and `codeAction/resolve` on a `Fix All:` entry returns no `edit`
at all (C20). The scope is mandatory and case-sensitive: a lowercase spelling fails with "Sequence
contains no elements" and an omitted one with an `InvalidCastException` (S4b), so the enum is
`Document|Project|Solution` and the tool argument that maps onto it is validated rather than
forwarded.

## An edit computed against other text

**D112 — An edit Roslyn computed against text that is not the file on disk is refused, not
written.** Roslyn answers about the text it holds, and for a document an LSP client has open that is
the client's text; the applier writes into the file as it is on disk (D61). When the two differ — an
editor sharing the engine with unsaved changes, or a file a shell command rewrote that the client
never re-sent, which the watcher does not hand to Roslyn either because it leaves open documents out
(D56) — every edit lands at an offset Roslyn never meant, and the wrong file used to be written and
reported `ok`. Issue #3 was one instance (D111 removed that cause); this is the guard for all of
them. `RoslynToolContext.ApplyEditAsync`, the one place the four mutating tools plan, asks
`IRoslynEngine.OpenTextAsync` for every file that received text edits, except one the edit itself
creates or moves, and refuses the plan — preview included — when the held text differs from the disk
text, naming the file and what to do. Line endings are compared away, because LSP positions are a line
and a character and a client holding the same lines with other terminators cannot move an edit. The engine answers from its mirror when it
hosts or owns the Roslyn (D91 puts every attached client's documents there), and an attached engine
asks the host with `claude-roslyn-lsp/documentText`, answered from the host's mirror and never
forwarded; the mirror matches the file a URI names rather than its spelling
(`DocumentMirror.FindFile`), because a client may encode a drive letter differently from this
server. An answer that cannot be had is null, which is the behaviour before this decision: a check
that cannot judge does not refuse.

## Running tests

**D132 — `runTests` runs the tests in a method, a class or a file through Roslyn's own
`textDocument/runTests`, as a run that outlives the call, one at a time.** Decided 2026-12-06. An
MCP-only client — Codex, Gemini CLI, Cursor — had no way to run a test through this server, and the
targeted test after an edit is the check `getDiagnostics`' design-time pass is not. Roslyn already
builds, discovers and runs (C87), so this is mediation, not a test runner (D1).

- **Addressing.** `symbol` (a name or a position, D63, D123) or `path`, exactly one. A symbol's range is
  the outline range of its declaration, the node `getSymbolSource` cuts (D124), so a method runs itself
  and a class its tests; a member that is not a test runs its class's tests, which is Roslyn's rule
  (C87) and shows in `total`. A path runs the whole file. The readiness gate comes first (D66).
- **A run outlives the call.** `Mcp/Engine/TestRunHub` sends one request per run under a token of its
  own and keeps what streams. A call waits `TestTools.RunBudget`, 40 s, D126's figure for the same
  reason: Codex's default tool timeout is 60 s, and the 180 s this repository's Codex pack allows may
  already be two-thirds spent on the readiness gate. Then it answers `outcome: "running"` with the
  counts so far and the run goes on. The next call for the same document and range joins it rather
  than building again, and gets its end; a run that ended unwatched is kept for that call and
  delivered once. One whose build has since been overtaken is dropped instead, as its build is of code
  that is gone: `BuildInputCount` moves for a changed file the engine told Roslyn of, an LSP client's
  edit to an open document, and such a document rewritten on disk behind its client (D133). So is one
  nobody came for in 15 minutes, D126's cap. A run still in flight is joined whatever changed, with a note, because replacing it would build
  beside it. The count a run answers for is taken when its request goes out, not when it was asked
  for, because the build reads the disk then: a run queued behind another builds what was edited
  meanwhile. A queued run whose turn comes after a change, with no call waiting, is dropped rather than
  built for nobody. The client's cancellation ends the wait and never the run: a `$/cancelRequest`
  stops none of Roslyn's work (C89), so cancelling would only throw the result away. The hub lets a run
  go 30 minutes after its request went out, when the backend changes, and at shutdown.
- **What a run keeps.** Not its whole stream: every stage's first message (the report orders stages
  by them), every message with counts (the test results) and every build line with `: error ` in it,
  up to 5,000 of those, and each stage's last 100 messages (a failed build's summary, discovery's
  verdict). A large solution's build of thousands of lines keeps about two hundred, and the answer
  reads the same.
- **One at a time.** Roslyn serves two runs side by side, so two runs are two `dotnet build`s of one
  project at once (C90). A second target waits for the first run, and says so.
- **Progress.** The tool takes the SDK's `IProgress<ProgressNotificationValue>`, bound to the
  request's progress token and absent from the schema, and reports each stage, each change in the
  counts and, every ten seconds of silence, a heartbeat — never a build line — so a client that measures
  a call by its silence does not abort a working run. `SmokeTest` proves the binding on the published
  binary.
- **The answer.** `status` and `note` (D66), `outcome` — `passed`, `failed`, `buildFailed`, `noTests`,
  `running` — the target, the project, the counts, each failure with its name, message and a stack
  trimmed to the frames in workspace files with relative paths, and for a failed build the errors
  read off the streamed build output in MSBuild's canonical form, each once (C88), never just "failed
  to run build". `Mcp/Tools/TestRunReport` reads the stream by its shape — stage order, counts,
  `[Outcome] Name`, indentation — because the words are localized; the English ones only sharpen a note.
  An empty discovery says which of C91's two reasons it was. A run Roslyn refused for another reason,
  or one that stopped, is a tool error with the stream's last lines. Lists are cut by D116.
- **Annotations: destructive, not idempotent, no `preview`.** It writes no source, but it builds,
  overwriting `bin` and `obj`, and runs the project's own code, whose effects nothing here bounds.
  `destructiveHint: false` would invite a client to auto-approve running arbitrary code. A call after a
  run was answered builds and runs it all again, so it is not idempotent. A preview of a run is the run.
- **Cost.** 1,927 characters of `tools/list`, 648 of them description and input schema;
  `ToolSchemaTests`' ceiling rose from 29,000 to 31,000 for this tool alone.
- **Sharing.** Through a shared host the request is forwarded with its token and each `$/progress` goes
  to the one client that asked (D88). An `OwnedRoslynEngine` that hosts used to consume every report
  under its own pass prefix before the host could route it, which dropped an attached engine's
  workspace pass (D126) and would have dropped its runs; it now hands those reports on as well.
