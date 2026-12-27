using System.ComponentModel;
using System.Diagnostics;
using Xunit;

namespace RemoteDesk.Tests;

public sealed class InteractiveProcessPriorityTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OverlappingSessionsRestoreOnlyAfterTheLastDistinctLease(bool newestEndsFirst)
    {
        var process = new FakePriority();
        var priority = new InteractiveProcessPriority(process.Read, process.Write);
        var first = priority.Acquire();
        Assert.Equal(ProcessPriorityClass.Normal, process.Current);
        var second = priority.Acquire();
        var earlier = newestEndsFirst ? second : first;
        var later = newestEndsFirst ? first : second;

        earlier.Dispose();
        earlier.Dispose();
        Assert.Equal([ProcessPriorityClass.Normal], process.Writes);
        later.Dispose();
        later.Dispose();
        Assert.Equal([ProcessPriorityClass.Normal, ProcessPriorityClass.BelowNormal], process.Writes);
    }

    [Theory]
    [InlineData(ProcessPriorityClass.Idle)]
    [InlineData(ProcessPriorityClass.Normal)]
    [InlineData(ProcessPriorityClass.AboveNormal)]
    [InlineData(ProcessPriorityClass.High)]
    [InlineData(ProcessPriorityClass.RealTime)]
    public void DoesNotOwnOrChangeAnyOtherStartingPriority(ProcessPriorityClass initial)
    {
        var process = new FakePriority { Current = initial };
        var priority = new InteractiveProcessPriority(process.Read, process.Write);
        using (priority.Acquire()) { }
        Assert.Empty(process.Writes);
    }

    [Theory]
    [InlineData(ProcessPriorityClass.Idle)]
    [InlineData(ProcessPriorityClass.BelowNormal)]
    [InlineData(ProcessPriorityClass.AboveNormal)]
    public void LeavesExternalChangesIntactOnRelease(ProcessPriorityClass external)
    {
        var process = new FakePriority();
        var priority = new InteractiveProcessPriority(process.Read, process.Write);
        using (priority.Acquire())
            process.Current = external;
        Assert.Equal([ProcessPriorityClass.Normal], process.Writes);
        Assert.Equal(external, process.Current);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FailedAcquisitionDoesNotRestoreAnUnownedChangeOrBlockTheNextSession(bool writeFails)
    {
        var process = new FakePriority { FailRead = !writeFails, FailWrite = writeFails };
        var priority = new InteractiveProcessPriority(process.Read, process.Write);
        using (priority.Acquire())
        {
            process.FailRead = process.FailWrite = false;
            process.Current = ProcessPriorityClass.Normal;
        }
        Assert.Empty(process.Writes);

        process.Current = ProcessPriorityClass.BelowNormal;
        using (priority.Acquire()) { }
        Assert.Equal([ProcessPriorityClass.Normal, ProcessPriorityClass.BelowNormal], process.Writes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FailedRestoreDoesNotBreakDisposalOrLeakALease(bool writeFails)
    {
        var process = new FakePriority();
        var priority = new InteractiveProcessPriority(process.Read, process.Write);
        var lease = priority.Acquire();
        process.FailRead = !writeFails;
        process.FailWrite = writeFails;
        lease.Dispose();
        process.FailRead = process.FailWrite = false;
        lease.Dispose();
        Assert.Equal([ProcessPriorityClass.Normal], process.Writes);

        process.Current = ProcessPriorityClass.BelowNormal;
        process.Writes.Clear();
        using (priority.Acquire()) { }
        Assert.Equal([ProcessPriorityClass.Normal, ProcessPriorityClass.BelowNormal], process.Writes);
    }

    private sealed class FakePriority
    {
        public ProcessPriorityClass Current { get; set; } = ProcessPriorityClass.BelowNormal;
        public bool FailRead { get; set; }
        public bool FailWrite { get; set; }
        public List<ProcessPriorityClass> Writes { get; } = [];

        public ProcessPriorityClass Read() => FailRead ? throw new Win32Exception(5) : Current;

        public void Write(ProcessPriorityClass value)
        {
            if (FailWrite) throw new Win32Exception(5);
            Writes.Add(value);
            Current = value;
        }
    }
}
