using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;

using ClaudeRoslynLsp.Adapter;

using NUnit.Framework;

namespace ClaudeRoslynLsp.Tests.Live;

/// <summary>
/// Writes a rename into files behind the server's back, as an agent's own <c>Edit</c> tool or a shell
/// would, and waits until the watcher has the operating system's event for each file (D129).
/// </summary>
/// <remarks>
/// <para>
/// <b>The wait is for the operating system, not for Roslyn.</b> What D129 promises is that an event
/// the watcher already has reaches Roslyn's workspace before the next tool asks anything; an event the
/// operating system has not delivered yet cannot be handed over by anybody. So a test that wrote and
/// asked in the same microsecond would be measuring the kernel's delivery, and pass or fail with the
/// machine. Waiting for <see cref="FileWatchBridge.ChangeObserved"/> removes that, and adds nothing
/// that would rescue the behaviour before D129: the event then sat in the bridge's 200 ms batch and
/// another 200 ms in Roslyn's (C80), while the tool asked at once.
/// </para>
/// <para>
/// Only an event observed after the write began counts — not after it returned, because the operating
/// system can deliver the event while the call that wrote the file is still closing it. A late
/// duplicate from the previous round can therefore stand in for this one, and that is harmless: the
/// tool asks only after the write has returned, and the hand-over reads the file as it is then.
/// </para>
/// <para>
/// <b>An event for a document that is open counts too</b> (<see cref="FileWatchBridge.OpenDocumentChangedOnDisk"/>).
/// A tool's file pull opens a document and closes it with a notification nobody waits for, so a write
/// straight after it can find the document still open at the host. The watcher then has the event, and
/// does not post it (D56), and nothing is lost: the close makes Roslyn read the disk again, and the next
/// pull opens the file with what is on it. Waiting for <see cref="FileWatchBridge.ChangeObserved"/> alone
/// waited out its patience for an event that had come.
/// </para>
/// </remarks>
internal sealed class OutsideEdit : IDisposable
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private readonly FileWatchBridge _bridge;
    private readonly ConcurrentDictionary<string, long> _observed = new(PathComparer);
    private readonly SemaphoreSlim _signal = new(0);

    /// <summary>Starts recording what the bridge's watcher delivers.</summary>
    /// <param name="bridge">The bridge Roslyn's watchers were registered with: the owner's.</param>
    internal OutsideEdit(FileWatchBridge bridge)
    {
        _bridge = bridge;
        _bridge.ChangeObserved += OnObserved;
        _bridge.OpenDocumentChangedOnDisk += OnObservedOpen;
    }

    /// <summary>How the file system compares paths, so a drive letter spelled differently still matches.</summary>
    private static StringComparer PathComparer =>
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    /// <summary>
    /// Replaces <paramref name="from"/> with <paramref name="to"/> in each file, in place, and waits
    /// until the watcher has delivered an event for each one since its write began.
    /// </summary>
    /// <remarks>
    /// The bytes are kept as they were — a byte order mark decodes to U+FEFF and is encoded back, and
    /// line endings are untouched — so the only change is the rename, as with an agent's edit.
    /// </remarks>
    /// <param name="paths">The files, as full paths.</param>
    /// <param name="from">The text to replace; each file must contain it.</param>
    /// <param name="to">What replaces it.</param>
    /// <param name="cancellationToken">The test's cancellation.</param>
    /// <returns>How long after the last write began the watcher had every event.</returns>
    internal async Task<TimeSpan> RenameAsync(
        IReadOnlyList<string> paths,
        string from,
        string to,
        CancellationToken cancellationToken)
    {
        var written = new Dictionary<string, long>(PathComparer);

        foreach (var path in paths)
        {
            var text = Encoding.UTF8.GetString(await File.ReadAllBytesAsync(path, cancellationToken));

            Assert.That(text, Contains.Substring(from).Using(StringComparison.Ordinal), $"{path} has no '{from}' to rename");

            // Stamped before the write, because the operating system reports a write as it happens: the
            // event can be delivered before the call that made it has returned.
            written[Path.GetFullPath(path)] = Stopwatch.GetTimestamp();
            await File.WriteAllTextAsync(path, text.Replace(from, to, StringComparison.Ordinal), cancellationToken);
        }

        var waiting = Stopwatch.StartNew();

        while (!written.All(entry => _observed.TryGetValue(entry.Key, out var at) && at > entry.Value))
        {
            var remaining = Patience - waiting.Elapsed;

            if (remaining <= TimeSpan.Zero || !await _signal.WaitAsync(remaining, cancellationToken))
            {
                Assert.Fail($"The watcher did not deliver an event for every rewritten file within {Patience.TotalSeconds:0} s.");
            }
        }

        // From the last write to the last delivery, measured where each happened rather than where
        // this loop noticed.
        return Stopwatch.GetElapsedTime(written.Values.Max(), written.Keys.Max(key => _observed[key]));
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _bridge.ChangeObserved -= OnObserved;
        _bridge.OpenDocumentChangedOnDisk -= OnObservedOpen;
        _signal.Dispose();
    }

    private void OnObserved(string uri, int changeType) => Observe(uri);

    private void OnObservedOpen(string uri) => Observe(uri);

    private void Observe(string uri)
    {
        if (!Uri.TryCreate(uri, UriKind.Absolute, out var parsed) || !parsed.IsFile)
        {
            return;
        }

        _observed[Path.GetFullPath(parsed.LocalPath)] = Stopwatch.GetTimestamp();

        try
        {
            _signal.Release();
        }
        catch (ObjectDisposedException)
        {
            // An event already on its way when the test let go: on the watcher's thread, where a throw
            // would take the test process down.
        }
    }
}
