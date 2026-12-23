# 1.4.0

- The 1.3 surface is kept whole: every tool, argument, environment variable, verb and plugin option
  of 1.3.0 works as it did, but for the two defaults described next. This release adds one variable,
  `CLAUDE_ROSLYN_LSP_LOW_MEMORY_SHUTDOWN_MINUTES`.
- **An idle Roslyn is stopped early while the machine is short of memory.** While a tenth of the
  memory or less is free, a Roslyn nothing has asked anything for five minutes is shut down whatever
  its size, and the next request loads the solution again. Until now a machine running many agents
  kept every idle Roslyn that had not grown; six of them held 3.2 GB on the 32 GB machine this was
  measured on. While memory is short the `mcp` server also loads the solution at the first tool call
  instead of when a client connects. `CLAUDE_ROSLYN_LSP_LOW_MEMORY_SHUTDOWN_MINUTES` sets the
  minutes, and `0` switches both off.
- **Fixed: `getDiagnostics` with `ids` reports the rules you name at any severity.** It dropped
  everything below a warning first, so asking for `IDE0005` or `CA1822` answered `ok` with an empty
  list, which reads as clean. An explicit `minSeverity` still decides. `includeAnalyzers` without
  `ids` keeps its floor at warning, and now says how many diagnostics that left out and how to list
  them.
- `doctor` says how much memory the machine has free, whether that counts as short, and why each
  shared Roslyn was last stopped. `doctor --json` has the same as `machineMemory` and
  `lastRecycleReason`.
- The README says which two settings to use on a machine with
  [many agents](https://github.com/lahma/claude-roslyn-lsp#many-agents-on-one-machine).
- The skill no longer offers a go-to-type-definition that Claude Code's `LSP` tool does not have, and
  `applyCodeAction` no longer says that "Move type to X.cs" renames and deletes files.
- Roslyn stays pinned at 5.12.0-1.26426.8.

# 1.3.0

- The 1.2 surface is kept whole: every tool, argument, environment variable, verb and plugin option
  of 1.2.2 works as it did. This release adds one tool, `runTests`. **The Claude Code plugin now needs
  Claude Code 2.1.288 or later**; an earlier one refuses to load it.
- `runTests` runs the tests in a test method, a test class or a file. Roslyn builds the project and
  runs them through VSTest, and the answer is the passed, failed and skipped counts, each failure's
  message and stack, or a failed build's compiler errors. A run not done in 40 s goes on, and calling
  again with the same arguments waits for it. Codex, Gemini CLI and Cursor can now run a test through
  this server. Test projects that run only on Microsoft.Testing.Platform need a later Roslyn.
- Claude Code's LSP calls now wait for a solution that is still loading. Since 2.1.288 Claude Code
  gives up on an LSP request after 60 s, and the adapter holds a request until the solution has
  loaded, for up to 120 s, so a slow load failed its first calls. The plugin sets `requestTimeout` to
  150 s, which Claude Code before 2.1.288 does not accept.
- In a Claude Code session with a solution or project to open, `resolveSymbol` and `findReferences`
  are loaded upfront, so the model can call them without searching for them first. Every other tool,
  and every tool in a session with no C#, stays deferred.
- A request with `"params": null` no longer kills Roslyn, and one whose `params` is a string, number
  or boolean is refused with `-32600`. A request that crashes Roslyn anyway is asked again once after
  the restart; if Roslyn dies on it a second time, that request gets an error and the session carries
  on. Before, one such request ended the session.
- After Claude Code edits a file the LSP server has open, test runs and solution-wide diagnostics
  from before the edit are no longer returned as current, whichever server hosts the shared Roslyn. A
  test run from before a script rewrote such a file (`sed -i`, `git checkout`) is not either.
- When two Claude Code sessions in the same repository share one Roslyn, the second session's
  solution-wide `getDiagnostics` got nothing back. It now gets the same answer as the first.
- On Linux, a file replaced in place — this product's own edits, `sed -i` — is now recognised as
  changed, by asking Roslyn whether a project already holds it. MCP edits no longer reload every
  project they touch there, and `getDiagnostics` straight after a `sed -i` is no longer stale.
- An edit to a file Roslyn has just been handed as text no longer makes Roslyn reload its project,
  which saved a design-time build of each single-target project the edit touched (1.2-1.4 s each).
- The skill teaches the refactorings Roslyn offers as code actions — extract a method or an interface,
  introduce a constant or a parameter, and others — and no longer claims `getTypeMembers` answers for
  NuGet or BCL types.
- Roslyn stays pinned at 5.12.0-1.26426.8.

# 1.2.2

- A file edited behind the server's back, by an agent's own `Edit`, `Write` or `sed -i` or by a
  script, is handed to Roslyn before the next MCP tool asks. In 1.2.1, `getDiagnostics` on a caller
  straight after such a rename could still report the old name as missing (CS1061) for a few hundred
  milliseconds.
- A file rewritten by moving a temporary file over it, which is how this product's own edits and
  `sed -i` write, is now reported to Roslyn as changed rather than deleted and created again. On
  Windows an MCP rename no longer makes Roslyn reload each project it touched (1.5-2.6 s a rename),
  and `getDiagnostics` straight after a `sed -i` is no longer stale. Linux reports such a move as a
  new file, so there the reload stays.
- Roslyn stays pinned at 5.12.0-1.26426.8.

# 1.2.1

- The mutating tools answer only once Roslyn's workspace holds the edit. `getDiagnostics` straight
  after a rename, a fix or a format no longer reports the old symbol as missing. In 1.1.0 and 1.2.0
  a caller could show a false CS1061 for a few hundred milliseconds after an apply, and an agent
  checking right after the edit, as the skill tells it to, saw it.
- "Move type to X.cs" now waits until every target framework's project holds the new file, so a
  user of the moved type compiles cleanly straight after it. It takes a second or a few longer than
  before. If Roslyn has not added the file within 10 s, the answer names it.
- Roslyn stays pinned at 5.12.0-1.26426.8.

# 1.2.0

- The 1.1 surface is kept whole: every tool, argument, environment variable, verb and plugin option
  of 1.1.0 works as it did. This release adds two tools, `getSymbolSource` and `getCallHierarchy`,
  and serves the C# in Razor files.
- **A `path:line:col` now names the symbol at that position.** Pointed at a usage, such as a call or a
  local, it used to mean the method around it. So `findReferences` answered for the wrong symbol,
  and `renameSymbol` renamed the calling method and wrote it to disk. It now means what is used
  there. `resolveSymbol` at a position reports that symbol and the type there, which is how a client
  without an `LSP` tool asks "what is this".
- `getSymbolSource` returns one declaration's source, with its doc comment and attributes, by name or
  position, so an agent reads one member instead of a whole file. A long one is cut at a whole line
  with the `offset` to read on from.
- `getCallHierarchy` lists who calls a member, or what it calls, one level at a time. Each entry is a
  member, with its call lines and its own position to ask about next. Claude Code's `LSP` tool
  already answered this; Codex, Gemini CLI and Cursor now can too.
- `getDiagnostics` at project and solution scope streams Roslyn's analysis pass. A call answers
  within 40 s with what has been found and how many projects that covers, the pass keeps going in
  the background, and a repeat call is near-instant. Quartz.NET answers whole on the first call.
  OrchardCore's 239 projects used to be refused; they now answer with their coverage, and whole by
  the third call.
- The C# in Razor files is served. `findReferences` and `renameSymbol` reach `.razor` and `.cshtml`
  files, attributes included, and `getDiagnostics` reports a component's C# errors at their Razor
  positions at every scope. A solution with a broken component used to be reported clean. The
  plugin and the Copilot CLI, OpenCode and Neovim configurations map both extensions, so Claude
  Code's `LSP` tool and the diagnostics after an edit work there too.
- A `CLAUDE_ROSLYN_LSP_*` number, flag or log level that cannot be used still falls back to its
  default, but now says so on stderr and in `doctor`.
- Roslyn stays pinned at 5.12.0-1.26426.8 on purpose. nuget.org's newest build counts a
  project-data cache as a loaded project, but predates the fix that gives such a load its
  references, so it would answer from projects that cannot see `System`.
- If you add the `mcp` server to Claude Code by hand through `dnx`, run
  `dotnet dnx claude-roslyn-lsp@1.2.0 --yes doctor` once after upgrading, for the reason 1.1.0 gives
  below.

# 1.1.0

- The 1.0 surface is kept whole: every tool, argument, environment variable, verb and plugin option
  of 1.0.0 works as it did. This release adds one tool, `findImplementations`, and one variable,
  `CLAUDE_ROSLYN_LSP_SKILLS`.
- `findImplementations` finds what implements, overrides or derives from an interface, a class or a
  member, by name or by `path:line:col`, each with its declaration line, once across target
  frameworks and paged like `findReferences`. It is the list to work through before changing an
  interface or a virtual member, and it gives clients without an LSP tool (Codex, Gemini CLI,
  Cursor) the answer Claude Code's `LSP` tool gives. The skill teaches it in that order.
- The `mcp` server serves its C# workflow skill over the MCP Skills extension, as
  `claude-roslyn-lsp`, to clients that load skills from MCP servers: VS Code by default, and Claude
  Code from 2.1.331 on protocol 2026-07-28. It is served through the MCP SDK's own handlers and adds
  34 KB to the binary. `CLAUDE_ROSLYN_LSP_SKILLS=off` turns it off; the Claude Code plugin sets
  that, because it installs the skill itself.
- If you add the `mcp` server to Claude Code by hand through `dnx`, run
  `dnx claude-roslyn-lsp@1.1.0 --yes doctor` once after installing or upgrading: a first start that
  has to download the package can leave Claude Code on the older protocol, without MCP skills, for
  up to a week. On Windows `dnx` reports 0 whatever the tool exits with, so use `dotnet dnx` when
  `doctor`'s exit code matters.
- On protocol 2026-07-28 the `mcp` server starts loading the solution as soon as the client
  connects, as it already did on 2025-06-18; until now the first tool call paid the whole load.
  Every release binary is now smoke-tested on both protocol revisions.
- Tool results are smaller, and none goes over 40,000 characters, below the 50,000 at which Claude
  Code moves a result to a file. A list that is cut says so in `note` and says how to get the rest;
  an item too long on its own comes back with its text cut and the cut named, never as an empty
  list. A diff is limited in characters as well as lines, so a fully reformatted file no longer
  prints every line. `getTypeMembers` no longer repeats each member's signature as its `detail`,
  and the text block no longer escapes `<`, `>`, `+`, `&`, quotes or non-ASCII characters for the
  clients that read it (Claude Code reads the structured result).
- Navigation into source-generated code over LSP answers a file the agent can read. A
  `[GeneratedRegex]` method, a `[LibraryImport]` stub or a logging partial used to come back as a
  `roslyn-source-generated:` location nothing could open; the adapter now writes the generated text
  under its home directory (`doctor` says where), and a request on that file is answered about the
  generated code.
- Fixed: a class addressed by its name is the class. `getTypeMembers`, `findReferences` and
  `renameSymbol` refused every class with an explicit constructor as ambiguous with that
  constructor, and `resolveSymbol`'s `kind: constructor` matched nothing, because Roslyn reports a
  constructor as a method. `getTypeMembers` by name now considers only types.
- Fixed: `resolveSymbol` failed outright when Roslyn refused to hover one of its candidates, as it
  can right after an edit moves a declaration and its symbol index lags behind. That candidate is
  now listed without a signature, and the note says to resolve again.
- Fixed: a Roslyn download or start that timed out was swallowed as a cancellation, so the MCP tools
  kept answering `loading` and the LSP server kept waiting until the readiness budget ran out. Both
  now fail with a reason that says it timed out, and `install` and `doctor` report a timed-out
  download instead of crashing. The download is also bounded as a whole, as it was meant to be: a
  body that stalled part way through used to wait forever.
- Fixed: `install` and `doctor` crashed on a Roslyn download that broke part way, from a connection
  reset, a full disk or a cache directory that cannot be written. They now report it as a failed
  step of the resolution chain that says nothing was installed and to run
  `claude-roslyn-lsp install` again.
- `findReferences` reads each file of a page once, where it read it once per reference. Roslyn stays
  pinned at 5.12.0-1.26426.8.

# 1.0.0

- 1.0.0: the ten MCP tools, their arguments, the environment variables, the verbs and the plugin are
  the stable surface from here on.
- The Claude Code plugin is now called `roslyn-adapter`: install it as
  `roslyn-adapter@claude-roslyn-lsp`. Claude Code reserves plugin names beginning `claude-` for its
  own, and its validator refused the old name. The marketplace, the binary, the NuGet package and the
  MCP Registry entry keep the name `claude-roslyn-lsp`.
- Upgrading from 0.9.0 or earlier is a one-time reinstall, because `/plugin update` cannot follow a
  rename: `claude plugin marketplace update claude-roslyn-lsp`, then
  `claude plugin install roslyn-adapter@claude-roslyn-lsp` and
  `claude plugin uninstall claude-roslyn-lsp@claude-roslyn-lsp`. Plugin options are kept per plugin,
  so set them again; permission rules that name `mcp__plugin_claude-roslyn-lsp_roslyn__*` tools
  become `mcp__plugin_roslyn-adapter_roslyn__*`; and the first session downloads Roslyn once more,
  into the new plugin's data directory.

# 0.9.0

- `dnx claude-roslyn-lsp` now runs the Native AOT binary. The NuGet package is a pointer to one
  RID-specific package per release platform (`win-x64`, `win-arm64`, `linux-x64`, `linux-arm64`,
  `osx-arm64`), each built and handshake-tested on its own architecture, plus a framework-dependent
  `any` package for every other platform. The Claude Code plugin starts both of its servers through
  `dnx`, so a session no longer waits for two framework-dependent starts.
- Fixed (#3): `formatCode` deleted the first character of a file that starts with a UTF-8 byte order
  mark once Claude Code had opened it over LSP, and reported `ok`. Claude Code sends the mark as the
  document's first character; the adapter now removes it where a client's text enters, so Roslyn,
  the document mirror and a shared host all see the text the file holds. Positions on a first line
  no longer count the mark either.
- A mutating tool now refuses, preview included, an edit Roslyn computed against text that is not
  the file on disk — an editor's unsaved changes, or a file a shell command rewrote that the client
  never re-sent — and names the file, where it used to write the edit in the wrong place.
- Fixed (#4): `formatCode` applies the `.editorconfig` `end_of_line` and `insert_final_newline`
  rules after Roslyn's own formatting, as `dotnet format` does, so a repository checked with
  `dotnet format --verify-no-changes` stays clean. With a `.sln` solution, `getWorkspaceStatus`
  listed no projects and the `project` argument of `formatCode` and `getDiagnostics` matched
  nothing; a project that matches nothing is now reported as not found, with the projects there are.
- A tool call whose argument names are not the advertised ones is refused before the tool runs,
  naming the spelling it most likely meant. A mis-cased `Preview` used to be dropped, so a call meant
  as a preview wrote to disk.
- Listed in the official MCP Registry as `io.github.lahma/claude-roslyn-lsp`, once nuget.org serves
  every package of a release.
- The Linux binaries need glibc 2.34 or newer (Ubuntu 22.04, Debian 12, RHEL 9), and the release
  build fails rather than ship one that needs more.
- Build and test toolchain: Fallout 10.5.0, ModelContextProtocol 2.4.0, Microsoft.Extensions 10.0.15,
  and the test suite on NUnit 5 and Microsoft.Testing.Platform. Still .NET 10; Roslyn stays pinned at
  5.12.0-1.26426.8.

# 0.2.0

- An idle session gives its Roslyn's memory back. Measured on a 44-project solution, most of what a
  working day adds to the child is not workspace state but free space in its garbage-collected heap,
  and an idle process allocates nothing, so no collection ever runs to return it. About a minute after
  the workspace loads the adapter now measures the child — private bytes on Windows, the working set
  elsewhere — and when nothing has asked it anything for `CLAUDE_ROSLYN_LSP_IDLE_RECYCLE_MINUTES` (20)
  and it has grown past the larger of twice that baseline and the baseline plus 512 MB
  (`CLAUDE_ROSLYN_LSP_RECYCLE_GROWTH_FACTOR`), it is shut down cleanly. The next request relaunches it,
  is held while the solution reloads with every open document's unsaved text replayed, and is
  answered under the id the client is waiting on; a recycle never spends the crash budget. A shared
  host recycles only when every attached server has been quiet, keeps its pipe and session file while
  dormant, and is woken by whichever asks first. `CLAUDE_ROSLYN_LSP_IDLE_SHUTDOWN_MINUTES` (off by
  default) unloads an idle child whatever its size.
- Before deciding, the adapter asks an idle child's runtime for a compacting collection over .NET's
  own diagnostics channel, so a recycle judges what the workspace still holds rather than free space:
  on Quartz.NET one collection took a child from 1,023 MB to 863 MB with no reload at all.
- The child runs with `DOTNET_GCConserveMemory=7` unless `CLAUDE_ROSLYN_LSP_GC_CONSERVE` or an
  inherited `DOTNET_GCConserveMemory` says otherwise. That caps the free space its collector keeps
  committed: the same workload ended at 1,236 MB instead of 1,465 MB, and at 1,028 MB instead of
  1,366 MB after a compaction, for no measurable CPU.
- `getWorkspaceStatus` reports `recycles`, `baselineMegabytes`, `lastRecycleAt` and
  `privateMegabytes`. `doctor` lists every shared host on the machine with its Roslyn's working set
  and private bytes, state, idle time, recycles, baseline and attached clients, plus a total. Session
  files are rewritten atomically, and stale ones, orphaned locks (on Windows) and leftover temporary
  files are swept by every new host and by `doctor --fix` — never a live host of another version.
- Fixed: a relaunched backend's endpoint was never disposed, leaking a process handle per relaunch;
  registrations accumulated across relaunches; an attached engine kept reporting a dead Roslyn's
  process id after its host relaunched; and a client attaching while the host reloaded was told the
  workspace was loaded. Roslyn stays pinned at 5.12.0-1.26426.8.

# 0.1.0

- First release. One Native AOT binary that puts Microsoft's `roslyn-language-server` — pinned at
  **5.12.0-1.26426.8**, downloaded and hash-verified on first use — in front of coding agents two
  ways at once: `claude-roslyn-lsp lsp` mediates an LSP session so a client that refuses
  registrations, configuration and progress still gets a working C# language server, and
  `claude-roslyn-lsp mcp` exposes ten refactoring tools over MCP.
- The `lsp` verb answers `initialize` immediately from its own capability document, discovers and
  opens the solution, holds semantic requests until Roslyn reports the workspace loaded rather than
  answering them empty, answers the ~140 registrations and 80 configuration sections Roslyn asks
  about, turns Roslyn's pull diagnostics into the push a client renders, watches the workspace on
  Roslyn's behalf, and relaunches a Roslyn that dies without the client ever learning it happened —
  including replaying a request that was in flight at the time.
- The `mcp` verb runs a Roslyn of its own, started as soon as the client finishes the handshake so
  the solution load is paid before the first question rather than by it. Its tools are
  `getWorkspaceStatus`, `resolveSymbol`, `getTypeMembers`, `findReferences`, `getDiagnostics`,
  `getCodeActions`, `applyCodeAction`, `renameSymbol`, `fixDiagnostics` and `formatCode`. Symbols
  are addressed by name or by `path:line:col`, every number is 1-based, and the four tools that
  write files all take `preview` and preserve each file's byte-order mark and line endings.
- The Roslyn child runs with the workstation garbage collector by default, against its own
  configuration: about 0.44 GB instead of about 2 GB on a 239-project solution, for roughly eight
  seconds more on the load. `CLAUDE_ROSLYN_LSP_GC=server` takes the other side of that trade.
- `claude-roslyn-lsp doctor` reports the whole resolution chain — the runtime identifier, the
  `dotnet` host, where Roslyn was looked for and what won, the cache, which solution would be opened
  and why, whether anything else in Claude Code is claiming C#, and which garbage collector the
  child will use — and then launches Roslyn and completes a real handshake, so its exit code means
  "runnable right now" rather than "the paperwork is in order". `install` is the same with the
  download allowed.
- Ships as a Claude Code plugin carrying both servers and the agent skill, as a NuGet tool for
  `dnx`, and as a Native AOT archive per platform. Configuration files for Copilot CLI, OpenCode,
  Neovim, Helix, Zed, Codex, Gemini CLI, Cursor, VS Code and Claude Desktop are in `docs/clients/`.
- The two servers share **one Roslyn per solution**. Whichever starts first launches it, publishes
  itself under the adapter's home and serves a named pipe; the other attaches and starts nothing, in
  about a tenth of a second against the seconds a solution load costs. Requests from the attached
  side are renumbered onto the host's connection and held by the same readiness gate, documents are
  reference-counted so one server closing a file does not take it away from the other, and a Roslyn
  that dies is relaunched once for both of them. If the hosting process goes away the other becomes
  the host. `getWorkspaceStatus` reports `engine: "owned"` or `"attached"` with the host's process
  id, `doctor` lists the session directory, and `CLAUDE_ROSLYN_LSP_SHARE=off` keeps each server's
  Roslyn private — which is also what every failure in the rendezvous falls back to.
