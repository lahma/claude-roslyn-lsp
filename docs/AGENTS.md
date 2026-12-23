# Agent instructions: the documents

> **Read this when:** you record a wire fact in `roslyn-protocol-facts.md` or a package change in
> `package-budget.md`, add or change a client configuration pack under `clients/`, or change the README
> snippet that quotes one.
>
> One of the co-located instruction files indexed from the repository-root [`AGENTS.md`](../AGENTS.md);
> read that first.

## The wire facts

The **C-numbered** findings live in [`docs/roslyn-protocol-facts.md`](roslyn-protocol-facts.md), cited
from code comments, decisions and tests by number. Add to that file, never restate a fact in an
instruction file. Each section there says when its facts were observed, against which build, on which
solution and platform and with what probe, because that is what the next person needs to repeat it: a
finding that changes on a pin bump is re-verified there with the new date.

Not every number is a wire observation, and the others are there because the same code cites them:
`dnx` (C35–C37, C68), Claude Code (C40–C42, C67), and the host, where C55, C56, C62 and C71 record a
BCL path function that behaves differently off Windows, the order two operating systems report a dead
backend in, a hand-moved clock that loses a race on Linux, and what a fired `HttpClient` timeout looks
like. C72 was read from dotnet/roslyn's sources: it records what a future pin must contain (D122), and
is re-verified on the wire when that pin arrives.

**If a solution ever stops finishing its load, read C52 and then C48**, in that order. They are two
independent causes of the same silence — every project reported "successfully loaded", a restore
that visibly restored everything, and then no `projectInitializationComplete` until the readiness
budget runs out. C52 is MSBuild node reuse holding the restore child's output pipe open, and its fix
is one environment variable on the child; C48 is the restore's `project.assets.json` write never
reaching Roslyn because nothing was watching for it. Both were found by the live tests, and neither
would ever have been found by a scripted backend.

## The package history

[`package-budget.md`](package-budget.md) has one dated entry per change to the package set, newest
last. An entry is a record: a later change gets an entry of its own, and a rule that holds for every
update goes in [`../build/AGENTS.md`](../build/AGENTS.md#the-package-budget), which is loaded with the
build.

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
