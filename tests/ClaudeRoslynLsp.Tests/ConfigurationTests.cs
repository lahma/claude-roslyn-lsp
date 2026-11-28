using System.Text.Json;

using ClaudeRoslynLsp.Cli;
using ClaudeRoslynLsp.Configuration;

using Microsoft.Extensions.Logging;

using NUnit.Framework;

namespace ClaudeRoslynLsp.Tests;

/// <summary>
/// Covers <see cref="ClaudeRoslynLspOptions.FromEnvironment(Func{string, string?})"/>: every
/// variable's default, the plugin-option precedence, and what a bad value falls back to.
/// </summary>
/// <remarks>
/// <para>
/// Everything goes through the <see cref="Func{T, TResult}"/> overload, so no test mutates the real
/// process environment — which is global, shared with every parallel test, and would make these
/// results depend on execution order.
/// </para>
/// <para>
/// The rule under test throughout is that <b>reading configuration never throws</b>. A typo in a
/// client's environment block must not produce a server that dies at startup, because stdout is the
/// protocol channel in both modes and a dead process has nowhere to explain itself.
/// </para>
/// </remarks>
public class ConfigurationTests
{
    /// <summary>The skill switch (D117): the one place this file spells it.</summary>
    private const string SkillSwitch = "CLAUDE_ROSLYN_LSP_SKILLS";

    /// <summary>The name the Claude Code plugin writes <see cref="SkillSwitch"/> under.</summary>
    private const string PluginSkillSwitch = ClaudeRoslynLspOptions.PluginOptionPrefix + SkillSwitch;

    /// <summary>Values that mean true, and the ones that mean false.</summary>
    public static IEnumerable<object[]> BooleanValues =>
    [
        ["1", true],
        ["true", true],
        ["TRUE", true],
        ["yes", true],
        ["on", true],
        ["0", false],
        ["false", false],
        ["no", false],
        ["off", false],
    ];

    /// <summary>
    /// Every variable the design names, each with a value that differs from that variable's default.
    /// Used to prove the read is complete: a variable nobody reads is a documented knob that silently
    /// does nothing, which is the one configuration bug a user cannot diagnose.
    /// </summary>
    public static IEnumerable<object[]> AllVariables =>
    [
        ["CLAUDE_ROSLYN_LSP_SOLUTION", "/repo/App.slnx"],
        ["CLAUDE_ROSLYN_LSP_ROSLYN_PATH", "/roslyn"],
        ["CLAUDE_ROSLYN_LSP_SERVER_PATH", "/roslyn"],
        ["CLAUDE_ROSLYN_LSP_ROSLYN_VERSION", "5.12.0-1.26426.8"],
        ["CLAUDE_ROSLYN_LSP_SERVER_VERSION", "5.12.0-1.26426.8"],
        ["CLAUDE_ROSLYN_LSP_ROSLYN_ARGS", "fake-roslyn"],
        ["CLAUDE_ROSLYN_LSP_CACHE_DIR", "/cache"],
        ["CLAUDE_ROSLYN_LSP_HOME", "/home"],
        ["CLAUDE_ROSLYN_LSP_OFFLINE", "1"],
        ["CLAUDE_ROSLYN_LSP_TRANSPORT", "stdio"],
        ["CLAUDE_ROSLYN_LSP_READY_TIMEOUT_SECONDS", "30"],
        ["CLAUDE_ROSLYN_LSP_DIAGNOSTICS", "0"],
        ["CLAUDE_ROSLYN_LSP_DIAGNOSTIC_MIN_SEVERITY", "error"],
        ["CLAUDE_ROSLYN_LSP_WORKSPACE_DIAGNOSTICS", "errors"],
        ["CLAUDE_ROSLYN_LSP_FILE_WATCHER", "0"],
        ["CLAUDE_ROSLYN_LSP_SHARE", "0"],
        [SkillSwitch, "0"],
        ["CLAUDE_ROSLYN_LSP_GC", "server"],
        ["CLAUDE_ROSLYN_LSP_GC_CONSERVE", "2"],
        ["CLAUDE_ROSLYN_LSP_IDLE_RECYCLE_MINUTES", "5"],
        ["CLAUDE_ROSLYN_LSP_RECYCLE_GROWTH_FACTOR", "3.5"],
        ["CLAUDE_ROSLYN_LSP_IDLE_SHUTDOWN_MINUTES", "240"],
        ["CLAUDE_ROSLYN_LSP_LOG_LEVEL", "Trace"],
        ["CLAUDE_ROSLYN_LSP_ROSLYN_LOG_LEVEL", "Trace"],
        ["CLAUDE_ROSLYN_LSP_OPTIONS", "{}"],
    ];

    [Test]
    public void AnEmptyEnvironmentProducesEveryDocumentedDefault()
    {
        var options = Read();

        Assert.That(options.Solution, Is.Null);
        Assert.That(options.SolutionVariable, Is.Null);
        Assert.That(options.RoslynPath, Is.Null);
        Assert.That(options.RoslynPathVariable, Is.Null);
        Assert.That(options.RoslynVersion, Is.Null);
        Assert.That(options.RoslynArguments, Is.Null);
        Assert.That(options.CacheDirectory, Is.Null);
        Assert.That(options.Home, Is.Null);
        Assert.That(options.Transport, Is.Null);
        Assert.That(options.DiagnosticMinSeverity, Is.Null);
        Assert.That(options.WorkspaceDiagnostics, Is.Null);
        Assert.That(options.RoslynOptionsJson, Is.Null);
        Assert.That(options.RoslynLogLevel, Is.Null);
        Assert.That(options.GarbageCollector, Is.Null);

        Assert.That(options.Offline, Is.False);
        Assert.That(options.Diagnostics, Is.True);
        Assert.That(options.FileWatcher, Is.True);
        Assert.That(options.Share, Is.True);
        Assert.That(options.ServeSkills, Is.True);
        Assert.That(options.LogLevel, Is.EqualTo(LogLevel.Information));
        Assert.That(options.ReadyTimeoutSeconds, Is.EqualTo(120));

        // The idle policy (D96, D100, D104, D106).
        Assert.That(options.IdleRecycleMinutes, Is.EqualTo(20));
        Assert.That(options.RecycleGrowthFactor, Is.EqualTo(2.0));
        Assert.That(options.IdleShutdownMinutes, Is.EqualTo(0));
        Assert.That(options.GcConserveMemory, Is.EqualTo(7));
        Assert.That(options.GcConserveMemoryVariable, Is.Null);
    }

    [Test]
    public void FromEnvironmentReadsTheRealProcessEnvironmentWithoutThrowing()
    {
        // The no-argument overload is what production calls; it must be exercised at least once,
        // whatever the machine's environment happens to hold.
        var options = ClaudeRoslynLspOptions.FromEnvironment();

        Assert.That(
            options.ReadyTimeoutSeconds,
            Is.InRange(ClaudeRoslynLspOptions.MinReadyTimeoutSeconds, ClaudeRoslynLspOptions.MaxReadyTimeoutSeconds));
    }

    [Test]
    public void ANullVariableSourceIsRejected()
    {
        Assert.Throws<ArgumentNullException>(() => ClaudeRoslynLspOptions.FromEnvironment(null!));
    }

    // ------------------------------------------------------------------ strings

    [Test]
    public void StringValuesAreTrimmed()
    {
        var options = Read(
            ("CLAUDE_ROSLYN_LSP_SOLUTION", "  D:\\repo\\App.slnx  "),
            ("CLAUDE_ROSLYN_LSP_TRANSPORT", " pipe "));

        Assert.That(options.Solution, Is.EqualTo("D:\\repo\\App.slnx"));
        Assert.That(options.Transport, Is.EqualTo("pipe"));
    }

    [TestCase("")]
    [TestCase("   ")]
    [TestCase("\t")]
    public void ABlankValueIsTheSameAsAnUnsetOne(string value)
    {
        // A variable set to the empty string is how a client configuration expresses "not
        // configured"; treating it as a path would make the adapter look for a solution called "".
        var options = Read(
            ("CLAUDE_ROSLYN_LSP_SOLUTION", value),
            ("CLAUDE_ROSLYN_LSP_ROSLYN_PATH", value));

        Assert.That(options.Solution, Is.Null);
        Assert.That(options.SolutionVariable, Is.Null);
        Assert.That(options.RoslynPath, Is.Null);
    }

    /// <summary>
    /// Every documented variable reaches a property, under its plain name and under the plugin
    /// prefix. A knob that is written down and never read is worse than one that does not exist: the
    /// user configures it, nothing happens, and there is no error to look up.
    /// </summary>
    [TestCaseSource(nameof(AllVariables))]
    public void EveryDocumentedVariableIsActuallyRead(string name, string value)
    {
        var unset = Read();

        // The comparisons below mean something only if two reads of one environment are equal, and
        // only if the value was taken rather than rejected: a rejection is a list of its own, and
        // would make the records differ for the wrong reason.
        Assert.That(Read(), Is.EqualTo(unset));
        Assert.That(Read((name, value)).RejectedValues, Is.Empty);

        Assert.That(Read((name, value)), Is.Not.EqualTo(unset));

        // The plugin layer is not a special case for the four options the manifest happens to map
        // today: an option added to the manifest later must not need a code change here to take
        // effect.
        Assert.That(Read((ClaudeRoslynLspOptions.PluginOptionPrefix + name, value)), Is.Not.EqualTo(unset));
    }

    // ------------------------------------------------------------------ aliases

    /// <summary>
    /// The design document names the Roslyn override both ways. The plugin manifest and the smoke
    /// test use the <c>ROSLYN_</c> spelling, so that is canonical — but somebody who followed the
    /// other half of the document must not get a variable that silently does nothing.
    /// </summary>
    [Test]
    public void TheServerPathAliasIsHonouredAndTheCanonicalSpellingWins()
    {
        Assert.That(Read(("CLAUDE_ROSLYN_LSP_SERVER_PATH", "/from-alias")).RoslynPath, Is.EqualTo("/from-alias"));
        Assert.That(Read(("CLAUDE_ROSLYN_LSP_SERVER_VERSION", "1.2.3")).RoslynVersion, Is.EqualTo("1.2.3"));

        var both = Read(
            ("CLAUDE_ROSLYN_LSP_ROSLYN_PATH", "/canonical"),
            ("CLAUDE_ROSLYN_LSP_SERVER_PATH", "/alias"));

        Assert.That(both.RoslynPath, Is.EqualTo("/canonical"));
        Assert.That(both.RoslynPathVariable, Is.EqualTo("CLAUDE_ROSLYN_LSP_ROSLYN_PATH"));
    }

    // ------------------------------------------------------------------ booleans, enums, numbers

    [TestCaseSource(nameof(BooleanValues))]
    public void FlagsAcceptTheDocumentedSpellings(string value, bool expected)
    {
        Assert.That(Read(("CLAUDE_ROSLYN_LSP_OFFLINE", value)).Offline, Is.EqualTo(expected));
        Assert.That(Read(("CLAUDE_ROSLYN_LSP_DIAGNOSTICS", value)).Diagnostics, Is.EqualTo(expected));
        Assert.That(Read(("CLAUDE_ROSLYN_LSP_FILE_WATCHER", value)).FileWatcher, Is.EqualTo(expected));
        Assert.That(Read((SkillSwitch, value)).ServeSkills, Is.EqualTo(expected));
    }

    [TestCase("maybe")]
    [TestCase("2")]
    [TestCase("")]
    public void AnUnrecognisedFlagKeepsItsDefault(string value)
    {
        // Defaults differ, which is the point: an unparsable value must land on the documented
        // default for that flag, not on "false" for all of them.
        Assert.That(Read(("CLAUDE_ROSLYN_LSP_OFFLINE", value)).Offline, Is.False);
        Assert.That(Read(("CLAUDE_ROSLYN_LSP_DIAGNOSTICS", value)).Diagnostics, Is.True);
        Assert.That(Read(("CLAUDE_ROSLYN_LSP_FILE_WATCHER", value)).FileWatcher, Is.True);
        Assert.That(Read((SkillSwitch, value)).ServeSkills, Is.True);
    }

    [TestCase("Debug", LogLevel.Debug)]
    [TestCase("debug", LogLevel.Debug)]
    [TestCase("TRACE", LogLevel.Trace)]
    [TestCase("Warning", LogLevel.Warning)]
    [TestCase("None", LogLevel.None)]
    public void TheLogLevelIsParsedCaseInsensitively(string value, LogLevel expected)
    {
        Assert.That(Read(("CLAUDE_ROSLYN_LSP_LOG_LEVEL", value)).LogLevel, Is.EqualTo(expected));
        Assert.That(Read(("CLAUDE_ROSLYN_LSP_ROSLYN_LOG_LEVEL", value)).RoslynLogLevel, Is.EqualTo(expected));
    }

    [TestCase("42")]
    [TestCase("-1")]
    [TestCase("Verbose")]
    [TestCase("")]
    public void AnUnrecognisedLogLevelFallsBack(string value)
    {
        // Enum.TryParse accepts bare numbers, so "42" would otherwise become a LogLevel of 42 and
        // silently suppress every log line.
        Assert.That(Read(("CLAUDE_ROSLYN_LSP_LOG_LEVEL", value)).LogLevel, Is.EqualTo(LogLevel.Information));

        // Roslyn's level stays null rather than defaulting: the launcher owns that default, and an
        // unset variable must stay distinguishable from a deliberate choice.
        Assert.That(Read(("CLAUDE_ROSLYN_LSP_ROSLYN_LOG_LEVEL", value)).RoslynLogLevel, Is.Null);
    }

    [TestCase("1", 1)]
    [TestCase("30", 30)]
    [TestCase("3600", 3600)]
    public void TheReadinessTimeoutAcceptsItsRange(string value, int expected)
    {
        Assert.That(Read(("CLAUDE_ROSLYN_LSP_READY_TIMEOUT_SECONDS", value)).ReadyTimeoutSeconds, Is.EqualTo(expected));
    }

    [TestCase("0")]
    [TestCase("-5")]
    [TestCase("3601")]
    [TestCase("soon")]
    [TestCase("1e3")]
    public void AnOutOfRangeReadinessTimeoutFallsBackToTheDefault(string value)
    {
        // A zero-second gate would pass every request straight through during load, which is the
        // failure mode the gate exists to prevent - and it would do it silently.
        Assert.That(Read(("CLAUDE_ROSLYN_LSP_READY_TIMEOUT_SECONDS", value)).ReadyTimeoutSeconds, Is.EqualTo(120));
    }

    // ---------------------------------------------------------------------------------------
    // The idle policy (D96, D100, D104, D106)
    // ---------------------------------------------------------------------------------------

    [TestCase("1.2", 1.2)]
    [TestCase("2.5", 2.5)]
    [TestCase("20", 20.0)]
    [TestCase("3e0", 3.0)]
    public void TheGrowthFactorIsADecimalReadWithTheInvariantCulture(string value, double expected)
    {
        Assert.That(Read(("CLAUDE_ROSLYN_LSP_RECYCLE_GROWTH_FACTOR", value)).RecycleGrowthFactor, Is.EqualTo(expected));
    }

    /// <summary>
    /// A comma is not a decimal separator here, whatever the machine's culture says: read as one on a
    /// German box, <c>2,5</c> would be twenty-five and nothing would ever be recycled. And NaN has to
    /// fail the range check, which a pair of comparisons would let through.
    /// </summary>
    [TestCase("2,5")]
    [TestCase("1.1")]
    [TestCase("20.5")]
    [TestCase("NaN")]
    [TestCase("Infinity")]
    [TestCase("-3")]
    [TestCase("twice")]
    public void AnUnusableGrowthFactorFallsBackToTheDefault(string value)
    {
        Assert.That(Read(("CLAUDE_ROSLYN_LSP_RECYCLE_GROWTH_FACTOR", value)).RecycleGrowthFactor, Is.EqualTo(2.0));
    }

    [TestCase("0", 0)]
    [TestCase("1", 1)]
    [TestCase("10080", 10080)]
    public void TheIdleWindowsAcceptZeroToAWeek(string value, int expected)
    {
        Assert.That(Read(("CLAUDE_ROSLYN_LSP_IDLE_RECYCLE_MINUTES", value)).IdleRecycleMinutes, Is.EqualTo(expected));
        Assert.That(Read(("CLAUDE_ROSLYN_LSP_IDLE_SHUTDOWN_MINUTES", value)).IdleShutdownMinutes, Is.EqualTo(expected));
    }

    [TestCase("-1")]
    [TestCase("10081")]
    [TestCase("soon")]
    public void AnOutOfRangeIdleWindowFallsBackToItsOwnDefault(string value)
    {
        // Different defaults, which is the point: the recycle is on by default and the shutdown off.
        Assert.That(Read(("CLAUDE_ROSLYN_LSP_IDLE_RECYCLE_MINUTES", value)).IdleRecycleMinutes, Is.EqualTo(20));
        Assert.That(Read(("CLAUDE_ROSLYN_LSP_IDLE_SHUTDOWN_MINUTES", value)).IdleShutdownMinutes, Is.EqualTo(0));
    }

    [TestCase("0", 0)]
    [TestCase("9", 9)]
    public void TheConserveLevelAcceptsZeroToNineAndSaysWhereItCameFrom(string value, int expected)
    {
        var options = Read(("CLAUDE_ROSLYN_LSP_GC_CONSERVE", value));

        Assert.That(options.GcConserveMemory, Is.EqualTo(expected));
        Assert.That(options.GcConserveMemoryVariable, Is.EqualTo("CLAUDE_ROSLYN_LSP_GC_CONSERVE"));
    }

    /// <summary>An unusable value is the default, and doctor must not credit the variable with it.</summary>
    [TestCase("10")]
    [TestCase("-1")]
    [TestCase("high")]
    public void AnUnusableConserveLevelFallsBackAndNamesNoSource(string value)
    {
        var options = Read(("CLAUDE_ROSLYN_LSP_GC_CONSERVE", value));

        Assert.That(options.GcConserveMemory, Is.EqualTo(ClaudeRoslynLspOptions.DefaultGcConserveMemory));
        Assert.That(options.GcConserveMemoryVariable, Is.Null);
    }

    [Test]
    public void TheConserveLevelGoesThroughThePluginLayerToo()
    {
        var options = Read(
            ("CLAUDE_PLUGIN_OPTION_CLAUDE_ROSLYN_LSP_GC_CONSERVE", "1"),
            ("CLAUDE_ROSLYN_LSP_GC_CONSERVE", "8"));

        Assert.That(options.GcConserveMemory, Is.EqualTo(1));
        Assert.That(options.GcConserveMemoryVariable, Is.EqualTo("CLAUDE_PLUGIN_OPTION_CLAUDE_ROSLYN_LSP_GC_CONSERVE"));
    }


    // ---------------------------------------------------------------------------------------
    // The plugin-option layer
    // ---------------------------------------------------------------------------------------

    /// <summary>
    /// A Claude Code plugin substitutes an option the user never filled in as the <b>empty string</b>
    /// rather than omitting it, so an option mapped straight onto <c>CLAUDE_ROSLYN_LSP_SOLUTION</c>
    /// would set that variable to <c>""</c> in the child process and shadow a value the user already
    /// had. Blank from the plugin layer therefore means <em>absent</em>, and the plain variable still
    /// wins the day. This is sonarqube-mcp issue #1, adopted rather than re-learned.
    /// </summary>
    [TestCase("")]
    [TestCase("   ")]
    public void AnEmptyPluginOptionDoesNotShadowTheAmbientVariable(string pluginValue)
    {
        var options = Read(
            ("CLAUDE_PLUGIN_OPTION_CLAUDE_ROSLYN_LSP_SOLUTION", pluginValue),
            ("CLAUDE_PLUGIN_OPTION_CLAUDE_ROSLYN_LSP_ROSLYN_PATH", pluginValue),
            ("CLAUDE_PLUGIN_OPTION_CLAUDE_ROSLYN_LSP_ROSLYN_VERSION", pluginValue),
            ("CLAUDE_PLUGIN_OPTION_CLAUDE_ROSLYN_LSP_LOG_LEVEL", pluginValue),
            ("CLAUDE_ROSLYN_LSP_SOLUTION", "/ambient/App.slnx"),
            ("CLAUDE_ROSLYN_LSP_ROSLYN_PATH", "/ambient/roslyn"),
            ("CLAUDE_ROSLYN_LSP_ROSLYN_VERSION", "9.9.9"),
            ("CLAUDE_ROSLYN_LSP_LOG_LEVEL", "Debug"));

        Assert.That(options.Solution, Is.EqualTo("/ambient/App.slnx"));
        Assert.That(options.SolutionVariable, Is.EqualTo("CLAUDE_ROSLYN_LSP_SOLUTION"));
        Assert.That(options.RoslynPath, Is.EqualTo("/ambient/roslyn"));
        Assert.That(options.RoslynVersion, Is.EqualTo("9.9.9"));
        Assert.That(options.LogLevel, Is.EqualTo(LogLevel.Debug));
    }

    /// <summary>A filled-in option is the point of the prompt, so it wins over the environment.</summary>
    [Test]
    public void AConfiguredPluginOptionWinsOverTheAmbientVariable()
    {
        var options = Read(
            ("CLAUDE_PLUGIN_OPTION_CLAUDE_ROSLYN_LSP_SOLUTION", "/plugin/App.slnx"),
            ("CLAUDE_PLUGIN_OPTION_CLAUDE_ROSLYN_LSP_LOG_LEVEL", "Trace"),
            ("CLAUDE_ROSLYN_LSP_SOLUTION", "/ambient/App.slnx"),
            ("CLAUDE_ROSLYN_LSP_LOG_LEVEL", "Debug"));

        Assert.That(options.Solution, Is.EqualTo("/plugin/App.slnx"));
        Assert.That(options.SolutionVariable, Is.EqualTo("CLAUDE_PLUGIN_OPTION_CLAUDE_ROSLYN_LSP_SOLUTION"));
        Assert.That(options.LogLevel, Is.EqualTo(LogLevel.Trace));
    }

    /// <summary>
    /// The precedence applies to the parsed readers too, not only the string ones — otherwise a
    /// plugin option for a flag or a number would be a prompt whose answer is thrown away.
    /// </summary>
    [Test]
    public void ThePluginLayerCoversFlagsAndNumbersAsWell()
    {
        var options = Read(
            ("CLAUDE_PLUGIN_OPTION_CLAUDE_ROSLYN_LSP_DIAGNOSTICS", "0"),
            ("CLAUDE_PLUGIN_OPTION_CLAUDE_ROSLYN_LSP_READY_TIMEOUT_SECONDS", "30"),
            ("CLAUDE_ROSLYN_LSP_DIAGNOSTICS", "1"),
            ("CLAUDE_ROSLYN_LSP_READY_TIMEOUT_SECONDS", "90"));

        Assert.That(options.Diagnostics, Is.False);
        Assert.That(options.ReadyTimeoutSeconds, Is.EqualTo(30));
    }

    /// <summary>
    /// D117: the Claude Code plugin fixes <c>off</c> under the prefixed name, because it installs the
    /// same file as a plugin skill. The prefixed name is read first, so the plugin's answer wins over
    /// whatever the user's environment says — and a blank one is absent here as everywhere else.
    /// </summary>
    [Test]
    public void ThePluginsFixedSkillSettingWinsOverTheAmbientOne()
    {
        Assert.That(
            Read((PluginSkillSwitch, "off"), (SkillSwitch, "on")).ServeSkills,
            Is.False);
        Assert.That(
            Read((PluginSkillSwitch, ""), (SkillSwitch, "off")).ServeSkills,
            Is.False,
            "A blank plugin value is absent, so the ambient one decides.");
    }

    /// <summary>The plugin sets this one from <c>${CLAUDE_PLUGIN_DATA}</c>, unprefixed and by design.</summary>
    [Test]
    public void TheHomeDirectoryIsReadFromThePlainVariable()
    {
        Assert.That(Read(("CLAUDE_ROSLYN_LSP_HOME", "/plugin/data")).Home, Is.EqualTo("/plugin/data"));
    }

    // ---------------------------------------------------------------------------------------
    // Rejected values (D10)
    // ---------------------------------------------------------------------------------------

    /// <summary>
    /// A value of every parsed variable that it cannot use, with what the variable takes and what is
    /// used instead: a number that does not parse and one out of range, a decimal written with a
    /// comma, each flag and both log levels.
    /// </summary>
    public static IEnumerable<object[]> UnusableValues =>
    [
        ["CLAUDE_ROSLYN_LSP_READY_TIMEOUT_SECONDS", "2m", "a whole number from 1 to 3600", "the default (120)"],
        ["CLAUDE_ROSLYN_LSP_READY_TIMEOUT_SECONDS", "7200", "a whole number from 1 to 3600", "the default (120)"],
        ["CLAUDE_ROSLYN_LSP_IDLE_RECYCLE_MINUTES", "-1", "a whole number from 0 to 10080", "the default (20)"],
        ["CLAUDE_ROSLYN_LSP_IDLE_SHUTDOWN_MINUTES", "soon", "a whole number from 0 to 10080", "the default (0)"],
        ["CLAUDE_ROSLYN_LSP_GC_CONSERVE", "10", "a whole number from 0 to 9", "the default (7)"],
        ["CLAUDE_ROSLYN_LSP_RECYCLE_GROWTH_FACTOR", "2,5", "a number from 1.2 to 20 written with a decimal point", "the default (2)"],
        ["CLAUDE_ROSLYN_LSP_RECYCLE_GROWTH_FACTOR", "NaN", "a number from 1.2 to 20 written with a decimal point", "the default (2)"],
        ["CLAUDE_ROSLYN_LSP_OFFLINE", "maybe", "one of 1, true, yes, on, 0, false, no or off", "the default (off)"],
        ["CLAUDE_ROSLYN_LSP_DIAGNOSTICS", "2", "one of 1, true, yes, on, 0, false, no or off", "the default (on)"],
        ["CLAUDE_ROSLYN_LSP_FILE_WATCHER", "enabled", "one of 1, true, yes, on, 0, false, no or off", "the default (on)"],
        ["CLAUDE_ROSLYN_LSP_SHARE", "sometimes", "one of 1, true, yes, on, 0, false, no or off", "the default (on)"],
        [SkillSwitch, "disabled", "one of 1, true, yes, on, 0, false, no or off", "the default (on)"],
        ["CLAUDE_ROSLYN_LSP_LOG_LEVEL", "Verbose", "one of Trace, Debug, Information, Warning, Error, Critical or None", "the default (Information)"],
        ["CLAUDE_ROSLYN_LSP_ROSLYN_LOG_LEVEL", "42", "one of Trace, Debug, Information, Warning, Error, Critical or None", "Roslyn's default level (Warning)"],
    ];

    /// <summary>
    /// A value that falls back is recorded with the variable it came from, what that variable takes
    /// and what is used instead, so the fallback can be reported rather than leave no trace.
    /// </summary>
    [TestCaseSource(nameof(UnusableValues))]
    public void AValueThatFallsBackIsRecorded(string variable, string value, string expected, string fallback)
    {
        var rejected = Read((variable, value)).RejectedValues;

        Assert.That(rejected, Is.EqualTo(new[] { new RejectedValue(variable, value, expected, fallback) }));
        Assert.That(
            rejected[0].Message,
            Is.EqualTo($"{variable} was set to '{value}', which is not {expected}; it was ignored, and {fallback} is used instead."));
    }

    /// <summary>
    /// The plugin's value is read first, so it is the one that was rejected and the one to change.
    /// The plain variable underneath is not consulted, as for any value the plugin supplies.
    /// </summary>
    [Test]
    public void ARejectedPluginOptionIsNamedByThePluginsVariable()
    {
        var options = Read(
            ("CLAUDE_PLUGIN_OPTION_CLAUDE_ROSLYN_LSP_READY_TIMEOUT_SECONDS", "soon"),
            ("CLAUDE_ROSLYN_LSP_READY_TIMEOUT_SECONDS", "30"));

        Assert.That(options.ReadyTimeoutSeconds, Is.EqualTo(120));
        Assert.That(
            options.RejectedValues.Select(rejected => rejected.Variable),
            Is.EqualTo(["CLAUDE_PLUGIN_OPTION_CLAUDE_ROSLYN_LSP_READY_TIMEOUT_SECONDS"]));
    }

    /// <summary>Blank is how a client configuration says "not configured": unset, not rejected.</summary>
    [Test]
    public void ABlankOrUsableValueIsNotRejected()
    {
        var options = Read(
            ("CLAUDE_ROSLYN_LSP_OFFLINE", ""),
            ("CLAUDE_ROSLYN_LSP_READY_TIMEOUT_SECONDS", "   "),
            (ClaudeRoslynLspOptions.PluginOptionPrefix + "CLAUDE_ROSLYN_LSP_LOG_LEVEL", ""),
            ("CLAUDE_ROSLYN_LSP_LOG_LEVEL", "debug"),
            ("CLAUDE_ROSLYN_LSP_RECYCLE_GROWTH_FACTOR", "3e0"));

        Assert.That(options.RejectedValues, Is.Empty);
    }

    [Test]
    public void EveryRejectedValueIsRecordedInTheOrderTheyAreRead()
    {
        var options = Read(
            ("CLAUDE_ROSLYN_LSP_LOG_LEVEL", "loud"),
            ("CLAUDE_ROSLYN_LSP_OFFLINE", "maybe"),
            ("CLAUDE_ROSLYN_LSP_GC_CONSERVE", "high"));

        Assert.That(
            options.RejectedValues.Select(rejected => rejected.Variable),
            Is.EqualTo(["CLAUDE_ROSLYN_LSP_GC_CONSERVE", "CLAUDE_ROSLYN_LSP_OFFLINE", "CLAUDE_ROSLYN_LSP_LOG_LEVEL"]));
    }

    /// <summary>What each verb does with them as soon as its logger exists: one warning apiece.</summary>
    [Test]
    public void EachRejectedValueIsLoggedAsOneWarning()
    {
        var options = Read(("CLAUDE_ROSLYN_LSP_OFFLINE", "maybe"), ("CLAUDE_ROSLYN_LSP_LOG_LEVEL", "loud"));
        var logger = new RecordingLogger();

        RejectedValue.Report(logger, options.RejectedValues);

        Assert.That(
            logger.Records,
            Is.EqualTo(options.RejectedValues.Select(rejected => (LogLevel.Warning, rejected.Message))));
    }

    /// <summary><c>doctor</c>'s Configuration section, as text and as <c>--json</c>.</summary>
    [Test]
    public void DoctorListsEveryRejectedValue()
    {
        var options = Read(
            ("CLAUDE_ROSLYN_LSP_READY_TIMEOUT_SECONDS", "7200"),
            (ClaudeRoslynLspOptions.PluginOptionPrefix + "CLAUDE_ROSLYN_LSP_SHARE", "sometimes"));

        Assert.That(
            DoctorCommand.ConfigurationLines(options),
            Is.EqualTo(options.RejectedValues.Select(rejected => ("rejected", rejected.Message))));

        var json = WriteRejectedValues(options);

        Assert.That(json.GetArrayLength(), Is.EqualTo(2));

        foreach (var (element, rejected) in json.EnumerateArray().Zip(options.RejectedValues))
        {
            Assert.That(element.GetProperty("variable").GetString(), Is.EqualTo(rejected.Variable));
            Assert.That(element.GetProperty("value").GetString(), Is.EqualTo(rejected.Value));
            Assert.That(element.GetProperty("expected").GetString(), Is.EqualTo(rejected.Expected));
            Assert.That(element.GetProperty("fallback").GetString(), Is.EqualTo(rejected.Fallback));
            Assert.That(element.GetProperty("message").GetString(), Is.EqualTo(rejected.Message));
        }

        Assert.That(
            json[1].GetProperty("variable").GetString(),
            Is.EqualTo("CLAUDE_PLUGIN_OPTION_CLAUDE_ROSLYN_LSP_SHARE"));
    }

    /// <summary>A report that says nothing about configuration could mean it was never checked.</summary>
    [Test]
    public void DoctorSaysSoWhenNothingWasRejected()
    {
        var options = Read(("CLAUDE_ROSLYN_LSP_READY_TIMEOUT_SECONDS", "30"));

        Assert.That(DoctorCommand.ConfigurationLines(options).Select(line => line.Label), Is.EqualTo(["rejected values"]));
        Assert.That(DoctorCommand.ConfigurationLines(options)[0].Value, Does.StartWith("none").Using(StringComparison.Ordinal));
        Assert.That(WriteRejectedValues(options).GetArrayLength(), Is.EqualTo(0));
    }

    /// <summary>Renders <c>doctor</c>'s <c>rejectedValues</c> member alone and returns the array.</summary>
    private static JsonElement WriteRejectedValues(ClaudeRoslynLspOptions options)
    {
        using var buffer = new MemoryStream();

        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            DoctorCommand.WriteRejectedValues(writer, options);
            writer.WriteEndObject();
        }

        using var document = JsonDocument.Parse(buffer.ToArray());

        return document.RootElement.GetProperty("rejectedValues").Clone();
    }

    /// <summary>Builds a variable source from the pairs a test cares about; everything else is unset.</summary>
    private static ClaudeRoslynLspOptions Read(params (string Name, string Value)[] variables)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var (name, value) in variables)
        {
            map[name] = value;
        }

        return ClaudeRoslynLspOptions.FromEnvironment(name => map.TryGetValue(name, out var value) ? value : null);
    }

    /// <summary>Keeps the level and the formatted text of every record logged through it.</summary>
    private sealed class RecordingLogger : ILogger
    {
        internal List<(LogLevel Level, string Text)> Records { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            ArgumentNullException.ThrowIfNull(formatter);
            Records.Add((logLevel, formatter(state, exception)));
        }
    }
}
