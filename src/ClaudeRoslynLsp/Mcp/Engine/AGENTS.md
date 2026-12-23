# Agent instructions: the engine behind the tools

> **Read this when:** you touch `IRoslynEngine` or an implementation of it — `OwnedRoslynEngine`,
> `NotWiredRoslynEngine`, the attached engine — the workspace status, the workspace diagnostic pull,
> a configuration round trip, or what moves the change count and the build count.
>
> One of the co-located instruction files indexed from the repository-root
> [`AGENTS.md`](../../../../AGENTS.md); read that first. The tools above this seam are in
> [`../AGENTS.md`](../AGENTS.md); the components below it are the mediation's, in
> [`../../Adapter/AGENTS.md`](../../Adapter/AGENTS.md), the idle recycle `OwnedRoslynEngine` runs is in
> [`../../Adapter/Recycling/AGENTS.md`](../../Adapter/Recycling/AGENTS.md), and sharing one Roslyn
> between processes is in [`../../Adapter/Sharing/AGENTS.md`](../../Adapter/Sharing/AGENTS.md).

## The seam

**D60 — The tool layer talks to an interface, and the fake lives in the test project.**
`Mcp/Engine/IRoslynEngine` is the whole of what the MCP half needs from a running Roslyn, expressed
at the LSP level: zero-based positions, `data` blobs passed through as `JsonElement`. Almost all of
this product's judgement — symbol addressing, per-TFM de-duplication, code-action ids, diagnostic
filtering, the edit applier, the preview cache — lives *above* that line, and none of it needs a
quarter-gigabyte child process to be exercised; `FakeRoslynEngine` answers with payloads transcribed
from a real server and the whole tool suite runs in two seconds. The seam is at the LSP level rather
than at a domain level on purpose: a `FindReferences(symbol)` method would put the interesting
decisions on the far side of it, where no test can reach them. Its shapes are a **third**
source-generated context, `Mcp/Engine/RoslynEngineJsonContext`, chained with neither of the other
two — D7's rule is about chaining, not about counting, and merging this into
`Protocol/LspJsonContext` would give the mediation and the MCP half one file to fight over.

**D75 — The MCP half composes the mediation's components; it does not share its session.**
`Mcp/Engine/OwnedRoslynEngine` reuses every class that carries a decision — `ServerEndpoint` and the
authored `initialize` in it (D14), `ReadinessGate` (D46), `ConfigurationResponder` (D48),
`RegistrationTracker`, `ProgressTracker`, `ServerRequestHandler`, `WorkspaceOpener`,
`RoslynSupervisor` (D57), `FileWatchBridge` (D55-D56), `DocumentMirror`, `IdMap` (D47),
`LaunchedRoslynFactory` (D50), `SolutionDiscovery` (D39-D42) — and writes only the lifecycle glue
that joins them. The alternative on offer was extracting a `BackendSession` shared with
`AdapterSession`, and it was declined on the evidence: that class's glue exists to *serve a peer* —
two id maps, byte forwarding with an id rewrite, a queue of somebody else's requests, call-hierarchy
de-duplication on the way back — and none of it exists where the caller is a method on the object. A
shared session would mean inventing an abstraction for "the peer" whose only second implementation
is "there isn't one", and putting that refactor underneath a mediation that took a live session to
get right. The shared engine (D87) — one host, one attach client — is where the two lifecycles
genuinely merge, and that is the seam worth cutting along. The three small helpers that *were*
duplicated are shared instead: `Adapter/RoslynResponses` completes a response, reads an error code,
and builds a `$/cancelRequest`. So is the rule for a start that throws (amended 2026-11-28):
`Adapter/BackendStartFailure` calls it a cancellation only when the owner's own token is cancelled,
because a timed-out download is a cancellation too (C71), and the two copies it replaced were wrong
in the same way.

**D76 — The `mcp` verb starts Roslyn as soon as a client shows up, not from the first tool call.**
Every MCP client starts its servers when the session starts and may not call a tool for minutes, so
launching then spends the 3-45 s load (C31, C53) during time the user is already spending; a first
tool call then answers immediately instead of being the thing that pays. A session that never asks a
C# question pays for a child process it did not need, and that is the trade taken deliberately: the
alternative makes the *first* question the slow one, and the first question is the one that decides
whether the model uses these tools again. *Shows up* depends on the revision. On 2025-06-18 it is
`notifications/initialized`. 2026-07-28 has no handshake, so no such notification: 1.0.0 waited for
one that never came, and every client on that revision paid the load on its first tool call
(amended 2026-11-28). There it is the client's first request of any kind, `server/discover` or not.
`Mcp/EagerStart` is an incoming message filter (`WithMessageFilters`, ModelContextProtocol 2.4.0)
rather than a notification handler, which could only wait for the notification: it reads a
request's revision from the `_meta` the SDK has already projected onto it, passes every message on
unchanged, and fires once per process whatever follows. Tools still gate on
`EnsureReadyAsync(CLAUDE_ROSLYN_LSP_READY_TIMEOUT_SECONDS)`, which starts the engine itself if
nothing has, and answer `loading` rather than hanging (D66). While the machine is short of memory
nothing has: `StartEagerly` then leaves the start to that first call (D134, in
[`../../Adapter/Recycling/AGENTS.md`](../../Adapter/Recycling/AGENTS.md)).

## Settings, status and the workspace pull

**D77 — Changing a Roslyn setting is a round trip, and the answer outranks every standing one.**
`ConfigurationResponder` gains runtime overrides that sit *above* the client's own settings, the
environment and the defaults, because an override is set by a call that cannot
work without it — a solution-wide pull needs `fullSolution` (C14), `formatCode organizeUsings: true`
needs the format option — where every other layer is a standing preference. Losing to a static
setting would make those calls answer emptily and successfully. The change is a
`workspace/didChangeConfiguration` notification, and the engine then *waits for the
`workspace/configuration` request Roslyn issues in response*, because that pull is the only
observable moment at which the value is in effect. Two seconds, and a build that stopped re-pulling
gets a logged warning rather than a failed call.

**D78 — The project list is read off the solution file, not asked for.** Roslyn's custom methods
(C39) have no "describe the workspace" request, and the only thing that names a project is a log
line the default child level does not emit (D37). `Mcp/Engine/WorkspaceProjects` therefore reads the
`.slnx`/`.sln` for its project entries and each project file for a literal `TargetFramework(s)`;
`Mcp/Engine/WorkspaceLoadTracker` layers on what Roslyn *does* report — the progress stream's
`Loading N project(s)` and, when the level is raised, the per-project outcomes. The target
frameworks are a text scan and a best effort, exactly as D41's project count is: a project that gets
its TFM from a `Directory.Build.props` reports none, because an empty list reads as "not known"
where a wrong list would read as a fact. Evaluating a project file properly means MSBuild, which
hard rule 1 and the package budget both refuse.

**D84 — `getWorkspaceStatus` reports how this server got its Roslyn.** `engine: "owned"` means this
process launched one of its own; `engine: "attached"`, with `hostProcessId` beside it, means it is
using the one another `claude-roslyn-lsp` process launched for the same solution (D23). Reporting
the distinction is the point: whether a session running both servers has one Roslyn or two is the
difference between 0.3 GB and 0.6 GB on a small solution and rather more on a large one, and this is
where that stops being a paragraph in the README and becomes something an answer says. `processId`
still names Roslyn itself in both cases, so the two numbers answer two different questions.

**D82 — `workspace/diagnostic` needs the analyzer scope raised as well as the compiler one, and a
fix-all looks for its site in the cheapest place that can answer.** C14's second sentence, which
cost a live run: with only `dotnet_compiler_diagnostics_scope` at `fullSolution`, a closed file's
compiler errors are reported and its IDE and CA diagnostics are not — so `fixDiagnostics IDE0005
scope: "solution"` answered "no occurrence of IDE0005" on a solution that has one. `IRoslynEngine`
therefore has a second scope member, and `DiagnosticQuery` raises it only when `includeAnalyzers` or
an explicit `ids` list says the caller wants analyzers, because every analyzer over every file is
the expensive half and D48's standing answer stays `openFiles`. Raising it is still not *sufficient*
on a busy machine (C57), so `fixDiagnostics` no longer depends on it: given a `path` it finds the
site with a **document** pull, which always carries analyzer diagnostics, whatever scope the fix
itself is asked to reach. The site and the reach are two different questions and were being answered
by one call.

**D83 — A workspace diagnostic pull is bounded, falls back to the last report, and is confirmed
after a scope change.** Three behaviours, one method, all of them C57 and C58. Bounded, because the
pull is a long poll and an unbounded one makes a second `getDiagnostics scope: "solution"` a call
that never returns. Falling back to the previous report rather than to nothing, because Roslyn
holding the request *means* "nothing has changed since I last told you". And sampled again for a
short budget after a scope change — waiting for Roslyn's own `workspace/diagnostic/refresh` where it
sends one, and stopping as soon as the report is no longer the one the first pull returned — because
the change does not reach the pull that follows it and a pull already waiting is not woken by it.
The budget is eight seconds and deliberately short of what a contended machine needs: sampling for
thirty did not rescue that case either, and it made every call where the first pull was already
right thirty seconds slower for nothing. The one case that is not a fallback is the **first** pull
of a session: with nothing cached, a timeout throws a sentence naming `scope: "project"` and `scope:
"file"` rather than answering with an empty list, because an empty list would say "nothing was
found" about a solution nothing had looked at — which is the failure this product exists to remove.
That path is not hypothetical: OrchardCore's 239 projects do not finish a first solution-wide pass
inside 120 s (C61). *Amended 2026-12-05 by D126:* the pull is now a streamed pass that outlives the
call, the 120 s wait and its refusal are gone, and a held pull is complete the moment it has
re-streamed what the last answered pass did (C77); the bound and the scope confirmation stand.

**D126 — A project- or solution-scoped diagnostic pull is a streamed pass that outlives the call,
and a call answers inside 40 s with what has arrived and how much of its scope that covers.** Roslyn
computes a workspace pull one source at a time and, given a `partialResultToken`, sends each report
the moment it has it (C76), so waiting for the whole answer was a choice, and on a large solution the
wrong one (C61).
- **One pass, in the background.** The first project- or solution-scoped call starts a pass under a
  fresh token; `Mcp/Engine/WorkspaceDiagnosticCache` merges what streams in, per URI — a pass's first
  report replaces earlier passes', a second is another framework and sits beside it, `unchanged`
  keeps, a complete pass drops what it no longer reports — and the engine forgets cache and pass when
  the backend changes (D98) or a scope does (C57). A call waits `DiagnosticQuery.WorkspaceBudget` and
  answers; the pass goes on, and the next call joins it. It ends when Roslyn answers; at
  `OwnedRoslynEngine.PassCap` (15 min, against first passes of 35 s on Quartz.NET and 92 s on
  OrchardCore); when the backend or scope changes; or, warm, once it has streamed every project file as
  often as the last answered pass did — the moment Roslyn starts holding it (C77) — complete, and let go
  at once rather than after D83's ten seconds. Silence before a pass's first report is Roslyn
  computing, never a hold (C77): a rule that read it as one stopped OrchardCore's recomputing second
  pass and answered "0 of 239". Only a stream that started, stopped short of the last answered pass
  and then went a minute without a report (`OwnedRoslynEngine.StalledPass`) is let go, and says it
  stopped. A pass that started before this engine told Roslyn a file changed (a tool's edit, its
  watcher, an LSP client's edit — D133) is replaced by the next call rather than joined. Roslyn's
  refreshes are not that signal: OrchardCore sends one every two seconds with nothing edited (C77).
- **Coverage is counted in project files, and Roslyn's answer is the measure.** A project is analysed
  once its file has reported per framework (C76): as often as in the last answered pass, else as often
  as its file states frameworks (D78). A project-scoped call answers when its project is analysed, a
  solution-scoped one complete only when the pass is. A project that failed to load is absent from the
  stream (C77), so a complete pass names the listed projects it never reported, and a project-scoped
  call about one is refused rather than answered with an empty list.
- **Never a partial answer as the whole one.** Partial: `ok`, `hasMore`, and a note that leads with
  how many projects are analysed after how long and that the pass continues. Nothing in scope yet:
  `loading`, "not a clean result", and only `scope: "file"` as the faster question — project scope
  reads the same pass, so D83's refusal that sent agents there is gone. `fixDiagnostics` reports "not
  found yet" as that. No result field was added (D20): `DiagnosticsResult.Incomplete` is internal.
- **Forty seconds** is a judgement about the agent, not a client's limit (Codex allows 300 s): long
  enough for Quartz.NET to answer whole on its first call (a 35 s pass, plus C57's settle), short
  enough that no call stands for a minute when a coverage the agent can act on would serve it better,
  and the 120 s that ended in nothing showed waiting does not scale. OrchardCore answers "nothing
  yet", then partial, then whole.
- **Razor files are pulled as documents beside the pass** (`Mcp/Tools/RazorDocuments`), because the
  workspace pull says nothing about them (C78): those of projects whose file names a Razor SDK, four at
  a time inside the same budget, a cut counted in the note. What each file answered is kept until it or
  `IRoslynEngine.ChangeCount` moves, so successive calls cover a set one call cannot — OrchardCore's
  1,617 files — instead of starting again from the first. Per-document pulls were measured for C#
  too and refused (C78): the whole pass's CPU for one framework of one project, a refresh per open
  and close, and open documents a concurrent pass skips (C15).
- **Through a shared host** the pass is forwarded with its token, and each `$/progress` carrying it
  goes to that client only (D88, D89 in [`../../Adapter/Sharing/AGENTS.md`](../../Adapter/Sharing/AGENTS.md)).

The scope round trip is D82's and D83's: after a change the cache is dropped, the pass starts after
the refresh and the settle, and a pass Roslyn answers inside `ScopeConfirmBudget` that still looks
like the old scope — no project reported, or the count from before — is sampled again.

## What moves the change count

**D133 — An LSP client's edit to a document it has open moves the engine's change count, whichever
verb hosts the shared Roslyn.** Decided 2026-12-06 (task zz5r). `IRoslynEngine.ChangeCount` moved for
a new backend, the engine's own writes (`NotifyFilesChangedAsync`) and its watcher's batches. A
client's `didChange` and `didSave` reached Roslyn without counting, and the watcher skips an open
document (D56). So after Claude Code's `Edit` on a file the `lsp` half had open, a run that ended
unwatched was delivered as current (D132) and an older pass was joined (D126).
- **What counts** (`Adapter/Sharing/WorkspaceChange.Counts`):
  - `didChange` always.
  - `didSave` always: Roslyn's text is unchanged, but a test run builds from the disk (C87), and the
    save is the only word of that for an open document.
  - `didOpen` only when its text differs from the disk, line endings compared away as D112 compares
    them. Different text is an unsaved edit Roslyn now answers from. Claude Code opens every file it
    reads, and a look must not throw away a 30-second pass.
  - `didClose` by the same rule, on the text Roslyn held until then.
  - A text or file that cannot be read counts.
- **`mcp` hosts** (the plugin's shape, D76). `SharedRoslynHost` judges each attached client's document
  notification, and an attached engine's `workspace/didChangeWatchedFiles`. It then calls
  `ISharedEngineHost.RecordClientChange`, which moves the hosting engine's count.
- **`lsp` hosts, and every other attached client.** The host sends `claude-roslyn-lsp/workspaceChanged`
  (D105's model, in D89's fan-out set) when one attached client changes something. It sends it too when
  its owner raises `ISharedEngineHost.WorkspaceChanged`: for its client's counted notifications, its
  watcher's batches and an engine's writes. An attached engine moves its count once per notification.
  It reads no order into the host's number, which only rides along.
- **Coalescing is on the pipe, not on the count.** Moving the count starts nothing: a run or a pass is
  compared with it when the next call comes. A burst of keystrokes between two calls therefore costs
  that call what one edit would.
  - The host sends the first change after a quiet window at once.
  - It sends the rest of that window as one notification when the window closes, carrying its number
    as it stands. That is at most one per `SharedRoslynHost.AnnouncementWindow` (250 ms) to each client.
  - An attached engine's flush before a tool call (D129) sends a pending one at once.
- **`CLAUDE_ROSLYN_LSP_SHARE=off`** needs nothing. Each verb has a private Roslyn, the editor's
  documents are in the other process's mirror, and this engine's watcher counts the disk write.
  `OwnedRoslynEngineChangeCountTests` holds that.
- **Each consumer is now right.**
  - `TestRunHub` (D132) drops a finished run after an editor's edit, and does not build a queued run
    for nobody.
  - The workspace pass (D126) is replaced rather than joined.
  - `Mcp/Tools/RazorDocuments` forgets what it pulled. That is conservative, as it already was for a
    tool's write: every kept file, for any edit.
- **What stays open.**
  - An engine's own write comes back to it from its host as one more move. That is conservative.
  - An attached engine reads an announcement one pipe hop late. A write the host's batch was still
    holding can therefore be compared before its word arrives. D129's flush is a notification by
    design, and the hop is well under a millisecond.
  - A `didOpen` carrying the text a client's own `Edit` just wrote, read before the watcher's event,
    counts nowhere. The operating system's event normally comes first (C84).
  - A shell write to an open document moved nothing (D56), although `runTests` builds from the disk.
    The amendment below closes it.

*Amended 2026-12-06 (task xnjq): two counts.* `sed -i`, a script or a `git checkout` that rewrites a
document a client holds open reached no count, because the watcher drops it: Roslyn answers from the
client's text (D56). A test run builds from the disk (C87), so a run that ended unwatched before such a
write was delivered as current (D132).
- **`IRoslynEngine.BuildInputCount`** is what a build reads: `ChangeCount` plus each such write, so it
  moves whenever `ChangeCount` does, by construction. `TestRunHub` reads it. The workspace pass (D126)
  and `Mcp/Tools/RazorDocuments` keep reading `ChangeCount`: Roslyn's text did not change, and a pass
  replaced for nothing costs the 30 seconds it exists to save.
- **The watcher still posts nothing for an open document.** `FileWatchBridge` raises
  `OpenDocumentChangedOnDisk` instead, at once rather than with the batch, and its owner moves its build
  count.
- **Through a shared host** that watcher is the host's, the only one (D88). Its owner raises
  `ISharedEngineHost.WorkspaceChanged` with `WorkspaceChangeKind.Disk`, and the announcement carries
  `"disk": true`, so an attached engine moves its build count alone. D133's window still coalesces: one
  that gathered an edit is announced as an edit, one that gathered only such writes as `disk`. A field
  that is missing or unreadable reads as an edit, which moves both counts.
- **The same write, twice.** Claude Code's `Edit` writes the disk and sends `didChange`: both counts
  move, and the watcher's event moves the build count once more. A count only answers "has anything
  changed since", so one move too many costs nothing. `didSave` still moves both, as it did.
- `SharedWorkspaceChangeTests` holds both host shapes and the window, `OwnedRoslynEngineChangeCountTests`
  `CLAUDE_ROSLYN_LSP_SHARE=off`, where a document this engine holds open is the case.
