// The cores a container leaves the process, as Linux tells them: those it may run on, and the time it has of them, the least
// of its group's and of those above it, in the files of either version.
using System;
using System.IO;
using Vorticity.Execution;
using Xunit;

namespace Vorticity.Tests.Execution;

public sealed class ContainerCoresTests
{
    [Fact]
    public void TheCoresAProcessMayRunOnAreCountedInTheirRanges()
    {
        Assert.Equal(32, ContainerCores.Allowed("Name:\tx\nCpus_allowed:\tffffffff\nCpus_allowed_list:\t0-31\nMems_allowed:\t1\n"));
        Assert.Equal(6, ContainerCores.Allowed("Cpus_allowed_list:\t0-3,8,10\n"));
        Assert.Equal(1, ContainerCores.Allowed("Cpus_allowed_list:\t7\n"));
        Assert.Null(ContainerCores.Allowed("Cpus_allowed_list:\t\n"));
        Assert.Null(ContainerCores.Allowed("Cpus_allowed_list:\t3-1\n"));
        Assert.Null(ContainerCores.Allowed("Name:\tx\n"));
        Assert.Null(ContainerCores.Allowed(null));
    }

    [Fact]
    public void AShareOfTheCoresIsWholeOnesAndOneAtLeast()
    {
        Assert.Equal(16, ContainerCores.Count(16, null));
        Assert.Equal(3, ContainerCores.Count(16, 2.5));
        Assert.Equal(1, ContainerCores.Count(16, 0.1));
        Assert.Equal(4, ContainerCores.Count(4, 8));
    }

    /// <summary>The time of a group is the least of its own and of those above it: a pod's over a container of none.</summary>
    [Fact]
    public void TheLeastTimeOnTheWayUpIsTheProcesss()
    {
        string root = Path.Combine(Path.GetTempPath(), "vorticity-cgroup-" + Guid.NewGuid().ToString("N"));
        string pod = Path.Combine(root, "pod");
        string container = Path.Combine(pod, "container");
        try
        {
            Directory.CreateDirectory(container);
            Assert.Null(ContainerCores.ShareV2(root, "/pod/container"));
            Assert.Null(ContainerCores.ShareV1(root, "/pod/container"));

            System.IO.File.WriteAllText(Path.Combine(container, "cpu.max"), "max 100000\n");
            Assert.Null(ContainerCores.ShareV2(root, "/pod/container"));
            System.IO.File.WriteAllText(Path.Combine(pod, "cpu.max"), "250000 100000\n");
            Assert.Equal(2.5, ContainerCores.ShareV2(root, "/pod/container"));
            System.IO.File.WriteAllText(Path.Combine(container, "cpu.max"), "100000 100000\n");
            Assert.Equal(1, ContainerCores.ShareV2(root, "/pod/container"));
            Assert.Equal(2.5, ContainerCores.ShareV2(root, "/pod"));

            System.IO.File.WriteAllText(Path.Combine(container, "cpu.cfs_quota_us"), "-1\n");
            System.IO.File.WriteAllText(Path.Combine(container, "cpu.cfs_period_us"), "100000\n");
            Assert.Null(ContainerCores.ShareV1(root, "/pod/container"));
            System.IO.File.WriteAllText(Path.Combine(container, "cpu.cfs_quota_us"), "300000\n");
            Assert.Equal(3, ContainerCores.ShareV1(root, "/pod/container"));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
