# Agent instructions: the documents

> **Read this when:** you record a wire fact in `roslyn-protocol-facts.md`, add or change a client
> configuration pack under `clients/`, or change the README snippet that quotes one.
>
> One of the co-located instruction files indexed from the repository-root [`AGENTS.md`](../AGENTS.md);
> read that first.

## The wire facts

The **C-numbered** findings live in [`docs/roslyn-protocol-facts.md`](roslyn-protocol-facts.md):
C1-C47 were observed on the wire against the pinned server on 2026-09-10 (WP0 spikes, WP3),
C63-C65 by WP9 with two halves of this product sharing one server, C66 by WP10 on what an idle
child's memory is made of and what a forced compacting collection gives back, and
C48-C54 by WP4 against the fixture solution and against real Quartz.NET (30 projects) and
OrchardCore (239 projects) sessions through Claude Code 2.1.267. C55, C56, C62 and C71 are *host* findings rather
than protocol ones — a BCL path function that behaves differently off Windows, the order two
operating systems report a dead backend in, what a fired `HttpClient` timeout looks like and how far
it reaches — kept in the same file because they are cited from the
same code and there is nowhere else they would be re-verified from. C72 was read from dotnet/roslyn's
sources and pull requests rather than observed: it records what a future pin must contain (D122), and
it is re-verified on the wire when that pin arrives. C73-C75 were observed by the read tools' work
(2026-12-05) through the MCP half's live tests: what Roslyn answers at a usage, the outline ranges a
declaration's source is cut from, and call hierarchy on the pin. C76-C78 were observed on 2026-12-05 by a
probe streaming the workspace pull against the fixture, Quartz.NET (21 projects), OrchardCore (239)
and a one-component Blazor fixture, and are what D126 is built on. C79 was probed with the
published 1.1.0 binary on a throwaway Blazor and MVC solution, the Razor counterpart of the fixture.
C80-C82 were observed on 2026-12-05 by a probe that applied renames, moves and deletions through
the MCP half's engine and pulled callers at once, against the fixture, the Razor fixture and
Quartz.NET, and are what D128 is built on; C83, the same day, by a probe that polled a created file's
project contexts back to back after a CI failure on Linux showed C82's signal was one framework's.
C84 was observed on 2026-12-06 by probes that wrote renames behind the `mcp` and `lsp` verbs' backs,
with the published 1.2.1 binary and with the change, on the fixture and Quartz.NET, and is what D129
is built on. C85 was observed the same day by probes of what a Windows and a Linux watcher report for a
file replaced in place, and by C84's probes with D129's amendment. C86 was observed on 2026-12-06
when a probe's `"params": null` ended the published 1.2.1 binary's Roslyn and, through D74's replay,
its `lsp` session, and was then read in StreamJsonRpc's and dotnet/roslyn's sources at the pin.
C87-C91 were observed the same day by probes driving `textDocument/runTests` against the pin on
copies of the fixture — a passing, a failing, a failed-build, a slowed and a cancelled run, and two
at once — and are what D132 is built on. C92 was observed on 2026-12-07 in WSL2 (kernel 6.18), by
C85's probes run there with Release builds of `main` and of the change, and is what D129's second
amendment is built on. C93 was read in dotnet/roslyn's sources at the pin and the SDK's targets the
same day, and measured with C85's probe on the fixture and this repository, and is why D128 and D129
leave a handed-over document out of the watched-file notification. They are cited from code comments
and tests by number. Add
to that file, never restate a fact in an instruction file; a finding that changes on a pin bump gets
re-verified there with the new date.

**If a solution ever stops finishing its load, read C52 and then C48**, in that order. They are two
independent causes of the same silence — every project reported "successfully loaded", a restore
that visibly restored everything, and then no `projectInitializationComplete` until the readiness
budget runs out. C52 is MSBuild node reuse holding the restore child's output pipe open, and its fix
is one environment variable on the child; C48 is the restore's `project.assets.json` write never
reaching Roslyn because nothing was watching for it. Both were found by the live tests, and neither
would ever have been found by a scripted backend.

## The client configuration packs

**D73 — the configuration for every other client is a checked-in file, not a fenced block.**
`docs/clients/` holds one complete, minimal file per client — Copilot CLI, OpenCode, Neovim, Helix,
Zed, Codex, Gemini CLI, Cursor, VS Code, Claude Desktop and a local Claude Code plugin directory —
and `README.md` quotes them rather than being their source. Three reasons. A file can be copied
verbatim, which is what a reader actually does with it. A file can be *parsed by a test*, and
`ConfigSnippetTests` does: every one has to parse in its own format, name only variables
`ClaudeRoslynLspOptions` actually reads, and launch the binary with a verb — this product has no
default verb, so a snippet that forgot one is a server that exits 2 before the handshake and a
client that reports it as a crash. And `.github/lsp.json` is the same idea turned on the repository
itself: it is this checkout's own Copilot CLI configuration, pinned to the published package, so the
project is configured by the file it ships.

What no test can check is whether the surrounding key names are the ones somebody else's parser
expects. Those are facts about other people's software; they are stated in `README.md` next to each
snippet, with the ones nobody has run — Neovim, Helix, Zed — labelled untested rather than presented
as verified. Zed gets the additional caveat that it cannot attach a language server it does not
already know about, so the snippet replaces the binary behind its C# extension's server instead of
adding one.
