# Agent instructions: the idle recycle

> **Read this when:** you touch when an idle Roslyn is stopped or how it comes back: `BackendRecycler`
> and its policy, what counts as activity, the memory baseline and the threshold, a machine short of
> memory, the readiness gate's dormant state, the stop by protocol, or either owner's `IRecycleTarget`.
>
> One of the co-located instruction files indexed from the repository-root
> [`AGENTS.md`](../../../../AGENTS.md); read that first. The gate, the endpoint and the crash path a
> recycle works through are the mediation's, in [`../AGENTS.md`](../AGENTS.md).

## One policy, two owners

Both owners of a Roslyn — `AdapterSession` in the LSP half and `OwnedRoslynEngine` in the MCP half —
run `BackendRecycler`. The rest of the recycle lives beside the code it touches: the compactor (D101)
and the conserve level (D104) in [`../../Roslyn/AGENTS.md`](../../Roslyn/AGENTS.md), what the session
file and the attached clients are told (D102, D103, D105) in
[`../Sharing/AGENTS.md`](../Sharing/AGENTS.md), and `doctor`'s view of every host (D107) in
[`../../AGENTS.md`](../../AGENTS.md).

**D95 — One activity clock per Roslyn, owned by the process that owns the child, and it counts only
what a person asked for.** `Adapter/Recycling/BackendRecycler` stamps it. In `lsp` mode every client
message counts except three: `shutdown` and `exit` (waking a dormant Roslyn to shut it down again
would be a whole load spent on a goodbye) and `$/cancelRequest` (the client giving up is the
opposite of using it). In `mcp` mode the stamp is `EnsureReadyAsync`, which every tool calls first —
`getWorkspaceStatus` included — plus a tool's document opens and closes and its file-change
notifications. A shared host's clock is also fed by every attached client through
`ISharedEngineHost.Recycler`, with the same three exclusions and two more: an attached
`textDocument/diagnostic` and `workspace/diagnostic`, because an attached LSP session's bridge sends
those in reaction to the `workspace/diagnostic/refresh` the host fans out (D89), and Roslyn sends a
refresh whenever background analysis settles or a project file changes — counting them would let
Roslyn keep itself awake through its own clients. What never counts: the bridges' own traffic
(`AskAsync`, `NotifyServer`), `ServerRequestHandler`'s answers, and anything Roslyn originates. A
process whose engine is *attached* owns no child, never recycles, and reaches the host's clock
through the messages it forwards — and an attached MCP engine also sends
`claude-roslyn-lsp/activity` at the start of every tool call, which the host counts and swallows,
because the pull exclusion cannot tell a bridge's refresh-driven pull from a person's
`getDiagnostics scope: "solution"`, and that call sends nothing else.

**D96 — A grown backend whose session has gone idle is stopped, and relaunched lazily by the next
request; the gate has a `Dormant` state for the gap.** The recycle fires when the window
`CLAUDE_ROSLYN_LSP_IDLE_RECYCLE_MINUTES` (20; `0` is off) has passed since the last activity, the
gate is open, nothing is held or in flight, and the newest memory sample exceeds the threshold
(D100). Lazily, because a quiet session may never ask again and an eager reload would pay the load —
and most of the growth back — for nothing. `ReadinessGate.MarkDormant` closes the gate *before*
Roslyn is told anything, so whatever arrives from then on is held rather than forwarded into a
server that is shutting down. Dormant is not `MarkRestarting`: a restarting gate arms the load
budget at once and would open itself `READY_TIMEOUT_SECONDS` later onto no backend, narrating a load
nobody started every ten seconds. A dormant gate holds with no clock, mirrors document notifications
and drops the rest, and **every request it holds raises `HeldWhileDormant`**, which is wired to the
activity clock: the gate is the one place every request passes through — the client's, an attached
client's, a D74 re-hold, a shared forward waiting to be asked again — so it is the one place that
can promise none of them waits for ever. The wake is `MarkWaking` → `Starting` with the timers
armed, so the budget counts from the wake; then the crash path's reconnect (D57) — mirror replayed
at its latest *unsaved* text, solution re-opened, `ReapplyConfiguration` — and one
`window/logMessage` (lsp) or log line (mcp) saying why the next answer is slow. A recycle abandoned
before Roslyn heard anything — a request slipped in, activity arrived since the decision — reopens
through `CancelDormant`, which deliberately does not raise `Opened`: nothing downstream was told the
gate had closed. **Neither the stop nor the wake may strand the session (the 0.2.0 review,
2026-10-20).** A recycle target never throws once its gate is dormant — a failure before Roslyn was
told anything undoes the recycle, one after it ends the process and retires the endpoint by hand —
and if one ever does the policy asks it `IsDormant` instead of assuming the backend still runs,
because a dormant gate under a running policy holds every request for ever and wakes nothing. A wake
whose relaunch fails refuses only what was held for it (`-32603`, "the next request tries again")
and returns the gate (`ReturnToDormant`) and the policy (`OnWakeFailed`) to dormant, failing the
session only after `BackendRecycler.MaxConsecutiveWakeFailures` (3) in a row, because a wake is a
launch the session would never have made had it kept its child and a transient failure in it must
not end a session that was working.

**D97 — A recycle stops Roslyn by protocol, never by disposing the connection, and kills it only
through a seam that touches nothing else.** `ServerEndpoint.StopByProtocolAsync` sends `shutdown` (5
s), `exit`, and waits 10 s for `Connection.Exited`; the read loop then sees the stream end, which is
what tells the owner the backend has gone. Disposal is the wrong primitive because for a shared host
disposing the *current* connection is what withdraws the session file and closes every attached
client's pipe (D93) — a recycle that disposed would turn "the backend went quiet for a reload" into
"the host went away" for every other process using it. A Roslyn still alive after `exit` is ended
through `RoslynConnection.Terminate`, which the launcher sets to a process-tree kill and the sharing
wrapper passes straight through, and which leaves the connection — and the sharing built on it —
exactly where it was. `StopByProtocolAsync` itself never throws — a faulted `Exited` is a backend
that is gone, and a kill that fails is logged (a tree kill throws `AggregateException` when part of
the tree is somebody else's, which `RoslynConnection.Kill` now catches) — because its caller has
already closed the gate (D96).

**D98 — The endpoint of a backend that has gone is kept until a successor exists, and everything
that described it is forgotten when one connects.** After a crash the dead endpoint used to be
dropped with `_server = null` and never disposed, which leaked a process handle per relaunch; with
recycles once per idle period over days that matters. It is now kept as `_retired` and disposed in
`ConnectAsync` right after the successor is adopted — by which time the sharing factory's generation
has moved on, so the wrapper releases the dead process's handles without stopping hosting — or at
session stop, where for a *dormant* host it is the only connection there is and its disposal is what
still withdraws the session file. In the same place the registration table is cleared
(`RegistrationTracker.Clear`): entries are keyed by the id Roslyn minted, a new process mints new
ones, and without the clear a session recycled hourly for a week would stand its watchers up from
168 identical sets. The MCP engine also forgets C45's process id and its cached workspace report
there, on every relaunch rather than only after a wake: a pull the new process holds means "nothing
new since I last told you", and it has told this engine nothing yet (C58).

**D99 — A recycle never spends the crash budget, and a crash after one gets all of it.** The owner
records "recycling generation g" in `_stateLock`, in the same block that captures the server, and
`OnBackendGone` reads it in its own lock block: the backend going away while that flag names the
current generation is the recycle — the supervisor (D57) is not asked, nothing is relaunched, the
gate stays dormant — and a death during the stop is simply the exit that was asked for. The flag is
cleared there, and the generation is bumped as for a crash, so a backend that dies after the wake is
a different generation and therefore a crash with two restarts in ten minutes in front of it. A
client request that passed the gate in the instant before it closed is re-held by the D74 path into
the dormant gate — holding it wakes the backend — so the request that raced the recycle is also the
one that undoes it. The MCP engine has no replay for a tool call already at Roslyn, so it abandons
the recycle whenever anything is in flight once the gate has closed, and replaces `_opened` as the
gate closes so a tool call that stamps activity from then on waits for the relaunched workspace.

**D100 — The baseline is per backend generation, the metric is private bytes on Windows and the
working set elsewhere, and the threshold is `max(baseline × factor, baseline + 512 MB)`.** The
baseline is sampled once, 60 s after the workspace has really loaded — the gate opening into
`ProjectsLoaded`, or the `projectInitializationComplete` that arrives after a `LoadTimedOut`
(`ReadinessGate.LoadedLate`) — because the instant of `projectInitializationComplete` is not the
settled size — the first pulls, the analyzers' first pass over the open documents and the build
hosts winding down land in the seconds after it — and because a sample taken a minute after a
*timeout* is a workspace still loading, whose low threshold would recycle a solution slower than its
budget every idle period (the 0.2.0 review). The process is the child this process launched: C45's
`_roslyn_processId` when it names that child, the child's own id when it does not
(`BackendRecycler.ChooseProcess`), because a wrapper on `CLAUDE_ROSLYN_LSP_ROSLYN_PATH` — or the
`fake-roslyn` verb, which announces 4242 — names a process this adapter never started. On Windows
the working set is the wrong number: the OS trims an idle process's working set as soon as anything
else wants memory, and a grown child was observed at 119 MB of working set over 711 MB of private
bytes — a threshold on the first would keep exactly the child the recycle exists for. On Linux
`PrivateMemorySize64` is not the anonymous resident memory a GC heap is, and the resident set is
what the kernel's own accounting uses. The factor (`CLAUDE_ROSLYN_LSP_RECYCLE_GROWTH_FACTOR`, 2,
invariant-culture decimal, 1.2-20) alone is wrong at both ends — doubling a 300 MB baseline is
growth one find-references produces — so the 512 MB floor decides small solutions and the factor
decides large ones. The policy looks once a minute and decides synchronously in the timer callback,
so the decision is made at the moment the clock says; and it never looks at all while the gate is
not open or while anything is held or in flight (`IdMap.PendingCount`, which includes an attached
client's forwards and the bridges' pulls, all of them bounded).

**D106 — An idle shutdown regardless of size exists and is off.**
`CLAUDE_ROSLYN_LSP_IDLE_SHUTDOWN_MINUTES` recycles after that much idle time whatever the backend
holds — the issue's second proposal, for a machine running a dozen sessions where four children that
have answered nothing for 22 hours are 1.7 GB nobody is using. Off by default because every relaunch
costs a whole solution load: growth takes the children that grew, and D134 the idle ones once memory
is short. When several rules are due, this one is the reason given. It needs no baseline and skips the
compaction step, which belongs to the growth rule.

**D134 — While the machine is short of memory, a backend idle for five minutes is stopped whatever its
size, and `mcp` starts none before a tool asks.** On 2026-12-23 a 32 GB machine with 0.6 GB free ran
eighteen adapters. Six held a Roslyn of 300-725 MB, 3.2 GB private together, one of them idle for half
an hour. None had grown past D100's floor, so no rule would ever have stopped one.
- **The rule** is a third one in the same recycler (D96), so its stop, its dormant gate and its wake are
  the ones that exist. It needs no baseline and no compaction, like D106's shutdown. `BackendRecycler`
  asks in the order idle shutdown, low memory, growth, and the first that is due is the reason given: in
  the log line, in the session file (`lastRecycleReason`) and in `doctor`.
- **Short** is the .NET runtime's own line for a high memory load, `GCMemoryInfo.HighMemoryLoadThresholdBytes`:
  90 % of physical memory, or of a container's limit, and a little more from 80 GB up. The runtime reads
  the load with `GlobalMemoryStatusEx`, `MemAvailable` or a cgroup's figures, so no platform code is
  needed here. It keeps the load of the *last collection*, though, which in an idle process may be hours
  old, and is zero before the first. `MachineMemory.Read` therefore forces a gen0 collection first. Over
  90 s on that machine the figure without one stood at 93 % while the load moved between 87 % and 96 %;
  with one it equalled `GlobalMemoryStatusEx` in 30 samples of 30, for about 0.1 ms each.
  `DOTNET_GCHighMemPercent`, a hexadecimal percentage, moves the line, so the rule can be watched on a
  machine with room; Roslyn inherits it.
- **When.** At the look once a minute (D100), and only for a backend already idle for the window, so a
  session in use never pays for a reading. Each host looks at its own moment of the minute and measures
  then, so hosts stop one after another only for as long as memory is short.
- **On by default, at five minutes** (`CLAUDE_ROSLYN_LSP_LOW_MEMORY_SHUTDOWN_MINUTES`), where D106's is
  off: a reload costs one session seconds, a machine that is paging costs every session, and nobody
  looks for a variable before the machine is full. It is separate from
  `CLAUDE_ROSLYN_LSP_IDLE_RECYCLE_MINUTES`, so `0` there leaves it on.
- **The eager start waits too.** D76 loads a solution for a client that may never ask, a dozen of them on
  that machine, and this rule would stop each five minutes later. `OwnedRoslynEngine.StartEagerly` leaves
  the start to the first tool call while memory is short. With room, D76 stands: starting lazily for
  everybody would make every first question the slow one to spare the machines that are full. `0`
  switches this off with the rule.
- **Only the real launcher's sessions look at the machine.** The scripted backends get no reader, so a
  smoke leg or a test does the same on a full machine as on an empty one.
