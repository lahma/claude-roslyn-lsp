---
name: claude-roslyn-lsp
description: >-
  Navigate, refactor and check C# through the claude-roslyn-lsp adapter, which fronts Microsoft's
  Roslyn language server. Use when a task touches C# symbols rather than C# text — renaming a type
  or member across a solution, finding callers or implementations, reading one member, listing what
  a type has on it, extracting a method or an interface, asking whether an edit still compiles or
  its tests pass, fixing one warning everywhere it occurs, organising usings or formatting — and the
  adapter is attached as an MCP server (`resolveSymbol`, `findReferences`, `findImplementations`,
  `getCallHierarchy`, `getSymbolSource`, `getTypeMembers`, `getDiagnostics`, `runTests`,
  `getCodeActions`, `applyCodeAction`, `fixDiagnostics`, `renameSymbol`, `formatCode`,
  `getWorkspaceStatus`), as an LSP server behind the built-in `LSP` tool, or both. Covers the order
  the calls go in: the symbol before the grep, a semantic rename before an edit, a design-time
  diagnostic pass before a build, and what to do while the solution loads.
license: MIT
compatibility: Requires the claude-roslyn-lsp adapter attached as an MCP server, as an LSP server, or both, plus the .NET 10 SDK. C# and Visual Basic solutions only.
---

# Roslyn C# workflow

The MCP server's `initialize` instructions already state the conventions that span every tool —
1-based positions, workspace-relative paths, symbols addressed by name or by `path:line:col`, edits
written straight to disk — and each tool's schema describes its own arguments. Neither can say which
tool to reach for *instead of* the one you were about to reach for, or what order the calls go in.
That is this file.

## Before you grep

A question about a C# **symbol** has an exact answer, and text search does not know it. Grep finds a
name; it cannot tell an override from a coincidence, it misses every call through an interface, and
it reports the same identifier in a comment, a string and an unrelated namespace.

- *Where is this declared, and what is its signature?* — `resolveSymbol`. It takes a name
  (`IScheduler.Start`, matched as a dot-segment suffix), so you do not need a line number to start
  from, and ambiguity comes back as every candidate rather than as a guess.
- *What is this, and what type is it?* — `resolveSymbol` with the `path:line:col` you are looking at.
  A position names the symbol used there — on a call, the method called; on a local or a `var`,
  its declaration — and the signature it reports is the hover at that position, so it says the type.
- *Who calls it? What breaks if I change it?* — `findReferences`, with the source line beside each
  hit and a per-file summary. This is the call that decides whether a change is a two-line edit or a
  refactoring.
- *Which members call it, and who calls those?* — `getCallHierarchy`: one entry per calling member
  with the lines of its calls, and the entry's own position to pass back as `symbol` for the next
  level up. `direction: "callees"` lists what a member calls. A call through an interface is listed
  under the interface member, so ask about that member too. In Claude Code the `LSP` tool's incoming
  and outgoing calls answer the same question; without it, this is the only way short of reading
  every body.
- *What implements this interface, overrides this member, derives from this class?* —
  `findImplementations`, each with its declaration line. `findReferences` lists those too, but
  buried among the call sites.
- *What does this type have on it?* — `getTypeMembers`, for a type declared in the checkout, without
  reading the file at all. A type from a NuGet package or the BCL is outside it, by name or by
  position: `resolveSymbol` at a use of it reports the signature there, and the `LSP` tool's go to
  definition at that use points into Roslyn's decompiled source of the whole type, a file you can read.
- *What does this method actually do?* — `getSymbolSource`, by name or position: that one
  declaration, with its doc comment and attributes, instead of a whole file in context. A long one
  comes back cut at a whole line with the `offset` to read on from. Read the file itself when you need
  what is around the member, or when you are about to edit it — Claude Code's `Edit` wants a `Read` of
  the file first.
- *Then the built-in `LSP` tool, by position* — hover, go to definition, implementation,
  incoming and outgoing calls. It needs a file, a line and a character for every
  call. **`resolveSymbol` is where those come from.** Resolving the symbol first and passing the
  reported `path:line:col` straight into the `LSP` tool is the whole pairing: no grep, no guessed
  line number, no reading a file to count lines.

Text search is still the right tool for string literals, comments, `.csproj`, `.props`, `.json`,
`.md`, a name that may not be C# at all, and "does this word appear anywhere in the repository".

## Changing an interface or a virtual member

A signature that other types implement or override is one edit per implementation, and the compiler
finds them a project at a time. Go in this order:

1. `resolveSymbol` the member, to be sure which one the name means.
2. `findImplementations` on it: every member that implements or overrides it, across projects. An
   answer that is only the symbol's own declaration means nothing does.
3. Edit the declaration and each implementation it listed — or, for a rename, one `renameSymbol`,
   which reaches them all.
4. `getDiagnostics` with `scope: "solution"` and `minSeverity: "error"` for what the list cannot
   show: the callers. `getCallHierarchy` or `findReferences` finds those before the change, if you
   would rather know first.

## Renames and moves

`renameSymbol` is a solution-wide semantic rename: it crosses projects, follows overrides and
interface implementations, and touches nothing that merely shares the name. A search and replace
does the opposite of all three. It also reaches the C# in `.razor` and `.cshtml` files: a call in a
component's markup, or a component parameter used as an attribute (`<Hello Name="…">`).

- **Never rename a C# symbol with `sed`, `perl -pi`, or an `Edit` per file.** The declaration is the
  easy part; the call sites in another project, the override two types down and the interface member
  are what a text pass gets wrong, and it gets them wrong silently until the build.
- **Never rename by editing the declaration and letting the compiler find the rest.** That turns one
  operation into a compile-error hunt, and the errors only cover the projects that compile at all.
- A parameter or a local is renamed the same way, by the `path:line:col` of its declaration or of
  any use of it.
- `renameSymbol` renames the *symbol*, not the file. To move a type into a file of its own, call
  `getCodeActions` at the declaration and `applyCodeAction` on the "Move type to X.cs" entry — it
  creates the file, moves the declaration and keeps the usings.

## Refactoring through code actions

Roslyn's refactorings are code actions, and these apply with no dialog: extract a method or a local
function, introduce a constant or a local (for one occurrence or all of them), introduce a parameter
(updating the call sites, or as a new overload), extract an interface or a base class, make a member
static, turn a method into a property, use an expression body, move a type to its own file. Each is
two calls:

1. `getCodeActions` at the position — for an extraction, at the range: `line` and `col` to `endLine`
   and `endCol` around the statements or the expression.
2. `applyCodeAction` with the `id` the list reported; `preview: true` first when it crosses files.

Then tidy what Roslyn made up. An extraction names what it creates `NewMethod`, `V`, `ICalculator` or
`NewBaseType`: `renameSymbol` each one to what it is. Extracting an interface or a base class takes
every public member and leaves the new type in the same file; move it with "Move type to X.cs", and
check the files with `getDiagnostics` at `scope: "file"`, because one such run wrote a `using` twice.

## After every edit

Attached as an LSP server, the adapter pushes diagnostics for a file you just edited on its own —
you do not have to ask for the file you are working in. What is worth asking for is everything else:

1. `getDiagnostics` with `scope: "file"` immediately after an edit, whenever the edit was not
   trivial. About a second.
2. `getDiagnostics` with `scope: "solution"` and `minSeverity: "error"` **before claiming the work is
   done**. That is the difference between "my file compiles" and "the solution compiles". The first
   solution-wide pass of a session compiles every project. A call waits up to 40 s, then answers
   with what it has and how much of the solution that covers, while the pass goes on in the
   background, so call again for the rest. A partial answer says so, and `status: "loading"` means
   nothing has been looked at yet; neither is a clean result. `scope: "project"` answers as soon as
   that project is analysed. Repeat calls are quick once a pass has finished, and Razor components
   are checked with the rest.
3. `runTests` on the test method or class that covers the change — or `path` for a file of tests —
   when the question is whether it still *works*. It is a real build of that project and a real run,
   so it is the check the design-time pass is not; keep it targeted rather than the whole suite. A
   run not done in 40 s answers `running`: call again with the same arguments, which waits for that
   run instead of starting another. `noTests` with a note about VSTest means this Roslyn cannot run
   that project's tests; use `dotnet test` there.

`getDiagnostics` is a *design-time* pass — the same analysis an IDE underlines with — not a build. It
does not run source generators the way a build does, it has no MSBuild errors in it, and it runs no
tests. Run the real build when the question is any of those but the tests — a generator's output, a
packaging or target-framework problem, an MSBuild task — and the whole suite once, at the end,
instead of after every edit.

## Fixing warnings at scale

One diagnostic id repeated across forty files is one call, not forty edits.

- `fixDiagnostics` with the id and a scope — file, project or solution — applies Roslyn's own fix-all
  for it. `IDE0005` (unnecessary usings) and `CA1822` (member can be static) are the usual ones.
- `getDiagnostics` with `ids` lists where the rule occurs first, when you want to see that before the
  fix. It reports the rules you name at any severity; `includeAnalyzers` alone stays at warning, and
  most IDE and CA rules are below it.
- `getCodeActions` then `applyCodeAction` when the fix is one site, or when you want to see which
  fixes Roslyn actually offers before picking one. Entries that support a fix-all say so, and
  `applyCodeAction` takes the scope to apply it across.
- `formatCode` for whitespace, honouring the repository's own `.editorconfig`; set `organizeUsings`
  when using directives are the point. It never shells out to `dotnet format`, so it costs a second
  rather than a restore and a build, and it applies `end_of_line` and `insert_final_newline` the way
  `dotnet format` does.
- Fix by id, in one pass, rather than by hand per file: the hand pass is where the fortieth file
  quietly gets a different treatment from the first.

## Preview first when the blast radius is unknown

Every mutating tool takes `preview: true`, which writes nothing and returns the diff. Calling the
same tool again with `preview: false` applies exactly what was previewed, not a fresh computation of
it.

Preview when the scope is a project or the solution, when the symbol is a common word, or when you
are about to fix an id you have not seen the sites of. Skip it for a rename you have already
confirmed with `findReferences` — a preview that is always run is a step nobody reads.

## Solution loading and status

Roslyn loads the whole solution before it can answer anything semantically. That is a few seconds on
a small repository and up to two minutes on a large one. It happens once per session — and again
after a long quiet spell, because a server left idle with a lot of memory is stopped to give it back
and the next call reloads it.

- Tools answer `status: "loading"` rather than hanging. That is not a failure and not an empty
  result — do something else and come back. A `loading` after a pause, with a note saying the
  server was stopped while the session was idle, is the same thing: retry in a few seconds.
- `getWorkspaceStatus` says which solution is open, how many projects have loaded, and what failed
  to load. Call it when an answer looks wrong, when a symbol you can see in a file is not found, or
  when the first call reports `loading`.
- **A monorepo usually loads the wrong solution.** Discovery scores what it finds; it does not know
  which one you are working in. Fix it once, for everybody, with `.vscode/settings.json`'s
  `dotnet.defaultSolution`, or per client with the `CLAUDE_ROSLYN_LSP_SOLUTION` environment variable
  in the configuration that launches the server. Neither takes effect until the server restarts.
- **A symbol that is missing everywhere** usually means its project is not in the loaded solution, or
  did not restore. `getWorkspaceStatus` lists the projects; `claude-roslyn-lsp doctor` reports the
  .NET host, the Roslyn server it resolved, and which solution it would open, and exits non-zero if
  the server cannot start at all.

## When not to use it

- **Non-C# files.** XAML, JSON, YAML, MSBuild files and shell scripts are not in the semantic model.
  Read and edit them directly. Razor is half in: the C# inside `.razor` and `.cshtml` files is
  (references, renames, diagnostics), and the markup around it is not.
- **Generated code under `obj/`, `bin/` or a generator's output directory.** Diagnostics from there
  are filtered out on purpose, and editing it is editing something that is about to be overwritten.
- **A project that does not restore.** Nothing semantic works until it does; run the restore or the
  build first and read the error it gives you.
- **A question the checkout already answers.** Whether a file exists, what it contains, what the last
  commit changed — the file system and `git` are instant and free.

## After the tools changed files

Every applied edit says which files it wrote. **Re-read each of them before editing it yourself.**
Claude Code's `Edit` tool refuses a file that changed since it was last read, and its refusal does
not say that the change was yours from one tool ago. This is the single most common way a
refactoring turn stalls.
