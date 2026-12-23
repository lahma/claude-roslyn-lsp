using System.ComponentModel;
using System.Text;
using System.Text.Json;

using ClaudeRoslynLsp.Adapter.Recycling;
using ClaudeRoslynLsp.Adapter.Sharing;
using ClaudeRoslynLsp.Cli;

using Microsoft.Extensions.Logging.Abstractions;

using NUnit.Framework;

namespace ClaudeRoslynLsp.Tests;

/// <summary>
/// <c>doctor</c>'s "Shared engines" section: what it says about every host on the machine, in both
/// forms, and that it deletes nothing unless asked (D94, D103, D107).
/// </summary>
/// <remarks>
/// Against a real session directory with a scripted process sampler, which is the whole reason the
/// section is its own class: the rest of <c>doctor</c> launches a real Roslyn.
/// </remarks>
public class SharedEngineReportTests
{
    private const long Megabyte = 1024 * 1024;

    private static readonly DateTimeOffset Now = new(2026, 10, 19, 16, 0, 0, TimeSpan.Zero);

    /// <summary>
    /// A session file naming a process <c>doctor</c> may not look at is reported, not crashed on —
    /// and <c>--fix</c> leaves it, because a check that cannot judge must not delete (finding 1).
    /// </summary>
    [Test]
    public void TheReportSurvivesAProcessItCannotLookAt()
    {
        const int Denied = int.MaxValue - 11;

        using var home = TempWorkspace.Create("doctor-denied");
        var registry = new SessionRegistry(
            Path.Combine(home.Root, SessionRegistry.DirectoryName),
            NullLogger.Instance,
            static pid => pid == Denied ? throw new Win32Exception(5, "Access is denied.") : true,
            sweepLocks: false,
            pidNamespace: null);

        var key = SessionRegistry.KeyFor("/w/Service/Service.slnx");

        registry.Write(key, new SharedSession(
            Denied,
            ServerVersion.Value,
            SharedSession.PipeTransport,
            "claude-roslyn-lsp-share-service",
            "/w/Service/Service.slnx",
            Now.AddHours(-1)));

        var report = SharedEngineReport.Gather(registry, sharingEnabled: true, fix: true, static _ => null, machine: null, lowMemoryMinutes: 5);

        Assert.That(report.Entries, Has.Exactly(1).Items);
        var entry = report.Entries.Single();

        Assert.That(entry.Report.Alive, Is.True);
        Assert.That(report.Stale.Sessions, Is.EqualTo(0));
        Assert.That(File.Exists(registry.FileFor(key)), Is.True);
    }

    [Test]
    public void TheJsonCarriesWhatEachLiveHostsRoslynHoldsAndATotal()
    {
        using var home = TempWorkspace.Create("doctor-shared");
        var registry = SessionRegistry.ForHome(home.Root, NullLogger.Instance);

        var live = SessionRegistry.KeyFor("/w/Live/Live.slnx");
        var dead = SessionRegistry.KeyFor("/w/Dead/Dead.slnx");

        registry.Write(live, new SharedSession(
            Environment.ProcessId,
            ServerVersion.Value,
            SharedSession.PipeTransport,
            "claude-roslyn-lsp-share-live",
            "/w/Live/Live.slnx",
            Now.AddHours(-3),
            RoslynProcessId: 4242,
            State: "dormant",
            LastActivityAt: Now.AddMinutes(-47),
            BaselineMegabytes: 410,
            Recycles: 2,
            LastRecycleAt: Now.AddMinutes(-27),
            AttachedClients: 1,
            LastRecycleReason: BackendStatus.LowMemoryReason));

        registry.Write(dead, new SharedSession(
            int.MaxValue - 7,
            ServerVersion.Value,
            SharedSession.PipeTransport,
            "claude-roslyn-lsp-share-dead",
            "/w/Dead/Dead.slnx",
            Now.AddDays(-2)));

        var report = SharedEngineReport.Gather(
            registry,
            sharingEnabled: true,
            fix: false,
            pid => pid == 4242 ? new BackendMemorySample(300 * Megabyte, 700 * Megabyte) : null,
            new MachineMemory(31000 * Megabyte, 32000 * Megabyte, 28800 * Megabyte),
            lowMemoryMinutes: 5);

        using var json = Render(report);
        var sharing = json.RootElement.GetProperty("sharing");

        var session = sharing.GetProperty("sessions").EnumerateArray()
            .Single(x => x.GetProperty("key").GetString() == live);

        Assert.That(session.GetProperty("usable").GetBoolean(), Is.True);
        Assert.That(session.GetProperty("roslynProcessId").GetInt32(), Is.EqualTo(4242));
        Assert.That(session.GetProperty("state").GetString(), Is.EqualTo("dormant"));
        Assert.That(session.GetProperty("idleMinutes").GetInt32(), Is.EqualTo(47));
        Assert.That(session.GetProperty("baselineMegabytes").GetInt32(), Is.EqualTo(410));
        Assert.That(session.GetProperty("recycles").GetInt32(), Is.EqualTo(2));
        Assert.That(session.GetProperty("lastRecycleReason").GetString(), Is.EqualTo("lowMemory"));
        Assert.That(session.GetProperty("attachedClients").GetInt32(), Is.EqualTo(1));
        Assert.That(session.GetProperty("roslyn").GetProperty("workingSetBytes").GetInt64(), Is.EqualTo(300 * Megabyte));
        Assert.That(session.GetProperty("roslyn").GetProperty("privateBytes").GetInt64(), Is.EqualTo(700 * Megabyte));

        // The stale one is listed, not measured: the process it names has gone.
        var stale = sharing.GetProperty("sessions").EnumerateArray()
            .Single(x => x.GetProperty("key").GetString() == dead);

        Assert.That(stale.GetProperty("usable").GetBoolean(), Is.False);
        Assert.That(stale.TryGetProperty("roslyn", out _), Is.False);

        var totals = sharing.GetProperty("totals");

        Assert.That(totals.GetProperty("liveHosts").GetInt32(), Is.EqualTo(1));
        Assert.That(totals.GetProperty("roslynWorkingSetBytes").GetInt64(), Is.EqualTo(300 * Megabyte));
        Assert.That(totals.GetProperty("roslynPrivateBytes").GetInt64(), Is.EqualTo(700 * Megabyte));

        var machine = sharing.GetProperty("machineMemory");

        Assert.That(machine.GetProperty("freeBytes").GetInt64(), Is.EqualTo(1000 * Megabyte));
        Assert.That(machine.GetProperty("totalBytes").GetInt64(), Is.EqualTo(32000 * Megabyte));
        Assert.That(machine.GetProperty("short").GetBoolean(), Is.True);
        Assert.That(machine.GetProperty("lowMemoryShutdownMinutes").GetInt32(), Is.EqualTo(5));

        // Counted, and still there: plain doctor deletes nothing (D94).
        Assert.That(sharing.GetProperty("stale").GetProperty("sessions").GetInt32(), Is.EqualTo(1));
        Assert.That(File.Exists(registry.FileFor(dead)), Is.True);

        Assert.That(
            sharing.GetProperty("note").GetString()!,
            Contains.Substring("CLAUDE_ROSLYN_LSP_SHARE=off").Using(StringComparison.Ordinal));
    }

    [Test]
    public void TheTextNamesTheRoslynMemoryTheStateAndTheTotal()
    {
        using var home = TempWorkspace.Create("doctor-shared-text");
        var registry = SessionRegistry.ForHome(home.Root, NullLogger.Instance);
        var key = SessionRegistry.KeyFor("/w/Live/Live.slnx");

        registry.Write(key, new SharedSession(
            Environment.ProcessId,
            ServerVersion.Value,
            SharedSession.PipeTransport,
            "claude-roslyn-lsp-share-live",
            "/w/Live/Live.slnx",
            Now.AddHours(-1),
            RoslynProcessId: 4242,
            State: "running",
            LastActivityAt: Now.AddMinutes(-5),
            BaselineMegabytes: 410,
            AttachedClients: 0));

        var report = SharedEngineReport.Gather(
            registry,
            sharingEnabled: true,
            fix: false,
            _ => new BackendMemorySample(820 * Megabyte, 1100 * Megabyte),
            machine: null,
            lowMemoryMinutes: 5);

        var lines = report.Lines(Now);

        Assert.That(lines, Has.Exactly(1).Matches<(string Label, string Value)>(line => line.Label.Trim() == "roslyn"));
        var roslyn = lines.Single(line => line.Label.Trim() == "roslyn").Value;

        Assert.That(roslyn, Contains.Substring("pid 4242").Using(StringComparison.Ordinal));
        Assert.That(roslyn, Contains.Substring("820 MB working set, 1100 MB private").Using(StringComparison.Ordinal));
        Assert.That(roslyn, Contains.Substring("running").Using(StringComparison.Ordinal));
        Assert.That(roslyn, Contains.Substring("last used 5 min ago").Using(StringComparison.Ordinal));
        Assert.That(roslyn, Contains.Substring("baseline 410 MB").Using(StringComparison.Ordinal));

        Assert.That(lines, Has.Exactly(1).Matches<(string Label, string Value)>(line => line.Label == "total"));
        var total = lines.Single(line => line.Label == "total").Value;
        Assert.That(total, Contains.Substring("1 live host(s)").Using(StringComparison.Ordinal));

        Assert.That(lines, Has.Some.Matches<(string Label, string Value)>(line => line.Label == "not listed"));
    }

    /// <summary>
    /// D134: the text says why a host's Roslyn was last stopped, in words for each rule, and nothing about
    /// a reason a file from another build does not give.
    /// </summary>
    [TestCase("lowMemory", "2 recycle(s) (the last 27 min ago because the machine was short of memory)")]
    [TestCase("growth", "2 recycle(s) (the last 27 min ago because it had grown)")]
    [TestCase("idleShutdown", "2 recycle(s) (the last 27 min ago because nothing had used it (CLAUDE_ROSLYN_LSP_IDLE_SHUTDOWN_MINUTES))")]
    [TestCase(null, "2 recycle(s) (the last 27 min ago)")]
    public void TheTextSaysWhyAHostWasLastRecycled(string? reason, string expected)
    {
        using var home = TempWorkspace.Create("doctor-shared-reason");
        var registry = SessionRegistry.ForHome(home.Root, NullLogger.Instance);

        registry.Write(SessionRegistry.KeyFor("/w/Live/Live.slnx"), new SharedSession(
            Environment.ProcessId,
            ServerVersion.Value,
            SharedSession.PipeTransport,
            "claude-roslyn-lsp-share-live",
            "/w/Live/Live.slnx",
            Now.AddHours(-3),
            State: "dormant",
            Recycles: 2,
            LastRecycleAt: Now.AddMinutes(-27),
            LastRecycleReason: reason));

        var lines = SharedEngineReport
            .Gather(registry, sharingEnabled: true, fix: false, static _ => null, machine: null, lowMemoryMinutes: 5)
            .Lines(Now);

        Assert.That(
            lines.Single(line => line.Label.Trim() == "roslyn").Value,
            Contains.Substring(expected + ",").Using(StringComparison.Ordinal));
        Assert.That(lines, Has.None.Matches<(string Label, string Value)>(line => line.Label == "machine memory"));
    }

    /// <summary>D134: what the machine has left, and what that means for an idle Roslyn.</summary>
    [TestCase(16000, 5, "16000 of 32000 MB free (50%), not short")]
    [TestCase(31000, 5, "1000 of 32000 MB free (3%), short: a Roslyn nothing has used for 5 min is shut down")]
    [TestCase(31000, 0, "1000 of 32000 MB free (3%), short; CLAUDE_ROSLYN_LSP_LOW_MEMORY_SHUTDOWN_MINUTES=0")]
    public void TheTextSaysWhetherTheMachineIsShortOfMemory(int loadMegabytes, int minutes, string expected)
    {
        using var home = TempWorkspace.Create("doctor-shared-machine");

        var lines = SharedEngineReport
            .Gather(
                SessionRegistry.ForHome(home.Root, NullLogger.Instance),
                sharingEnabled: true,
                fix: false,
                static _ => null,
                new MachineMemory(loadMegabytes * Megabyte, 32000 * Megabyte, 28800 * Megabyte),
                minutes)
            .Lines(Now);

        Assert.That(
            lines.Single(line => line.Label == "machine memory").Value,
            Does.StartWith(expected).Using(StringComparison.Ordinal));
    }

    /// <summary><c>doctor --fix</c> sweeps first, so the listing is what stayed (D103).</summary>
    [Test]
    public void FixSweepsBeforeListing()
    {
        using var home = TempWorkspace.Create("doctor-shared-fix");
        var registry = SessionRegistry.ForHome(home.Root, NullLogger.Instance);
        var dead = SessionRegistry.KeyFor("/w/Dead/Dead.slnx");

        registry.Write(dead, new SharedSession(
            int.MaxValue - 7,
            ServerVersion.Value,
            SharedSession.PipeTransport,
            "claude-roslyn-lsp-share-dead",
            "/w/Dead/Dead.slnx",
            Now.AddDays(-2)));

        var report = SharedEngineReport.Gather(registry, sharingEnabled: true, fix: true, static _ => null, machine: null, lowMemoryMinutes: 5);

        Assert.That(report.Entries, Is.Empty);
        Assert.That(report.Stale.Sessions, Is.EqualTo(1));
        Assert.That(File.Exists(registry.FileFor(dead)), Is.False);

        using var json = Render(report);
        Assert.That(json.RootElement.GetProperty("sharing").GetProperty("removed").GetProperty("sessions").GetInt32(), Is.EqualTo(1));
    }

    private static JsonDocument Render(SharedEngineReport report)
    {
        using var buffer = new MemoryStream();

        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            report.WriteJson(writer, Now);
            writer.WriteEndObject();
        }

        return JsonDocument.Parse(Encoding.UTF8.GetString(buffer.ToArray()));
    }
}
