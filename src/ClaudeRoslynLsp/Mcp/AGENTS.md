# Agent instructions: the MCP tools

> **Read this when:** you add or change an MCP tool, its description or arguments, a result shape, the
> server instructions, or the shipped agent skill.
>
> One of the co-located instruction files indexed from the repository-root
> [`AGENTS.md`](../../../AGENTS.md); read that first. The engine behind the tools is in
> [`Engine/AGENTS.md`](Engine/AGENTS.md), what the read tools make of Roslyn's answers in
> [`Tools/AGENTS.md`](Tools/AGENTS.md), and the edit applier the four mutating tools share in
> [`../Edits/AGENTS.md`](../Edits/AGENTS.md).

## The tool surface

Fourteen tools: the ten D20 froze, `findImplementations` (D119), `getSymbolSource` (D124),
`getCallHierarchy` (D125) and `runTests` (D132). Names are camelCase verb-noun; lines and columns
are **1-based** in and out; paths are workspace-relative with forward slashes; every tool sets
`UseStructuredContent` and every result carries `status` (`ok` / `loading` / `failed`) and an
optional `note` in the same place (D66). Every `symbol`-shaped argument accepts a name or a
`path:line:col` address (D63), and a position names the symbol at it (D123).

| Tool | Annotations | What it does |
|---|---|---|
| `getWorkspaceStatus` | readOnly, idempotent | The solution, how far it has loaded, load errors, projects with their target frameworks, the Roslyn build, and the language server's pid and working set (C45, C38). The tool every `loading` note points at. |
| `resolveSymbol` | readOnly, idempotent | `symbol`, `kind?`, `maxResults?` → declarations with 1-based positions and hover signatures. The replacement for grepping a declaration, and the feeder for Claude Code's own `LSP` tool. Ambiguity returns every candidate. |
| `getTypeMembers` | readOnly, idempotent | `type`, `maxResults?` → a type's members without reading the file. |
| `findReferences` | readOnly, idempotent | `symbol`, `includeDeclaration?`, `maxResults?`, `offset?` → semantic references with the source line beside each, a `byFile` summary, de-duplicated across target frameworks (C24), paged. |
| `findImplementations` | readOnly, idempotent | `symbol`, `maxResults?`, `offset?` → the declarations that implement, override or derive from an interface, a class or a member, with the line beside each, de-duplicated across target frameworks, paged as `findReferences` is (D119). |
| `getSymbolSource` | readOnly, idempotent | `symbol`, `kind?`, `offset?` → one declaration's lines with its doc comment and attributes, cut at whole lines with `offset` to read on (D124). |
| `getCallHierarchy` | readOnly, idempotent | `symbol`, `direction?`, `maxResults?`, `offset?` → one level of callers or callees, an entry per member with its call lines, de-duplicated across target frameworks, paged (D125). |
| `getDiagnostics` | readOnly, idempotent | `scope?`, `path?`, `project?`, `minSeverity?`, `includeAnalyzers?`, `ids?`, `maxResults?` → compiler and (opt-in) analyzer diagnostics for a file, a project or the solution, in about a second (D67). Carries the design-time caveat. |
| `getCodeActions` | readOnly, idempotent | `path`, `line`, `col`, `endLine?`, `endCol?`, `kind?` → the lightbulb list, with a stable `id`, `diagnosticIds` and `fixAllScopes` per entry (D64). |
| `applyCodeAction` | **destructive**, not idempotent | `path`, `line`, `col`, `id?`, `title?`, `endLine?`, `endCol?`, `fixAllScope?`, `preview` → resolves and applies one action, optionally across the document, project or solution. |
| `renameSymbol` | mutating, not destructive, idempotent | `symbol`, `newName`, `preview` → a solution-wide semantic rename. Does not rename the file. |
| `fixDiagnostics` | **destructive**, idempotent | `diagnosticId`, `scope?`, `path?`, `project?`, `preview` → finds a site of the diagnostic, then Roslyn's own fix-all across that scope (D65). |
| `runTests` | **destructive**, not idempotent | `symbol?`, `path?` → builds the project and runs the tests in a method, a class or a file through Roslyn's `textDocument/runTests`: counts, each failure's message and stack, or a failed build's errors; a run outlives a call's 40 s and the next call joins it (D132). |
| `formatCode` | mutating, not destructive, idempotent | `paths?`, `project?`, `organizeUsings?`, `preview` → `textDocument/formatting`, honouring `.editorconfig` — its `end_of_line` and `insert_final_newline` included (D113) — never shelling out to `dotnet format`. |

All fourteen declare `openWorldHint: false`. The four mutating tools all take `preview` (default `false`),
return the same `EditResult` shape, and answer an applied edit with one fixed sentence (D62).

**D20 — The MCP tool table and its annotations.** Settled by WP5a; the table is *The tool surface*
above and the arguments are **D60-D69**. camelCase verb-noun names, 1-based positions,
workspace-relative paths, structured content, and a `preview` flag on every mutating tool. Amended
2026-11-28 by D119, which adds an eleventh tool: the 1.0.0 contract allows adding one, and the ten
this froze keep their names, arguments, annotations and result shapes. D124 and D125 added a twelfth
and a thirteenth on the same terms on 2026-12-05, and D132 a fourteenth on 2026-12-06.

D119 (`findImplementations`), D124 (`getSymbolSource`) and D125 (`getCallHierarchy`) — what each
read tool makes of Roslyn's answer — are in [`Tools/AGENTS.md`](Tools/AGENTS.md), with D123, what a
position names, and D132, `runTests`.

**D131 — In a session with C# to open, `resolveSymbol` and `findReferences` ask Claude Code to load
them upfront.** Claude Code defers every MCP tool behind its tool search unless the tool's `_meta`
says `"anthropic/alwaysLoad": true` (code.claude.com/docs/en/mcp, *Mark a tool to load upfront or
stay deferred*): a model sees the name and nothing more until it thinks to search, by which time it
has usually grepped. These two are the questions a C# task opens with, and the ones the skill puts
before the grep (D70), so their schemas are in context from the start — 2,075 and 2,079 characters,
about a thousand tokens — in every session that has a solution or a project to open, which
`IRoslynEngine.OpensWorkspace` reads from discovery's choice without starting a load, and in no
other. The rest stay deferred: the skill names them, and these two lead to them. `Mcp/UpfrontTools`,
a `tools/list` filter registered with the tools, marks copies of the two and never the SDK's own
instances, whose `_meta` the 2025-06-18 copies share; other clients ignore the key. Not the
server-wide `alwaysLoad` a plugin entry can set: that would load every schema, 28,549 characters
(`ToolSchemaTests`), into every session with the plugin, C# or not. Whether the mark changes what a model
reaches for is not measured; what it costs is, and `UpfrontToolsTests` holds it to these two tools
and to sessions with C#.

## Adding a tool

**Adding a tool means editing seven places**, and the tests fail if any of them is missed:

1. the tool method itself, in one of the six classes under `src/ClaudeRoslynLsp/Mcp/Tools/`;
2. its result record in `Mcp/Models/ToolResults.cs`, **and** a `[JsonSerializable]` line for it in
   `Mcp/Models/RoslynToolJsonContext.cs` — without which the schema exporter cannot describe it and
   `dotnet test` fails rather than the AOT publish (D6);
3. `McpServerSetup.RegisterTools` and `McpServerSetup.ToolTypes`, if it is a new class;
4. the table in *The tool surface* above;
5. `ExpectedToolNames` in `build/Build.cs`, which is the only assertion made against the *published*
   binary;
6. `ToolInventoryTests.ExpectedToolNames` and its annotation rows, plus a row in
   `ToolSchemaTests`'s frozen schema table;
7. `.claude/skills/claude-roslyn-lsp/SKILL.md` — `AgentSkillTests` requires every tool to be named
   there, in backticks, and every tool-shaped name in it to exist (see *The agent skill* below).

## The server and its backend

**D5 — A bare `ServiceCollection` for the MCP server**, not `Host.CreateApplicationBuilder`. The SDK
registers `McpServer` as a singleton and running it directly is the SDK's own AOT test-app shape;
the generic host would add configuration providers, metrics and lifetime machinery to a cold start
that a client waits on. `PosixSignalRegistration` handles SIGINT/SIGTERM instead.

**D69 — A build with no backend registers `NotWiredRoslynEngine`, which fails with one sentence.**
The MCP handshake and `tools/list` must work with no Roslyn in the picture — that is the leg
`SmokeTest` drives against a published Native AOT binary on every release RID, and it is also what a
client sees in the seconds before anything is launched. Registering nothing would make the container
throw at the first call with the SDK's generic "An error occurred"; this names the problem and the
command that diagnoses it. `EnsureReadyAsync` is the one member that does not throw — it answers
`Failed`, a state every tool already handles, so every gated tool returns a status object and
`getWorkspaceStatus` answers correctly instead of failing. WP5b replaces the factory, and nothing
above the seam changes.

**D80 — The `mcp` verb has the same backend vocabulary as `lsp`, plus one value for "none".** `mcp
--smoke` runs the scripted backend in this process, `CLAUDE_ROSLYN_LSP_FAKE_BACKEND=child` runs it
as a child, and `=none` registers `NotWiredRoslynEngine`. That last one used to be what happened by
default, which made `SmokeTest`'s claim about D69 accidental; with the eager start (D76) it would
also have become a 70 MB download on five release runners, so it is spelled out. `SmokeTest` now
drives **two** MCP legs: `=none`, which proves the handshake and `tools/list` do not depend on a
backend at all, and `--smoke`, which proves on both revisions that one is started when the client
arrives — stderr logs it — and puts no byte on stdout, the channel it would corrupt.

## Addressing, statuses and argument names

**D63 — Symbols are addressed by name or by `path:line:col`, and every number a model sees is
1-based.** The name form is what fixes the behaviour this product exists to fix — a name survives an
edit that moves the declaration, and a model that can write `resolveSymbol("IScheduler.Start")`
never greps for a line number first. The position form is what makes these tools compose with Claude
Code's own `LSP` tool, which reports and consumes positions; what a position names — on a usage,
the symbol used there — is D123, in [`Tools/AGENTS.md`](Tools/AGENTS.md#what-a-position-names). `Mcp/SymbolAddress` parses the position
form from the **right**, because a Windows drive letter is a colon too. A dotted name matches as a
dot-segment suffix, so `IScheduler.Start` matches `Quartz.IScheduler.Start` and `Scheduler.Start`
does not; the qualifier is checked against Roslyn's container text (`in IScheduler (project …)`),
because `workspace/symbol` searches simple names and reports no namespace. A constructor is named
after its type and arrives as a `method` (6), never as `constructor` (9) — `GetItemKind` in Roslyn's
`AbstractNavigateToSearchService.InProcess.cs` — so `Mcp/Tools/ToolLookup` drops from a name lookup
every constructor whose own type is also a candidate: `EditCache` means the class, which 1.0.0 refused
as ambiguous with its own constructor, and the constructor stays reachable as `EditCache.EditCache`,
by position, or with `kind: constructor`, which matches a method named after its declaring type.
`getTypeMembers` considers only the kinds a type arrives as. LSP counts from zero and
every editor, compiler error and stack trace in the C# world counts from one, so the conversion
happens here and in the result mapping, and nowhere else. A `resolveSymbol` candidate whose hover
Roslyn refuses is kept without its signature, with a note to resolve again, rather than failing the
call or being dropped as stale — on 2026-11-28 `workspace/symbol` listed a just-moved type at a line
its old file no longer had — because an index that is behind catches up, and a list silently
shorter than it would read as the answer.

**D66 — A workspace that is not ready produces a `status`, never a hang and never an error.** Every
result record carries `status` and `note` in the same place, so "is this a real answer" is one
property lookup across every tool. Three behaviours were available: block, which is what the LSP half
does because a language client has nowhere else to be (D46); fail, which teaches a model the server
is broken; or answer with a status. An MCP call is a turn of a conversation — a model told "still
loading, 3 of 8 projects" can do something else and come back, and a model told nothing for two
minutes cannot. Every tool gates on `EnsureReadyAsync(CLAUDE_ROSLYN_LSP_READY_TIMEOUT_SECONDS)`
first and asks Roslyn nothing until it passes, because a question asked early comes back empty
rather than wrong-looking (C27).

**D68 — The workspace root is the process's working directory.** Every MCP client — Claude Code,
Codex, Gemini CLI, Cursor — launches a stdio server with the workspace as its current directory, and
no protocol field carries a root. That directory bounds *writes*, not analysis: a solution
configured elsewhere still loads, and `getWorkspaceStatus` reports its real path so the discrepancy
is visible rather than mysterious.

**D109 — A call's argument names must be the advertised ones, exactly, or the tool does not run.**
The MCP SDK binds `tools/call` arguments by exact name and ignores the rest — verified over stdio on
ModelContextProtocol 2.2.0 and 2.4.0 alike in sonarqube-mcp. Here that is a safety issue, not a
usability one: the four mutating tools take `preview` (D62), so `"Preview": true` was dropped and
the call **wrote to disk** while the model believed it had previewed, and a mis-cased `symbol` or
`path` failed as the SDK's bare "An error occurred invoking …". `Mcp/Tools/ToolArgumentNames`, a
call-tool filter registered with the tools in `McpServerSetup.RegisterTools`, checks every call
against the input schema `tools/list` published and answers a tool error (`isError`, so the model
retries) naming each unknown name with the one it most likely meant — the same name in another case,
then the nearest within two edits, then the one name it is a prefix of — each required argument not
passed, and the accepted names. A case-only mismatch is **refused, not bound**: the boundary keeps
one spelling, and the refusal names it. `SmokeTest` sends a mis-cased `Preview` to every shipped
binary and requires the refusal, which needs no Roslyn because it comes before the tool runs.

## What a result costs

**D115 — The text block of a result is written with the relaxed encoder.**
`McpServerSetup.CreateToolSerializerOptions` sets `JavaScriptEncoder.UnsafeRelaxedJsonEscaping`,
because the SDK writes every `UseStructuredContent` result's text block with those options
(`JsonSerializer.Serialize(result, AIFunction.JsonSerializerOptions…)` in `AIFunctionMcpServerTool`,
ModelContextProtocol.Core 2.4.0), `McpJsonUtilities.DefaultOptions` sets no encoder, and the default
one spells `< > + & ' "`, the backtick and every non-ASCII character as a six-character escape the
model then reads. Measured over stdio on 1.0.0 against this repository's own solution: a rename
preview of `RoslynToolContext` was 12,562 characters against 11,240 relaxed (91 `\u002B`, 44 `\u003C`,
49 `\u003E`, 68 `\u0022` among them), a `formatCode` preview 7% longer. It is safe because the default
exists for JSON embedded in HTML and this text never is: it travels as the value of a JSON-RPC
string, which the transport escapes again with its own options, and what JSON itself requires —
quote, backslash, control characters — is still escaped. The gain lands on clients that read the
text block (Codex, Gemini CLI, Cursor, VS Code, Copilot CLI); Claude Code appears to hand the model
the structured content, which the transport writes as before. The same options generate the schemas,
and `ToolSchemaTests` shows they come out identical either way; `ToolResultSizeTests` asserts the
characters arrive verbatim through a real `McpClient`.

**D116 — No tool result is larger than 40,000 characters, and a cut list says so and how to get the
rest.** Claude Code saves a text result over 50,000 characters (or 25,000 tokens,
`MAX_MCP_OUTPUT_TOKENS`) to a file and gives the model the path, and a result that is one line of
JSON leaves that file nothing to page through. The defaults stay well under it (about 290 characters a
diagnostic, 200 a reference, 315 a symbol match, 110 a project), but an explicit `maxResults` up to
the clamp, long analyzer messages or a large solution do not. So every list-returning tool ends in
`Mcp/Tools/ResultBudget.Fit`, one helper rather than ten cut-offs: it measures the result serialized
with the shipped tool options — the text block itself — and, when it is over, keeps the longest
prefix of the list that fits, measured with the note the cut adds, so a count of items or a guess per
item cannot drift from what is sent. 40,000 is a fifth below the limit, for a client that renders the
structured content and spells a string differently, and for token-dense text: it stays under 25,000
tokens down to 1.6 characters a token. A cut sets `hasMore` where the result has it and appends one
sentence to the note — *Cut to k of n …, to fit a client's limit on the size of one tool result;* and
how to get the rest: `offset` for `findReferences`, a qualified name or `kind` for `resolveSymbol`,
where the rest are declared for `getTypeMembers`, `ids`, `minSeverity` or a smaller scope for
`getDiagnostics`, `kind` for `getCodeActions`. Two lists that cannot be paged are bounded on their
own to half the budget: `findReferences`' `byFile`, or a page would have no room for a reference and
the next none either, and `getWorkspaceStatus`' `loadErrors`, kept ahead of the projects because they
are why other answers are missing things. A reference's `lineText` is cut at 500 characters for the
same reason. The edit tools' file list is cut the same way, after D62's fixed sentence, and
`Edits/UnifiedDiff` is budgeted in characters (16,000) as well as lines, with no hunk exempt — a
file's first hunk used to be printed whole, so a file reformatted top to bottom put every line in
the answer. **A list never comes back empty for want of room**: when its first item alone is over,
the item is kept with one text cut to fit — a diagnostic's message, a match's or a member's
signature, an action's title, a load error, a path — and the note says so (*its message cut to
39,512 of 120,000 characters*), because an empty list tells a model there was nothing there. That is
why `Fit` takes the item text to cut as a parameter rather than an option. The cut is found by
bisection over measured candidates, since an escaped character takes up to six in the text, and it
never splits a surrogate pair; the one case it declines is a result whose other members already fill
the budget, where cutting the item would lose it for nothing. The limit is not raised with
`_meta["anthropic/maxResultSizeChars"]`: a bigger result is a bigger bill for the context it lands
in, and that key (at most 500,000) is for a tool that is over by design, which none of these is. In the same spirit `getTypeMembers` leaves a member's
`detail` out when it repeats the name, which for Roslyn is every member: `detail` is optional in its
output schema now, with its type unchanged, so a client that validates structured content does not
refuse the shorter form.

## Code actions and diagnostics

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
`command.arguments[0].NestedCodeActions`, not out of `data`, and each child gets its own id.

**D65 — Fix-all goes through `codeAction/resolveFixAll`, never through the marker command.**
`executeCommandProvider.commands` is empty (C19) — `roslyn.client.fixAllCodeAction` is a client-side
marker, not something to execute — and `codeAction/resolve` on a `Fix All:` entry returns no `edit`
at all (C20). The scope is mandatory and case-sensitive: a lowercase spelling fails with "Sequence
contains no elements" and an omitted one with an `InvalidCastException` (S4b), so the enum is
`Document|Project|Solution` and the tool argument that maps onto it is validated rather than
forwarded.

**D67 — `getDiagnostics` is two completely different requests wearing one name, and it corrects what
comes back.** File scope goes through `textDocument/diagnostic` with no `identifier` (C9), which
needs the document *open* — a closed file answers zero items whatever the scope (C13) — so it opens
it with the bytes on disk and closes it again **unless it was already open**, because closing a
document the LSP half is mirroring would revert Roslyn's view to disk. Project and solution scope go
through `workspace/diagnostic`, which reports closed files only under a `fullSolution` compiler
scope (C14), so the scope is raised for the call and the answer is then cleaned of the three things
C15 says arrive uninvited: `obj/**` and `bin/**` sources, `.csproj` entries, and one copy per target
framework. Analyzer diagnostics are opt-in and the floor is `warning`, so the default answer is
"what stops this compiling" rather than everything an IDE would underline; an explicit `ids` list is
the caller being specific and overrides that. Every answer carries the design-time caveat, and a
workspace-scoped one also says that open files were skipped.

## An edit computed against other text

**D112 — An edit Roslyn computed against text that is not the file on disk is refused, not
written.** Roslyn answers about the text it holds, and for a document an LSP client has open that is
the client's text; the applier writes into the file as it is on disk (D61). When the two differ — an
editor sharing the engine with unsaved changes, or a file a shell command rewrote that the client
never re-sent, which the watcher cannot report either because open documents are excluded from it
(D56) — every edit lands at an offset Roslyn never meant, and the wrong file used to be written and
reported `ok`. Issue #3 was one instance (D111 removed that cause); this is the guard for all of
them. `RoslynToolContext.ApplyEditAsync`, the one place the four mutating tools plan, asks
`IRoslynEngine.OpenTextAsync` for every file that received text edits and refuses the plan — preview
included — when the held text differs from the disk text, naming the file and what to do. Line
endings are compared away, because LSP positions are a line and a character and a client holding the
same lines with other terminators cannot move an edit. The engine answers from its mirror when it
hosts or owns the Roslyn (D91 puts every attached client's documents there), and an attached engine
asks the host with `claude-roslyn-lsp/documentText`, answered from the host's mirror and never
forwarded; the mirror matches the file a URI names rather than its spelling
(`DocumentMirror.FindFile`), because a client may encode a drive letter differently from this
server. An answer that cannot be had is null, which is the behaviour before this decision: a check
that cannot judge does not refuse.

## The agent skill

`.claude/skills/claude-roslyn-lsp/SKILL.md` is one file and it is the **primary lever of this
project**, not an add-on. Everything else here is machinery for answering a question correctly; the
skill is the only thing that decides whether the question gets asked at all. The complaint this
repository started from is behavioural — an agent reaching for `grep` and `sed` on C# — and no
amount of correct `textDocument/references` fixes a model that never sends one.

D70-D72 and D117 below are recorded here rather than among the other decisions, because each of
them is about this file and would be read nowhere else; D73, the client configuration packs, is in
[`docs/AGENTS.md`](../../../docs/AGENTS.md).

### The budget of attention

Guidance can live in three places, and they are paid for at three different rates. Putting a
sentence in the wrong one is either a tax on every session that never touches C# or a rule the
caller never sees.

| Surface | Paid by | What belongs there |
|---|---|---|
| `Mcp/ServerInstructions.cs` | **every session** that attaches the MCP server, whether or not any C# work happens | Only what a caller needs *before* the first call and cannot learn from a schema: what the server is, what it costs to start, and the conventions that span every tool. Roughly ten lines, and it has to stay that way. |
| A tool's `[Description]`, and each parameter's | the client, per tool, when it renders or calls one — `tools/list` is sent to every session, and `ToolSchemaTests` holds it under a ceiling | Everything true of *that* tool: what its arguments mean, what its defaults are, what it returns. A parameter's description is the short form of a convention the instructions state for every tool (*A name (IScheduler.Start) or a 1-based path:line:col.*), short but still standing alone, because some clients drop the instructions; one two tools share is a constant in `Mcp/Tools/ParameterDescriptions.cs`, written once, and `ToolSchemaTests` fails on a copy. |
| `SKILL.md` body | only a session that actually starts C# work — the frontmatter description is the only always-loaded part | The order the calls go in, and what to reach for *instead of* what. |

**D70 — the skill holds order and substitution, because a schema structurally cannot.** Every schema
describes one tool, so no schema can say "resolve the symbol before you search for it", "rename
semantically instead of editing the declaration and chasing the compiler", or "run a design-time
diagnostic pass instead of a build". Those are statements about *pairs* of tools, one of which is
usually a tool this server does not own — `Grep`, `Edit`, `Bash dotnet build`. The skill is the only
surface where a claim about two tools can be made at all.

**D71 — the skill teaches two tool families at once, and the pairing between them is the point.**
Claude Code's built-in `LSP` tool has nine read-only operations and needs a file, a line and a
character for every one of them; this server's tools are name-addressed and include the mutations.
A model that has only the first has to find a position before it can navigate, and the only way it
knows to find one is to search for it — which is the exact habit being replaced. So the skill
teaches the join: `resolveSymbol` reports the `path:line:col` the `LSP` tool consumes, and once that
sentence is in the skill the built-in tool stops being a reason to grep. This is why the skill names
a tool it does not own, and why `AgentSkillTests`' verb scan is written to ignore identifiers that
are not shaped like this server's names.

**D72 — one canonical copy, and a test that keeps it in step.** The file lives under
`.claude/skills/`, which is what Claude Code loads from a checkout, what the plugin manifest points
at, and what `npx skills add` and `gh skill install` read when installing into another agent. There
is no second copy anywhere; every other tool is pointed at this path, and the binary that serves it
over MCP embeds this very file, linked from the project file rather than copied (D117).
`AgentSkillTests` cross-references it against the *reflected* tool inventory in both directions,
which is what makes the skill one of the seven places a new tool has to be added — the build embeds
the file but nothing in it reads what the file says, so it is exactly the kind of document that would
keep advertising a surface that has moved on.
The scaffold's escape hatch, which let the "every tool is named" direction pass while the skill was
an under-construction placeholder, was removed with WP6: naming no tool is no longer a state this
repository has.

### Serving it over MCP

**D117 — The `mcp` server serves the skill over the MCP Skills extension, by hand;
`CLAUDE_ROSLYN_LSP_SKILLS=off` stops it, and the Claude Code plugin sets that.** Until this decision a client reached the skill only
through a second install — the plugin's `skills` path in Claude Code, `npx skills add` or
`gh skill install` everywhere else (D4) — which most people pasting an MCP snippet never do. The
Skills extension (`io.modelcontextprotocol/skills`, SEP-2640, Final) lets the server that owns the
tools hand over the playbook for them: VS Code loads MCP skills by default since 1.147, and Claude
Code since 2.1.331, over protocol 2026-07-28 only — the revision D118 drives on every shipped binary.
`Mcp/ServedSkill` embeds `.claude/skills/claude-roslyn-lsp/SKILL.md` (a `Link` and a fixed
`LogicalName` in the csproj, so D72's one copy stands) and serves it **by hand, through the core
SDK's raw handlers**: `skills/list` and `skills/get` as two `McpServerOptions.RequestHandlers`
entries answering the frontmatter and a one-file manifest whose sha256 digest and size are computed
from the bytes served, `resources/list` and `resources/read` through `WithListResourcesHandler` and
`WithReadResourceHandler`, and -32602 for a URI it does not serve. Never `McpServerResource.Create`
and no URI template: the SDK's function-based resource path, which the Skills package goes through,
cost the Native AOT binary 2.2 MB, against tens of kilobytes for these
([*Package budget changes*](../../../build/AGENTS.md#package-budget-changes), 2026-11-28). The
frontmatter reader takes only the two YAML forms the file uses and refuses anything else, and the
tests hold it to the package's reader. A binary therefore always serves the playbook written for its
own tools; it is listed as `claude-roslyn-lsp`, at `skill://claude-roslyn-lsp/SKILL.md`, in the
shape bitbucket-mcp serves its own. The switch reads like every flag here — `0/false/no/off`, an
unreadable value keeping the default, on — through the plugin-option layer. Off, `RegisterTools`
registers nothing of it, so the server declares neither the extension nor the resources capability,
which nothing else here uses. The plugin fixes `CLAUDE_PLUGIN_OPTION_CLAUDE_ROSLYN_LSP_SKILLS=off` in
`mcpServers.roslyn` alone (the `lsp` verb speaks no MCP), because it installs the same file as a
plugin skill and a client loading both would list it twice; the prefixed name is read first, so the
fixed value wins over the user's environment, and `PluginManifestTests` names it in
`FixedSettings`. The plugin keeps its `skills` path rather than leaning on the server: MCP skills
are unavailable in `claude -p`, the Agent SDK, Bedrock and Vertex, API-key logins, and Team or
Enterprise plans until an admin enables them. The raw `skills/*` handlers are experimental
(MCPEXP002); the opt-in is one scoped `#pragma` at their one site in `ServedSkill.cs`, never a
`NoWarn`. `ServedSkillTests` reads the skill through a real client on 2026-07-28 and the Skills
package, which is test-only — listed with the file's frontmatter, served byte for byte, passing
`SkillVerifier` and `ReadSkillResourceAsync`, -32602 for an unknown URI — and with the switch off
finds no extension, no resources and no `skills/list`. A wrong digest fails the verification test,
and a missing `skills/list` fails it and the listing test.
