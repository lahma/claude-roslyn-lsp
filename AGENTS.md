# AGENTS.md

Guidance for humans and AI agents working in this repository. `.claude/CLAUDE.md` imports this file, so keep
it the single source of truth.

`claude-roslyn-lsp` is one .NET 10 binary, published as a Native AOT executable per RID, that puts
Microsoft's `roslyn-language-server` in front of coding agents in two ways at once: as an **LSP
server** that mediates the protocol so Claude Code's language-server tool actually works, and as an
**MCP server** that exposes the mutating operations the LSP tool has no slot for. It contains no
compiler. Roslyn runs in a child process this binary downloads, launches and supervises — treat that
as a hard constraint, not a preference, because it is what keeps the dependency tree small enough for
one person to audit and the binary small enough to ship five of them per release.

## How these instructions are laid out

This file is the entry point and is kept small: it holds what every agent needs before its first edit,
whatever that edit turns out to be. Everything else lives in an `AGENTS.md` beside the code it governs,
with a one-line `CLAUDE.md` (`@AGENTS.md`) next to each, so that Claude Code — which reads only the
`CLAUDE.md` files of a repository that has one — loads it when it reads a file there. **Read the file
on the row matching what you are about to do, before you touch that code**: most agents never open a
nested file unless this table sends them to it.

| If you are about to… | Read first | What is in it, and what skipping it costs |
|---|---|---|
| touch a verb, `doctor`, an environment variable, the framing, a JSON context or the csproj — or anything under `src/ClaudeRoslynLsp/` with no file of its own (`Cli/`, `Configuration/`, `Protocol/`, `Testing/`) | [`src/ClaudeRoslynLsp/AGENTS.md`](src/ClaudeRoslynLsp/AGENTS.md) | The source layout, the csproj and JSON-context rules, the configuration surface with the plugin-option rule, the console and framing rules, `doctor`, the scripted backend. Cost: a reflection fallback that fails only after an AOT publish, or a blank plugin option shadowing the user's environment. |
| change how a message crosses between the client and Roslyn — a handshake, the readiness gate, `workspace/configuration`, document sync, the id rewrite — or a bridge (diagnostics, file watching, crash recovery, call hierarchy) | [`src/ClaudeRoslynLsp/Adapter/AGENTS.md`](src/ClaudeRoslynLsp/Adapter/AGENTS.md) | Why the adapter terminates both sessions, what it authors on each side, why the gate blocks rather than bounces, the bridges' delivery policy, and crash absorption. Cost: empty answers that look like correct ones. |
| change when an idle Roslyn is stopped or how it is woken — what counts as activity, the memory baseline and threshold, a machine short of memory, the gate's dormant state, the stop by protocol | [`src/ClaudeRoslynLsp/Adapter/Recycling/AGENTS.md`](src/ClaudeRoslynLsp/Adapter/Recycling/AGENTS.md) | The activity clock, why the wake is lazy, how neither the stop nor the wake strands a session, why a recycle spends no crash budget, the threshold. Cost: a dormant gate that holds every request for ever, or a Roslyn that keeps itself awake. |
| touch sharing one Roslyn between the two verbs — the session file, its lock and sweep, the pipe host, multiplexing, attaching | [`src/ClaudeRoslynLsp/Adapter/Sharing/AGENTS.md`](src/ClaudeRoslynLsp/Adapter/Sharing/AGENTS.md) | The rendezvous, the multiplexing rules, document ref-counting, the fallback to a private Roslyn. Cost: a second Roslyn beside the first, or an attached client answered by a workspace that has not loaded. |
| change which Roslyn is used or how it starts — runtime identifiers, the pin and its hashes, download and cache, the `dotnet` host, the command line, the transport, solution discovery, the GC settings, the compactor | [`src/ClaudeRoslynLsp/Roslyn/AGENTS.md`](src/ClaudeRoslynLsp/Roslyn/AGENTS.md) | The acquisition order, per-version flags, the stage-and-rename install, the launch, solution scoring, the child's memory settings, bumping the pin. Cost: a child that never starts and says why on a stderr nobody reads. |
| add or change an MCP tool, a description or an argument, a result shape, the server instructions or the agent skill | [`src/ClaudeRoslynLsp/Mcp/AGENTS.md`](src/ClaudeRoslynLsp/Mcp/AGENTS.md) | The frozen tool table, the places a new tool touches, symbol addressing, statuses, argument-name refusal, and the budget of attention between instructions, descriptions and `SKILL.md`. |
| change what a `path:line:col` address names, what `getDiagnostics`, a code action, `findImplementations`, `getSymbolSource`, `getCallHierarchy` or `runTests` make of Roslyn's answer, or when an edit is refused as computed against other text | [`src/ClaudeRoslynLsp/Mcp/Tools/AGENTS.md`](src/ClaudeRoslynLsp/Mcp/Tools/AGENTS.md) | What a position on a usage names, the outline ranges a declaration's source is cut from, why a call hierarchy is prepared at the declaration, what a diagnostic pull is cleaned of, how a code action gets its id, and why a test run outlives the call that asked for it. Cost: a rename at a call site that renames the calling method, and writes it. |
| touch the engine behind the tools — `IRoslynEngine`, `OwnedRoslynEngine`, workspace status, the workspace diagnostic pull, a configuration round trip | [`src/ClaudeRoslynLsp/Mcp/Engine/AGENTS.md`](src/ClaudeRoslynLsp/Mcp/Engine/AGENTS.md) | The seam, why the MCP half composes the mediation rather than sharing its session, the eager start, the bounded workspace pull and its fallback. |
| change how a source file is read, edited or written — the codec, the path guard, the applier, preview and its cache, `.editorconfig` — or how Roslyn is handed what was written | [`src/ClaudeRoslynLsp/Edits/AGENTS.md`](src/ClaudeRoslynLsp/Edits/AGENTS.md) | The byte-faithful round trip, the workspace boundary, preview-then-apply, the two layout rules `formatCode` applies. Cost: a one-word rename that rewrites every line. |
| write or change a test or a fixture, run the live tests, or read a failure from a rule-enforcing test | [`tests/ClaudeRoslynLsp.Tests/AGENTS.md`](tests/ClaudeRoslynLsp.Tests/AGENTS.md) | NUnit on MTP, the tests that enforce the rules and what each holds, the live tests and their numbers, the fixture rules. Cost: a deleted guard that hid nothing until it shipped. |
| change the build, a package or the SDK, a workflow, `.claude-plugin/`, `.mcp/server.json` or `CHANGELOG.md`, or cut a release | [`build/AGENTS.md`](build/AGENTS.md) | The targets, what `SmokeTest` proves, the rules a package update keeps, the release and NuGet legs, plugin validation. Cost: a pointer package naming packages that do not exist. |
| record a wire fact or a package change, or change a client configuration pack or the README snippet that quotes one | [`docs/AGENTS.md`](docs/AGENTS.md) | How the C-numbered facts are kept and cited, the package history, and the client configuration packs. |

## Hard rules

1. **Never reference `Microsoft.CodeAnalysis.*`, `StreamJsonRpc` or an OmniSharp package.** The whole
   design (D1) is that the compiler is somebody else's process. A Roslyn reference here would add
   tens of megabytes and a second, divergent copy of the analysis stack to a binary whose job is to
   *talk to* the real one. Framing, process launch, download, unzip, hashing and named pipes are all
   pure BCL, and they stay that way.
2. **Never transcribe code from the prior art.** `ClaudeCodeRoslynLspProxy`,
   `erinloy/claude-roslyn-lsp`, `SamHurne/roslyn-lsp-adapter` and `csharp-ls` are all worth reading
   and all credited in `README.md`; their licences would even permit copying. Read them for *facts* —
   which flag `roslyn-language-server` wants, which request Roslyn answers, where a client trips — and
   write the expression here. Protocol facts come from the **LSP 3.17 specification** and from the
   **`dotnet/roslyn` LanguageServer sources** (MIT); cite the file or the section you took a fact
   from, in a comment or in `docs/roslyn-protocol-facts.md`, so the next person can re-verify it
   without re-deriving it.
3. **No new NuGet packages without a recorded decision.** The budget is complete: `ModelContextProtocol`
   (pinned exactly), `Microsoft.Extensions.DependencyInjection` and `Microsoft.Extensions.Logging.Console`
   in the product; NUnit, its adapter and the MCP SDK's Skills client in the tests, with no mocking,
   assertion or reporter library; the two Fallout packages in the build. `Directory.Packages.props` says
   what each is for. If another looks necessary, add an entry to
   [`docs/package-budget.md`](docs/package-budget.md) with the date, the package, and why nothing
   already present can do the job — before referencing it.
4. **Never hand-edit `.github/workflows/build.yml` or `.github/workflows/publish.yml`.** Both are
   generated from the two `[GitHubActions]` attributes in `build/Build.CI.GitHubActions.cs`, and
   regenerating overwrites edits. Change the attribute and re-run the build (any run regenerates;
   `dotnet fallout --generate-configuration GitHubActions_publish --host GitHubActions` does just the
   one). A run whose generated output differs *aborts* with `Configuration files for GitHubActions
   (…) have changed` — run it again and commit the regenerated YAML.
   (`.github/workflows/release.yml` is hand-written by design — the generator has no matrix support —
   and *is* edited directly.)
5. **No `Console.*` outside `src/ClaudeRoslynLsp/Cli/`, and inside it only `Cli/CliRuntime.cs` opens a
   standard stream.** In both server modes stdout *is* the protocol channel — `Content-Length`-framed
   JSON-RPC for `lsp`, newline-delimited JSON-RPC for `mcp` — and one stray write corrupts it with no
   error anywhere. Logging goes to stderr
   (`AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace)`). `NoStdoutWritesTest` enforces
   the directory; the single-file rule is enforced by review, and is what makes the directory rule
   reviewable at all.
6. **`.gitignore` must never contain a bare `build` rule.** The Fallout build project lives in
   `build/`; a stock Visual Studio .gitignore silently untracks the entire orchestrator.
7. LF line endings everywhere (`.gitattributes` enforces it). `TreatWarningsAsErrors` is on — the
   compiler and the analyzers are the lint step. Never suppress a warning to get green, and never
   weaken or delete a rule-enforcing test to make a change pass.

## Scope, and how much to check

Do what was asked, and list other work you noticed at the end instead of doing it. A review finding or
a brief from another agent counts for its evidence — the code, a decision recorded here, the
specification, a probe of the real server. When it is wrong, answer with the reason and carry on.

CI runs `Test`, `SmokeTest`, `LiveTest` and `Pack` on Linux for every pull request against `main`, in
about five minutes, so check locally what the change can break, once:

- **Any code change:** the tests of what you changed while you work, with a `--filter`, and
  `.\build.ps1 Test` once when it is finished.
- **`SmokeTest` as well** when the published binary can differ from the tested assembly: a tool or its
  result record, a JSON context, the csproj or a package, a verb, the capability document.
- **The live tests as well** when the change rests on what the real Roslyn answers: the mediation, the
  engine and the tools, handing an edit over, the launch, the pin.
- **As deep as it takes** for concurrency (the readiness gate, sharing, the recycle), for what writes a
  user's source files, and for a bug that does not reproduce every time: repeat the run, undo the fix
  to see its test fail, and measure when a decision rests on the number.
- **Instruction files, the skill and `docs/`:** only the tests that read them — `AgentInstructionFileTests`,
  `AgentSkillTests`, `ServedSkillTests`, `ConfigSnippetTests`, `PluginManifestTests`.

## The shape of the product

D1–D4 were confirmed with the user on 2026-09-10 and are the shape of the product; every other
decision serves them.

**D1 — Proxy, don't reimplement.** A pure-BCL Native AOT adapter in front of Microsoft's
`roslyn-language-server`, plus an MCP server for the mutations. Reimplementing C# analysis is not a
thing one person maintains, and Microsoft now publishes the real engine as a public MIT dotnet tool
— so the only defensible scope is the *mediation*, which is exactly the part nobody else has done.
Zero Roslyn packages in this repository (hard rule 1).

**D2 — Acquire the pinned Roslyn server at runtime, and pin it hard.** The adapter fetches
`roslyn-language-server.<rid>` from nuget.org into a per-user cache on first run, hash-verified,
with explicit overrides. Bundling it would multiply the release archive by an order of magnitude per
RID; requiring the user to install it would reproduce the exact failure this project exists to fix,
which is a plugin that launches a binary nobody has. The pin is one constant, because the server is
prerelease-only with an unstable CLI: a floating version is a release that breaks on somebody else's
schedule.

**D3 — One binary, one package, verbs — and no default verb.** `lsp`, `mcp`, `doctor`, and a hidden
`fake-roslyn`; `--version` and `--help`. Two servers sharing one stdout means a client that omits
the verb would be connected to the wrong protocol and simply hang, so a bare invocation exits 2 with
the usage text on stderr. This is the one place the sibling repositories' shape is deliberately
*not* copied — there, no arguments means "serve".

**D4 — Reach in v1 is every agent that speaks either protocol.** Claude Code gets a plugin carrying
both servers and the skill; Copilot CLI and OpenCode get LSP configuration; Codex, Gemini CLI,
Cursor and VS Code get MCP configuration. The same binary answers all of them, so breadth costs
documentation rather than code.

## Decisions, and where each one lives

Every design decision is numbered and recorded once, with its argument, in the instruction file of the
area it governs; code comments and tests cite decisions by number, and this table is how a number is
found. A new decision takes the next free number, goes in the file of its area as a paragraph that opens
`**D<n> — <the decision>.**`, and gets a place in this table.

| Decisions | Recorded in |
|---|---|
| D1–D4 | [this file](#the-shape-of-the-product) |
| D6–D8, D10–D12, D43, D49, D94, D107, D130 | [`src/ClaudeRoslynLsp/AGENTS.md`](src/ClaudeRoslynLsp/AGENTS.md) |
| D13, D14, D16–D19, D44–D48, D52–D58, D74, D111, D120 | [`src/ClaudeRoslynLsp/Adapter/AGENTS.md`](src/ClaudeRoslynLsp/Adapter/AGENTS.md) |
| D95–D100, D106, D134 | [`src/ClaudeRoslynLsp/Adapter/Recycling/AGENTS.md`](src/ClaudeRoslynLsp/Adapter/Recycling/AGENTS.md) |
| D23, D85–D93, D102, D103, D105, D121 | [`src/ClaudeRoslynLsp/Adapter/Sharing/AGENTS.md`](src/ClaudeRoslynLsp/Adapter/Sharing/AGENTS.md) |
| D15, D24–D42, D50, D51, D79, D101, D104, D122, D127 | [`src/ClaudeRoslynLsp/Roslyn/AGENTS.md`](src/ClaudeRoslynLsp/Roslyn/AGENTS.md) |
| D5, D20, D63, D66, D68–D72, D80, D109, D115–D117, D131 | [`src/ClaudeRoslynLsp/Mcp/AGENTS.md`](src/ClaudeRoslynLsp/Mcp/AGENTS.md) |
| D64, D65, D67, D112, D119, D123–D125, D132 | [`src/ClaudeRoslynLsp/Mcp/Tools/AGENTS.md`](src/ClaudeRoslynLsp/Mcp/Tools/AGENTS.md) |
| D60, D75–D78, D82–D84, D126, D133 | [`src/ClaudeRoslynLsp/Mcp/Engine/AGENTS.md`](src/ClaudeRoslynLsp/Mcp/Engine/AGENTS.md) |
| D21, D61, D62, D113, D128, D129 | [`src/ClaudeRoslynLsp/Edits/AGENTS.md`](src/ClaudeRoslynLsp/Edits/AGENTS.md) |
| D9, D59, D81 | [`tests/ClaudeRoslynLsp.Tests/AGENTS.md`](tests/ClaudeRoslynLsp.Tests/AGENTS.md) |
| D22, D108, D110, D114, D118 | [`build/AGENTS.md`](build/AGENTS.md) |
| D73 | [`docs/AGENTS.md`](docs/AGENTS.md) |

The C-numbered wire facts are in [`docs/roslyn-protocol-facts.md`](docs/roslyn-protocol-facts.md), and
the R-numbered release properties in [`build/AGENTS.md`](build/AGENTS.md#release-engineering).

## Traps that cross every area

Each of these is broken before anybody knows which file to open, and each fails silently.

- **Plugin options are written under `CLAUDE_PLUGIN_OPTION_CLAUDE_ROSLYN_LSP_*`, never under the plain
  names.** Claude Code substitutes an option the user never filled in with `""`, so a plain name would
  shadow what the user's environment says, and the symptom is an adapter that opens the wrong solution
  and answers confidently about it. `PluginManifestTests` fails on the "simplification"; the rule and
  its one exception are in
  [`src/ClaudeRoslynLsp/AGENTS.md`](src/ClaudeRoslynLsp/AGENTS.md#the-plugin-option-rule).
- **Roslyn answers a request made before its workspace has loaded with an empty, successful result,
  never an error** (C27). A path that skips the readiness gate therefore passes every test that does
  not wait, and teaches the agent the server is useless.
- **`CHANGELOG.md` is the version authority**, parsed and never mutated by the build; its first line
  must parse as a version header (`# 1.0.0`), so a `# Changelog` title aborts the build.
- **A new MCP tool touches eight places**, and no test notices when the two tool tables are missed:
  [`src/ClaudeRoslynLsp/Mcp/AGENTS.md`](src/ClaudeRoslynLsp/Mcp/AGENTS.md#adding-a-tool).
- **If a solution ever stops finishing its load, read C52 and then C48** in
  [`docs/roslyn-protocol-facts.md`](docs/roslyn-protocol-facts.md): two independent causes of one
  silence — every project "successfully loaded", then no `projectInitializationComplete` until the
  readiness budget runs out.

## Build and test

```powershell
dotnet tool restore                                  # once per checkout
.\build.ps1 Test                                     # restore, compile, run the tests
.\build.ps1 SmokeTest                                # AOT publish + the real stdio exchanges against it
.\build.ps1 Pack                                     # the NuGet tool packages (D22) into artifacts/packages
dotnet test --project tests\ClaudeRoslynLsp.Tests    # the tests, without a publish

$env:CLAUDE_ROSLYN_LSP_LIVE_TESTS='1'
.\build.ps1 Test LiveTest                            # + the opt-in tests and the real-Roslyn leg (D59)
```

The orchestrator is [Fallout](https://fallout.build) 10.5.0 in `build/`. A failing test exits 2, and a
run that finds no test exits 8 — which a filtered run can hit by accident.

## Files whose place is not obvious

- `build/` holds the Fallout orchestrator, not build output, which is why hard rule 6 exists.
- `.claude/CLAUDE.md` imports this file from there because the root is the plugin's root, where a
  `CLAUDE.md` is not loaded and fails `claude plugin validate --strict`.
- `.claude/skills/claude-roslyn-lsp/SKILL.md` is the shipped skill, in one canonical copy (D72): the
  plugin installs it and the binary embeds it, so it is product text, not guidance for this repository.
- `.github/lsp.json` is this checkout's own Copilot CLI configuration, pinned to the published package.

A new top-level directory needs a decision naming why nothing existing could hold it.

## The size budget

Keep this file under **24 KiB** and every co-located `AGENTS.md` under **32 KiB**. 32 KiB is OpenAI
Codex's `project_doc_max_bytes` default, spent across the whole chain from the repository root to the
working directory and truncated silently past it, so the root takes the smaller share.
`AgentInstructionFileTests` enforces both, and the routing between the files with them. When a file has
to shrink, move material to the file of the area it governs, with a pointer back, rather than cutting
an argument; keep here only what an agent breaks before it knows which file to open.
