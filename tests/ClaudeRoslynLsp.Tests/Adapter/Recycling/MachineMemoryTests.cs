using ClaudeRoslynLsp.Adapter.Recycling;

using NUnit.Framework;

namespace ClaudeRoslynLsp.Tests.Adapter.Recycling;

/// <summary>What the low-memory rule reads the machine's memory from (D134).</summary>
public class MachineMemoryTests
{
    /// <summary>
    /// A real reading of whatever machine this is. The load is above zero only because the reading forces a
    /// collection: the runtime reports the load of the last one, and zero before the first.
    /// </summary>
    [Test]
    public void TheMachineIsMeasuredWithItsThreshold()
    {
        var collections = GC.CollectionCount(0);

        Assert.That(MachineMemory.Read(), Is.Not.Null);
        var machine = MachineMemory.Read()!.Value;

        Assert.That(GC.CollectionCount(0), Is.GreaterThanOrEqualTo(collections + 2), "Each reading is of now, not of the last collection.");
        Assert.That(machine.TotalBytes, Is.GreaterThan(0));
        Assert.That(machine.LoadBytes, Is.GreaterThan(0));
        Assert.That(machine.HighLoadBytes, Is.InRange(machine.TotalBytes / 2, machine.TotalBytes));
    }

    /// <summary>Short from the threshold on, and never less than nothing left.</summary>
    [TestCase(89, false, 11)]
    [TestCase(90, true, 10)]
    [TestCase(100, true, 0)]
    [TestCase(104, true, 0)]
    public void MemoryIsShortFromTheThresholdOn(int load, bool isShort, int freePercent)
    {
        var machine = new MachineMemory(load, 100, 90);

        Assert.That(machine.IsShort, Is.EqualTo(isShort));
        Assert.That(machine.FreePercent, Is.EqualTo(freePercent));
    }
}
