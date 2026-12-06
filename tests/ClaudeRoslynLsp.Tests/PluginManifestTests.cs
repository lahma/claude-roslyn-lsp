using System.Text.Json;

using ClaudeRoslynLsp.Configuration;

using NUnit.Framework;

namespace ClaudeRoslynLsp.Tests;

/// <summary>
/// The two Claude Code plugin manifests that make this repository installable with
/// <c>/plugin marketplace add lahma/claude-roslyn-lsp</c>: <c>.claude-plugin/marketplace.json</c>
/// (the catalog) and <c>.claude-plugin/plugin.json</c> (the plugin itself, whose source is the
/// repository root).
/// </summary>
/// <remarks>
/// <para>
/// One install delivers three things — the skill, an LSP server and an MCP server — described by
/// paths and version strings that nothing else in the build reads back. A skill path that stops
/// resolving ships a plugin with no skill; a <c>dnx</c> pin left behind at release time ships this
/// version's skill driving last version's binary; a <c>.cs</c> mapping that goes missing ships an LSP
/// server that is never launched, with no error anywhere. None of that fails elsewhere, which is what
/// this file is for.
/// </para>
/// <para>
/// The two server entries are the part worth being strict about. They are the <em>same binary</em>
/// with a different final argument, so their environment blocks have to be the same block: a
/// configuration option that reaches the MCP half and not the LSP half produces an adapter whose two
/// faces disagree about which solution they are looking at, and the symptom is answers that are
/// merely wrong. The one kind of entry allowed to differ is a fixed setting, and the only ones
/// allowed are those <see cref="FixedSettings"/> names, in the section it names them for.
/// </para>
/// <para>
/// Read with <see cref="JsonDocument"/> rather than deserialized, because the test project runs with
/// <c>JsonSerializerIsReflectionEnabledByDefault=false</c> (D6) and these files have no business in a
/// <c>JsonSerializerContext</c>.
/// </para>
/// </remarks>
public class PluginManifestTests
{
    /// <summary>The file that identifies the repository root when walking up from the test assembly.</summary>
    private const string RootMarker = "claude-roslyn-lsp.slnx";

    private const string MarketplacePath = ".claude-plugin/marketplace.json";
    private const string PluginPath = ".claude-plugin/plugin.json";

    /// <summary>The local plugin directory the README offers instead of the marketplace.</summary>
    private const string LocalPluginPath = "docs/clients/claude-code-local-plugin/.claude-plugin/plugin.json";
    private const string ServerManifestPath = ".mcp/server.json";
    private const string ChangelogPath = "CHANGELOG.md";

    /// <summary>The plugin's name (D114).</summary>
    /// <remarks>
    /// Not the product's name: Claude Code reserves plugin names beginning <c>claude-</c> for
    /// Anthropic's own, and <c>roslyn-lsp</c> belongs to several other public plugins. A plugin's
    /// name is also what its tool ids (<c>mcp__plugin_roslyn-adapter_roslyn__*</c>) and its install
    /// id are made of, so changing it again is a reinstall for every user — asserted here so it
    /// cannot drift by accident.
    /// </remarks>
    private const string PluginName = "roslyn-adapter";

    /// <summary>
    /// The marketplace's name, which stays the product's: it is what <c>/plugin marketplace add</c>
    /// registered for every existing user, and Claude Code reserves the prefix for plugin names, not
    /// marketplace names.
    /// </summary>
    private const string MarketplaceName = "claude-roslyn-lsp";

    /// <summary>
    /// The one environment variable the manifest is allowed to set under its own name, and the value
    /// it must be set to.
    /// </summary>
    /// <remarks>
    /// It is exempt because it is not a user option at all: Claude Code substitutes
    /// <c>${CLAUDE_PLUGIN_DATA}</c> with a real directory it owns, so there is no "user left it
    /// blank" case to guard against and no plain variable underneath for it to shadow.
    /// </remarks>
    private const string PluginDataVariable = "CLAUDE_ROSLYN_LSP_HOME";

    /// <inheritdoc cref="PluginDataVariable"/>
    private const string PluginDataPlaceholder = "${CLAUDE_PLUGIN_DATA}";

    private const string Prefix = ClaudeRoslynLspOptions.PluginOptionPrefix;

    /// <summary>The skill switch (D117), by its plain name: the one place this file spells it.</summary>
    private const string SkillSwitch = "CLAUDE_ROSLYN_LSP_SKILLS";

    /// <summary>
    /// The settings the manifest fixes instead of prompting for — by server section, then by plain
    /// variable name, with the value — which are the one exception to "every prefixed entry is a
    /// <c>${user_config.…}</c> placeholder".
    /// </summary>
    /// <remarks>
    /// <para>
    /// Named here so that the exception cannot grow unnoticed: a fixed value is a value every install
    /// shares and no user is asked about. Each one still carries the plugin-option prefix, so every
    /// key but the data directory does, and the prefixed name is read first — so a fixed value wins
    /// over the user's environment, which is the point of fixing it. Unlike a prompt, it is never
    /// blank, so it cannot shadow anything the way an unfilled option does.
    /// </para>
    /// <para>
    /// Per section because the one there is today belongs to one verb: only <c>mcp</c> speaks MCP, so
    /// only its entry is told not to serve the skill over it.
    /// </para>
    /// </remarks>
    private static readonly Dictionary<string, Dictionary<string, string>> FixedSettings = new(StringComparer.Ordinal)
    {
        ["lspServers"] = new(StringComparer.Ordinal),

        // D117: the plugin installs the skill as a plugin skill (its "skills" path), so the MCP server
        // must not also serve it over the Skills extension, or a client that loads both lists it twice.
        ["mcpServers"] = new(StringComparer.Ordinal) { [SkillSwitch] = "off" },
    };

    /// <summary>
    /// The plugin's source is the repository root, which is what lets the manifest point at the one
    /// canonical <c>SKILL.md</c> under <c>.claude/skills/</c> instead of a second copy. A plugin
    /// cannot reference files outside its own root, so any other source would force a duplicate.
    /// </summary>
    [Test]
    public void TheMarketplaceListsThisRepositoryAsItsOnePlugin()
    {
        var root = FindRepositoryRoot();

        using var marketplace = Read(root, MarketplacePath);
        using var plugin = Read(root, PluginPath);

        Assert.That(marketplace.RootElement.GetProperty("name").GetString(), Is.EqualTo(MarketplaceName));
        Assert.That(plugin.RootElement.GetProperty("name").GetString(), Is.EqualTo(PluginName));

        Assert.That(
            string.IsNullOrWhiteSpace(marketplace.RootElement.GetProperty("owner").GetProperty("name").GetString()), Is.False,
            "A marketplace needs an owner name; users see it before they trust the source.");

        var plugins = marketplace.RootElement.GetProperty("plugins").EnumerateArray().ToList();

        Assert.That(plugins, Has.Exactly(1).Items);
        var entry = plugins.Single();

        Assert.That(entry.GetProperty("name").GetString(), Is.EqualTo(PluginName));
        Assert.That(entry.GetProperty("source").GetString(), Is.EqualTo("./"));
    }

    /// <summary>
    /// <c>CHANGELOG.md</c> is the version authority the whole build reads from, and an explicit
    /// plugin <c>version</c> is what Claude Code keys updates off: leave it behind and users are told
    /// they are already up to date.
    /// </summary>
    [Test]
    public void ThePluginVersionIsTheVersionAuthority()
    {
        var root = FindRepositoryRoot();

        using var plugin = Read(root, PluginPath);

        Assert.That(plugin.RootElement.GetProperty("version").GetString(), Is.EqualTo(ReadChangelogVersion(root)));
    }

    /// <summary>
    /// Both servers are the same pinned package, launched with the verb that selects which protocol
    /// it speaks.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The pin is explicit, never floating: Claude Code keys plugin updates off the plugin
    /// <c>version</c>, so a floating <c>dnx claude-roslyn-lsp</c> would change what the plugin runs
    /// without the plugin version moving — invisible to <c>/plugin update</c>, and able to pair this
    /// release's skill with a binary that no longer matches it.
    /// </para>
    /// <para>
    /// The package id is read out of <c>.mcp/server.json</c> rather than written here, which closes
    /// the chain: <see cref="McpServerManifestTests"/> pins that identifier to the csproj's
    /// <c>&lt;PackageId&gt;</c>, so a rename has exactly one place to be made.
    /// </para>
    /// </remarks>
    [TestCase("lspServers", "lsp")]
    [TestCase("mcpServers", "mcp")]
    public void EachServerRunsThePinnedPackageWithItsOwnVerb(string section, string verb)
    {
        var root = FindRepositoryRoot();
        var version = ReadChangelogVersion(root);

        using var plugin = Read(root, PluginPath);
        using var server = Read(root, ServerManifestPath);

        var packageId = NuGetPackage(server).GetProperty("identifier").GetString();
        var entry = Server(plugin, section);

        var command = entry.GetProperty("command").GetString()!;

        // A command with a space in it is a command Claude Code will look for as one file name, and
        // the failure is a server that never starts with nothing in the log to say why.
        Assert.That(command, !Contains.Substring(" ").Using(StringComparison.Ordinal));

        Assert.That(
            entry.GetProperty("args").EnumerateArray().Select(argument => argument.GetString()).ToArray(),
            Is.EqualTo(new[] { $"{packageId}@{version}", "--yes", verb }));
    }

    /// <summary>
    /// The two servers are one binary, so they get one environment: every prompted value and the data
    /// directory, in the same order. Compared as an ordered sequence of pairs, which is as close to
    /// "the same block" as a parsed document can express. What each entry fixes for its own verb is
    /// held to <see cref="FixedSettings"/> by <see cref="ThePluginFixesExactlyTheSettingsItNames"/>.
    /// </summary>
    [Test]
    public void BothServersAreGivenTheIdenticalEnvironmentBlockBesideTheirFixedSettings()
    {
        var root = FindRepositoryRoot();

        using var plugin = Read(root, PluginPath);

        var lsp = SharedPairs(plugin, "lspServers");
        var mcp = SharedPairs(plugin, "mcpServers");

        Assert.That(mcp, Is.EqualTo(lsp));
        Assert.That(lsp, Is.Not.Empty);
    }

    /// <summary>
    /// Every literal in an environment block other than the data directory is a fixed setting the
    /// test names, under the plugin-option prefix and in the section it is named for — and nothing
    /// the test names is missing.
    /// </summary>
    /// <remarks>
    /// Then D117 end to end: the MCP block as the plugin hands it over turns serving the skill off,
    /// even against an environment that turns it on, because the prefixed name is read first.
    /// </remarks>
    [Test]
    public void ThePluginFixesExactlyTheSettingsItNames()
    {
        var root = FindRepositoryRoot();

        using var plugin = Read(root, PluginPath);

        foreach (var (section, expected) in FixedSettings)
        {
            var literals = new Dictionary<string, string>(StringComparer.Ordinal);

            foreach (var (name, value) in EnvironmentPairs(Server(plugin, section)))
            {
                if (name == PluginDataVariable || value.StartsWith("${user_config.", StringComparison.Ordinal))
                {
                    continue;
                }

                Assert.That(
                    name, Does.StartWith(Prefix).Using(StringComparison.Ordinal),
                    $"{section} fixes '{name}' under its plain name; a fixed value goes under {Prefix}{name}, which is read first.");

                literals.Add(name[Prefix.Length..], value);
            }

            Assert.That(
                literals, Is.EquivalentTo(expected),
                $"{section} fixes values the test does not name, or misses one it does. A literal is shared by every "
                + "install: state the exception in FixedSettings, or prompt for it.");
        }

        var mcp = EnvironmentPairs(Server(plugin, "mcpServers")).ToDictionary(pair => pair.Name, pair => pair.Value, StringComparer.Ordinal);
        var options = ClaudeRoslynLspOptions.FromEnvironment(name =>
            mcp.TryGetValue(name, out var value) ? value : name == SkillSwitch ? "on" : null);

        Assert.That(options.ServeSkills, Is.False, "The plugin's MCP server must not serve the skill it already installs.");
    }

    /// <summary>
    /// Every configured value is written to a <c>CLAUDE_PLUGIN_OPTION_</c> name, and the single
    /// exception is the plugin's own data directory.
    /// </summary>
    /// <remarks>
    /// Mapping an option straight onto its plain variable name sets that variable to the empty string
    /// whenever the user leaves the option blank, which shadows whatever their environment already
    /// said. The adapter reads the prefixed name first and treats blank as absent, so the two halves
    /// only work together — see <see cref="ClaudeRoslynLspOptions.PluginOptionPrefix"/>.
    /// </remarks>
    [TestCase("lspServers")]
    [TestCase("mcpServers")]
    public void EveryVariableIsWrittenUnderThePluginOptionPrefixExceptTheDataDirectory(string section)
    {
        var root = FindRepositoryRoot();

        using var plugin = Read(root, PluginPath);

        var environment = EnvironmentPairs(Server(plugin, section));
        var exceptions = new List<string>();

        foreach (var (name, value) in environment)
        {
            if (name.StartsWith(ClaudeRoslynLspOptions.PluginOptionPrefix, StringComparison.Ordinal))
            {
                // The prefix is only half of it: the suffix has to be a variable the adapter
                // actually reads. A misspelling here fails nowhere — the launcher writes the value,
                // the reader looks for a different name, and the user's answer to the prompt is
                // discarded in silence.
                var suffix = name[ClaudeRoslynLspOptions.PluginOptionPrefix.Length..];

                Assert.That(
                    EnvironmentSurface.Accepted.Contains(suffix), Is.True,
                    $"{section} maps an option onto '{name}', but nothing in ClaudeRoslynLspOptions reads "
                    + $"'{suffix}'. The prompt would be answered and thrown away.");

                continue;
            }

            exceptions.Add(name);

            Assert.That(
                name == PluginDataVariable, Is.True,
                $"{section} sets '{name}' directly. An unset option substitutes as the empty string, which "
                + $"would shadow a {name} the user already has in their environment. Map it to "
                + $"{ClaudeRoslynLspOptions.PluginOptionPrefix}{name} instead.");

            Assert.That(value, Is.EqualTo(PluginDataPlaceholder));
        }

        Assert.That(exceptions, Is.EqualTo([PluginDataVariable]));
    }

    /// <summary>
    /// Every prompt the plugin declares reaches the server, and nothing reaches it that was never
    /// prompted for.
    /// </summary>
    /// <remarks>
    /// A mistyped <c>${user_config.…}</c> placeholder does not fail anywhere: Claude Code passes the
    /// placeholder text through as the value, so the server receives the literal string
    /// <c>"${user_config.solutoin}"</c> and treats it as a path. An option nothing references is the
    /// mirror image — a prompt whose answer is discarded.
    /// </remarks>
    [TestCase("lspServers")]
    [TestCase("mcpServers")]
    public void EveryUserConfigOptionIsReferencedByExactlyOneEnvironmentEntry(string section)
    {
        var root = FindRepositoryRoot();

        using var plugin = Read(root, PluginPath);

        var options = plugin.RootElement.GetProperty("userConfig")
            .EnumerateObject()
            .Select(option => option.Name)
            .ToList();

        Assert.That(options, Is.Not.Empty);

        var referenced = new List<string>();

        foreach (var (name, value) in SharedPairs(plugin, section))
        {
            if (name == PluginDataVariable)
            {
                continue;
            }

            Assert.That(
                value.StartsWith("${user_config.", StringComparison.Ordinal) && value.EndsWith('}'), Is.True,
                $"{section} passes {name} as '{value}', which is a literal, not a configured value, and not a fixed "
                + "setting FixedSettings names.");

            referenced.Add(value["${user_config.".Length..^1]);
        }

        Assert.That(
            referenced.OrderBy(name => name, StringComparer.Ordinal),
            Is.EqualTo(options.OrderBy(name => name, StringComparer.Ordinal)));

        Assert.That(referenced.Distinct(StringComparer.Ordinal).Count(), Is.EqualTo(referenced.Count));

        foreach (var option in options)
        {
            var declared = plugin.RootElement.GetProperty("userConfig").GetProperty(option);

            Assert.That(declared.GetProperty("type").GetString(), Is.EqualTo("string"));

            // Every option is optional, and an omitted default is not the same as "": Claude Code
            // substitutes the empty string either way, and stating it keeps the prompt honest.
            Assert.That(declared.GetProperty("default").GetString(), Is.EqualTo(string.Empty));

            Assert.That(
                string.IsNullOrWhiteSpace(declared.GetProperty("description").GetString()), Is.False,
                $"userConfig option '{option}' has no description; that is what the user reads next to the prompt.");
        }
    }

    /// <summary>
    /// The file-extension mapping is what actually launches the LSP server. Without it the entry is
    /// configuration nothing ever triggers, and the failure is silent — no error, just an agent that
    /// keeps using grep on C#. Razor files are mapped too (D127): Claude Code sends a file to a server
    /// only for an extension the server is mapped to, and without that the C# inside `.razor` and
    /// `.cshtml` gets neither the `LSP` tool nor diagnostics after an edit.
    /// </summary>
    [Test]
    public void TheLspServerIsMappedToCSharpAndRazorFiles()
    {
        var root = FindRepositoryRoot();

        using var plugin = Read(root, PluginPath);

        var mapping = Server(plugin, "lspServers").GetProperty("extensionToLanguage");

        Assert.That(mapping.GetProperty(".cs").GetString(), Is.EqualTo("csharp"));
        Assert.That(mapping.GetProperty(".razor").GetString(), Is.EqualTo("aspnetcorerazor"));
        Assert.That(mapping.GetProperty(".cshtml").GetString(), Is.EqualTo("aspnetcorerazor"));
    }

    /// <summary>
    /// The launch envelope: how long the client waits for the server to start and for an answer, and
    /// how many times it restarts one that crashed — the same in the marketplace plugin and in the
    /// local plugin directory.
    /// </summary>
    /// <remarks>
    /// These are not defaults worth re-deriving later. <c>startupTimeout</c> unset means "wait
    /// forever", which turns a broken install into a session that hangs. <c>requestTimeout</c> is
    /// Claude Code's 60 s by default, under the readiness gate's budget, which would fail exactly the
    /// requests the gate holds while a solution loads; so it sits above that budget (D130).
    /// <c>maxRestarts</c> is a budget the adapter is designed to protect by absorbing Roslyn crashes
    /// itself rather than spending.
    /// </remarks>
    /// <param name="path">The manifest, relative to the repository root.</param>
    [TestCase(PluginPath)]
    [TestCase(LocalPluginPath)]
    public void TheLspServerDeclaresItsLaunchEnvelope(string path)
    {
        var root = FindRepositoryRoot();

        using var plugin = Read(root, path);

        var entry = Server(plugin, "lspServers");

        Assert.That(entry.GetProperty("startupTimeout").GetInt32(), Is.EqualTo(120_000));
        Assert.That(entry.GetProperty("requestTimeout").GetInt32(), Is.EqualTo(150_000));
        Assert.That(
            entry.GetProperty("requestTimeout").GetInt32(),
            Is.GreaterThan(ClaudeRoslynLspOptions.DefaultReadyTimeoutSeconds * 1000),
            "a held request must be answered before Claude Code gives up on it (D130)");
        Assert.That(entry.GetProperty("shutdownTimeout").GetInt32(), Is.EqualTo(10_000));
        Assert.That(entry.GetProperty("restartOnCrash").GetBoolean(), Is.True);
        Assert.That(entry.GetProperty("maxRestarts").GetInt32(), Is.EqualTo(3));
        Assert.That(entry.GetProperty("diagnostics").GetBoolean(), Is.True);
    }

    /// <summary>
    /// The manifest names the skill directory explicitly, because the plugin's source is the
    /// repository root and the default <c>skills/</c> scan would otherwise find nothing.
    /// </summary>
    [Test]
    public void EveryDeclaredSkillPathResolvesToASkill()
    {
        var root = FindRepositoryRoot();

        using var plugin = Read(root, PluginPath);

        var paths = plugin.RootElement.GetProperty("skills")
            .EnumerateArray()
            .Select(path => path.GetString()!)
            .ToList();

        Assert.That(paths, Is.Not.Empty);

        foreach (var path in paths)
        {
            Assert.That(path, Does.StartWith("./").Using(StringComparison.Ordinal));

            var skill = Path.Combine(root, path[2..].Replace('/', Path.DirectorySeparatorChar), "SKILL.md");

            Assert.That(
                File.Exists(skill), Is.True,
                $"{PluginPath} declares the skill path '{path}', which has no SKILL.md. The plugin would "
                + "install with no skill at all.");
        }
    }

    /// <summary>The one server entry in a section, which is <c>roslyn</c> in both.</summary>
    private static JsonElement Server(JsonDocument plugin, string section)
    {
        var servers = plugin.RootElement.GetProperty(section).EnumerateObject().ToList();

        Assert.That(servers, Has.Exactly(1).Items);
        var entry = servers.Single();
        Assert.That(entry.Name, Is.EqualTo("roslyn"));

        return entry.Value;
    }

    /// <summary>
    /// One server's environment block without the settings <see cref="FixedSettings"/> names for its
    /// section — the part both servers must agree on — in declaration order.
    /// </summary>
    private static List<(string Name, string Value)> SharedPairs(JsonDocument plugin, string section) =>
        EnvironmentPairs(Server(plugin, section))
            .Where(pair => !(pair.Name.StartsWith(Prefix, StringComparison.Ordinal)
                && FixedSettings[section].TryGetValue(pair.Name[Prefix.Length..], out var fixedValue)
                && fixedValue == pair.Value))
            .ToList();

    /// <summary>One server's environment block, in declaration order.</summary>
    private static List<(string Name, string Value)> EnvironmentPairs(JsonElement server) =>
        server.GetProperty("env")
            .EnumerateObject()
            .Select(entry => (entry.Name, entry.Value.GetString()!))
            .ToList();

    private static JsonDocument Read(string root, string relativePath)
        => JsonDocument.Parse(File.ReadAllText(Path.Combine(root, relativePath)));

    /// <summary>
    /// The one <c>packages</c> entry of <c>.mcp/server.json</c> that describes the NuGet channel —
    /// the id <c>dnx</c> is given comes from there.
    /// </summary>
    private static JsonElement NuGetPackage(JsonDocument server)
        => server.RootElement.GetProperty("packages")
            .EnumerateArray()
            .Single(package => package.GetProperty("registryType").GetString() == "nuget");

    /// <summary>The version authority: <c>CHANGELOG.md</c>'s first line is a <c># version</c> header.</summary>
    private static string ReadChangelogVersion(string root)
    {
        var first = File.ReadLines(Path.Combine(root, ChangelogPath)).First().Trim();

        Assert.That(first, Does.StartWith("# ").Using(StringComparison.Ordinal));
        return first[2..].Trim();
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, RootMarker)))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new InvalidOperationException($"Could not find {RootMarker} above {AppContext.BaseDirectory}.");
    }
}
