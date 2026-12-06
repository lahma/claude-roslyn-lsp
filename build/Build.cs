using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;

using Fallout.Common;
using Fallout.Common.CI;
using Fallout.Common.CI.GitHubActions;
using Fallout.Common.IO;
using Fallout.Common.Tooling;
using Fallout.Common.Tools.DotNet;
using Fallout.Common.Utilities.Collections;
using Fallout.Components;
using Fallout.Solutions;

using Serilog;

using static Fallout.Common.Tools.DotNet.DotNetTasks;

/// <summary>
/// The Fallout orchestrator for claude-roslyn-lsp.
/// </summary>
/// <remarks>
/// Restore and Compile come from the Fallout.Components interfaces. Hand-written are <c>Test</c>
/// (NUnit on Microsoft.Testing.Platform, which Fallout's VSTest-only <c>ITest</c> cannot drive, D9)
/// and the things specific to shipping a Native AOT binary that speaks two protocols:
/// <c>PublishAot</c> (publish + archive per RID, held to the glibc floor on Linux) and
/// <c>SmokeTest</c>, which drives real <c>Content-Length</c>-framed LSP sessions <em>and</em> real MCP
/// exchanges, on both protocol revisions (D118), against the published binary.
/// </remarks>
[ShutdownDotNetAfterServerBuild]
partial class Build : FalloutBuild,
    IHasSolution,
    IHasConfiguration,
    IHasArtifacts,
    IHasChangelog,
    IHasGitRepository,
    IRestore,
    ICompile,
    ICreateGitHubRelease
{
    public static int Main() => Execute<Build>(x => x.Test);

    /// <summary>
    /// The binary's product name. It is also the MCP <c>serverInfo.name</c> and the LSP
    /// <c>serverInfo.name</c>, both asserted by SmokeTest - one constant, checked over two protocols.
    /// </summary>
    const string ProductName = "claude-roslyn-lsp";

    /// <summary>
    /// The tool names <c>tools/list</c> must return, verbatim and complete.
    /// </summary>
    /// <remarks>
    /// The complete set, compared verbatim on a published Native AOT binary. This is the one place
    /// the inventory is asserted outside the test assembly, which is what makes it a check on the
    /// *shipped* server rather than on a reflected type list: an AOT publish that dropped a tool
    /// class, or a serializer context that could not describe a result type, fails here and nowhere
    /// else. Adding a tool means editing this array, the tool table in
    /// src/ClaudeRoslynLsp/Mcp/AGENTS.md, the README table, ToolInventoryTests, ToolSchemaTests and
    /// SKILL.md.
    /// </remarks>
    static readonly string[] ExpectedToolNames =
    [
        "applyCodeAction",
        "findImplementations",
        "findReferences",
        "fixDiagnostics",
        "formatCode",
        "getCallHierarchy",
        "getCodeActions",
        "getDiagnostics",
        "getSymbolSource",
        "getTypeMembers",
        "getWorkspaceStatus",
        "renameSymbol",
        "resolveSymbol",
        "runTests",
    ];

    /// <summary>
    /// The newest glibc a Linux binary may need, which makes it the oldest Linux it starts on (R3).
    /// </summary>
    /// <remarks>
    /// A Native AOT binary is linked against the glibc of the image that builds it, so this floor moves
    /// whenever the runner image does - <c>ubuntu-latest</c> becoming Ubuntu 26.04 would raise it with no
    /// change here. <see cref="AssertGlibcFloor"/> fails a publish that needs more. Raise it only on
    /// purpose, together with README.md's requirement.
    /// </remarks>
    static readonly Version MaxGlibc = new(2, 34);

    /// <summary>How long SmokeTest waits for one MCP exchange's responses before giving up.</summary>
    static readonly TimeSpan SmokeTestTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How long the LSP leg waits for the server to exit after <c>exit</c>.
    /// </summary>
    /// <remarks>
    /// Deliberately short. The whole exchange is four small frames against a server with no backend,
    /// so anything slower than this is a server that did not understand <c>exit</c> - which is a bug
    /// a user experiences as an editor that hangs on shutdown, and is worth failing fast on.
    /// </remarks>
    static readonly TimeSpan LspExitTimeout = TimeSpan.FromSeconds(5);

    [Parameter("Runtime identifier to publish for - defaults to the host RID")]
    readonly string Runtime = RuntimeInformation.RuntimeIdentifier;

    [Solution] readonly Solution Solution;
    Solution IHasSolution.Solution => Solution;

    public AbsolutePath ArtifactsDirectory => RootDirectory / "artifacts";

    AbsolutePath SourceDirectory => RootDirectory / "src";
    AbsolutePath TestsDirectory => RootDirectory / "tests";
    // Spelled out rather than derived from ProductName: on Linux the path is case-sensitive, and the
    // project directory is PascalCase where the product is kebab-case.
    AbsolutePath ServerProject => SourceDirectory / "ClaudeRoslynLsp" / "ClaudeRoslynLsp.csproj";
    AbsolutePath TestProject => TestsDirectory / "ClaudeRoslynLsp.Tests" / "ClaudeRoslynLsp.Tests.csproj";
    AbsolutePath ChangelogPath => RootDirectory / "CHANGELOG.md";
    AbsolutePath PublishDirectory => ArtifactsDirectory / "publish" / Runtime;
    AbsolutePath StagingDirectory => ArtifactsDirectory / "staging" / Runtime;
    AbsolutePath ArchivesDirectory => ArtifactsDirectory / "archives";
    AbsolutePath ReleaseNotesFile => ArtifactsDirectory / "release-notes.md";

    bool IsWindowsRuntime => Runtime.StartsWith("win", StringComparison.OrdinalIgnoreCase);
    bool IsLinuxRuntime => Runtime.StartsWith("linux", StringComparison.OrdinalIgnoreCase);
    string ExecutableName => IsWindowsRuntime ? ProductName + ".exe" : ProductName;
    string ArchiveExtension => IsWindowsRuntime ? ".zip" : ".tar.gz";
    AbsolutePath PublishedExecutable => PublishDirectory / ExecutableName;
    AbsolutePath ArchiveFile => ArchivesDirectory / $"{ProductName}-{Version}-{Runtime}{ArchiveExtension}";

    /// <summary>The version parsed out of CHANGELOG.md - the single version authority.</summary>
    string Version { get; set; }

    ReleaseNotes LatestReleaseNotes { get; set; }

    /// <summary>True when this build is running for a <c>v*</c> tag - i.e. it is a release build.</summary>
    /// <remarks>
    /// Fallout's own repositories derive this from <c>GitRepository.Tags</c> because there the tag
    /// <em>is</em> the version. Here CHANGELOG.md is the version authority and the tag only has to
    /// agree with it, so on GitHub Actions the ref the run was triggered for is the authoritative
    /// answer: <c>GITHUB_REF_NAME</c> is the tag name on a tag push, and it is what
    /// <see cref="AssertReleaseTagMatchesChangelogVersion"/> compares against anyway. Off CI it falls
    /// back to a v* tag pointing at HEAD, so the gate can be exercised locally.
    /// </remarks>
    bool IsTaggedBuild => VersionTag != null;

    /// <summary>The <c>v*</c> tag this build is running for, or <c>null</c> if it is not a tag build.</summary>
    string VersionTag
    {
        get
        {
            if (GitHubActions.Instance == null)
            {
                return ((IHasGitRepository)this).GitRepository?.Tags.FirstOrDefault(IsVersionTag);
            }

            // GITHUB_REF_TYPE distinguishes a tag push from a branch push, but it is only consulted
            // when it is actually set, so the gate stays exercisable with GITHUB_REF_NAME alone.
            var refType = Environment.GetEnvironmentVariable("GITHUB_REF_TYPE");
            var refName = Environment.GetEnvironmentVariable("GITHUB_REF_NAME");

            return refType is null or "tag" && IsVersionTag(refName) ? refName : null;
        }
    }

    /// <summary>A version tag is <c>v</c> followed by a digit - so a <c>vnext</c> branch is not one.</summary>
    static bool IsVersionTag(string value) =>
        value?.StartsWith('v') == true && value.Length > 1 && char.IsAsciiDigit(value[1]);

    protected override void OnBuildInitialized()
    {
        base.OnBuildInitialized();

        // CHANGELOG.md is the version authority (never mutated by the build). Its first line must
        // parse as a version header - a "# Changelog" title would abort here.
        var changelog = new ReleaseNotesParser().Parse(File.ReadAllText(ChangelogPath));
        LatestReleaseNotes = changelog.FirstOrDefault()
            .NotNull($"{ChangelogPath} contains no parsable release section");

        Version = LatestReleaseNotes.SemVersion.ToString();
        Log.Information("Version from {Changelog}: {Version}", ChangelogPath, Version);
    }

    Target Clean => _ => _
        .Description("Deletes all build output and the artifacts directory")
        .Before<IRestore>()
        .Executes(() =>
        {
            SourceDirectory.GlobDirectories("**/bin", "**/obj").DeleteDirectories();
            TestsDirectory.GlobDirectories("**/bin", "**/obj").DeleteDirectories();
            ArtifactsDirectory.CreateOrCleanDirectory();
        });

    Configure<DotNetBuildSettings> ICompile.CompileSettings => _ => _
        .SetProperty("Version", Version);

    /// <summary>
    /// The NUnit suite on Microsoft.Testing.Platform (D9), against what <c>Compile</c> built.
    /// </summary>
    /// <remarks>
    /// Hand-written because Fallout's <c>ITest</c> drives VSTest only (Fallout-build/Fallout#674): MTP
    /// mode rejects both its positional project argument and its <c>--logger trx</c>. A failing test
    /// exits 2 and a run that finds no test exits 8, and either fails the target. With
    /// <c>CLAUDE_ROSLYN_LSP_LIVE_TESTS=1</c> the live tests run too, as they do in CI.
    /// </remarks>
    Target Test => _ => _
        .Description("Runs the NUnit suite on Microsoft.Testing.Platform")
        .DependsOn<ICompile>(x => x.Compile)
        .Executes(() =>
        {
            var configuration = ((IHasConfiguration)this).Configuration;
            Environment.SetEnvironmentVariable("TESTINGPLATFORM_TELEMETRY_OPTOUT", "1");
            DotNet($"test --project {TestProject} --configuration {configuration} --no-build --no-progress");
        });

    Target PublishAot => _ => _
        .Description("Publishes a Native AOT binary for --runtime and archives it into artifacts/archives")
        .Produces(ArchivesDirectory / "*.zip")
        .Produces(ArchivesDirectory / "*.tar.gz")
        .Executes(() =>
        {
            // Deliberately independent of Compile: the AOT publish is a self-contained, per-RID
            // Release publish (D8 - the RID only ever reaches the SDK through -r).
            PublishDirectory.CreateOrCleanDirectory();

            DotNetPublish(_ => _
                .SetProject(ServerProject)
                .SetConfiguration(Configuration.Release)
                .SetRuntime(Runtime)
                .SetSelfContained(true)
                .SetOutput(PublishDirectory)
                .SetProperty("Version", Version));

            Assert.True(PublishedExecutable.FileExists(),
                $"Native AOT publish did not produce '{PublishedExecutable}'");

            var glibc = IsLinuxRuntime ? AssertGlibcFloor(PublishedExecutable) : null;

            // Archive exactly the three files a user needs, not the whole publish directory.
            StagingDirectory.CreateOrCleanDirectory();
            PublishedExecutable.CopyToDirectory(StagingDirectory, ExistsPolicy.FileOverwrite);
            (RootDirectory / "LICENSE").CopyToDirectory(StagingDirectory, ExistsPolicy.FileOverwrite);
            (RootDirectory / "README.md").CopyToDirectory(StagingDirectory, ExistsPolicy.FileOverwrite);

            ArchivesDirectory.CreateDirectory();
            ArchiveFile.DeleteFile();

            if (IsWindowsRuntime)
            {
                StagingDirectory.ZipTo(ArchiveFile, fileMode: FileMode.Create);
            }
            else
            {
                // R2: NOT CompressionExtensions.TarGZipTo. It goes through SharpZipLib's
                // TarEntry.CreateEntryFromFile, which hard-codes every entry's mode to 0700 instead of
                // reading it off disk - the binary would come out of the archive unreadable by anyone
                // but the extracting user, and LICENSE/README.md would come out executable. The tar CLI
                // copies the real mode (0755 for a published AOT binary), and both the GitHub runners
                // and Git Bash on Windows ship it. Files are named explicitly so the archive is flat.
                ProcessTasks
                    .StartProcess("tar",
                        $"-czf {ArchiveFile} -C {StagingDirectory} {ExecutableName} LICENSE README.md")
                    .AssertWaitForExit()
                    .AssertZeroExitCode();
            }

            Log.Information("Created {Archive}", ArchiveFile);
            ReportSummary(_ => _
                .AddPair("Runtime", Runtime)
                .AddPair("Archive", ArchiveFile.Name)
                .AddPairWhenValueNotNull("Needs glibc", glibc));
        });

    /// <summary>
    /// R3: fails when a Linux binary needs a newer glibc than <see cref="MaxGlibc"/>, and returns the
    /// version it does need.
    /// </summary>
    string AssertGlibcFloor(AbsolutePath executable)
    {
        var needed = GlibcRequirements.Read(executable);

        if (needed.Count == 0)
        {
            Log.Information("{Executable} names no glibc version", executable);
            return null;
        }

        var highest = needed[^1];

        Assert.True(highest <= MaxGlibc,
            $"'{executable}' needs GLIBC_{highest}, newer than the recorded floor GLIBC_{MaxGlibc}, so it " +
            "would no longer start on every Linux README.md promises. The build image has most likely moved: build " +
            "on the older one, or raise MaxGlibc in build/Build.cs and the README's requirement on purpose.");

        Log.Information("{Executable} needs glibc {Highest} or newer (floor {Floor})", executable, highest, MaxGlibc);
        return highest.ToString();
    }

    Target SmokeTest => _ => _
        .Description("Drives real LSP sessions, and MCP exchanges on both protocol revisions, against the published AOT binary")
        .DependsOn(PublishAot)
        .Executes(() =>
        {
            var tools = AssertServerAnswers(PublishedServer);

            ReportSummary(_ => _
                .AddPair("Runtime", Runtime)
                .AddPair("LSP legs", "2")
                .AddPair("MCP legs", $"2, each on {HandshakeRevision} and {PerRequestRevision}")
                .AddPair("Tools", tools.ToString()));
        });

    /// <summary>
    /// How to start one server under test: a native binary, or <c>dotnet</c> with the framework-dependent
    /// dll - the archive's binary, a tool package's, or the <c>any</c> fallback's.
    /// </summary>
    /// <param name="FileName">The program to start.</param>
    /// <param name="Arguments">What goes before the verb: empty for a binary, the quoted dll for <c>dotnet</c>.</param>
    /// <param name="WorkingDirectory">Where it runs, and where the smoke solution is written.</param>
    sealed record ServerUnderTest(string FileName, string Arguments, AbsolutePath WorkingDirectory);

    ServerUnderTest PublishedServer => new(PublishedExecutable, string.Empty, PublishDirectory);

    /// <summary>
    /// The legs every shipped binary must pass - the archive's, each RID tool package's and the
    /// <c>any</c> fallback's - returning how many tools <c>tools/list</c> answered with.
    /// </summary>
    int AssertServerAnswers(ServerUnderTest server)
    {
        // Written so it resolves. Solution discovery treats an explicit setting that names
        // nothing as a hard failure rather than a fall-through (D39), and a failed selection
        // opens the readiness gate at once - which would let the definition request through
        // before the backend reported the workspace loaded and quietly turn the gate assertion
        // below into a test of nothing.
        var smokeSolution = server.WorkingDirectory / "SmokeTest.slnx";
        File.WriteAllText(smokeSolution, "<Solution />");

        // The file the mcp --smoke leg runs the tests of (D132). The scripted backend answers any range
        // with one passing test; the file only has to be there, inside the workspace, for the tool to ask.
        File.WriteAllText(server.WorkingDirectory / SmokeTestFile, "public class SmokeTests { }\n");

        // Leg 1: the LSP verb against the scripted backend running INSIDE the server process.
        // This is the leg that proves the mediation itself survived Native AOT compilation on
        // this architecture - framing, the readiness gate, the id map, shutdown ordering.
        RunLspHandshake(server, "in-process fake backend", new Dictionary<string, string>
        {
            ["CLAUDE_ROSLYN_LSP_SOLUTION"] = smokeSolution,
        }, arguments: "lsp --smoke");

        // Leg 2: the same exchange with the scripted backend in a CHILD PROCESS, which is the
        // only leg that proves the plumbing: that this RID can spawn a child at all, that its
        // three redirected handles are wired the right way round, and that nothing the child
        // writes at startup lands on what is now a protocol channel. The real server does
        // exactly that in one of its transports (C7), so it is not a hypothetical.
        RunLspHandshake(server, "child-process fake backend", new Dictionary<string, string>
        {
            ["CLAUDE_ROSLYN_LSP_SOLUTION"] = smokeSolution,
            ["CLAUDE_ROSLYN_LSP_FAKE_BACKEND"] = "child",
        }, arguments: "lsp");

        // Leg 3: the MCP verb with NO backend wired in at all (D69). The handshake and
        // tools/list must not depend on one - that is what lets a client render the tool surface
        // in the seconds before anything has been launched, and what keeps this leg free of a
        // 70 MB download on five release runners. Then the same server on 2026-07-28 (D118), with
        // the skill served, which is what a user who sets nothing gets (D117).
        var noBackend = new Dictionary<string, string> { ["CLAUDE_ROSLYN_LSP_FAKE_BACKEND"] = "none" };
        var toolNames = Handshake(server, noBackend, ExpectedToolNames, arguments: "mcp", backendStarts: false);
        Discover(server, noBackend, ExpectedToolNames, arguments: "mcp", skillServed: true, backendStarts: false);

        // Leg 4: the MCP verb with the scripted backend and the eager start (D76) actually
        // running, on both revisions: it has to start when the client arrives - at initialized on
        // 2025-06-18, at the first request on 2026-07-28 - and put no byte on stdout, which is the
        // protocol channel. Its 2026-07-28 exchange also carries the skill switch exactly as the
        // Claude Code plugin writes it, where proving the switch costs no process of its own (D117).
        Handshake(server, BackendStartLogged, ExpectedToolNames, arguments: "mcp --smoke", backendStarts: true);
        Discover(
            server,
            new Dictionary<string, string>(BackendStartLogged) { [PluginSkillSwitch] = "off" },
            ExpectedToolNames,
            arguments: "mcp --smoke",
            skillServed: false,
            backendStarts: true);

        return toolNames.Length;
    }

    /// <summary>
    /// Drives the published binary against the fixture solution and a <b>real</b> Roslyn.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The gap SmokeTest cannot close. Every smoke leg speaks to a scripted backend, which proves
    /// the mediation and proves nothing at all about whether Microsoft's server still answers what
    /// this adapter believes it answers. This target acquires the pinned server for real, opens a
    /// three-project solution that has never been restored, and asserts on the one thing the product
    /// exists for: a compile error arriving as a <c>publishDiagnostics</c> at a client that never
    /// asked for one.
    /// </para>
    /// <para>
    /// Opt-in through <c>CLAUDE_ROSLYN_LSP_LIVE_TESTS=1</c>, and <c>OnlyWhenStatic</c> rather than a
    /// runtime check so that a run without it says "skipped" instead of quietly passing. The
    /// download lands in <c>artifacts/roslyn-home</c>, which is inside the directory CI already
    /// caches and <c>Clean</c> already empties.
    /// </para>
    /// </remarks>
    Target LiveTest => _ => _
        .Description("Drives the published binary against the fixture solution and a real Roslyn")
        .DependsOn(PublishAot)
        .OnlyWhenStatic(() => Environment.GetEnvironmentVariable("CLAUDE_ROSLYN_LSP_LIVE_TESTS") == "1")
        .Executes(() =>
        {
            var fixture = RootDirectory / "tests" / "fixtures" / "HelloSolution";
            var solution = fixture / "HelloSolution.slnx";
            var program = fixture / "Hello.App" / "Program.cs";

            Assert.True(solution.FileExists(), $"The fixture solution is missing: {solution}");
            Assert.True(program.FileExists(), $"The fixture's Program.cs is missing: {program}");

            RunLspHandshake(
                PublishedServer,
                "real Roslyn against the fixture solution",
                new Dictionary<string, string>
                {
                    ["CLAUDE_ROSLYN_LSP_SOLUTION"] = solution.ToString(),
                    ["CLAUDE_ROSLYN_LSP_HOME"] = (ArtifactsDirectory / "roslyn-home").ToString(),

                    // Not inherited: the smoke legs set it, and a leftover value would put the
                    // scripted backend in front of the test that exists to avoid one.
                    ["CLAUDE_ROSLYN_LSP_FAKE_BACKEND"] = string.Empty,
                },
                arguments: "lsp",
                rootUri: UriOf(fixture),
                document: program,
                expectedDiagnosticCode: "CS0029",
                answerTimeout: LiveAnswerTimeout);

            ReportSummary(_ => _
                .AddPair("Runtime", Runtime)
                .AddPair("Solution", solution.Name));
        });

    // ---------------------------------------------------------------------------------------
    // The LSP leg
    // ---------------------------------------------------------------------------------------

    const int LspInitializeId = 1;
    const int LspDefinitionId = 2;
    const int LspShutdownId = 3;

    /// <summary>
    /// How long the live leg allows for the whole exchange.
    /// </summary>
    /// <remarks>
    /// Four minutes, and almost all of it is budget for the first run on a cold machine: about
    /// 70 MB of Roslyn to download, 140 MB to extract, a solution to restore server-side and three
    /// projects to load. A warm run finishes in seconds - the local measurement is 24 s including
    /// a kill and a relaunch - so this is a deadlock detector, not a target.
    /// </remarks>
    static readonly TimeSpan LiveAnswerTimeout = TimeSpan.FromMinutes(4);

    /// <summary>How long the LSP leg waits for a request that the readiness gate is holding.</summary>
    /// <remarks>
    /// The scripted backend reports the workspace loaded a fraction of a second after
    /// <c>solution/open</c>, so this is generous by two orders of magnitude. It is a deadlock
    /// detector, not a budget.
    /// </remarks>
    static readonly TimeSpan LspAnswerTimeout = TimeSpan.FromSeconds(20);

    /// <summary>
    /// Spawns the published binary as an LSP server and drives a whole session over stdio:
    /// <c>initialize</c>, <c>initialized</c>, a <c>didOpen</c> and a <c>textDocument/definition</c>;
    /// then, once the definition has been answered, <c>shutdown</c> and <c>exit</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// stdout is read as <b>frames</b>, and the whole stream has to parse as a sequence of them with
    /// no bytes left over. That is the point of this leg: it is the only check that nothing in the
    /// process - a logger, a startup banner, a stray Console.WriteLine somebody added in
    /// <c>Cli/</c> where the source scan permits it - writes anything to stdout that is not a
    /// message. A source scan cannot prove that; a running binary can.
    /// </para>
    /// <para>
    /// The definition request is what proves the <em>mediation</em> rather than the transport. It is
    /// sent immediately after <c>initialized</c>, while the scripted backend is still loading, and
    /// that backend answers navigation with an empty successful result until it reports the workspace
    /// loaded - exactly as the real server does (C27). So a non-empty answer here can only mean the
    /// readiness gate held the request and released it afterwards; a gate that had been "simplified"
    /// away would produce a well-formed, successful, empty answer and fail this assertion.
    /// </para>
    /// <para>
    /// <c>shutdown</c> is deliberately <b>not</b> sent until that answer has arrived. Writing the
    /// whole exchange up front would let a correct server shut down with the request still held, and
    /// the leg would then be asserting nothing about the gate at all.
    /// </para>
    /// <para>
    /// stderr is captured and folded into every failure message, because a server that dies during
    /// startup says why there and nowhere else.
    /// </para>
    /// </remarks>
    /// <param name="server">The binary under test.</param>
    /// <param name="legName">What this leg is called in the log and in failure messages.</param>
    /// <param name="environment">Extra environment variables that select the backend.</param>
    /// <param name="arguments">The verb and its flags.</param>
    /// <param name="rootUri">The workspace root the client declares; the fake legs use a made-up one.</param>
    /// <param name="document">
    /// A real file to open and ask about, for the live leg. Null uses the one-line document the fake
    /// legs need, which exists only to give the definition request something to name.
    /// </param>
    /// <param name="expectedDiagnosticCode">
    /// A diagnostic the leg waits for on <c>publishDiagnostics</c> before shutting down. Only the
    /// live leg sets it: the scripted backend has no semantic model and publishes nothing.
    /// </param>
    /// <param name="answerTimeout">How long a held request may take. Null uses the smoke budget.</param>
    void RunLspHandshake(
        ServerUnderTest server,
        string legName,
        IReadOnlyDictionary<string, string> environment,
        string arguments,
        string rootUri = "file:///smoke",
        AbsolutePath document = null,
        string expectedDiagnosticCode = null,
        TimeSpan? answerTimeout = null)
    {
        var budget = answerTimeout ?? LspAnswerTimeout;
        var documentUri = document == null ? "file:///smoke/Program.cs" : UriOf(document);
        var documentText = document == null ? "class Program { }" : File.ReadAllText(document);

        // The fake legs ask about the only identifier in their one-line document; the live leg asks
        // about a real call site, found by text so that editing the fixture's comments cannot
        // silently move it.
        var position = document == null
            ? (Line: 0, Character: 6)
            : FindPosition(documentText, "calculator.Compute()", "Compute");

        // Written out whole rather than assembled, so each one reads exactly as it goes on the wire.
        // The ids must stay in step with the Lsp*Id constants.
        //
        // The $$$ and the spaces before the trailing braces are not style: in a raw interpolated
        // string a run of N braces is the interpolation delimiter, and JSON ends in runs of them.
        // Three dollars moves the delimiter to {{{ }}}, and one space between the last closing
        // braces keeps any literal run below it. JSON does not care about the space.
        var session = new[]
        {
            $$$"""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"processId":null,"rootUri":"{{{rootUri}}}","capabilities":{} } }""",
            """{"jsonrpc":"2.0","method":"initialized","params":{}}""",
            $$$"""{"jsonrpc":"2.0","method":"textDocument/didOpen","params":{"textDocument":{"uri":"{{{documentUri}}}","languageId":"csharp","version":1,"text":{{{JsonEncode(documentText)}}} } } }""",
            $$$"""{"jsonrpc":"2.0","id":2,"method":"textDocument/definition","params":{"textDocument":{"uri":"{{{documentUri}}}"},"position":{"line":{{{position.Line}}},"character":{{{position.Character}}} } } }""",
        };

        var goodbye = new[]
        {
            """{"jsonrpc":"2.0","id":3,"method":"shutdown"}""",
            """{"jsonrpc":"2.0","method":"exit"}""",
        };

        var diagnostics = new List<string>();

        using var process = new Process { StartInfo = StartInfoFor(server, arguments, environment) };
        process.ErrorDataReceived += (_, e) => Collect(diagnostics, e.Data);

        Log.Information("Starting {Executable} {Arguments} ({Leg})", server.FileName, arguments, legName);
        process.Start();
        process.BeginErrorReadLine();

        // Drained on its own thread so a server that answers before we finish writing cannot fill the
        // pipe buffer and deadlock us both. It keeps every byte for the byte-exact frame check at the
        // end and, as it goes, records which ids have been answered so the exchange can wait for one.
        var collector = new LspFrameCollector(process.StandardOutput.BaseStream);

        foreach (var request in session)
        {
            WriteLspFrame(process.StandardInput.BaseStream, request);
        }

        var answered = collector.WaitForId(LspDefinitionId, budget);

        if (!answered)
        {
            process.Kill(entireProcessTree: true);
            collector.Join();

            Assert.Fail(
                $"[{legName}] textDocument/definition (id {LspDefinitionId}) was never answered within " +
                $"{budget.TotalSeconds:0} s. A request the readiness gate holds must still be " +
                $"answered once the workspace loads.{FormatDiagnostics(diagnostics)}");
        }

        if (expectedDiagnosticCode != null)
        {
            // The whole point of the live leg. Roslyn reports diagnostics by pull and Claude Code
            // consumes only push, so a published set arriving here - unasked for, at a client that
            // declared nothing - is the one thing no scripted backend can prove.
            var published = collector.WaitForDiagnostic(documentUri, expectedDiagnosticCode, budget);

            if (!published)
            {
                process.Kill(entireProcessTree: true);
                collector.Join();

                Assert.Fail(
                    $"[{legName}] no publishDiagnostics carrying {expectedDiagnosticCode} arrived for " +
                    $"{documentUri} within {budget.TotalSeconds:0} s. The diagnostics bridge is what turns " +
                    $"Roslyn's pull into the push this client only understands.{FormatDiagnostics(diagnostics)}");
            }

            Log.Information("[{Leg}] {Code} was published for {Document}", legName, expectedDiagnosticCode, documentUri);
        }

        foreach (var request in goodbye)
        {
            WriteLspFrame(process.StandardInput.BaseStream, request);
        }

        var exited = process.WaitForExit((int) LspExitTimeout.TotalMilliseconds);

        if (!exited)
        {
            process.Kill(entireProcessTree: true);
            collector.Join();

            Assert.Fail(
                $"[{legName}] The LSP server did not exit within {LspExitTimeout.TotalSeconds:0} s of " +
                $"being sent shutdown and exit.{FormatDiagnostics(diagnostics)}");
        }

        collector.Join();

        Assert.True(collector.Failure == null,
            $"[{legName}] Reading the LSP server's stdout failed: {collector.Failure?.Message}" +
            FormatDiagnostics(diagnostics));

        // The specification's rule, and the reason the exchange sends shutdown before exit: exit
        // after shutdown is 0, exit without one is 1.
        Assert.True(process.ExitCode == 0,
            $"[{legName}] The LSP server exited with code {process.ExitCode} after a shutdown/exit " +
            $"sequence, expected 0.{FormatDiagnostics(diagnostics)}");

        var responses = ParseLspFrames(collector.Bytes, diagnostics);

        Assert.True(responses.ContainsKey(LspInitializeId),
            $"[{legName}] The LSP server never answered initialize (id {LspInitializeId})." +
            FormatDiagnostics(diagnostics));
        Assert.True(responses.ContainsKey(LspShutdownId),
            $"[{legName}] The LSP server never answered shutdown (id {LspShutdownId})." +
            FormatDiagnostics(diagnostics));

        var result = responses[LspInitializeId].GetProperty("result");
        var serverName = result.GetProperty("serverInfo").GetProperty("name").GetString();

        Assert.True(serverName == ProductName,
            $"[{legName}] initialize returned serverInfo.name '{serverName}', expected '{ProductName}'.");

        // C26: the capability document is this repository's own, not the backend's. The scripted
        // backend answers with Roslyn's real one, which advertises all three of these.
        var capabilities = result.GetProperty("capabilities");

        foreach (var provider in new[] { "semanticTokensProvider", "codeLensProvider", "inlayHintProvider" })
        {
            Assert.True(!capabilities.TryGetProperty(provider, out _),
                $"[{legName}] The adapter advertised '{provider}', which it bridges nothing for.");
        }

        Assert.True(capabilities.TryGetProperty("definitionProvider", out _),
            $"[{legName}] The adapter did not advertise definitionProvider.");

        AssertDefinitionWasHeldUntilReady(legName, responses, diagnostics);

        var shutdown = responses[LspShutdownId];

        Assert.True(shutdown.TryGetProperty("result", out var shutdownResult)
                    && shutdownResult.ValueKind == JsonValueKind.Null,
            $"[{legName}] shutdown must answer with a result member that is present and null; JSON-RPC " +
            "identifies a response by the presence of result or error.");

        Log.Information("LSP handshake OK ({Leg}): {Server} answered {Count} request(s) and exited 0",
            legName, serverName, responses.Count);
    }

    /// <summary>
    /// Asserts that the definition answer is the one the backend only gives once the workspace is
    /// loaded - which is the whole of the readiness gate, proved on a real binary.
    /// </summary>
    /// <param name="legName">Which leg is being checked.</param>
    /// <param name="responses">Everything the server wrote, keyed by id.</param>
    /// <param name="diagnostics">The server's stderr, folded into any failure.</param>
    static void AssertDefinitionWasHeldUntilReady(
        string legName,
        IReadOnlyDictionary<int, JsonElement> responses,
        List<string> diagnostics)
    {
        var definition = responses[LspDefinitionId];

        Assert.True(!definition.TryGetProperty("error", out var error),
            $"[{legName}] textDocument/definition failed: {error}.{FormatDiagnostics(diagnostics)}");

        var locations = definition.GetProperty("result");

        Assert.True(locations.ValueKind == JsonValueKind.Array,
            $"[{legName}] textDocument/definition returned a '{locations.ValueKind}', expected an array.");

        Assert.True(locations.GetArrayLength() > 0,
            $"[{legName}] textDocument/definition returned an EMPTY array. The scripted backend answers " +
            "navigation empty until it reports the workspace loaded (C27), so an empty answer here means " +
            "the request was forwarded before the readiness gate should have released it." +
            FormatDiagnostics(diagnostics));
    }

    /// <summary>
    /// Reads a server's stdout on its own thread, keeping every byte and noting which JSON-RPC ids
    /// have been answered so far.
    /// </summary>
    /// <remarks>
    /// Two jobs in one class because they have to share the read: the byte-exact frame check at the
    /// end needs the whole stream, and the exchange needs to know when a particular answer has
    /// arrived so it can send the next message. A second reader on the same pipe would race the first.
    /// </remarks>
    sealed class LspFrameCollector
    {
        readonly MemoryStream _buffer = new();
        readonly HashSet<int> _answered = [];
        readonly List<string> _notifications = [];
        readonly Thread _thread;
        readonly object _gate = new();

        internal LspFrameCollector(Stream stdout)
        {
            _thread = new Thread(() => Read(stdout)) { IsBackground = true };
            _thread.Start();
        }

        /// <summary>What went wrong while reading, if anything.</summary>
        internal Exception Failure { get; private set; }

        /// <summary>Every byte the server wrote.</summary>
        internal byte[] Bytes
        {
            get
            {
                lock (_gate)
                {
                    return _buffer.ToArray();
                }
            }
        }

        /// <summary>Blocks until a response with <paramref name="id"/> has been seen, or gives up.</summary>
        /// <param name="id">The JSON-RPC id being waited for.</param>
        /// <param name="timeout">How long to wait.</param>
        internal bool WaitForId(int id, TimeSpan timeout)
        {
            var deadline = DateTime.UtcNow + timeout;

            while (DateTime.UtcNow < deadline)
            {
                lock (_gate)
                {
                    if (_answered.Contains(id))
                    {
                        return true;
                    }

                    if (Failure != null || !_thread.IsAlive)
                    {
                        return false;
                    }
                }

                Thread.Sleep(20);
            }

            return false;
        }

        /// <summary>
        /// Blocks until a <c>publishDiagnostics</c> for one document carries a diagnostic code.
        /// </summary>
        /// <remarks>
        /// Matched as substrings of the raw message rather than by parsing. The body is one
        /// notification whose URI and codes are both distinctive strings, and a JSON walk here would
        /// only be a second implementation of what <c>ParseLspFrames</c> already does at the end.
        /// </remarks>
        /// <param name="uri">The document URI.</param>
        /// <param name="code">The diagnostic id, e.g. <c>CS0029</c>.</param>
        /// <param name="timeout">How long to wait.</param>
        internal bool WaitForDiagnostic(string uri, string code, TimeSpan timeout)
        {
            var deadline = DateTime.UtcNow + timeout;

            while (DateTime.UtcNow < deadline)
            {
                lock (_gate)
                {
                    foreach (var notification in _notifications)
                    {
                        if (notification.Contains(uri, StringComparison.Ordinal)
                            && notification.Contains(code, StringComparison.Ordinal))
                        {
                            return true;
                        }
                    }

                    if (Failure != null || !_thread.IsAlive)
                    {
                        return false;
                    }
                }

                Thread.Sleep(20);
            }

            return false;
        }

        /// <summary>Waits for the reader to finish, which happens when the server closes stdout.</summary>
        internal void Join() => _thread.Join(TimeSpan.FromSeconds(5));

        void Read(Stream stdout)
        {
            var pending = new List<byte>();
            var chunk = new byte[4096];

            try
            {
                int read;

                while ((read = stdout.Read(chunk, 0, chunk.Length)) > 0)
                {
                    lock (_gate)
                    {
                        _buffer.Write(chunk, 0, read);
                    }

                    for (var index = 0; index < read; index++)
                    {
                        pending.Add(chunk[index]);
                    }

                    NoteCompleteFrames(pending);
                }
            }
            catch (Exception exception)
            {
                Failure = exception;
            }
        }

        /// <summary>Pulls whole frames off the front of the buffer and records their ids.</summary>
        void NoteCompleteFrames(List<byte> pending)
        {
            while (true)
            {
                var wire = pending.ToArray();
                var separator = wire.AsSpan().IndexOf("\r\n\r\n"u8);

                if (separator < 0)
                {
                    return;
                }

                var header = Encoding.ASCII.GetString(wire, 0, separator);
                var length = -1;

                foreach (var line in header.Split("\r\n"))
                {
                    var colon = line.IndexOf(':');

                    if (colon > 0
                        && line.Substring(0, colon).Trim()
                            .Equals("Content-Length", StringComparison.OrdinalIgnoreCase)
                        && int.TryParse(line.Substring(colon + 1).Trim(), out var parsed))
                    {
                        length = parsed;
                    }
                }

                var start = separator + 4;

                if (length < 0 || wire.Length < start + length)
                {
                    return;
                }

                try
                {
                    using var document = JsonDocument.Parse(wire.AsMemory(start, length));

                    if (document.RootElement.TryGetProperty("method", out var method))
                    {
                        if (method.GetString() == "textDocument/publishDiagnostics")
                        {
                            var text = Encoding.UTF8.GetString(wire, start, length);

                            lock (_gate)
                            {
                                _notifications.Add(text);
                            }
                        }
                    }
                    else if (document.RootElement.TryGetProperty("id", out var id) && id.TryGetInt32(out var value))
                    {
                        lock (_gate)
                        {
                            _answered.Add(value);
                        }
                    }
                }
                catch (JsonException)
                {
                    // The final ParseLspFrames pass is what reports a malformed body; this pass only
                    // has to know which ids have come back.
                }

                pending.RemoveRange(0, start + length);
            }
        }
    }

    /// <summary>The <c>file:</c> URI of a path, which is what an LSP client sends.</summary>
    static string UriOf(AbsolutePath path) => new Uri(path.ToString()).AbsoluteUri;

    /// <summary>Encodes a string as a JSON string literal, quotes included.</summary>
    /// <remarks>
    /// A whole source file goes through this, so the escaping has to be real: the fixture carries
    /// backslashes in its doc comments and every line ends in one of two ways depending on how git
    /// checked it out.
    /// </remarks>
    static string JsonEncode(string value)
    {
        var buffer = new MemoryStream();

        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStringValue(value);
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    /// <summary>
    /// Finds a zero-based LSP position by searching the text, rather than hard-coding a line number.
    /// </summary>
    /// <param name="text">The whole document.</param>
    /// <param name="lineContains">A substring identifying the line.</param>
    /// <param name="token">The token in it whose first character is the position.</param>
    static (int Line, int Character) FindPosition(string text, string lineContains, string token)
    {
        var lines = text.ReplaceLineEndings("\n").Split('\n');

        for (var index = 0; index < lines.Length; index++)
        {
            if (!lines[index].Contains(lineContains, StringComparison.Ordinal))
            {
                continue;
            }

            var character = lines[index].IndexOf(token, StringComparison.Ordinal);

            if (character >= 0)
            {
                return (index, character);
            }
        }

        Assert.Fail($"'{lineContains}' is not in the document; the fixture has moved underneath this build.");
        return default;
    }

    /// <summary>Writes one <c>Content-Length</c>-framed message.</summary>
    static void WriteLspFrame(Stream stream, string message)
    {
        var body = Encoding.UTF8.GetBytes(message);

        // The header is ASCII and the length is the encoded BYTE count. Written together, because a
        // header that reaches the peer without its body is a frame the peer waits forever for.
        var frame = new MemoryStream();
        var header = Encoding.ASCII.GetBytes(
            "Content-Length: " + body.Length.ToString(CultureInfo.InvariantCulture) + "\r\n\r\n");

        frame.Write(header, 0, header.Length);
        frame.Write(body, 0, body.Length);

        var bytes = frame.ToArray();
        stream.Write(bytes, 0, bytes.Length);
        stream.Flush();
    }

    /// <summary>
    /// Parses the whole of stdout as a sequence of frames, keyed by JSON-RPC id, and fails on any
    /// byte that is not part of one.
    /// </summary>
    static IReadOnlyDictionary<int, JsonElement> ParseLspFrames(byte[] wire, List<string> diagnostics)
    {
        var responses = new Dictionary<int, JsonElement>();
        var offset = 0;

        while (offset < wire.Length)
        {
            var relative = wire.AsSpan(offset).IndexOf("\r\n\r\n"u8);

            Assert.True(relative >= 0,
                $"stdout carried {wire.Length - offset} trailing byte(s) that are not a framed message: " +
                $"'{Preview(wire, offset)}'.{FormatDiagnostics(diagnostics)}");

            var headerText = Encoding.ASCII.GetString(wire, offset, relative);
            int? contentLength = null;

            foreach (var line in headerText.Split("\r\n"))
            {
                if (line.Length == 0)
                {
                    continue;
                }

                var colon = line.IndexOf(':');

                Assert.True(colon > 0,
                    $"stdout carried the header line '{line}', which has no field separator." +
                    FormatDiagnostics(diagnostics));

                var name = line.Substring(0, colon).Trim();
                var headerValue = line.Substring(colon + 1).Trim();

                if (name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                {
                    Assert.True(
                        int.TryParse(headerValue, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed),
                        $"Content-Length was '{headerValue}', which is not a non-negative integer." +
                        FormatDiagnostics(diagnostics));

                    contentLength = parsed;
                }
                else
                {
                    Assert.True(name.Equals("Content-Type", StringComparison.OrdinalIgnoreCase),
                        $"stdout carried the header '{name}', which the LSP base protocol does not define." +
                        FormatDiagnostics(diagnostics));
                }
            }

            Assert.True(contentLength.HasValue,
                "A message on stdout carried no Content-Length header." + FormatDiagnostics(diagnostics));

            var start = offset + relative + 4;

            Assert.True(start + contentLength.Value <= wire.Length,
                $"A message declared {contentLength.Value} body bytes but only {wire.Length - start} " +
                $"followed.{FormatDiagnostics(diagnostics)}");

            using var document = JsonDocument.Parse(wire.AsMemory(start, contentLength.Value));

            if (document.RootElement.TryGetProperty("id", out var id) && id.TryGetInt32(out var value))
            {
                responses[value] = document.RootElement.Clone();
            }

            offset = start + contentLength.Value;
        }

        return responses;
    }

    /// <summary>A short, printable excerpt of whatever was on stdout that should not have been.</summary>
    static string Preview(byte[] wire, int offset)
    {
        var length = Math.Min(120, wire.Length - offset);
        return Encoding.UTF8.GetString(wire, offset, length).Replace("\r", "\\r").Replace("\n", "\\n");
    }

    // ---------------------------------------------------------------------------------------
    // The MCP leg
    // ---------------------------------------------------------------------------------------

    /// <summary>
    /// Drives one MCP handshake on 2025-06-18 and asserts the inventory it answers with, returning the
    /// names for any further assertion the caller wants to make.
    /// </summary>
    /// <param name="server">The binary under test.</param>
    /// <param name="environment">Extra environment variables for the server process, or null.</param>
    /// <param name="expectedToolNames">The complete set <c>tools/list</c> must return.</param>
    /// <param name="arguments">The verb. This binary has no default one, so it is never empty.</param>
    /// <param name="backendStarts">Whether this leg wires a backend, which must then start at the handshake (D76).</param>
    string[] Handshake(
        ServerUnderTest server,
        IReadOnlyDictionary<string, string> environment,
        string[] expectedToolNames,
        string arguments,
        bool backendStarts)
    {
        // With a backend, the leg also runs a test (D132): the only call here that reaches the backend, and
        // the one whose progress parameter the SDK binds to the request's progress token, which is what a
        // Native AOT publish could lose without a single other leg noticing.
        var exchange = backendStarts
            ? RunExchange(server, arguments, environment, [.. HandshakeRequests, RunTestsRequest],
                [InitializeId, ToolsListId, ArgumentCheckId, RunTestsId])
            : RunExchange(server, arguments, environment, HandshakeRequests,
                [InitializeId, ToolsListId, ArgumentCheckId]);
        var responses = exchange.Responses;

        var serverName = Result(responses, InitializeId, "initialize")
            .GetProperty("serverInfo").GetProperty("name").GetString();
        Assert.True(serverName == ProductName,
            $"initialize returned serverInfo.name '{serverName}', expected '{ProductName}'");

        var toolNames = AssertToolNames(Result(responses, ToolsListId, "tools/list"), expectedToolNames, "tools/list");

        // D109 on the binary itself: a mis-cased `preview` is refused, as a tool error naming the right
        // spelling, instead of being dropped - which would make the rename write to disk while the
        // caller believed it was looking at a diff. It is refused before the tool runs, so this needs no
        // backend: with none wired (leg 3) the tool itself would only have answered `failed`.
        AssertArgumentRefusal(Result(responses, ArgumentCheckId, "tools/call"), "tools/call");

        if (backendStarts)
        {
            AssertBackendStarted(exchange, HandshakeRevision);
            AssertTestRunProgress(exchange);
        }

        Log.Information("MCP handshake OK ({Revision}): {Server} exposed {Count} tool(s){Mode}",
            HandshakeRevision,
            serverName,
            toolNames.Length,
            Describe(environment));

        return toolNames;
    }

    /// <summary>
    /// Drives one MCP exchange on 2026-07-28 (D118) - the revision without a handshake, and the only
    /// one Claude Code loads MCP skills over - and asserts what it answers.
    /// </summary>
    /// <remarks>
    /// <c>server/discover</c> has to support the revision and, when the skill is served (D117), declare
    /// the Skills extension and the resources capability, or neither when it is switched off;
    /// <c>tools/list</c> the same tools as the handshake; <c>skills/list</c> the shipped skill, or no
    /// such method; and the mis-cased <c>Preview</c> has to be refused by name (D109) on this revision
    /// too. Every result of this revision carries <c>resultType</c>, so that is asserted where the
    /// result is ours to shape.
    /// </remarks>
    /// <param name="server">The binary under test.</param>
    /// <param name="environment">Extra environment variables for the server process, or null.</param>
    /// <param name="expectedToolNames">The complete set <c>tools/list</c> must return.</param>
    /// <param name="arguments">The verb.</param>
    /// <param name="skillServed">Whether the configuration this leg runs with serves the skill.</param>
    /// <param name="backendStarts">
    /// Whether this leg wires a backend, which must then start at the first request (D76): this
    /// revision has no <c>notifications/initialized</c> to start it from.
    /// </param>
    void Discover(
        ServerUnderTest server,
        IReadOnlyDictionary<string, string> environment,
        string[] expectedToolNames,
        string arguments,
        bool skillServed,
        bool backendStarts)
    {
        var exchange = RunExchange(server, arguments, environment, PerRequestRequests,
            [DiscoverId, PerRequestToolsListId, SkillsListId, PerRequestArgumentCheckId]);
        var responses = exchange.Responses;

        var discover = Result(responses, DiscoverId, "server/discover");
        var versions = discover.GetProperty("supportedVersions").EnumerateArray().Select(x => x.GetString()).ToArray();
        Assert.True(versions.Contains(PerRequestRevision),
            $"server/discover supports [{string.Join(", ", versions)}], expected {PerRequestRevision} among them");

        var capabilities = discover.GetProperty("capabilities");
        var declaresResources = capabilities.TryGetProperty("resources", out _);
        var declaresSkills = capabilities.TryGetProperty("extensions", out var extensions) &&
                             extensions.TryGetProperty(SkillsExtension, out _);
        Assert.True(declaresResources == skillServed && declaresSkills == skillServed,
            $"server/discover declared {capabilities.GetRawText()}, expected " +
            (skillServed
                ? $"the resources capability and the {SkillsExtension} extension (D117)"
                : $"neither the resources capability nor the {SkillsExtension} extension, the skill being switched off (D117)"));

        var toolNames = AssertToolNames(Result(responses, PerRequestToolsListId, "tools/list"), expectedToolNames,
            $"tools/list ({PerRequestRevision})");

        if (skillServed)
        {
            var listing = Result(responses, SkillsListId, "skills/list");
            AssertComplete(listing, "skills/list");

            var skills = listing.GetProperty("skills").EnumerateArray()
                .Select(x => (Uri: x.GetProperty("uri").GetString(), Name: x.GetProperty("frontmatter").GetProperty("name").GetString()))
                .ToArray();
            Assert.True(skills is [(SkillUri, SkillName)],
                $"skills/list returned [{string.Join(", ", skills.Select(x => $"{x.Name} at {x.Uri}"))}], " +
                $"expected only {SkillName} at {SkillUri}");
        }
        else
        {
            var response = responses[SkillsListId];
            Assert.True(
                response.TryGetProperty("error", out var error) &&
                error.GetProperty("code").GetInt32() == MethodNotFound,
                $"skills/list with the skill switched off answered {response.GetRawText()}, expected {MethodNotFound} " +
                "(no such method): a server that lists it while the plugin also installs it shows it twice (D117)");
        }

        var call = Result(responses, PerRequestArgumentCheckId, "tools/call");
        AssertComplete(call, "tools/call");
        AssertArgumentRefusal(call, $"tools/call ({PerRequestRevision})");

        if (backendStarts)
        {
            AssertBackendStarted(exchange, PerRequestRevision);
        }

        Log.Information("MCP exchange OK ({Revision}): {Count} tool(s), skill {Skill}{Mode}",
            PerRequestRevision,
            toolNames.Length,
            skillServed ? $"{SkillName} served" : "not served",
            Describe(environment));
    }

    /// <summary>
    /// Asserts that a <c>tools/list</c> result names exactly <paramref name="expectedToolNames"/>, and
    /// returns the names it listed, sorted.
    /// </summary>
    static string[] AssertToolNames(JsonElement result, string[] expectedToolNames, string request)
    {
        var toolsElement = result.GetProperty("tools");
        Assert.True(toolsElement.ValueKind == JsonValueKind.Array,
            $"{request} returned a '{toolsElement.ValueKind}' for 'tools', expected an array");

        var toolNames = toolsElement.EnumerateArray()
            .Select(x => x.GetProperty("name").GetString())
            .OrderBy(x => x, StringComparer.Ordinal)
            .ToArray();

        var expected = expectedToolNames.OrderBy(x => x, StringComparer.Ordinal).ToArray();

        Assert.True(toolNames.SequenceEqual(expected, StringComparer.Ordinal),
            $"{request} returned [{string.Join(", ", toolNames)}], expected [{string.Join(", ", expected)}]");

        return toolNames;
    }

    /// <summary>Asserts that a <c>tools/call</c> with a mis-cased <c>Preview</c> came back as D109's refusal.</summary>
    static void AssertArgumentRefusal(JsonElement call, string request)
    {
        var refusal = string.Concat(call.GetProperty("content").EnumerateArray()
            .Where(x => x.GetProperty("type").GetString() == "text")
            .Select(x => x.GetProperty("text").GetString()));

        Assert.True(
            call.TryGetProperty("isError", out var isError) && isError.ValueKind == JsonValueKind.True &&
            refusal.Contains("'Preview' is spelled 'preview'", StringComparison.Ordinal),
            $"{request} renameSymbol with a mis-cased Preview returned {call.GetRawText()}, expected a tool error " +
            "naming 'preview' (D109)");
    }

    /// <summary>
    /// Asserts that the exchange started its backend (D76), which the engine logs as event 5100 -
    /// <c>OwnedRoslynEngine.Log.Starting</c>, at <c>Information</c>, which <see cref="BackendStartLogged"/> pins.
    /// </summary>
    /// <remarks>
    /// Without this, "a backend started from the client's arrival puts no byte on stdout" is true of a
    /// backend that never started. Stdout itself is held clean by <see cref="RunExchange"/>.
    /// </remarks>
    static void AssertBackendStarted(Exchange exchange, string revision)
    {
        Assert.True(exchange.Stderr.Any(line => line.Contains(BackendStartLine, StringComparison.Ordinal)),
            $"The mcp --smoke exchange on {revision} never logged '{BackendStartLine}': the backend was not started " +
            $"when the client arrived (D76).{FormatDiagnostics([.. exchange.Stderr])}");
    }

    /// <summary>
    /// Asserts that the smoke leg's <c>runTests</c> answered the scripted run's one passing test, and that
    /// its stream reached the client as <c>notifications/progress</c> under the request's token (D132).
    /// </summary>
    /// <remarks>
    /// The tool's <c>IProgress&lt;ProgressNotificationValue&gt;</c> parameter is bound by the SDK when the tool
    /// is created, by reflection over the method; this is the check that the binding, and the notification it
    /// sends, survived trimming on this binary.
    /// </remarks>
    static void AssertTestRunProgress(Exchange exchange)
    {
        var call = Result(exchange.Responses, RunTestsId, "tools/call runTests");
        var structured = call.TryGetProperty("structuredContent", out var content) ? content : default;

        Assert.True(
            structured.ValueKind == JsonValueKind.Object
            && structured.GetProperty("outcome").GetString() == "passed"
            && structured.GetProperty("passed").GetInt32() == 1,
            $"runTests on the scripted backend answered {call.GetRawText()}, expected outcome 'passed' with 1 passed (D132)");

        var progress = exchange.Notifications
            .Where(x => x.GetProperty("method").GetString() == "notifications/progress")
            .Select(x => x.GetProperty("params"))
            .Where(x => x.TryGetProperty("progressToken", out var token) && token.GetString() == RunTestsProgressToken)
            .ToArray();

        Assert.True(progress.Length > 0,
            $"runTests sent no notifications/progress under its token '{RunTestsProgressToken}': the SDK did not bind the " +
            $"tool's progress parameter on this binary (D132).{FormatDiagnostics([.. exchange.Stderr])}");

        Log.Information("MCP runTests OK: {Count} progress notification(s), the last '{Message}'",
            progress.Length,
            progress[^1].TryGetProperty("message", out var message) ? message.GetString() : null);
    }

    /// <summary>The file the <c>mcp --smoke</c> leg runs the tests of, in the server's working directory.</summary>
    const string SmokeTestFile = "SmokeTests.cs";

    /// <summary>The progress token the smoke leg's <c>runTests</c> call carries.</summary>
    const string RunTestsProgressToken = "fallout-smoketest-run";

    /// <summary>The words <c>OwnedRoslynEngine</c> logs a start with (event 5100).</summary>
    const string BackendStartLine = "Starting the owned Roslyn backend";

    /// <summary>
    /// The log level that lets <see cref="BackendStartLine"/> through, under both names it is read by, so
    /// that a level set on this machine cannot hide it.
    /// </summary>
    static readonly Dictionary<string, string> BackendStartLogged = new()
    {
        ["CLAUDE_ROSLYN_LSP_LOG_LEVEL"] = "Information",
        [PluginOptionPrefix + "CLAUDE_ROSLYN_LSP_LOG_LEVEL"] = "Information",
    };

    /// <summary>Asserts the <c>resultType</c> every 2026-07-28 result carries.</summary>
    static void AssertComplete(JsonElement result, string request)
    {
        var resultType = result.TryGetProperty("resultType", out var value) ? value.GetString() : null;
        Assert.True(resultType == "complete",
            $"{request} on {PerRequestRevision} answered resultType '{resultType}', expected 'complete'");
    }

    /// <summary>The <c>result</c> of one response, or a failure that quotes the error it carried instead.</summary>
    static JsonElement Result(IReadOnlyDictionary<int, JsonElement> responses, int id, string request)
    {
        var response = responses[id];
        Assert.True(response.TryGetProperty("result", out var result),
            $"{request} failed: {response.GetRawText()}");

        return result;
    }

    static string Describe(IReadOnlyDictionary<string, string> environment) =>
        environment == null ? string.Empty : " with " + string.Join(", ", environment.Select(x => $"{x.Key}={x.Value}"));

    /// <summary>The revision every client before 2026-07-28 opens with <c>initialize</c>.</summary>
    const string HandshakeRevision = "2025-06-18";

    /// <summary>The revision without a handshake, which every request names in its <c>_meta</c> (D118).</summary>
    const string PerRequestRevision = "2026-07-28";

    const string SkillsExtension = "io.modelcontextprotocol/skills";
    const string SkillName = "claude-roslyn-lsp";
    const string SkillUri = $"skill://{SkillName}/SKILL.md";

    /// <summary>JSON-RPC's "method not found", which an undeclared extension's method answers.</summary>
    const int MethodNotFound = -32601;

    /// <summary>
    /// The skill switch under both of the names it is read by (D117). An inherited value is taken out
    /// of every MCP exchange's environment unless the leg sets it, so the default leg tests what a
    /// user who sets nothing gets, not what this machine happens to say.
    /// </summary>
    static readonly string[] SkillSwitchVariables = [SkillSwitch, PluginSkillSwitch];

    /// <summary>The skill switch (D117): the one place this file spells it.</summary>
    const string SkillSwitch = "CLAUDE_ROSLYN_LSP_SKILLS";

    /// <summary>The name the Claude Code plugin writes the switch under, which is read first.</summary>
    const string PluginSkillSwitch = PluginOptionPrefix + SkillSwitch;

    /// <summary>The prefix of a value the Claude Code plugin launcher hands the server.</summary>
    const string PluginOptionPrefix = "CLAUDE_PLUGIN_OPTION_";

    const int InitializeId = 1;
    const int ToolsListId = 2;
    const int ArgumentCheckId = 3;
    const int RunTestsId = 4;
    const int DiscoverId = 11;
    const int PerRequestToolsListId = 12;
    const int SkillsListId = 13;
    const int PerRequestArgumentCheckId = 14;

    /// <summary>The 2025-06-18 exchange: initialize, initialized, tools/list and one refused tools/call.</summary>
    /// <remarks>
    /// The literal ids must stay in sync with the id constants; the JSON is written out verbatim rather
    /// than interpolated so it reads exactly as it goes on the wire.
    /// </remarks>
    static readonly string[] HandshakeRequests =
    [
        """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"fallout-smoketest","version":"1.0.0"}}}""",
        """{"jsonrpc":"2.0","method":"notifications/initialized"}""",
        """{"jsonrpc":"2.0","id":2,"method":"tools/list","params":{}}""",
        """{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"renameSymbol","arguments":{"symbol":"Program","newName":"Renamed","Preview":true}}}""",
    ];

    /// <summary>
    /// The smoke leg's test run (D132), sent after <see cref="HandshakeRequests"/> when a backend is wired,
    /// with a progress token so the stream comes back as <c>notifications/progress</c>.
    /// </summary>
    static readonly string RunTestsRequest =
        """{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"_meta":{"progressToken":"fallout-smoketest-run"},"name":"runTests","arguments":{"path":"SmokeTests.cs"}}}""";

    /// <summary>
    /// The 2026-07-28 exchange: server/discover, tools/list, skills/list and one refused tools/call.
    /// </summary>
    /// <remarks>
    /// Verbatim like <see cref="HandshakeRequests"/>. There is no handshake on this revision: every
    /// request carries the revision, the client's capabilities and its name in <c>_meta</c>, and one
    /// without the capabilities is answered -32602. The capabilities are empty on purpose - the Skills
    /// extension is declared by the server and asks nothing of the client, whose only obligation is to
    /// call <c>skills/list</c> after seeing that declaration.
    /// </remarks>
    static readonly string[] PerRequestRequests =
    [
        """{"jsonrpc":"2.0","id":11,"method":"server/discover","params":{"_meta":{"io.modelcontextprotocol/protocolVersion":"2026-07-28","io.modelcontextprotocol/clientCapabilities":{},"io.modelcontextprotocol/clientInfo":{"name":"fallout-smoketest","version":"1.0.0"}}}}""",
        """{"jsonrpc":"2.0","id":12,"method":"tools/list","params":{"_meta":{"io.modelcontextprotocol/protocolVersion":"2026-07-28","io.modelcontextprotocol/clientCapabilities":{},"io.modelcontextprotocol/clientInfo":{"name":"fallout-smoketest","version":"1.0.0"}}}}""",
        """{"jsonrpc":"2.0","id":13,"method":"skills/list","params":{"_meta":{"io.modelcontextprotocol/protocolVersion":"2026-07-28","io.modelcontextprotocol/clientCapabilities":{},"io.modelcontextprotocol/clientInfo":{"name":"fallout-smoketest","version":"1.0.0"}}}}""",
        """{"jsonrpc":"2.0","id":14,"method":"tools/call","params":{"_meta":{"io.modelcontextprotocol/protocolVersion":"2026-07-28","io.modelcontextprotocol/clientCapabilities":{},"io.modelcontextprotocol/clientInfo":{"name":"fallout-smoketest","version":"1.0.0"}},"name":"renameSymbol","arguments":{"symbol":"Program","newName":"Renamed","Preview":true}}}""",
    ];

    /// <summary>
    /// What one MCP exchange produced: the responses by id, the notifications the server sent, and everything
    /// it wrote to stderr.
    /// </summary>
    sealed record Exchange(
        IReadOnlyDictionary<int, JsonElement> Responses,
        IReadOnlyList<string> Stderr,
        IReadOnlyList<JsonElement> Notifications);

    /// <summary>
    /// Spawns the server, writes <paramref name="requests"/> as newline-delimited JSON-RPC and returns
    /// the responses to <paramref name="ids"/>, keyed by id, with the server's stderr.
    /// </summary>
    /// <remarks>
    /// <para>
    /// stdin is deliberately held open until every response has been read: the stdio transport tears
    /// down as soon as stdin hits EOF and drops whatever is still in flight, so closing stdin first
    /// loses responses. Responses are matched by id because the order is not guaranteed.
    /// </para>
    /// <para>
    /// Every line on stdout, to the end of the process, has to be a JSON-RPC message: that is what
    /// proves a backend started during the exchange (D76) wrote nothing to the protocol channel, a
    /// line after the last response included. stderr is returned only once the process has gone, so
    /// that it is complete.
    /// </para>
    /// </remarks>
    /// <param name="server">The binary under test.</param>
    /// <param name="arguments">The verb to launch with.</param>
    /// <param name="environment">
    /// Extra environment variables for the server process, layered on top of this process's own. Null
    /// inherits the environment unchanged, but for <see cref="SkillSwitchVariables"/>.
    /// </param>
    /// <param name="requests">The lines to write, in order.</param>
    /// <param name="ids">The ids whose responses the exchange waits for.</param>
    Exchange RunExchange(
        ServerUnderTest server,
        string arguments,
        IReadOnlyDictionary<string, string> environment,
        IReadOnlyList<string> requests,
        IReadOnlyList<int> ids)
    {
        var responses = new Dictionary<int, JsonElement>();
        var notifications = new List<JsonElement>();
        var diagnostics = new List<string>();
        Exception readerFailure = null;

        var startInfo = StartInfoFor(server, arguments, environment);
        foreach (var name in SkillSwitchVariables.Where(name => environment?.ContainsKey(name) != true))
        {
            startInfo.Environment.Remove(name);
        }

        using var process = new Process { StartInfo = startInfo };
        process.ErrorDataReceived += (_, e) => Collect(diagnostics, e.Data);

        Log.Information("Starting {Executable} {Arguments}", server.FileName, arguments);
        process.Start();
        process.BeginErrorReadLine();

        var reader = new Thread(() =>
        {
            try
            {
                string line;
                while ((line = process.StandardOutput.ReadLine()) != null)
                {
                    if (line.Length == 0)
                    {
                        continue;
                    }

                    using var document = JsonDocument.Parse(line);
                    if (document.RootElement.TryGetProperty("id", out var id) && id.TryGetInt32(out var value))
                    {
                        lock (responses)
                        {
                            responses[value] = document.RootElement.Clone();
                        }
                    }
                    else if (document.RootElement.TryGetProperty("method", out _))
                    {
                        lock (responses)
                        {
                            notifications.Add(document.RootElement.Clone());
                        }
                    }
                }
            }
            catch (Exception exception)
            {
                readerFailure = exception;
            }
        }) { IsBackground = true };
        reader.Start();

        try
        {
            foreach (var request in requests)
            {
                process.StandardInput.WriteLine(request);
                process.StandardInput.Flush();
            }

            var stopwatch = Stopwatch.StartNew();
            while (true)
            {
                lock (responses)
                {
                    if (ids.All(responses.ContainsKey))
                    {
                        break;
                    }
                }

                if (readerFailure != null)
                {
                    throw new InvalidOperationException(
                        $"Reading the server's stdout failed.{FormatDiagnostics(diagnostics)}", readerFailure);
                }

                if (process.HasExited && stopwatch.Elapsed > TimeSpan.FromSeconds(1))
                {
                    throw new InvalidOperationException(
                        $"The server exited with code {process.ExitCode} before answering." +
                        FormatDiagnostics(diagnostics));
                }

                Assert.True(stopwatch.Elapsed < SmokeTestTimeout,
                    $"Timed out after {SmokeTestTimeout.TotalSeconds:0} s waiting for the responses to ids " +
                    $"{string.Join(", ", ids)}.{FormatDiagnostics(diagnostics)}");

                Thread.Sleep(millisecondsTimeout: 25);
            }
        }
        finally
        {
            // Only now: EOF on stdin is the server's shutdown signal.
            TryCloseInput(process);

            if (process.WaitForExit(milliseconds: 5000))
            {
                // The overload without a timeout is the one that waits for the redirected stderr's
                // events to be delivered, which the timed one does not.
                process.WaitForExit();
            }
            else
            {
                Log.Warning("Server did not exit after stdin was closed; killing it");
                process.Kill(entireProcessTree: true);
            }

            reader.Join(TimeSpan.FromSeconds(5));
        }

        if (readerFailure != null)
        {
            throw new InvalidOperationException(
                $"The server's stdout carried something that is not a JSON-RPC message.{FormatDiagnostics(diagnostics)}",
                readerFailure);
        }

        lock (responses)
        lock (diagnostics)
        {
            return new Exchange(new Dictionary<int, JsonElement>(responses), [.. diagnostics], [.. notifications]);
        }
    }

    /// <summary>The start info every leg uses: redirected streams, UTF-8 without a BOM, and the verb.</summary>
    /// <param name="server">The binary under test.</param>
    /// <param name="arguments">The verb to launch with.</param>
    /// <param name="environment">Extra variables layered on this process's own block, or null.</param>
    static ProcessStartInfo StartInfoFor(
        ServerUnderTest server,
        string arguments,
        IReadOnlyDictionary<string, string> environment)
    {
        var startInfo = new ProcessStartInfo
                        {
                            FileName = server.FileName,
                            Arguments = server.Arguments.Length == 0 ? arguments : server.Arguments + " " + arguments,
                            WorkingDirectory = server.WorkingDirectory,
                            UseShellExecute = false,
                            RedirectStandardInput = true,
                            RedirectStandardOutput = true,
                            RedirectStandardError = true,
                            // Without a BOM: with one, the first MCP request reaches the server as a
                            // -32700 parse error and the exchange waits for an answer that never comes.
                            StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                            StandardOutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                            StandardErrorEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                        };

        // ProcessStartInfo.Environment starts as a copy of this process's block, so assigning here
        // overrides one variable and leaves PATH and the rest intact.
        foreach (var variable in environment ?? new Dictionary<string, string>())
        {
            startInfo.Environment[variable.Key] = variable.Value;
        }

        return startInfo;
    }

    static void Collect(List<string> diagnostics, string line)
    {
        if (line == null)
        {
            return;
        }

        lock (diagnostics)
        {
            diagnostics.Add(line);
        }
    }

    static void TryCloseInput(Process process)
    {
        try
        {
            process.StandardInput.Close();
        }
        catch (IOException)
        {
            // The server may already have gone away.
        }
    }

    static string FormatDiagnostics(List<string> diagnostics)
    {
        lock (diagnostics)
        {
            return diagnostics.Count == 0
                ? string.Empty
                : Environment.NewLine + "Server stderr:" + Environment.NewLine + string.Join(Environment.NewLine, diagnostics);
        }
    }

    string ICreateGitHubRelease.Name => $"v{Version}";

    /// <summary>A version with a pre-release suffix (0.1.0-rc.1, 0.0.1-test) never gets marked "Latest".</summary>
    bool ICreateGitHubRelease.Prerelease => Version.Contains('-');

    IEnumerable<AbsolutePath> ICreateGitHubRelease.AssetFiles => ArchivesDirectory.GlobFiles("*.zip", "*.tar.gz");

    /// <summary>
    /// The release body is read from here rather than from CHANGELOG.md directly.
    /// </summary>
    /// <remarks>
    /// <c>ICreateGitHubRelease</c> builds the body with <c>ChangelogTasks.ExtractChangelogSectionNotes</c>,
    /// which only recognises <c>## </c> headings and stops a section at the first line that is not a
    /// bullet. Our changelog uses <c>#</c> headings (the format <c>ReleaseNotesParser</c> - the version
    /// authority - expects) and wraps its bullets over several lines, so pointed at CHANGELOG.md that
    /// helper finds nothing and the release ships with an empty body. <see cref="WriteReleaseNotes"/>
    /// rewrites the top section into the shape it does understand.
    /// </remarks>
    string IHasChangelog.ChangelogFile => ReleaseNotesFile;

    // Both actions run before the inherited release logic: actions are appended in call order.
    Target ICreateGitHubRelease.CreateGitHubRelease => _ => _
        .Executes(AssertReleaseTagMatchesChangelogVersion)
        .Executes(WriteReleaseNotes)
        .Inherit<ICreateGitHubRelease>();

    /// <summary>
    /// Rewrites the newest CHANGELOG.md section into <see cref="ReleaseNotesFile"/> as a
    /// <c>## version</c> heading followed by one single-line bullet per entry, which is the only shape
    /// <c>ExtractChangelogSectionNotes</c> reads back in full.
    /// </summary>
    void WriteReleaseNotes()
    {
        var bullets = new List<string>();

        foreach (var line in LatestReleaseNotes.Notes)
        {
            // A "- " line opens a new entry; every other line is the continuation of a wrapped one.
            // The leading prose paragraph has no bullet to continue, so it becomes an entry itself.
            if (line.StartsWith("- ", StringComparison.Ordinal) || bullets.Count == 0)
            {
                bullets.Add(line.StartsWith("- ", StringComparison.Ordinal) ? line[2..] : line);
            }
            else
            {
                bullets[^1] += " " + line;
            }
        }

        var lines = new List<string> { $"## {Version}" };
        lines.AddRange(bullets.Select(x => $"- {x}"));

        ReleaseNotesFile.Parent.CreateDirectory();
        ReleaseNotesFile.WriteAllLines(lines.ToArray());

        Log.Information("Wrote {Count} release note(s) to {File}", bullets.Count, ReleaseNotesFile);
    }

    /// <summary>
    /// In CI the git tag is what people see; CHANGELOG.md is what the build believes. If the two
    /// disagree the release would be named after one and contain the other, so fail loudly.
    /// </summary>
    void AssertReleaseTagMatchesChangelogVersion()
    {
        if (GitHubActions.Instance == null)
        {
            Log.Warning("Not running in GitHub Actions - skipping the release tag check");
            return;
        }

        var expected = $"v{Version}";
        var actual = Environment.GetEnvironmentVariable("GITHUB_REF_NAME");

        Assert.True(actual == expected,
            $"Refusing to publish: the workflow ran for ref '{actual}' but CHANGELOG.md says the version " +
            $"is {Version} (tag '{expected}'). Tag the commit that carries the matching CHANGELOG entry.");
    }
}
