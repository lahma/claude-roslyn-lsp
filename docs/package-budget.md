# Package budget: what changed, and why

One entry per change to the package set, newest last. Hard rule 3 in the root
[`AGENTS.md`](../AGENTS.md) asks for an entry before a new package is referenced: the date, the package,
and why nothing already present can do the job. What holds for every update is in
[`build/AGENTS.md`](../build/AGENTS.md#the-package-budget).

## 2026-09-10 — `NuGet.Frameworks` 7.9.0, `build/_build.csproj` only, inherited from the siblings

The .NET SDK binds `NuGet.Frameworks, Version=7.9.0.0` by strong name inside the build process
whenever Fallout's `ITest` evaluates a test project in-process — which it does only when
`GITHUB_ACTIONS` is set, so the failure is invisible locally and appears on the first CI run. Fallout
10.4.0 brings 6.14.3 transitively through `NuGet.Packaging`, and the app-local copy shadows the SDK's,
so every CI `Test` run throws `InvalidProjectFileException`. Pinning forward is safe in both
directions, because the runtime binds a higher assembly version than the one requested. Removed on
2026-11-19, once Fallout 10.5.0 brought 7.9.0 in on its own (below).

## 2026-11-19 — Fallout 10.4.0 to 10.5.0, and the `NuGet.Frameworks` pin removed

10.5.0 brings `NuGet.Frameworks` and `NuGet.Packaging` 7.9.0 itself (Fallout-build/Fallout#677, which
closed #638), the version .NET SDK 10.0.4xx binds, so the build project references the two Fallout
packages and nothing else. The CI path was reproduced locally before the pin went — `dotnet fallout
Test` with `GITHUB_ACTIONS=true` and the `GITHUB_*` variables set for that one process, still on
Fallout's `ITest` — and passed. The bump also clears NU1902/NU1903 on the build project's restore:
10.4.0 brought System.Security.Cryptography.Pkcs and System.Security.Cryptography.Xml 10.0.10, which
carry known advisories, and 10.5.0 brings 10.0.13. `build.ps1` takes 10.5.0's bootstrap change
(`DOTNET_INSTALL_SKIP_TAR=1`, Fallout-build/Fallout#730). When the pin has to come back is in
[`build/AGENTS.md`](../build/AGENTS.md#the-package-budget).

## 2026-11-19 — the tests move to NUnit 5 on Microsoft.Testing.Platform

`xunit.v3`, `xunit.runner.visualstudio` and `Microsoft.NET.Test.Sdk` out; `NUnit` 5.0.0 and
`NUnit3TestAdapter` 6.3.1 in, with the adapter's MTP runner enabled (D9). The restored test graph goes
from 40 packages to 30, and everything beyond the two references arrives through the adapter (the
platform, its VSTest bridge and its telemetry extension). The move kept every test: 845 run, 839 passed
and 6 skipped before and after, the same 549 method names with the same count each, and a deliberately
broken assertion failed the run with exit code 2; the six live tests passed under NUnit against the
real server. Nothing else was added: no TRX or GitHub reporter, so CI reports the runner's own console
output and exit code. bitbucket-mcp, on the same stack, added `GitHubActionsTestLogger` for
annotations and a job summary; declined here, as in sonarqube-mcp, because the console output already
names a failing test with its assertion, and a CI nicety is not worth a package and its graph in a
project whose dependency tree one person audits. The telemetry extension is switched off by the
`Test` target (`TESTINGPLATFORM_TELEMETRY_OPTOUT=1`).

## 2026-11-19 — app version refresh, no ids added or removed

`ModelContextProtocol` `[2.2.0]` to `[2.4.0]`, still an exact pin; for net10.0 it adds no package id,
only newer `Microsoft.Extensions.*.Abstractions` versions. Two of its changes touch this server: since
2.3.0 `tools/list` keeps registration order (nothing here depends on the order — `SmokeTest` and
`ToolInventoryTests` sort both sides), and since 2.4.0 protocol property names match case-sensitively
(modelcontextprotocol/csharp-sdk#1934). `Microsoft.Extensions.DependencyInjection` and
`Microsoft.Extensions.Logging.Console` 10.0.12 to **10.0.15**, deliberately not 11.0.0 (D108).

## 2026-11-28 — `ModelContextProtocol.Extensions.Skills` `[2.4.0]`, `tests/` only (D117)

The SDK's client for the MCP Skills extension (`io.modelcontextprotocol/skills`, SEP-2640) and its
`SkillVerifier`: `ServedSkillTests` reads the served skill through them exactly as a host does, and
holds the server's frontmatter reader to the package's own. Test-only by measurement. Serving through
the package grew the win-x64 AOT binary from 19,718,144 bytes to 21,945,344 (+11.3%), because it
registers its files through the SDK's function-based resource path (`AIFunctionMcpServerResource`:
Regex for URI templates, `TypeConverter` binding, their generics and metadata) — sonarqube-mcp put
84% of the same growth on that path alone. `Mcp/ServedSkill` instead answers `skills/list`,
`skills/get` and the resource through the core SDK's raw handlers, for +34,816 bytes (+0.18%) on the
same command. Its one dependency is `ModelContextProtocol` `[2.4.0]`, so it is pinned exactly with it and
adds one package id to the test graph and none to the product's. Its client APIs carry
`[Experimental("MCPEXP005")]` and the product's raw `skills/*` handlers `MCPEXP002`, each opted into at
its one site: the test client and `ServedSkill.cs`.
