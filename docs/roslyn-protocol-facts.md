# roslyn-language-server 5.12.0-1.26426.8: observed protocol facts

Every entry below was observed on the wire against the pinned server (Windows 11, .NET SDK 10.0.401,
2026-09-10) with a two-project fixture, not read from source. They are numbered C1..C71 and cited
from AGENTS.md, the code and the tests. Re-verify the ones marked (re-measure) on a real solution.

C48-C54 were observed by WP4 against `tests/fixtures/HelloSolution` (three projects, one
multi-targeted), against **Quartz.NET** (`Quartz.slnx`, 30 projects) and against **OrchardCore**
(`OrchardCore.slnx`, 239 projects, 7,711 `.cs` files) — the last two through a real Claude Code
2.1.267 session driving the published Native AOT binary as a `--plugin-dir` LSP server.

## Acquisition and launch

- **C1** The tool-store path is ~290 characters and `Process.Start` fails with "file not found"
  even though the file exists. Keep the cache layout flat (`<cache>/roslyn/<version>/<rid>/...`).
- **C2** `dotnet tool install` rejects `--prerelease` together with `--version`; an exact
  prerelease `--version` alone installs fine.
- **C3** nuget.org's registration index has no `packageHash`; the catalog leaf reached through
  `catalogEntry.@id` has `packageHash` (base64 SHA-512), `packageHashAlgorithm` and
  `packageSize`. All eight RID hashes matched a local SHA-512 of the nupkg.
- **C4** The `.nupkg.sha512` file inside a tool store is NOT the SHA-512 of the nupkg next to it.
- **C5** There are eight RID packages, not seven: `DotnetToolSettings.xml` also lists
  `linux-musl-arm64`.
- **C6** `--extensionLogDirectory` produced no files at `--logLevel Information`; all logging
  arrives as `window/logMessage` (21-22 lines during startup).
- **C7** In `--stdio` mode stdout carries only LSP frames and stderr is empty. In `--pipe` mode a
  646-byte startup banner is written to the child's stdout, so a pipe launcher must drain stdout
  and never treat it as protocol.
- **C8** `--pipe` accepts `name` and `\\.\pipe\name`, with or without `CurrentUserOnly` on the
  server stream. Roslyn is the pipe client; the adapter creates
  `NamedPipeServerStream(name, InOut, 1, Byte, Asynchronous | CurrentUserOnly)` and waits.
  Connect plus `initialize` took 0.6-0.7 s.
- **C29** `roslyn-language-server.exe` is a thin client that spawns its own
  `Microsoft.CodeAnalysis.LanguageServer` daemon per instance; two clients gave four processes
  and no shared workspace, even with a shared `ROSLYN_LANGUAGE_SERVER_DAEMON_PIPE_NAME`. Launch
  `Microsoft.CodeAnalysis.LanguageServer.dll` directly.
- **C30** Roslyn restores the solution itself server-side when `obj/` is missing (+3.3 s) and
  never asks the client; no `_roslyn_*` message was ever sent and `_roslyn_projectNeedsRestore`
  does not exist in this build.
- **C31** Readiness: `initialize` answers in under 1 s; `workspace/projectInitializationComplete`
  (a notification with no `params`) at 2.5-3.3 s for two projects, 6.3 s with a cold restore,
  9.3 s on a contended machine. Exactly one `$/progress` stream (token = bare GUID, title
  `Loading <solution>...`), preceded by `window/workDoneProgress/create`.
- **C38** (re-measured 2026-09-10, WP4) 253 MB working set with the shipped `System.GC.Server:
  true`, 247 MB with `DOTNET_gcServer=0`; the env var overrides the runtimeconfig. Peak working set
  scales with the solution, not with the server: **356 MB** for the three-project `HelloSolution`
  through a full live session (load, pulls, a watcher reload, a relaunch), **576 MB** for
  Quartz.NET's 30 projects during a load plus one diagnostic pull, and **948 MB** for the same
  solution when the session also ran `findReferences` across 135 files. Plan for roughly
  300 MB + 10 MB per project, and expect a solution-wide reference search to double it.
- **C39** Custom methods present: `solution/open`, `project/open`,
  `workspace/projectInitializationComplete`, `codeAction/resolveFixAll`,
  `workspace/_roslyn_restore`, `workspace/_roslyn_restorableProjects`,
  `workspace/_roslyn_refreshSourceGenerators`, `window/_roslyn_showToast`,
  `roslyn/updateLogLevel`, `roslyn/resolveContext@2`, and a `textDocument/_vs_*` family.
- **C43** (2026-09-10, WP3) A bare handshake — `initialize` with an **empty** `capabilities` object,
  no `initialized`, then `shutdown`/`exit` — answers in 0.33-0.63 s, sends **zero**
  `window/logMessage` notifications, and the process exits 0 within 18-27 ms of `exit`. Peak working
  set at that point is 84 MB; C38's 253 MB is a *loaded solution*, not a started server. It still
  advertises 26 capabilities (`textDocumentSync`, `semanticTokensProvider`, `codeLensProvider`,
  `inlayHintProvider`, `_vs_onAutoInsertProvider` and the rest), which is C26 restated from the
  other direction: the client declaring nothing changes nothing. Pipe connect was 0.18-0.62 s;
  stdio "connect" is 5 ms because there is nothing to connect.
- **C44** (2026-09-10, WP3) The flat container lower-cases both id and version in the path, and a
  request for a mixed-case version is a 404 rather than a redirect. `tools/net10.0/<rid>/` extracts
  to 163 files at the top level plus `BuildHost-net472/`, `BuildHost-netcore/`, `Targets/` and 13
  culture folders; `Microsoft.CodeAnalysis.LanguageServer.runtimeconfig.json` asks for `net10.0`
  with `"rollForward": "Major"` and `System.GC.Server: true`.
- CLI of this build: `--debug --brokeredServicePipeName --logLevel --telemetryLevel --sessionId
  --extension --devKitDependencyPath --csharpDesignTimePath --extensionLogDirectory --pipe
  --stdio --autoLoadProjects [max] --sourceGeneratorExecutionPreference <Automatic|Balanced>
  --clientProcessId <pid> --daemon --daemonKeepAlive <s>`. `--stdio` and `--pipe` are mutually
  exclusive and one is required.
- **C45** The `initialize` result carries a non-standard `_roslyn_processId` naming the process
  that actually holds the workspace. With the thin client in the picture (C29) that is a different
  pid from the one launched, so it is the only number worth reporting for memory or for a kill.
- **C47** `window/logMessage` is sent with `"type": 5`, which LSP 3.17 does not define (it is
  3.18's `Debug`). A client that switches over 1-4 drops or mishandles roughly a third of Roslyn's
  startup output.

## Configuration

- Roslyn issues two `workspace/configuration` requests asking for 80 sections; answering `null`
  everywhere yields defaults. Sections are `csharp|<group>.<name>` / `visual_basic|...` except
  `navigation.*`, `projects.*`, `code_style.formatting.new_line.insert_final_newline` and the
  Razor/HTML ones. Notable: `csharp|background_analysis.dotnet_compiler_diagnostics_scope`,
  `csharp|background_analysis.dotnet_analyzer_diagnostics_scope`,
  `projects.dotnet_enable_automatic_restore`, `navigation.dotnet_navigate_to_decompiled_sources`,
  `csharp|formatting.dotnet_organize_imports_on_format`,
  `csharp|symbol_search.dotnet_search_reference_assemblies`.
- **C46** The two `workspace/configuration` requests are 75 sections and then 5, and the second
  arrives from the Razor subsystem after its cohost registrations — a client that answers only the
  first leaves a request outstanding in a subsystem that is on the startup path.

## Diagnostics

- **C9** `textDocument/diagnostic` with no `identifier` returns the union of every source.
- **C10** Only `DocumentCompilerSemantic` yields compiler errors and only
  `DocumentAnalyzerSemantic` yields IDE/CA diagnostics; sources with nothing to say return
  `{"kind":"full","items":[]}` without a `resultId`.
- **C11** The ten `textDocument/diagnostic` registrations arrive in a different order every run;
  key on `registerOptions.identifier` (the Razor one has none).
- **C12** `previousResultId` yields `{"kind":"unchanged"}` but `resultId` changes on every full
  report; store the latest per (uri, source).
- **C13** `textDocument/diagnostic` on a file that is not open always returns 0 items regardless
  of scope. Non-open files are only reachable via `workspace/diagnostic`.
- **C14** `workspace/diagnostic` returns closed-file diagnostics only when
  `csharp|background_analysis.dotnet_compiler_diagnostics_scope` is `fullSolution`, and only for
  `identifier` omitted or `WorkspaceDocumentsAndProject`; analyzer diagnostics for closed files
  additionally need `dotnet_analyzer_diagnostics_scope = fullSolution`.
- **C15** `workspace/diagnostic` skips open documents, includes `obj/**/*.cs` and `.csproj`
  entries, and lists a multi-targeted project once per TFM.
- **C16** IDE0005 arrives at severity 4 (Hint) at position 0:0 for the whole using block; CA1822
  at severity 3 (Information); `tags` mixes the LSP `Unnecessary` tag (1) with VS-private tags
  2147483640-2147483645 that must not be forwarded.
- **C17** About 90 ms from a full-text `didChange` to a clean pull; the first pull of a session
  costs 1.3-1.7 s. Full-text `didChange` is accepted although the server advertises incremental.
- **C27** Requests issued before `projectInitializationComplete` get empty successful results,
  never `ContentModified`.
- **C28** A `didOpen`ed file that belongs to no loaded project is served in misc-files mode with
  wrong diagnostics (IDE0005 on usings the project needs). Gate diagnostics on readiness too.

## Code actions, fix-all, rename

- **C18** `codeAction` `data` is `CodeActionResolveData` with PascalCase members
  `UniqueIdentifier, CustomTags, Range, TextDocument, CodeActionPath` plus `NestedCodeActions`
  or `FixAllFlavors`. Fix-all entries are separate items titled `Fix All: <title>` with
  `FixAllFlavors: ["Document","Project","Solution"]` and
  `command.command = "roslyn.client.fixAllCodeAction"`.
- **C19** `executeCommandProvider.commands` is `[]`; the `roslyn.client.*` commands are
  client-side markers.
- **C20** `codeAction/resolveFixAll` takes `{ "title", "data", "scope" }`; `scope` is
  case-sensitive (`Document|Project|Solution`) and mandatory; the plain action's `data` is
  accepted. `codeAction/resolve` on a `Fix All:` entry returns no `edit`.
- **C21** Resolved edits always use `documentChanges`; every `TextDocumentEdit` has
  `"version": null`. With `resourceOperations` advertised, `Move type to <X>.cs` resolves to a
  `{"kind":"create"}` operation first, then edits into the not-yet-existing file.
- **C22** A single `newText` can mix `\r\n` and `\n`; normalise incoming text, not only the file.
- **C23** Rename returns minimal character diffs (`Compute` to `Calculate` replaces `ompu` with
  `alcula`), crosses projects, one `TextDocumentEdit` per file; `prepareRename` returns a bare
  `Range`.
- Sites observed: IDE0005 gives `Remove unnecessary usings` (+ Fix All, + `Suppress or configure
  issues` nested); CA1822 gives `Make static` (+ Fix All), `Use expression body`, `Extract base
  class...`; an interface declaration gives only `Extract interface...`; a second type in a file
  gives `Move type to <X>.cs`, `Convert to positional record`, `Extract interface/base class`.

## Navigation

- **C24** Call hierarchy duplicates results once per TFM of a multi-targeted project;
  `workspace/symbol` and `rename` de-duplicate. De-duplicate by (uri, selectionRange).
  *Re-checked 2026-12-05 on the pin (C75):* `prepareCallHierarchy` now returns one item, but
  incoming calls still repeat a caller once per framework, so the de-duplication stays.
- **C25** Definition into a BCL symbol returns a real `file:` URI under
  `%TEMP%\MetadataAsSource\<hash>\DecompilationMetadataAsSourceFileProvider\<hash>\<Type>.cs`.
- **C26** Roslyn advertises `semanticTokensProvider`, `codeLensProvider`, `inlayHintProvider`
  and `_vs_onAutoInsertProvider` statically even when the client declared none; an adapter that
  authors its own capability document must filter what it forwards.
- **C70** `textDocument/implementation` answers `Location[]` whatever `linkSupport` says, and every
  location is a **zero-length** range at the start of a declaration's name: the handler navigates to
  a position rather than selecting the span (dotnet/roslyn#75418,
  `src/LanguageServer/Protocol/Handler/References/FindImplementationsHandler.cs`). An interface or an
  interface member answers with what implements it and the overrides of those; a class with every
  class derived from it, transitively, and not with itself; a virtual or abstract member with its
  overrides; anything else with itself, or a partial member with its implementation part. When
  nothing is found the answer is the symbol's **own declaration**, never an empty list
  (`FindSourceImplementationsAsync` in
  `src/Features/Core/Portable/FindUsages/AbstractFindUsagesService_FindImplementations.cs`). A
  partial type answers once per declaration, a generated one under a `roslyn-source-generated://`
  URI. Read off `dotnet/roslyn` main on 2026-11-28 and observed the same day through Claude Code's
  `LSP` tool on this repository's solution (task srn3): `IRoslynEngine` gave its three types and a
  `LoggerMessage.g.cs` part, `Stream` the four classes deriving from it, a sealed override itself.
- Call-hierarchy items carry opaque `data` (`SymbolKeyData`, `ProjectGuid`, `TextDocument`)
  that must be round-tripped verbatim. `serverInfo.name` is
  `CSharpVisualBasicLanguageServerFactory` with no version.

## File watching

- **C32** Roslyn registers 135-149 `workspace/didChangeWatchedFiles` watchers for a two-project
  solution, one `client/registerCapability` each; 113 are one-per-reference-assembly under the
  NuGet cache. Collapse by `baseUri`, ignore watchers rooted outside the workspace, compare glob
  sets not strings (`**/*{.cs,.razor,.cshtml}` and `**/*{.cs,.cshtml,.razor}` both occur).
  `client/unregisterCapability` uses the field name `unregisterations`.
- **C33** A `Created` event for a new `.cs` file does nothing; a `Changed` event for the owning
  `.csproj` (even with the file untouched on disk) triggers a re-evaluation and the symbol appears
  1.6-2.1 s later. Map "a `.cs` file appeared or disappeared" onto a synthetic `Changed` for the
  containing project file.
- **C34** Without the `didChangeWatchedFiles` client capability Roslyn registers nothing and has
  no in-process watcher fallback.

## dnx (SDK 10.0.401)

- **C35** `dnx` keeps stdout byte-clean cold and warm (1.8 s / 0.6 s); no prompt when stdout is
  redirected.
- **C36** `--yes` is consumed by `dnx` although `dnx --help` does not list it; position does not
  matter.
- **C37** `dnx` steals `--version`, `-v`, `--verbosity`, `--prerelease`, `--configfile`,
  `--source`, `--add-source`, `--allow-roll-forward`, `--disable-parallel`,
  `--ignore-failed-sources`, `--no-http-cache`, `--interactive`, `-?`, `-h`, `--help` from the
  tool and prints its own usage to stdout on a parse error. Documentation must never suggest
  `dnx claude-roslyn-lsp@x --version`; use `doctor`.
- **C68** (2026-11-28, SDK 10.0.404, package 1.0.0, Windows) **`dnx` loses the tool's exit code;
  `dotnet dnx` keeps it.** Given an unknown verb, the binary itself exits 2, and so does
  `dotnet dnx claude-roslyn-lsp@1.0.0 --yes nosuchverb`, with or without a `--` before the verb; the
  same command through `dnx`, with or without `--`, exits **0**, and so does `cmd /c dnx …`. `dnx` is
  `C:\Program Files\dotnet\dnx.cmd`, which runs `"%DOTNET%" exec "%SDK_PATH%" dnx %*` and then
  `endlocal`, and the batch file's own status is what the caller sees. `dnx` does strip a `--`: the
  tool reports "unknown argument 'nosuchverb'", not `--`. So on Windows `doctor`'s exit code — the
  one that says whether Roslyn is runnable (D43) — is only visible through `dotnet dnx`; warming the
  package cache needs no exit code and works through either. **Linux and macOS not verified.**

## Loading a real solution (WP4, 2026-09-10)

- **C48** **Without watched-file events, a solution that needs a restore never finishes loading at
  all.** Roslyn restores server-side when `obj/` is missing (C30) and logs `Restore complete`, and
  then stops: all three projects say "Successfully completed load", and
  `workspace/projectInitializationComplete` never arrives — observed for the full 120 s budget.
  (Note: C52 is a *second*, independent way to produce the same symptom — check it first, because
  its fix is one environment variable.) What unblocks the watcher case is the restore's own
  `project.assets.json` write coming back as a
  `workspace/didChangeWatchedFiles` event, after which Roslyn logs
  `[workspace/didChangeWatchedFiles] ... Completed (re)load of all projects` and reports
  initialization complete. So the `obj/` exception in the watcher's exclusion list is not a nicety
  for restore results: without it, a freshly cloned repository is a language server that answers
  nothing and says nothing about why. With the watcher working, the same solution loads in **3.9 s
  including the cold restore**.
- **C49** A 30-project solution (Quartz.NET) registers **433** `workspace/didChangeWatchedFiles`
  watchers: 342 rooted outside the workspace (the NuGet cache — C32's 113 for two projects scales
  with the reference graph) and **91 distinct directories inside it**. One `FileSystemWatcher` per
  directory is therefore not viable at that size; a single recursive watcher on the workspace root
  covers all 91 for one handle, and every registered pattern has to be re-based (`Quartz.csproj`
  becomes `**/Quartz.csproj`) to match from there.
- **C50** Claude Code sends **`textDocument/didOpen` for a file it edits, and no `didChange` or
  `didSave` afterwards** — one `didOpen` per session per file, carrying the text as it stands after
  the Edit tool wrote it. So the trigger that actually produces the diagnostics an agent sees is
  `didOpen`, not `didChange`: the debounce on `didChange` is for editors, and a `didOpen`-only
  client would get nothing at all from a bridge that only pulled on change.
- **C52** **MSBuild node reuse stalls the server-side restore, and therefore the whole load.**
  Roslyn restores by running `dotnet restore` and waiting for that child to finish. With node reuse
  on (the default), the restore leaves a persistent MSBuild node behind that inherits the child's
  output handle, so the pipe never reaches end of stream: every project logs `Restored ... (in
  90 ms)`, `Restore complete` never appears, no reload happens and
  `projectInitializationComplete` never arrives. Setting **`MSBUILDDISABLENODEREUSE=1` in the Roslyn
  child's environment** fixes it outright — the same solution then loads in 4.3 s. The failure is
  intermittent in the worst way, because it depends on whether a reusable node happens to be alive
  on the machine: the identical fixture loaded in 3.9 s an hour earlier and then failed six runs in
  a row. Anything that reproduces C48's symptom should check this first. The variable also keeps the
  machine clear of nodes: on 2026-12-23, loading a copy of `HelloSolution` without `obj/`, the restore
  and the two build hosts started two worker nodes each, all with `/nodeReuse:false`, and none was left
  five seconds after the load.
- **C51** Roslyn keeps registering capabilities for a long time after the workspace is loaded —
  516 live registrations were recorded on Quartz.NET, still arriving as `shutdown` was sent, and a
  session that ends early leaves a `$/progress` stream ending in `Cancelled`. A registration count
  is therefore not a readiness signal, and anything keyed off "registrations have settled" has to be
  debounced rather than waited for.

### OrchardCore: the first large-solution measurements (2026-09-10, WP4)

- **C53** **A 239-project solution loads in 20-46 s and registers 719 distinct watch directories.**
  `OrchardCore.slnx` on a warm cache: `workspace/projectInitializationComplete` at **20.4 s**
  (a colder run in the same series took 45.5 s), against a 120 s readiness default — so the default
  holds with roughly 2.5x headroom, and the recommendation is to leave it where it is. Roslyn
  registers **2,154-2,226** capabilities over the whole session and never stops (C51); the
  watched-file registrations are 719 distinct directories inside the workspace plus 279-394 rooted
  in the NuGet cache. Because the registrations arrive over the entire 45-second load, a watcher
  bridge that rebuilds per debounce rebuilds ~45 times; comparing the computed watch set against the
  applied one and generalising a project's own file name to `**/*.csproj` brings that to **4
  rebuilds and 27 skips**, which matters because every rebuild is a window in which an event is
  missed (C48).
- **C54** **Workstation GC cuts Roslyn's memory by about 3.4x on a large solution and costs load
  time.** OrchardCore with the shipped `System.GC.Server: true`: **1,931-2,089 MB** peak working set,
  **1,763-2,012 MB** peak private bytes. The same solution with `DOTNET_gcServer=0` in the child's
  environment: **577 MB** peak working set, **409 MB** peak private bytes, with the load at 28.2 s
  instead of 20.4 s. The variable reaches the child because the adapter passes its own environment
  through, so a Claude Code plugin can set it in its `env` block with no adapter change — which is
  exactly how this was measured. It is deliberately **not** the default: the trade is real in both
  directions, and 2 GB is only a problem on a machine where it is a problem.

| Measurement | Quartz.NET (30 projects) | OrchardCore (239 projects) |
|---|---|---|
| `doctor`, cold | — | 0.7 s, exit 0 |
| Solution chosen, score | `Quartz.slnx`, 40 | `OrchardCore.slnx`, 349 |
| `initialize` (answered by the adapter) | 22-30 ms | 24-63 ms |
| `projectInitializationComplete` | 5.9-6.2 s | 20.4 s warm, 45.5 s colder |
| `definition` (held by the gate) | 6.6 s | 20.9 s |
| `definition` (workspace loaded) | 1.3 s cold, 2 ms warm | 4 ms warm |
| `references` | 11.2 s (278 refs, 135 files) | 44.9 s (272 refs, 156 files) |
| `incomingCalls` | 3.6 s (225 calls) | 26.7 s (36 calls) |
| `shutdown` | 15-26 ms | 18 ms |
| Live capability registrations | 516 | 2,154-2,226 |
| Watch directories inside the root | 91 | 719 |
| Watch registrations outside the root | 342 | 279-394 |
| `FileSystemWatcher`s actually opened | 1 (collapsed) | 1 (collapsed) |
| Roslyn peak working set | 576-948 MB | 1,931-2,089 MB |
| Same, with `DOTNET_gcServer=0` | not measured | 577 MB (409 MB private) |

### Timings on Quartz.NET through Claude Code 2.1.267

Measured through the real client, with the published Native AOT binary as a `--plugin-dir` LSP
server. The client's `initialize` is answered by the adapter, not by Roslyn, which is why it is
three orders of magnitude faster than everything else.

| Exchange | Elapsed |
|---|---|
| `initialize` (adapter's own document, D45) | 22-30 ms |
| `projectInitializationComplete` (30 projects, warm cache) | 5.9-6.2 s |
| `textDocument/definition` (issued during the load, held by the gate) | 6.6 s |
| `textDocument/definition` (workspace loaded) | 1.3 s cold, 2 ms warm |
| `textDocument/prepareCallHierarchy` (held) | 6.8 s |
| `callHierarchy/incomingCalls` (225 calls) | 3.6 s |
| `textDocument/references` (278 references over 135 files) | 11.2 s |
| `shutdown` | 15-26 ms |

## The MCP half against the real server (WP5b, 2026-09-10)

Observed through `Mcp/Engine/OwnedRoslynEngine` — a second, independent client of the same pinned
server — against `tests/fixtures/HelloSolution`, Quartz.NET and OrchardCore. The first three are
protocol behaviour the LSP half never met, because it pushes diagnostics on a schedule of its own
and never changes a setting mid-session.

- **C57** **A diagnostic scope change does not reach the pull that follows it, and a pull already
  waiting is not woken by it.** Raising `csharp|background_analysis.dotnet_analyzer_diagnostics_scope`
  to `fullSolution` is answered on the `workspace/configuration` re-pull within a few milliseconds
  (75 sections, then 5 — the same two batches as startup, C46), and a `workspace/diagnostic` issued
  immediately afterwards still reports the *old* set. A fresh request about 1.5-2 s later carries the
  new one; a request that was already in flight when the option landed is simply held (C58) and
  never sees it. Roslyn computes the set when the request arrives, so the fix is another request
  rather than a longer wait — and one retry is not always enough: the same solution answered on the
  first confirming pull in one run and on the second in the next. **On a contended machine it does
  not answer at all**: six samples over thirty seconds, on a box running this repository's whole test
  suite beside Roslyn, never produced the analyzer set for closed files. Retrying is therefore worth
  a short budget and not a long one, and anything that must be reliable asks for the file instead —
  a *document* pull always carries them (C13's other side), which is where `fixDiagnostics` looks
  for the site of the diagnostic it is about to fix everywhere.
- **C58** **`workspace/diagnostic` is a long poll: with nothing new to say, Roslyn holds the request
  indefinitely.** Two consecutive pulls with nothing changed in between were both still outstanding
  after 10 s and never returned. An unbounded pull therefore turns a second
  `getDiagnostics scope: "solution"` into a call that never comes back. Being held *means* "nothing
  has changed since the last report I gave you", so a bounded pull that falls back to the previous
  report is not an approximation — it is the same answer, arrived at without hanging.
- **C59** **`tabSize: 0` crashes the formatter rather than being refused.**
  `textDocument/formatting` with `options.tabSize` of 0 answers `-32000 Unexpected false - file
  StringExtensions.cs line 210` with a Roslyn stack trace through
  `TriviaDataFactory.ComplexTrivia.ExtractLineAndSpace`; the value is asserted, not validated. Worth
  knowing because a positional record struct's parameter defaults belong to its *primary*
  constructor, so `new LspFormattingOptions()` produced exactly that value.
- **C60** **Quartz.NET (30 projects) through the MCP half, workstation GC.** `getWorkspaceStatus`
  answered `ok` with 30/30 projects and **300-343 MB** working set — against 576-948 MB for the same
  solution under the shipped server GC (C38), which is C54's trade confirmed on a second solution.
  `resolveSymbol("IScheduler.Start")` and a `renameSymbol` preview (2 files, 2 edits) each returned
  inside a 16-18 s `claude -p` run including the client's own startup and the whole solution load.
  `getDiagnostics scope: "solution", minSeverity: "error"` found 16 CS8618s but cost **~100 s**: the
  first solution-wide pass compiles every project, which is a different order of magnitude from the
  ~1 s a single file costs (C17).
- **C61** **OrchardCore (239 projects) through the MCP half.** Load plus `getWorkspaceStatus` plus
  `resolveSymbol` in a 48 s `claude -p` run; **439-473 MB** working set, against C54's 1,931-2,089 MB
  under server GC — a 4x saving on the largest solution measured. `getDiagnostics scope: "solution"`
  did **not** finish its first pass within 120 s and was refused with a sentence naming
  `scope: "project"` and `scope: "file"`, which is the intended outcome: an empty list there would
  say "nothing was found" about a solution nothing had looked at.

## Host and platform findings (WP5b, 2026-09-10)

Not facts about Roslyn — facts about the host this adapter runs on — but they were found while
verifying Roslyn's behaviour, they are cited from the same code, and there is nowhere else they
would be re-verified from, so they share the numbering.

- **C55** **`Path.GetFileName` does not split on `\` outside Windows, and it silently broke the one
  exception in the watcher's exclusion list.** On Linux a backslash is an ordinary filename
  character, so `Path.GetFileName(@"...\obj\project.assets.json")` returns the whole of
  `obj\project.assets.json`. `FileWatchBridge.IsExcluded` used it to spot the restore result, so on
  Linux the restore result was excluded along with the rest of `obj` — which is C48's failure
  exactly: a load that never finishes, with nothing in the log about why. The paths reaching that
  class are not all the host's own (a registration's `baseUri` and its globs come from Roslyn), so
  the file name is now taken from the last segment after splitting on **both** separators, which is
  what the exclusion walk beside it always did. The test data drives both spellings on both
  platforms.
- **C62** **A hand-moved clock only fires timers that already exist, and Linux loses that race where
  Windows wins it.** `DiagnosticsBridgeTests.AContentModifiedRefusalIsRetriedExactlyOnce` waited for
  the pull to be made and then advanced `TestTimeProvider` by the retry delay — but the bridge arms
  the retry in the *continuation* that observes the refusal, so on Linux the advance fired nothing
  and the timer, created a moment later, then waited out a delay that had already gone by. The test
  failed on three runs out of three under WSL and had never failed on Windows. The fix is
  `TestTimeProvider.WaitForTimerAsync`, which waits for the timer to exist before the clock moves; a
  longer sleep would only have changed the odds. Anything else in this repository that advances the
  test clock after triggering asynchronous work has the same shape and the same fix. A message that
  has been sent and not yet read is the same race with no timer to wait for (2026-11-28): the shared
  host counts an attached client's unanswered `initialized` at whatever the clock says when its pipe
  reader gets to it, which on one CPU is after every minute the test moves synchronously, so
  `SharedRecycleTests.AnAttachedDiagnosticPullDoesNotCountAsActivity` failed 18 runs in 20 under
  `taskset -c 0` in WSL with the handshake counted at minute 11, behind the pull it was meant to
  precede — and the fix there is a request sent behind the message that the host answers itself.
- **C56** **A backend killed mid-request is ordered differently on Linux and on Windows.** The live
  recovery phase kills Roslyn and asks a question. On Windows the process exit is observed before
  the next request is forwarded almost every time, so the request is held by the readiness gate and
  the relaunch answers it. On the Ubuntu CI runner the same sequence forwarded the request first and
  *then* saw the exit — `3 in-flight request(s) were answered with an error`, followed by
  `relaunching (attempt 1 of 2)`. The adapter now re-holds a forwarded request whose backend died
  and replays it after the relaunch (D74), so both orderings produce the same answer; the ordering
  itself is a property of how the two operating systems report a dead pipe and must not be relied
  on in either direction.

## The shared engine (WP9, 2026-09-10)

Measured on `tests/fixtures/HelloSolution` (three projects, one multi-targeted), warm cache, Windows
11, with an `lsp` session and an `mcp` engine in one process talking over a real named pipe — which
is the shape of the two processes a Claude Code plugin actually starts.

- **C63** **Attaching costs nothing measurable next to loading.** The host loaded the solution in
  **2.4-4.6 s** including the server-side restore; the second half was ready **0.0-0.1 s** after it
  started, because attaching is a pipe connect plus one `initialize` the host answers out of the
  result Roslyn already gave it. A `kill -9` of the shared Roslyn was answered again **3.2 s** later
  on the hosting LSP side and **3.9 s** later on the attached MCP side, with the attached half never
  having launched a server of its own; stopping the host process made the attached engine the owner
  of a freshly launched one **2.7 s** later. One Roslyn, **296 MB** peak working set under the
  workstation GC (D79) — against two of that for the same session before this work package, which is
  what the number is there to compare against.
- **C63b** **The same thing with two published binaries against Quartz.NET (30 projects), which is
  what the plugin actually does.** `claude-roslyn-lsp mcp` and `claude-roslyn-lsp lsp` started as
  separate processes with the same `CLAUDE_ROSLYN_LSP_HOME` and the same solution, each driven over
  its own stdio, both answering (`getWorkspaceStatus` reports 30/30 projects, `textDocument/
  documentSymbol` answers): **one** `Microsoft.CodeAnalysis.LanguageServer` process at **369-374 MB**,
  five runs out of five, including one with a cold payload cache where the second process attached
  while the first was still downloading. With `CLAUDE_ROSLYN_LSP_SHARE=off` the same script produced
  **two** processes at **720-724 MB**. The count is machine-wide — it is the set of language-server
  processes that appeared while the pair was running — so it is a floor on the saving rather than a
  controlled measurement.
- **C64** **`--pipe`'s naming rules apply to this product's own pipe too.** The shared host uses
  `NamedPipeServerStream(name, InOut, MaxAllowedServerInstances, Byte, Asynchronous |
  CurrentUserOnly)` and the attaching side a `NamedPipeClientStream` with `CurrentUserOnly` — the
  same options C8 established for Roslyn's own transport, and they behave the same way here. Off
  Windows .NET maps the name onto `/tmp/CoreFxPipe_<name>`, so the name must contain no path
  separator; `claude-roslyn-lsp-share-<pid>-<8 hex>` is 40-odd characters and safe on every platform
  this ships for. The random half is load-bearing: a host torn down and started again inside one
  process — which is what a relaunch does — would otherwise reuse a name a client may still hold.
- **C65** **A shared Roslyn means shared settings, and a raised diagnostic scope stays raised.**
  Roslyn has one set of options per process, so an attached `getDiagnostics scope: "solution"`
  raising `dotnet_compiler_diagnostics_scope` to `fullSolution` (C14) raises it for the *host's* push
  diagnostics as well, and nothing lowers it again for the life of the session. That is a real cost —
  full-solution compiler analysis is what makes a large solution expensive (D48) — and it is the same
  cost the MCP half already paid alone, now paid once instead of twice in two processes. It is
  recorded rather than fixed because lowering it after the call would make a second solution-wide
  pull pay C57's confirmation loop again, and because the two halves genuinely want the same answer.

## The memory of an idle child (WP10, 2026-10-19)

Measured by the coordinator with the pinned server (5.12.0-1.26426.8) under the workstation GC (D79)
on Quartz.NET's `Quartz.slnx` from current main, which has **44** project entries — C60's 30 was an
older checkout — on Windows 11, one run per configuration, over an agentic workload: open six files,
twelve rounds of edit and diagnostics, builds, a restore-input change and its revert, two
find-references, a 150-commit branch switch and back, two minutes idle, then one forced collection.
Memory figures are private bytes in MB unless they say otherwise, read from outside the process; the
GC figures are the runtime's own counters.

- **C66** **What a working day adds to a Roslyn child is part retained state and part fragmentation;
  a forced compacting collection gives the fragmentation back, and how much of the freed space the
  process then releases is set by the gen2 budget, which `DOTNET_GCConserveMemory` caps.**
  - Per step, with the conserve level unset:
    - Opening six files and their first diagnostics added **250 MB** private, **200 MB** of it live:
      the two projects' compilations, which is real state.
    - Twelve edit rounds added **335 MB** private while the live heap grew only **24 MB** and
      fragmentation went from **42 to 304 MB**: churn, not retention.
    - `dotnet build --no-restore` and `dotnet build` with a no-op restore changed nothing — not even a
      collection ran.
    - A restore-input change (central package management) and its revert added **35 MB**, and Roslyn
      itself spent about **1.7 s** of CPU on it, because the evaluation runs in its BuildHost process.
    - Two find-references, of 1,095 and 2,476 results, added **5 MB**.
    - A 150-commit branch switch and back added **120 MB**.
    - Two minutes idle changed nothing: no allocation, no collection.
    - A forced collection compacted the heap, and a second one 60 s later released nothing more — an
      idle process never decommits by itself.
  - The forced collection is the diagnostics IPC `CollectTracing2` with only the runtime provider's
    `GCHeapCollect` keyword (`0x800000`) enabled and rundown off. Its `OK` came back about **0.9 s**
    after the request on a 1 GB heap, because the runtime runs the collection while it enables the
    session (dotnet/runtime `src/coreclr/vm/eventtrace_gcheap.cpp`, `ETW::GCLog::ForceGCForDiagnostics`;
    the compaction decision is `src/coreclr/gc/plan_phase.cpp`, `decide_on_compacting`).
  - The free space kept committed after the collection follows the gen2 budget, which the conserve
    level caps at `f = (10/N − 1)/2 + 1` (`src/coreclr/gc/dynamic_tuning.cpp`,
    `desired_new_allocation`): about **495 MB** unset, **332 MB** at 5 (f = 1.5) and **183 MB** at 7
    (f ≈ 1.21). Roslyn's CPU over the whole run differed by less than run-to-run noise.
  - A fresh process is about **690 MB**, so after the compaction the gap a recycle could still win
    back is about **340 MB** at 7 against about **680 MB** unset.
  - What stays live after the compaction is about **200 MB** of syntax trees (green 139, red 62),
    **125 MB** of strings and **55 MB** of symbols (SOS `dumpheap -stat`) — the workspace itself.
  - The test process can be collected the same way from within itself, which is what
    `DiagnosticsIpcCompactorTests.ThisProcessIsCollectedWhenAsked` checks on every run: the gen2
    collection count goes up during the session enable.

| `DOTNET_GCConserveMemory` | After load | End of workload | After one forced GC (idle) | Live heap after it | GC committed after it | Roslyn CPU over the run |
|---|---|---|---|---|---|---|
| unset (0) | 697 | 1,465 | 1,366 | 555 | 1,050 | 426 s |
| 5 | 686 | 1,355 | 1,179 | 532 | 864 | 413 s |
| 7 | 698 | 1,236 | 1,028 | 534 | 717 | 423 s |

What this decides is D101 and D104: the child runs at 7, which halves the free space the collector
keeps committed after a full collection relative to 5 and costs nothing measurable, and an idle child
is compacted before the recycle judges it, so the threshold measures what the workspace retains
rather than what the collector has not yet given back.

## Claude Code 2.1.267 client (spike S3, 2026-09-10)

- **C40** A plugin-provided `lspServers` entry for `.cs` loaded via `claude --plugin-dir <dir>`
  is launched, the `LSP` tool is exposed, and a server-side `-32601` error is relayed verbatim
  to the model ("LSP request 'textDocument/documentSymbol' failed for server
  'plugin:roslyn-smoke:roslyn': ..."). No binary patch (tweakcc) is needed; the user settings
  had `ENABLE_LSP_TOOL=1`, so whether that variable is still required was not isolated.
- **C41** With the official `csharp-lsp@claude-plugins-official` plugin enabled, it won the
  `.cs` extension over the `--plugin-dir` plugin ("Command 'csharp-ls' not found"): marketplace
  plugins register first. For a single run it can be sidelined without touching user settings:
  `claude --settings '{"enabledPlugins":{"csharp-lsp@claude-plugins-official":false}}'`.
- **C42** The plugin manifest is JSON: a Windows `command` path must use forward slashes or
  escaped backslashes; with `D:\Work\...` unescaped the manifest failed to load silently.

## Claude Code 2.1.310 client (issue #3, 2026-11-19)

- **C67** Claude Code sends a UTF-8 file's byte order mark as the document's first character: the
  `text` of its `didOpen` (and of the full-text `didChange` after an edit) begins with U+FEFF. Roslyn
  keeps it as text: a `textDocument/formatting` of an already formatted file then answers one edit
  deleting `0:0-0:1`, and every column on the first line counts the mark. A closed file Roslyn reads
  from disk has no such character, and neither does the text `TextFileCodec` decodes (D61), so the
  same edit applied to the file removed its first real character. Reported in issue #3 against
  Roslyn 5.12.0-1.26426.8 on WSL2, reproduced by the reporter on two solutions, with the same file
  without a mark unaffected. Re-observed on Windows on 2026-11-19 by `SharedEngineLiveTests` with
  the adapter's strip switched off: the attached LSP half opened a formatted CRLF file with the mark
  as its first character, and the hosting MCP engine's `formatCode` answered one edit whose diff
  was `-using System;` / `+sing System;`. With the strip in place (D111) it finds nothing to change.

## Source-generated documents (2026-11-28)

- **C69** **A source-generated document is named
  `roslyn-source-generated://<project id>/<hint name>?documentId=…&hintName=…&assemblyName=…&assemblyVersion=…&typeName=…[&assemblyPath=…]`,
  and its text is served by LSP 3.18 `workspace/textDocumentContent`, `{uri}` → `{text}`.** The
  scheme is defined in dotnet/roslyn `src/LanguageServer/Protocol/Extensions/SourceGeneratedDocumentUri.cs`
  (read at e164690), and the handler is `Handler/TextDocumentContent/TextDocumentContentHandler.cs`,
  with `SourceGenerators/SourceGeneratedDocumentContentProvider.cs` behind it for this scheme, since
  "Refactor SG documents to use LSP textDocumentContent" (a26b299962, 2026-04-15). The pinned build's
  `Microsoft.CodeAnalysis.LanguageServer.Protocol.dll` contains `workspace/textDocumentContent` and
  `roslyn-source-generated`, and not the older `sourceGeneratedDocument/_roslyn_getText`. It was
  first seen through Claude Code's `LSP` tool: `goToImplementation` on an `IRoslynEngine` member
  answered three files and the partial that the logging generator emits for `OwnedRoslynEngine`.
  Observed live on 2026-11-28 against `Hello.App/Patterns.cs`, a `[GeneratedRegex]` partial, through
  an adapter that declares no `workspace.textDocumentContent`:
  - **The text is served anyway.** There is no static capability (`capabilities.workspace` is `{}`)
    and no dynamic registration (the methods registered were `textDocument/diagnostic`,
    `textDocument/documentColor`, `workspace/didChangeConfiguration` and
    `workspace/didChangeWatchedFiles`), yet the request answers with the generated text, CRLF line
    endings as the generator wrote them. `sourceGeneratedDocument/_roslyn_getText` answers `-32601`.
  - **Which answers carry the scheme.** Implementation of the partial method, from its declaration
    or a call site, answers the generated half alone. Implementation of the partial class answers the
    real file and the generated half. References with the declaration included answer the
    implementing half. `workspace/symbol` answers the class's generated part, the method and the
    generator's own `Digits_0` types. `prepareCallHierarchy` and `outgoingCalls` on generated code
    answer generated items, whose opaque `data.TextDocument.uri` repeats the URI. Definition from user
    code went to the declaring half in the real file; definition *on* generated code answers
    generated URIs. With `linkSupport: false` (D14), every one of them is a `Location`.
  - **The URI round-trips unopened.** Hover, definition and `documentSymbol` whose
    `textDocument.uri` is the generated URI, with no `didOpen` for it, answer semantically: hover
    gives `Regex Patterns.Digits()` with the generator's own remarks.
  - **The ids are per load.** Two launches against the same fixture named the project
    `7cc1c999-…` and then `9aa46fd9-…`, and the document `cfcd4d32-…` and then `c8cc47f6-…`, so a
    URI from one Roslyn names nothing in the next.
  - **On the wire every `&` in the query is written as `\u0026`**, and `assemblyPath` is
    percent-encoded inside it.

## A download that times out (2026-11-28)

A host finding like C55, C56 and C62: a fact about the runtime this adapter runs on, kept here
because it is cited from the same code and would be re-verified from nowhere else.

- **C71** **A fired `HttpClient.Timeout` is a `TaskCanceledException` whose own token reads
  cancelled, and under `ResponseHeadersRead` it stops at the headers.** Probed on 2026-11-28 on .NET
  10.0.15 (and 11.0.0) against a loopback listener with `Timeout` at 2 s and the caller passing
  `CancellationToken.None`:
  - **A server that accepts and never answers** ends `GetAsync` with `TaskCanceledException` *"The
    request was canceled due to the configured HttpClient.Timeout of 2 seconds elapsing."*, whose
    `InnerException` is a `TimeoutException` and whose own `CancellationToken` reports
    `IsCancellationRequested`. dotnet/runtime `src/libraries/System.Net.Http/src/System/Net/Http/HttpClient.cs`
    (release/10.0, 5b9b8d3) builds it in `HandleFailure` with `oce.CancellationToken`, the token of
    the linked source `PrepareCancellationTokenSource` armed with the timeout — so "is this
    cancelled" can only be asked of the caller's own token, as bitbucket-mcp also found (079cd63). A
    filter that lets every `OperationCanceledException` through as the caller's files a timeout as a
    cancellation: `OwnedRoslynEngine` and `AdapterSession` let it escape a start nobody awaits, and
    left the gate `Starting` until the readiness budget ran out, and `install` died of it unhandled.
  - **A server that sends its headers and then stalls the body** was still being read 10 s later.
    The same file's `SendAsync` returns as soon as the headers are in when the response is not
    buffered (`ShouldBufferResponse`), and `FinishSend` then disposes the timed source: the clock
    covers the request and the headers, never the body read after them.

  So `NuGetPayloadDownloader` bounds the whole transfer with the client's own `Timeout` and turns a
  cancellation the caller did not ask for into a `RoslynAcquisitionException` that says it timed out
  (D51), and `Adapter/BackendStartFailure` makes both owners count a cancellation as one only when the
  token they started it with says so.

## Project data caches (2026-12-05)

Read from dotnet/roslyn's sources and pull requests and from the pinned payload, not observed on the
wire: nothing on this machine had written a cache to observe.

- **C72** **The language server can initialise a project from `.lscache` project data instead of a
  design-time build. Whether that is safe depends on the build.**
  - **Where caches live.** `Microsoft.NET.ProjectData.Tasks` writes one cache per project, by
    default under `%LOCALAPPDATA%\Microsoft\dotnet-projectdata\` (the platform's user cache
    directory elsewhere; `DOTNET_PROJECTDATA_CACHE_DIR` overrides it). The file name is the SHA-1 of
    the project path, lower-cased on Windows and macOS. It goes beside the project as
    `<project>.csproj.lscache` instead when `EnableProjectDataInProjectFolder` is set, or when such a
    file already exists. Source: `src/ProjectData/Microsoft.NET.ProjectData/UserFolderCachePath.cs`.
  - **Who writes them.** The writer ships in SDK 11.0.100: `sdk/11.0.100/ProjectData/`, imported
    from `Sdks/Microsoft.NET.Sdk/Sdk/Sdk.targets`. It is off unless `EnableProjectDataOnBuild=true`
    or a host runs `/t:ProjectDataBuild`, which C# Dev Kit does. SDK 10.0.404 has no writer, so a
    repository whose `global.json` resolves to SDK 10 (this one, Quartz.NET) cannot produce a cache.
    OrchardCore, which rolls forward to the latest major, can.
  - **How the server reads them.** `LanguageServerProjectLoader` queues a cache load
    (`ProjectReloadPriority.CacheLoad`) ahead of each project's design-time build.
    `LanguageServerProjectSystem.TryLoadProjectFromCacheAsync` turns the cache into a
    `ProjectFileInfo`, and on a hit the design-time build becomes a background refresh.
  - **The pull requests that matter:**
    - **#84790** (merged 2026-08-20) is the reader. As merged, the load is reported done only after
      every project's design-time build; its description says so.
    - **#85107** (2026-09-10) counts a cache hit as a loaded project.
    - **#86148** (2026-10-21) fixes cache loads that "were not loading metadata references", and
      document folders.
    - **#86298** (2026-11-04) is the change after which a cache load is actually faster than a
      design-time build.
  - **By build.** A package's nuspec names the commit it was built from (`<repository … commit=…>`),
    and GitHub's compare API says whether that commit contains a pull request's merge commit.
    - **5.12.0-1.26426.8, the pin,** is `3aeb96c9`. It has #84790 and none of the other three. Its
      payload ships `Microsoft.NET.ProjectData.dll`.
    - **5.13.0-1.26514.10, nuget.org's newest on 2026-12-05,** is `d82b7f7d`. It has #84790 and
      #85107, and neither #86148 nor #86298.
  - **Who can write one through us** (spike, 2026-12-05). The 1.1.0 binary was driven through `mcp`
    with `EnableProjectDataOnBuild=true` in its environment, and `DOTNET_PROJECTDATA_CACHE_DIR`
    pointed at a scratch folder:
    - **A single-target SDK 11 project:** Roslyn's own design-time build wrote its cache
      (`version=2.2`, with `[metadataReferences]`, `[analyzerReferences]` and `[frameworkPacks]`).
      MSBuild reads the variable as a property, and the writer hooks `CoreCompile`.
    - **A multi-targeted one (`net10.0;net8.0`):** only the per-framework slices
      (`obj/Debug/<tfm>/<project>.slice`), and no cache. The merge runs after
      `DispatchToInnerBuilds`, which a per-framework design-time build never reaches.
    - **A project whose `global.json` resolves to SDK 10:** nothing, and it loaded normally.
    - **The same runs without the variable:** nothing.

## The read tools against the pin (2026-12-05)

Observed on the wire against 5.12.0-1.26426.8, the pin, through `OwnedRoslynEngine` and the
`HelloSolution` fixture (`McpToolsLiveTests`, which prints every answer quoted here), with the C#
handlers read in dotnet/roslyn `main` for the why.

- **C73** **At a usage, Roslyn answers about the symbol used there; `textDocument/definition` says
  which one that is.**
  - `definition` at the call `calculator.Compute()` in `Caller.cs` answered `Location[]` — D14
    declares no link support — with one location: `Calculator.cs`, the range of the name `Compute`
    (`17:15-17:22`, zero-based), not an empty range as `implementation` sends (C70). At `var` it named
    the inferred class; at `Console.WriteLine` a decompiled `MetadataAsSource` file (C25).
  - `references`, `prepareRename`/`rename` and `implementation` asked at that same position acted on
    `Compute`: the same references as asking at its declaration, a rename preview touching
    `Calculator.cs`, `Caller.cs`, `Program.cs` and `ShapeTests.cs`, and at `shape.Area()` the two
    implementations of `IShape.Area`. Hover there is the symbol as used:
    `(local variable) Calculator? calculator` on a local, `class Hello.Core.Calculator?` on its `var`,
    `void Console.WriteLine(int value) (+ 19 overloads)` on a call.
  - So the position a model hands over is the one to ask at, and the definition is only needed to
    describe what it named (D123). 1.1.0 instead sent the enclosing declaration's name, which made
    every one of those questions about `CallOnce`.
- **C74** **A C# outline range is the declaration's syntax node: attributes in, doc comment out, and a
  field is its declarator.** `DocumentSymbolsHandler` takes C# items from
  `CSharpSolutionExplorerSymbolTreeItemProvider` with `range` = `DeclarationNode.Span` and
  `selectionRange` = the name token; observed on `Hello.App/Declarations.cs`:
  - A class, a property and a method start at their first attribute (`[Serializable]`,
    `[Obsolete(…)]`); the `///` lines above are trivia and outside every range.
  - A field's node is its `VariableDeclaratorSyntax`: `_count = 1`, without its modifiers, type,
    attributes or semicolon. An enum member is `Light = 1`, without the comma. A positional record
    is one node over its whole line, with no child for `X` or `Y` (whose `workspace/symbol` entry
    points into the parameter list).
  - A local function is a child of the member that declares it (`Add(int, int) : int`, kind 6).
  - `name` and `detail` are the same text, a signature: `Compute() : int`, `_count : int`,
    `Sum(int, int) : int`, a type by its bare name. A file-scoped namespace runs to the end of the file.
  - So `getSymbolSource` reads whole lines and walks up over `///` and attribute lines (D124).
- **C75** **Call hierarchy is prepared at a declaration only, reports source callees only, and repeats
  a caller per target framework.**
  - `prepareCallHierarchy` at `Compute`'s name answered one item (`Calculator.Compute()`, kind 6,
    `detail` `Hello.Core.Calculator`, a `data` of `SymbolKeyData`, `ProjectGuid`, `TextDocument`); at
    the call `calculator.Compute()` and at the local `calculator` it answered `null`. A class
    (`Rectangle`) answered `null`; a property, a field and a constructor each answered an item, and a
    field's incoming calls are the members that read it.
  - On multi-targeted `Hello.Core` the item came **once** — C24 found two on the WP0 build — while
    `incomingCalls` listed `Caller.CallOnce()`, the caller inside that project, twice, and the callers
    in single-target projects once. De-duplicating both answers by (uri, selectionRange) still holds.
  - A call through an interface is reported for the interface member: `Program.Main` calls
    `shape.Area()`, and is a caller of `IShape.Area`, not of `Circle.Area`.
  - `outgoingCalls` of `Program.Main` listed the implicit `Calculator()` constructor (at the class
    name), `Compute`, `Circle(double)` and `IShape.Area()`, in body order, and **not**
    `Console.WriteLine`: callees outside source are not reported. The call to the `[GeneratedRegex]`
    partial `Digits()` is reported at its declaration in `Patterns.cs`, not in generated source.
  - `fromRanges` are in the caller's file for incoming calls and in the asked item's file for
    outgoing ones, as LSP 3.17 says.
  - The pin answers `textDocument/prepareTypeHierarchy` too — Roslyn has since dotnet/roslyn#83011
    (2026-04-07): at `IShape` one item, kind 11, `detail` `Hello.Core`, the whole declaration as its
    range, and a `data` payload of the same shape. D125 records why no tool asks it.

## Streaming the workspace pull (2026-12-05)

Observed on the wire against the pin (5.12.0-1.26426.8, Windows, SDK 10.0.404) by a probe that sent
`workspace/diagnostic` with a `partialResultToken` through `OwnedRoslynEngine`'s own forward path and
recorded every message Roslyn sent back, on a copy of `HelloSolution`, on Quartz.NET (`Quartz.slnx`,
21 projects, 2,326 reports a pass) and on OrchardCore (`OrchardCore.slnx`, 239 projects). Read
alongside dotnet/roslyn `main`: `AbstractPullDiagnosticHandler.cs` (sources processed one at a time,
each report to `BufferedProgress`, then `WaitForChangesAsync`, then the response) and
`WorkspaceDocumentsAndProjectDiagnosticSourceProvider.cs` (per project: documents, additional documents,
source-generated documents, then the project source). D126 is built on these three.

- **C76** **Given a partial result token, the workspace pull streams one report per `$/progress`,
  project by project with the project file last, and its response is empty.**
  - **The shape is positional:** `{"method":"$/progress","params":["<token>",{"items":[<one
    WorkspaceDocumentDiagnosticReport>]}]}` — StreamJsonRpc's array form, not LSP 3.17's named
    `{token, value}`, which Roslyn's work-done progress does use. Every notification carried exactly
    one report, and the response was `{"items":[]}`.
  - **The order** is `solution.Projects`', not the solution file's, and changes from run to run. Within
    a project come its documents — `obj/**` `AssemblyInfo`/`GlobalUsings` files and
    `roslyn-source-generated://` documents included — and then one report whose URI is the project file.
    A multi-targeted project contributes that whole group once per framework, the groups adjacent:
    `Hello.Core` twice, Quartz's core project six times. So a project's set is complete when its
    project file has reported once per framework.
  - **What it costs, first pass after the compiler scope was raised:** `HelloSolution` 29 reports in
    2.9 s. Quartz.NET 2,326 reports, the first 4.9 s after the request and the answer at 34.5 s, with
    47.7 s of Roslyn CPU. OrchardCore 9,875 reports, the first only after 39 s and the answer at
    92.1 s, with 126 s of CPU. C60's "~100 s" for Quartz.NET was a `claude -p` session on a busier
    machine; the order of magnitude, not the number, is what holds.
  - **Through the `mcp` verb with D126 in place** (the debug binary over stdio, `getDiagnostics
    scope: "solution", minSeverity: "error"` called until complete): Quartz.NET was ready 10.3 s after
    the process started and its first call answered complete in 26.6 s, 131 errors, naming the five
    projects the pass never reported (C77). OrchardCore was ready at 32.8 s; its first call answered
    `loading` after 40.3 s with 21 of 239 projects analysed and nothing found among them, the second
    a partial list of 2 errors after 40.2 s with 154 of 239 analysed, and the third the complete pass
    after 40.0 s — 57 errors, with 829 of the solution's 1,617 Razor files checked inside the budget
    and the note saying so. All 57 were in `.cs` files, real errors in that checkout's working tree
    (`OrchardCore.Navigation.Core` mid-change: CS1503, CS1061, CS1501 …); the Razor pulls found
    nothing in the 548-829 files they reached, so they reported no false errors there.
- **C77** **A held pull has already streamed everything; which projects a pass reports is Roslyn's to
  say, not the solution file's.**
  - Pulls after the first, with nothing changed, re-streamed the whole set and were then held (C58) —
    60 s and 30 s without an answer. `HelloSolution`'s 29 reports came in about 10 ms, Quartz.NET's
    2,326 in 0.17 s; OrchardCore's second pass re-streamed 9,907 reports over 46 s, 32 more than the
    first because its generators had produced documents during it, and was held only after that. So a
    held pull is not "nothing to say": it is the whole answer, followed by silence — and the silence
    comes only after it. Through the `mcp` verb, with Razor pulls (C78) competing for the server, an
    OrchardCore pass started straight after one Roslyn had answered sent nothing for more than ten
    seconds while it recomputed; a held pass is recognised by having re-streamed what the answered one
    did, never by being quiet.
  - Two Quartz.NET runs on the same checkout, both with `getWorkspaceStatus` at 21/21, reported
    different projects: one never reported `src/Quartz/Quartz.csproj` at all, the other never reported
    the five projects a load of the same checkout logged NuGet audit warnings treated as errors for
    (`Quartz.Examples.AspNetCore`, `Quartz.Examples`, `Quartz.Server`, `Quartz.Tests.Integration`,
    `Quartz.Tests.Unit`). A project that did not load is simply absent from the stream, with no report
    saying so.
  - `workspace/diagnostic/refresh` is not a change signal a pass could restart on: OrchardCore sent
    one every ~2 s for 16 s at the start of its first pass with nothing edited, and the per-document
    pulls of C78 drew one every ~2 s.
- **C78** **Per-document pulls are not a cheaper route to one project, and the workspace pull says
  nothing about Razor.**
  - **Per-document:** all 246 files of Quartz's core project, each opened with its disk text, pulled
    with `textDocument/diagnostic` and closed, four at a time on a freshly loaded server: 14.2 s and
    47.7 s of Roslyn CPU — as much as the whole 21-project workspace pass — for one target framework
    of one project, 971 diagnostics because a document pull always runs the analyzers (D82), and a
    `workspace/diagnostic/refresh` every ~2 s throughout, since every open and close is a solution
    change. Open documents are also exactly what a concurrent workspace pull skips (C15), and through a
    shared host every one of them is a ledger entry (D91). Faster to that one project than a pass that
    reaches it last, never cheaper, and not without a trace, so D126 does not use it for C# files.
  - **Razor:** on a one-project Blazor solution (`tests/fixtures/RazorSolution`) the workspace pass
    reported `Components/Broken.razor` and its generated `Components/Broken_razor.g.cs` with **no**
    diagnostics, though the component calls a method that does not exist; a `textDocument/diagnostic`
    for `Broken.razor` itself, opened with its disk text, answered CS1061 at the Razor position (line
    0, character 12) in 391 ms. dotnet/roslyn's `WorkspaceDiagnosticSourceHelpers.ShouldSkipDocument`
    says why: "Razor will directly ask us for document diagnostics for any razor file they are
    interested in". The 1.1.0 binary's `getDiagnostics scope: "solution", minSeverity: "error"`
    accordingly reported 0 errors on such a solution (observed by the coordinating session the same
    day), and `scope: "file"` on the `.razor` file reported the error.

## Razor files (2026-12-05)

Probed with the published 1.1.0 binary against the pinned server, on a one-project
`Microsoft.NET.Sdk.Web` solution (net10.0, SDK 11.0.100). `Hello.razor` calls `Greeter.Greet` in its
markup and declares `[Parameter] Name`, `Page.razor` uses `<Hello Name="World" />`, `Broken.razor`
calls a missing `Gret`, and an MVC view `Index.cshtml` calls `Greet` too.

- **C79** **The pinned server serves the C# in Razor files by itself. The only client-side question
  it asks, `razor/updateHtml`, can be refused.**
  - **Where the support comes from.** `LanguageServerExportProviderBuilder.s_dllsToIncludeInMef`
    names `Microsoft.VisualStudioCode.RazorExtension.dll` ("The Razor extension ships with Roslyn"),
    and the pinned payload contains it with `Microsoft.CodeAnalysis.Razor.Compiler.dll` and
    `Microsoft.CodeAnalysis.Remote.Razor.dll`. No launch argument is involved; C46's Razor cohost
    registrations are this extension starting.
  - **Over MCP:**
    - `findReferences Greeter.Greet` lists `Hello.razor:1:30`, `Index.cshtml:4:13` and the
      declaration, each with its Razor line as `lineText`.
    - A `renameSymbol` preview of `Greet` edits all three files.
    - Renaming `Hello.Name` edits the property, its use in `Hello.razor`'s markup, and the attribute
      in `Page.razor` (`<Hello Who="World" />`).
    - A file-scoped `getDiagnostics` of `Broken.razor` (opened with its disk text, pulled, closed)
      returns CS1061 at `1:13` of the Razor file.
    - `resolveSymbol Hello` finds the component at `Hello.razor:1:1`, with the container
      `Components/Hello_razor.g.cs - App (net10.0)`.
  - **Over LSP**, a `.razor` file opened with `languageId` `aspnetcorerazor`:
    - hover at `Greet` answers `string Greeter.Greet(string name)`;
    - definition answers `Greeter.cs`;
    - references answers the same three files;
    - the diagnostics bridge publishes CS1061 for `Broken.razor` and an empty set for `Hello.razor`.
    
    Roslyn's log shows `DocumentPullDiagnosticsEndpoint` computing them from the generated
    `Components/*_razor.g.cs` documents (under `obj/Debug/net10.0/…/RazorSourceGenerator/`) and
    translating them to the Razor file.
  - **In 1.1.0, a solution-scoped `getDiagnostics` reported 0 errors on the same solution.** The
    workspace pull skips Razor documents (C78). Only a document pull of the `.razor` file maps the
    error, which is what D126 now does for the Razor files of a project or solution scope.
  - **`razor/updateHtml`.** Razor sends it (`HtmlDocumentPublisher`) to synchronise a document's HTML
    projection before it forwards an HTML-side request to the client (`HtmlRequestInvoker`, which
    reuses the ordinary method names). Answered `-32601`, Razor logs "Error publishing Html text …
    Html document contents will be stale" and forwards nothing, and every C# answer above was given
    in that state.

## Seeing an applied edit at once (2026-12-05)

Observed against the pin (5.12.0-1.26426.8, commit `3aeb96c9`, Windows, SDK 10.0.404) by a probe that
applied renames through `OwnedRoslynEngine` — the applier's own write, then the variant under test —
and pulled callers with `getDiagnostics scope: "file"` back to back. On copies of `HelloSolution`
(`Calculator.Compute` and `Calculate`, four files; callers `Caller.cs`, `ShapeTests.cs`, `Program.cs`),
`RazorSolution` (`Greeter.SayHello` and `Greet`, two files; caller `Hello.razor`) and Quartz.NET
(`SystemTime.UtcNow`, 38 files in four projects; callers `src/Quartz/Core/JobRunShell.cs` in the
six-framework core project and `Plugin/History/LoggingJobHistoryPlugin.cs` in `Quartz.Plugins`). Read
alongside dotnet/roslyn at that commit: `LspDidChangeWatchedFilesHandler.cs`,
`ProjectSystemProject.cs` and its `BatchingDocumentCollection`, `LspWorkspaceManager.cs`,
`LanguageServerWorkspace.cs`; for C83, `LanguageServerProjectLoader.cs`, `LoadedProject.cs` and
`GetTextDocumentWithContextHandler.cs`. D128 is built on these four.

- **C80** **A file change reaches Roslyn's workspace a few hundred milliseconds after
  `workspace/didChangeWatchedFiles`, and nothing says when.**
  - **Why.** The handler is `MutatesSolutionState => false`: it raises an event and returns, outside
    the ordering Roslyn's queue gives everything else. The project system batches file changes for
    200 ms (`_fileChangesToProcess`, "chosen with absolutely no evidence whatsoever"), then gives each
    *closed* document a `WorkspaceFileTextLoader` over the file and leaves open ones alone.
  - **How long.** Every first pull after a rename was stale, reporting CS1061 for the new name:
    10 of 10 on the fixture, clean from 203-431 ms after the write; 4 of 4 on the Razor fixture,
    `Hello.razor` clean from 213-310 ms; 6 of 6 on Quartz.NET, the plugin clean from 240-703 ms and
    `JobRunShell.cs` from 482-1,461 ms, its stale pull alone taking 0.5-1.4 s.
  - **`workspace/diagnostic/refresh` is no signal for it.** None arrived inside the window. One
    arrived 2,000-2,050 ms after every text change, in all three solutions, which is Roslyn's own
    debounce, after the window had closed; none in the 3.7 s after a new file joined Quartz's core
    project; none in 10 s of idling on any of the three. OrchardCore sends one every two seconds with
    nothing edited (C77).
- **C81** **`textDocument/didOpen` then `textDocument/didClose`, sent at once, put the written text in
  the workspace before the next request, and leave nothing open.**
  - **Why.** Both handlers mutate solution state, so Roslyn's queue runs them in order ahead of any
    request sent after them. `LspWorkspaceManager.StartTrackingAsync` calls
    `LanguageServerWorkspace.TryOnDocumentOpenedAsync`, which opens the document — or the additional
    document a `.razor` file is — with the text sent. `StopTrackingAsync` calls
    `TryOnDocumentClosedAsync`, which closes it with `ProjectSystemProjectFactory.CreateFileTextLoader`
    over its path: the close reloads the file from disk; it does not revert to the text the
    workspace held before the open.
  - **Measured.** The pull straight after (0-4 ms after the last notification) was clean 29 times
    of 29: 15 on the fixture, 8 on the Razor fixture with `Hello.razor` itself among the documents
    opened as `csharp`, 6 on Quartz.NET. That includes 5, 4 and 3 runs where the probe sent **no**
    watcher event: the engine's own watcher batches for 200 ms (D56) and Roslyn for another 200, so at
    0-4 ms only the open and the close's loader can have carried the new text, and a close that
    reverted to the workspace's text would have been stale. Every caller was still clean 2.5 s later,
    after the watchers' reload. Documents held open and closed 0.1-0.2 s later gave the
    same answers before and after the close, so a close is safe at once.
  - **What it costs.** Reading 38 Quartz.NET files back and posting 76 notifications took 23-30 ms.
    The next pull took 175-463 ms, as long as one after a watcher event alone. Each burst drew one
    refresh about two seconds later (C80), not one per document as C78's continuous document pulls do.
- **C82** **A created or deleted `.cs` file joins or leaves its project only when the project is
  evaluated again, and `textDocument/documentSymbol` tells which side of that it is on.**
  - **When.** After C33's project nudge, a new file was in its project 926-976 ms after the write on
    the fixture (`Hello.Core`, two frameworks) and 2,215-2,217 ms after it in Quartz.NET's
    six-framework core project. A deleted one stayed until 2,420 ms (`Hello.App`). Opening a new file
    first does not hurry it: a document no project holds is a misc file (C28).
  - **The signal.** For a closed file no project holds, `textDocument/documentSymbol` is refused with
    -32000 "Value cannot be null. (Parameter 'Document is null when it was required for
    textDocument/documentSymbol')", and it is answered from the evaluation on, and the other way round
    for a deleted file. A user of the new type in another project was clean from the first pull after
    the first answer, 30 ms later on Quartz.NET. *Corrected the same day by C83:* "answered" means
    *one* target framework's project has the file, not all of them, and a user compiled against
    another still misses the type. That is how CI on Linux failed the move phase (run 47535923835,
    CS0234 for `Rectangle`). The times above are to the first framework.
  - **A moved type.** With the file it left handed over at once (C81) and nothing waited for, a user
    of the moved type in another project reported CS0234 from the first pull until 976 ms, 10 pulls.
    Through the watcher alone, in two runs, the old file's change never landed before the new file
    had joined: Roslyn applied it behind the project's reload. So 1.2.0's "Move type" showed no
    window, by an ordering inside Roslyn rather than anything the adapter did.
- **C83** **A project's evaluation adds or removes a file one target framework at a time, and
  `textDocument/_vs_getProjectContexts` says which frameworks hold it.**
  - **Why.** `LanguageServerProjectLoader` reloads a project by walking its `ProjectFileInfo`s, one per
    target framework, and `LoadedProject.UpdateWithNewProjectInfoAsync` applies each in a batch scope of
    its own, so the workspace changes once per framework. `GetTextDocumentWithContextHandler` answers
    `textDocument/_vs_getProjectContexts` from `Solution.GetDocumentIds(uri)`: one entry per project —
    per framework — holding the file, or `null` when none does.
  - **On the wire.** The request is `{"_vs_textDocument":{"uri":…}}` (`VSGetProjectContextsParams`; only
    the URI is read) and the pin answers it for closed documents. `Hello.Core/Calculator.cs` has two
    entries, `{"_vs_label":"Hello.Core (netstandard2.0)","_vs_id":"<guid>|<project path>
    ($netstandard2.0)","_vs_kind":2,"_vs_is_miscellaneous":false}` and its `net10.0` twin, beside
    `_vs_key` and `_vs_defaultIndex`. `Hello.App/Program.cs` has one, Quartz.NET's
    `src/Quartz/SystemTime.cs` six (net9.0 to net462 and netstandard2.0). A file no project holds is
    answered `null`.
  - **Growing, on the fixture.** New files in `Hello.Core` were polled back to back, both requests
    about 1.3 ms a round, Windows. 14 of 16 creates were seen in one framework's project alone, for
    0.8 ms to 3.6 s, five of them for 2.5-3.6 s. Both frameworks held the file 1.3-4.8 s after the
    write. The first was `net10.0` seven times in eight and `netstandard2.0` once, which held it alone
    for 2.8 s: the window in which `Hello.App`, a `net10.0` consumer, reports CS0234. Deletions went
    from two to `null` in 1.2-3.7 s, through one framework in 3 of 8 for up to 2.4 s.
  - **On Quartz.NET's core project**, all six frameworks held a new file 3.3, 5.5, 7.9 and 27.3 s after
    the write. The first create, a few seconds after the load was reported, had five at 15.1 s and
    the sixth only 12 s later. Deletions went from six to `null` in 2.3-3.4 s, through every count
    in between.
  - **`documentSymbol` is a one-framework signal.** It was answered whenever one framework held the
    file, and refused twice for a deleted file that one framework still held.

## Seeing an outside edit at once (2026-12-06)

Observed against the same pin, on Windows, with the published 1.2.1 binary and with the D129 branch
published the same way, both driven over stdio — `mcp` by a probe that wrote renames into files in
place behind the server's back and then called `getDiagnostics scope: "file"` on a caller, `lsp` by a
client holding the caller open — and through `McpToolsLiveTests` and `SharedEngineLiveTests`. On a copy
of Quartz.NET (`SystemTime.UtcNow` renamed in `src/Quartz/SystemTime.cs` and in its caller
`src/Quartz/Core/JobRunShell.cs`, six frameworks) and on copies of `HelloSolution`. D129 is built on it.

- **C84** **An edit written behind the server's back reaches Roslyn only through the watcher, and the
  hand-over D128 makes for a tool's writes closes that window for it too.**
  - **Before, `mcp`.** On Quartz.NET the first outside edit after a load was stale in 8 of 8 loads —
    five CS0117, "'SystemTime' does not contain a definition for 'CurrentUtc'" — when the pull started
    0-250 ms after the write, and clean in 3 of 3 from 500 ms. The later edits of a session were clean
    in 42 of 42 pulls 0-500 ms after the write, although a trace showed the bridge's batch reaching
    Roslyn 203-219 ms after the write, while the pull was already computing; why was not established,
    and no pull can count on it. On the fixture, ten renames written back to back, each pulled as soon
    as the watcher had its events: 5 of 10 stale, every pull whose caller disagreed with the text
    Roslyn had last loaded.
  - **After, `mcp`.** Flushed and handed over before the tool's first request: 0 of 10 stale on the
    fixture, 0 of 24 on Quartz.NET 0-500 ms after edits 10 s apart, and 4 of 4 first edits after a load
    clean, that first pull taking 390-875 ms where a settled one takes 125-265 ms, because it compiles
    the new text. An attached engine flushing through an `lsp` host: 2 of 2 clean, in 117-201 ms.
  - **The operating system's part.** The watcher had both events 0.2-0.6 ms after the writes began,
    sometimes before the call that wrote the file had returned; that is the window left.
  - **`lsp`.** The client holding the caller open with the rename already applied, a shell renaming the
    closed declaration, the caller polled every 20 ms: clean 438-484 ms after the write before, 234-281
    ms after (8 of 8 each), which is the bridge's 200 ms batch with no flush before a request. The
    client's open document was never handed over or closed.
  - **Cost.** Reading back and posting 64 Quartz.NET files — 721 KiB in 129 messages — took 12-13 ms in
    the bridge. Roslyn then compiles them: the next pull took 719-890 ms against 141-187 ms once settled,
    422-641 ms for 38 files, 250-344 ms for 16, and no more than a settled pull for one.
  - **A file replaced by rename arrives as created.** This product's own applier writes a temporary
    file and moves it over the target; on Windows the watcher reports each such file as deleted and
    created, so every MCP edit also sends C33's nudge for each project it touched, and Roslyn reloads
    them (1.5-2.6 s, "Completed (re)load of all projects"). `sed -i` replaces files the same way. C85
    has what each operating system reports, and what the bridge makes of it since.

## A file replaced in place (2026-12-06)

Observed on Windows 11 (NTFS) through .NET 10's `FileSystemWatcher`, and on Linux (WSL2, kernel 6.18,
ext4) through raw inotify, by probes that wrote a file in place, moved a temporary file over it as
`WorkspaceEditApplier.WriteAtomically` does, ran `sed -i` (Git for Windows' and GNU's), and deleted and
rewrote it. Then measured against the pin on Windows with Release builds of `main` (`c995fdf`) and of
the change, driving `mcp` over stdio on copies of `HelloSolution` and Quartz.NET: `renameSymbol` back and
forth, and `sed -i` on the declaration and a caller, each followed by a file pull of the caller. Read
alongside dotnet/roslyn at the pin's commit, `HostWorkspace/FileWatching/LspFileChangeWatcher.cs`, and
dotnet/runtime's `FileSystemWatcher.Linux.cs` on `release/10.0`.

- **C85** **A file replaced in place reaches a Windows watcher as a deletion and a creation of its
  path, and a Linux one as a creation alone; Roslyn reads only the path.**
  - **Windows.** A move over the file raises `Deleted` for it and then `Renamed` from the temporary
    name, 0.3 ms apart, after the temporary file's own `Created` and `Changed`. `sed -i` raises
    `Deleted` then `Created`. A write in place raises two `Changed`; a deletion and a rewrite `Deleted`,
    `Created`, `Changed`. The bridge reports a rename as the old name deleted, outside every pattern
    here, and the new one created.
  - **Linux.** The same move is `IN_MOVED_FROM` for the temporary name and `IN_MOVED_TO` for the
    target, one cookie, and no `IN_DELETE`; GNU `sed -i` likewise, through a `sedXXXXXX` file. .NET
    pairs the two into `Renamed`, which the bridge reports as a creation alone, indistinguishable from
    a new file without knowing the target was there. C92 is how the bridge knows.
  - **Roslyn.** `FileChangeContext.WatchedFilesHandler_OnNotificationRaised` raises `FileChanged` with
    each entry's path and never reads its `type`. A deletion and a creation of a document Roslyn holds
    therefore do what one `Changed` does; the difference is C33's nudge, which the pair draws from the
    bridge and a `Changed` does not.
  - **Before, with the pair.** The watcher's batch after a `renameSymbol` had 11 entries on the fixture
    (four files deleted and created, three nudges) and 33 on Quartz.NET (16 files, one nudge), and
    handed nothing over. Roslyn reloaded each project nudged, 6 renames of 6: all three of the
    fixture's, "Completed (re)load of all projects in" 1.5-1.9 s, and Quartz.NET's core project, in
    1.9-2.2 s. `sed -i` on a declaration and a caller in one project reloaded it 6 times of 6, in
    0.8-0.9 s and 2.0-5.4 s, and the caller pulled at once was stale every time: CS1061 on the fixture,
    five CS0117 on Quartz.NET.
  - **After, with one `Changed`.** No nudge, no reload of those projects, and every batch handed over:
    the four and 16 files of a rename, the two of a `sed -i`. Pulled at once after `sed -i`, 0 callers
    of 6 stale on each solution. The first pull after a Quartz.NET rename took 437-1,109 ms against
    328-750 ms, as the watcher's hand-over repeats D128's for the same 16 files.
  - **Roslyn reloads some projects on any change anyway.** `LoadedProject` watches each project's
    directory for `.cs`, `.cshtml` and `.razor` and asks for a reload whenever a path matches the
    project's file globs, whatever the change ("TODO: we only should listen for add/removals here").
    So the fixture's single-target `Hello.App` and `Hello.Tests` were still reloaded after every
    rename, in 1.4-1.6 s, with only `Changed` entries sent. The multi-targeted `Hello.Core`
    and Quartz.NET's core project never were; C93 has why.

## A null `params` (2026-12-06)

Observed on Windows with the published 1.2.1 binary's `lsp` verb (`CLAUDE_ROSLYN_LSP_SHARE=off`) on a
copy of `HelloSolution`, by a probe whose client sent `"params": null` for a method that takes none,
and again with the change. Then read in StreamJsonRpc 2.26.10 (`43bc3903c6`, the copy the pin ships),
`src/StreamJsonRpc/SystemTextJsonFormatter.cs`, and in dotnet/roslyn at the pin's commit (`3aeb96c9`),
`src/LanguageServer/Microsoft.CodeAnalysis.LanguageServer/LanguageServer/`. D74's bound and the cut
amended into D47 are built on it.

- **C86** **A message whose `params` is present and is neither an object nor an array ends Roslyn's
  process unanswered, and `null` is such a value.**
  - **On the wire.** `{"jsonrpc":"2.0","id":16,"method":"workspace/_roslyn_restorableProjects",
    "params":null}` ended the server. Its stderr's last words were `Unhandled exception.
    System.InvalidOperationException: Unexpected value kind: Null`, at
    `SystemTextJsonFormatter.JsonRpcRequest.CountArguments`, escaping `JsonRpc.ReadAndHandleRequestsAsync`
    and `LanguageServerConnectionManager.cs:line 203`. The same request with `params` left out was
    answered with the three project paths.
  - **Why.** `SystemTextJsonFormatter.Deserialize` sets `JsonArguments` from any `params` member that is
    present (line 112), and the setter calls `CountArguments`, which counts an array's items or an
    object's members and throws for every other kind, `Null`, `String`, `Number`, `True` and `False`
    alike (lines 586-604). That is while the message is still being read, before its id or method is
    used, so a notification does it too and nothing is answered.
  - **Why it is the process.** `LanguageServerConnectionManager.SuperviseAsync` awaits the server's
    `WaitForExitAsync` and catches a fault only `when (isolateFaults)` (lines 197-205), which is true for
    `NamedPipeDaemonConnectionSource` alone; `SingleLanguageServerConnectionSource`, the stdio or pipe
    server this adapter launches, says false, so the exception leaves `RunAsync` and the process.
  - **What it cost before.** D74 re-held the request and replayed it into every relaunch, each died
    the same way, and after D57's third death in ten minutes every request was refused. JSON-RPC 2.0
    (section 4) allows `params` to be a structured value or omitted, and LSP 3.17's `RequestMessage`
    and `NotificationMessage` say `params?: array | object`, so a client sending `null` is out of
    contract, and Python's `json.dumps` sends it as soon as a caller passes `None`.
  - **After.** Where a client's message enters, directly or at a shared host, the adapter cuts a
    `null` out (D47) and refuses any other value but an object or an array: a request is answered
    `-32600` and a notification dropped, the four messages it answers itself excepted. The probe's
    requests and notification with `"params": null` were answered by the Roslyn that loaded. With the
    cut alone, `"params": 5` ended Roslyn twice with `Unexpected value kind: Number`, D74's bound
    answered it with its error after the second death, and the third Roslyn answered every request
    after it; refused, it was answered `-32600` at once and Roslyn was untouched.

## Running tests (2026-12-06)

Observed on Windows 11 against the pin, driving `roslyn-language-server` directly over stdio — the
`lsp` verb consumes every `$/progress` (D44's handler table), so a stream is only visible from the
server itself or through the MCP engine — on copies of `HelloSolution`: unmodified (CS0029), with
`Program.cs` fixed, with one assertion broken, with an `Exec` of six seconds before `CoreCompile` in
`Hello.Tests`, and with one test sleeping eight seconds. Read alongside dotnet/roslyn at the pin's
commit 3aeb96c9: `src/LanguageServer/Microsoft.CodeAnalysis.LanguageServer/Testing/RunTestsHandler.cs`,
`TestDiscoverer.cs`, `TestDiscoverer.DiscoveryHandler.cs`, `TestRunner.cs`,
`TestRunner.TestRunHandler.cs`, `src/LanguageServer/Protocol/Handler/Testing/RunTestsParams.cs`,
`RunTestsPartialResult.cs`, `TestProgress.cs`, and `src/Features/Core/Portable/Testing/`.

- **C87** **`textDocument/runTests` builds the document's project, discovers through VSTest, runs the
  tests in the range, and streams all of it under the request's `partialResultToken`.**
  - **The request.** `{textDocument: {uri}, range, attachDebugger: false, runSettingsPath: null,
    partialResultToken}`. The document need not be open: a closed one was found in the workspace.
  - **The stream.** One `$/progress` per message, with *positional* parameters `[token, value]` as for
    the workspace pull (C76), and `value` a single `{stage, message, progress?}` object, never an
    array. The stages come in order — `Building project...`, `Discovering tests...`, `Running
    tests...` — and only the run's messages carry `progress: {testsPassed, testsFailed, testsSkipped,
    totalTests}`, `totalTests` from the first. Stage names and labels are Roslyn's localized resources,
    and `dotnet build` runs with `shouldLocalizeOutput: true`.
  - **The build** is `dotnet build <project file>` in the project's directory, one message per output
    line, restore included. **Discovery** reports its log lines; **the run** reports each batch of
    results as `[Outcome] DisplayName` lines, then an empty message, then `==== Summary ====`.
  - **The answer.** With a token, `[]` once everything has streamed. Without one, every message in
    the answer, in order.
  - **The range.** The test methods whose syntax intersects it run; when none does, the test methods
    whose class intersects it (`AbstractTestMethodFinder.GetPotentialTestMethodsAsync`). The whole
    `ShapeTests` class ran its 4 tests in 4.2 s, build included; a range over one method's signature
    ran 1, in 2.4 s on a warm build. A member that is not a test runs its class's tests.
  - **A failed test** is `[Failed] Name`, then `    Message:` and its text at eight spaces, then
    `    Stack Trace:` and the frames at eight (each frame's own three spaces after them), each frame
    `at Type.Method() in <absolute path>:line N` while it is in the test's code:
    `Assert.Equal() Failure: Values differ / Expected: 5 / Actual: 4`, then
    `at Hello.Tests.ShapeTests.SquareHasAnArea() in …\ShapeTests.cs:line 30` and two reflection
    frames.
- **C88** **A build that fails is answered `-32000 "Failed to run build, see test output for
  details"`, and the output it means is only in the stream.** The error's `data` is the
  `InvalidOperationException` thrown at `RunTestsHandler.cs` line 159; the message is a literal there,
  not a resource. The build's lines all stream first: on the unmodified fixture, 12 messages in 1.4 s,
  CS0029 among them twice in MSBuild's canonical form,
  `<path>\Program.cs(22,17): error CS0029: Cannot implicitly convert type 'string' to 'int' [<path>\Hello.App.csproj]`
  — once as the compiler reported it, once in the summary after `Build FAILED.`.
- **C89** **A `$/cancelRequest` answers `-32800` at once and stops none of the work.** Cancelled
  mid-build, the request was answered as the cancel arrived, 0.9 s after it was sent, and nothing more
  streamed, while the `dotnet build` child ran on to its end: the build's last target wrote its marker
  about five seconds after the cancel
  (`BuildAsync` awaits `WaitForExitAsync(cancellationToken)` and never kills the process). Cancelled
  the instant the run stage began, the request answered at once and the run did not stop: the other
  three results streamed under the token 1.8 s later and the sleeping test's 8.9 s later, with the
  summary, after the request had been answered.
- **C90** **Two runs at once are two builds of one project at once.** `RunTestsHandler` declares
  `MutatesSolutionState => false`, so Roslyn handles two requests side by side, and nothing in it
  serialises the builds: on the copy with the six-second step, a class and one of its methods asked
  0.2 s apart built from 10.5 s and 10.6 s to 18.2 s and 18.4 s, both inside the step together, both
  compiling `Hello.Core` and `Hello.App` into the same `bin` and `obj`. Both then discovered and ran,
  and answered 4 and 1 passed.
- **C91** **At the pin a test is found by its attribute's name and run through VSTest only, and a range
  without one still pays the build.** `CSharpTestMethodFinder` matches the syntactic name against
  `Fact`, `Theory` (xUnit), `Test`, `Theory`, `TestCase`, `TestCaseSource` (NUnit) and `TestMethod`
  (MSTest), each with or without `Attribute`, so a derived attribute under another name is not
  found; discovery is `VsTestConsoleWrapper.DiscoverTests` on the project's output, so a project on
  Microsoft.Testing.Platform without its VSTest bridge is not discovered either. Discovery by
  attribute type (dotnet/roslyn#85255) and Microsoft.Testing.Platform (#85271) came after the pin. A
  range with no test method — the `using` lines of `ShapeTests.cs`, all of `Calculator.cs` — built the
  project first, then answered `No test methods found in requested range` as discovery's second
  message and `[]`, in 0.6-0.7 s on a warm build.

## A replacement on Linux (2026-12-07)

Observed against the pin in WSL2 (Ubuntu, kernel 6.18, ext4), with the .NET 10.0.404 SDK and
`DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1`, the distribution having no ICU. Release builds of `main`
(`6da4f01`) and of the change, driving `mcp` over stdio with C85's probe on copies of `HelloSolution`
and Quartz.NET, GNU `sed -i` the outside writer; and `FileWatchBridgeTests` run there. D129's second
amendment is built on it.

- **C92** **On Linux a file replaced in place is told from a new one by asking Roslyn, before the
  watcher's notification goes out, whether a project holds its path.**
  - **The question.** `textDocument/_vs_getProjectContexts` (C83), asked when the watcher reports a
    document moved into place and no deletion of it. Roslyn has not been told of the move, so it answers
    from the workspace before it: one context that is not the misc-files project means the path was a
    document of the solution, and the move replaced it; `null` means a new file.
  - **Before, on `main`.** GNU `sed -i` on a declaration and a caller reached the bridge as two
    creations: C33's nudge, no hand-over, the project reloaded each time in 0.6-1.1 s, and the caller
    pulled at once stale 6 times of 6 on each solution, CS1061 on the fixture and five CS0117 on
    Quartz.NET. The watcher's batch after a `renameSymbol` was seven entries on the fixture and 17 on
    Quartz.NET, the documents' creations and a nudge per project, and Quartz.NET's core project
    reloaded after each, in 1.0 s.
  - **After.** Every moved document was asked about and answered before its batch went out, none
    unanswered in 24 batches: the 4 and 16 files of a rename and the 2 of a `sed -i`, each reported as
    changed and handed over, with no nudge and no reload of Quartz.NET's core project. The caller
    pulled at once after `sed -i` was clean 12 times of 12. The fixture's single-target `Hello.App` and
    `Hello.Tests` still reloaded after a rename, in 1.1-1.3 s, as on Windows (C85).
  - **The tests there.** `FileWatchBridgeTests` on `main` skip the move-over case (41 passed, 1
    skipped). With the change, 55 of 55 pass, and with the question disabled the move-over case fails,
    with the two that ask.

## A reload for nothing (2026-12-07)

Read in dotnet/roslyn at the pin's commit — `HostWorkspace/LoadedProject.cs`, and the BuildHost's
`MSBuild/ProjectFile/ProjectFile.cs` and `ProjectInstanceReader.cs` — and in the .NET 10.0.404 SDK's
`Sdks/Microsoft.NET.Sdk/Sdk/Sdk.targets`; then measured on Windows with Release builds of the change
before and after, driving `mcp` over stdio on copies of `HelloSolution` and of this repository, whose
projects have one target framework each. Upstream's later code was read on dotnet/roslyn's `main`.

- **C93** **At the pin Roslyn reloads a project with one target framework for any watched-file entry
  that matches its sources, whatever its type, and a multi-targeted project for none.**
  - **One target framework.** `LoadedProject` watches its project's directory for `.cs`, `.cshtml` and
    `.razor`, and `SourceFileCreatedOrDeletedChangeContext_FileChanged` raises `NeedsReload` for a path
    that matches one of the project's `FileGlobs` ("TODO: we only should listen for add/removals
    here"). The SDK's default `Compile Include="**/*.cs"` matches every source.
  - **Several.** The BuildHost reads `FileGlobs` off the evaluation it was handed
    (`ProjectInstanceReader.CreateProjectFileInfo`, `Project.GetAllGlobs()`), and
    `ProjectFile.GetProjectFileInfosAsync` hands every target framework's reader the project's outer
    evaluation. With `TargetFrameworks` set and `TargetFramework` not, that is the SDK's cross-targeting
    build, which imports `Microsoft.NET.Sdk.BeforeCommonCrossTargeting.targets` instead of
    `BeforeCommon.targets`, so never `Microsoft.NET.Sdk.DefaultItems.props`, where the `Compile` glob is.
    No path matches, nothing reloads, and a new file waits for C33's nudge: C33 was observed on the
    multi-targeted `Hello.Core`.
  - **Nothing a request sees.** `LoadedProject.UpdateWithNewProjectInfoAsync` diffs documents,
    references and the command line against what it last loaded and applies the differences in one
    batch scope, so a reload that finds the same project changes nothing; it costs the design-time build.
  - **Upstream** no longer reloads for a change: `aa3dce045` (2026-08-24, "Consider the type of file
    change when we process file changes") returns early on `FileChangeKind.Changed`. It is newer than
    the pin, so leaving a handed-over document out of the notification stops being needed once the pin
    passes it, and does no harm after.
  - **Measured, before and after leaving a handed-over document out.** A `renameSymbol` reloaded every
    project with one target framework that it touched, 6 renames of 6: the fixture's `Hello.App` and
    `Hello.Tests`, in 1.35-1.44 s, and this repository's `ClaudeRoslynLsp.csproj`, in 1.18-1.25 s. Left
    out, none was. An outside write in place to a declaration and its caller in this repository
    reloaded the project 6 times of 6, and then only on the first write. That write's events reached
    the bridge after the tool had flushed, in both builds, a JIT build's first event; the timer's batch
    carried them while the tool's file pull held the caller open, so its entry stayed (D129) and the
    caller pulled at once was stale both times. The first pull after an edit took as long either way,
    250-890 ms on this repository: a reload runs beside requests, not ahead of them, and what leaving
    the entry out saves is the design-time build.
