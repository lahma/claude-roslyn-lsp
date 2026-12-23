namespace ClaudeRoslynLsp.Adapter.Recycling;

/// <summary>
/// How much of the machine's physical memory is in use, and from where on the .NET runtime calls that
/// a high load (D134).
/// </summary>
/// <param name="LoadBytes">Physical memory in use, by every process together.</param>
/// <param name="TotalBytes">Physical memory there is; a container's limit inside one.</param>
/// <param name="HighLoadBytes">
/// The load from which memory is short: the runtime's own threshold, 90% of the total and more on a
/// machine with 80 GB or above, where a tenth would be a lot of free memory.
/// </param>
internal readonly record struct MachineMemory(long LoadBytes, long TotalBytes, long HighLoadBytes)
{
    /// <summary>Whether memory is short right now.</summary>
    internal bool IsShort => LoadBytes >= HighLoadBytes;

    /// <summary>What is left.</summary>
    internal long FreeBytes => Math.Max(0, TotalBytes - LoadBytes);

    /// <summary>What is left, as a whole percentage of the total.</summary>
    internal int FreePercent => (int) Math.Round(FreeBytes * 100.0 / TotalBytes);

    /// <summary>Measures the machine now.</summary>
    /// <remarks>
    /// <para>
    /// <b>The collection is what makes the number current.</b> <see cref="GCMemoryInfo.MemoryLoadBytes"/> is
    /// the load <em>when the last collection occurred</em>, and an adapter whose session is idle allocates
    /// nothing, so its last one may be hours old — or, in a process that never collected, there is none and
    /// the load reads as zero. A forced gen0 collection of this small heap took 0.1 ms and followed
    /// <c>GlobalMemoryStatusEx</c> to the percent over thirty samples; without it the figure never moved.
    /// </para>
    /// <para>
    /// Through the runtime rather than from the operating system, because it already asks each one the
    /// right question — <c>GlobalMemoryStatusEx</c>, <c>MemAvailable</c> in <c>/proc/meminfo</c>, macOS's
    /// <c>kern.memorystatus_level</c>, a container's own limit — and brings the threshold with it.
    /// </para>
    /// </remarks>
    /// <returns>The measurement, or null when the runtime does not know the total.</returns>
    internal static MachineMemory? Read()
    {
        GC.Collect(0, GCCollectionMode.Forced, blocking: true);

        var info = GC.GetGCMemoryInfo(GCKind.Any);

        return info.TotalAvailableMemoryBytes > 0
            ? new MachineMemory(info.MemoryLoadBytes, info.TotalAvailableMemoryBytes, info.HighMemoryLoadThresholdBytes)
            : null;
    }
}
