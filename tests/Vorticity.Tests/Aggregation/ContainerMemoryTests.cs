// What the process reads of its container's memory: a limit, or none when unbounded; and a working set, what the
// container uses less what the kernel takes back by itself: its clean file pages, as v2 and v1 name them, and the entries
// of the files it met, which v2 alone counts.
using System;
using System.IO;
using Xunit;

namespace Vorticity.Tests.Aggregation;

public sealed class ContainerMemoryTests
{
    [Fact]
    public void ALimitIsItsBytesAndAnUnboundedOneIsNone()
    {
        Assert.Equal(1L << 30, ContainerMemory.Bytes("1073741824\n"));
        Assert.Null(ContainerMemory.Bytes("max\n"));
        Assert.Null(ContainerMemory.Bytes("9223372036854771712\n"));
        Assert.Null(ContainerMemory.Bytes("0\n"));
        Assert.Null(ContainerMemory.Bytes(string.Empty));
    }

    [Fact]
    public void TheWorkingSetIsTheUseLessTheCleanFilePages()
    {
        // 1,000 used, 500 of them file pages, 30 of those dirty and 20 being written back: 550.
        const string V2 = "anon 400\nfile 500\nkernel 50\nactive_file 200\ninactive_file 300\nfile_dirty 30\nfile_writeback 20\nfile_mapped 9\n";
        const string V1 = "cache 600\nrss 400\ninactive_file 1\ntotal_active_file 200\ntotal_inactive_file 300\ntotal_dirty 30\ntotal_writeback 20\n";
        ContainerMemory.CgroupFiles v2 = ContainerMemory.V2;
        ContainerMemory.CgroupFiles v1 = ContainerMemory.V1;
        Assert.Equal(550, ContainerMemory.WorkingSetOf(1_000, V2, v2));
        Assert.Equal(550, ContainerMemory.WorkingSetOf(1_000, V1, v1));

        // Regression: a host whose questions read a disk cache on its NVMe, 6.77 GiB used, 2.13 of them anonymous and 4.58 of
        // file pages, 4.49 of these active: counted with them, as the kubelet does, its working set was 6.68 GiB, and the
        // budget refused its questions; it holds 2.19 GiB (2026-11-29).
        const long Gib = 1L << 30;
        string host = $"anon {213 * Gib / 100}\nfile {458 * Gib / 100}\nkernel {5 * Gib / 100}\nactive_file {449 * Gib / 100}\ninactive_file {9 * Gib / 100}\nfile_dirty 0\nfile_writeback 0\n";
        Assert.Equal((677 * Gib / 100) - (458 * Gib / 100), ContainerMemory.WorkingSetOf(677 * Gib / 100, host, v2));

        // Regression: a host whose disk cache holds 5.1 million files listed them as it started, 7.71 GiB used, 1.91 of them
        // anonymous and 5.72 of the entries of these files: counted with them, its working set was 7.65 GiB of its 10, and
        // the budget refused every question; it holds 1.93 GiB (2026-12-28).
        string listed = $"anon {191 * Gib / 100}\nfile {6 * Gib / 100}\nkernel {573 * Gib / 100}\nfile_dirty 0\nfile_writeback 0\nslab_reclaimable {572 * Gib / 100}\nslab_unreclaimable 0\nslab {572 * Gib / 100}\n";
        Assert.Equal((771 * Gib / 100) - (6 * Gib / 100) - (572 * Gib / 100), ContainerMemory.WorkingSetOf(771 * Gib / 100, listed, v2));

        // A stat that names no file page counts the use whole; one past the use counts nothing.
        Assert.Equal(1_000, ContainerMemory.WorkingSetOf(1_000, "anon 400\n", v2));
        Assert.Equal(0, ContainerMemory.WorkingSetOf(100, V2, v2));
    }

    /// <summary>The process's cgroup is the unified hierarchy's for v2, the memory controller's for v1, and the root when none is named.</summary>
    [Fact]
    public void TheProcesssCgroupIsTheOneItsHierarchyNames()
    {
        Assert.Equal("/kubepods/pod1/c2", Cgroup.PathOf("0::/kubepods/pod1/c2\n", controller: null));
        Assert.Equal("/", Cgroup.PathOf("0::/\n", controller: null));
        const string V1 = "12:pids:/docker/a\n9:memory:/docker/a\n4:cpu,cpuacct:/docker/a\n";
        Assert.Equal("/docker/a", Cgroup.PathOf(V1, "memory"));
        Assert.Equal("/docker/a", Cgroup.PathOf(V1, "cpu"));
        Assert.Equal("/", Cgroup.PathOf(V1, controller: null));
        Assert.Equal("/", Cgroup.PathOf(null, "memory"));
    }

    /// <summary>
    /// A limit set on a cgroup above the process's holds it too: the least of the limits on the way up to the root is the
    /// process's, read with the usage of the cgroup it is set on. Read at the root alone, a pod's limit over a container of
    /// none, or the process's own cgroup outside a namespace, went unseen.
    /// </summary>
    [Fact]
    public void TheLeastLimitOnTheWayUpIsTheProcesss()
    {
        string root = Path.Combine(Path.GetTempPath(), "vorticity-cgroup-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "pod", "container"));
            System.IO.File.WriteAllText(Path.Combine(root, "pod", "memory.max"), "1073741824\n");
            System.IO.File.WriteAllText(Path.Combine(root, "pod", "memory.current"), "1000\n");
            System.IO.File.WriteAllText(Path.Combine(root, "pod", "memory.stat"), "file 300\n");
            System.IO.File.WriteAllText(Path.Combine(root, "pod", "container", "memory.max"), "max\n");
            System.IO.File.WriteAllText(Path.Combine(root, "pod", "container", "memory.current"), "900\n");
            ContainerMemory.CgroupFiles files = ContainerMemory.V2 with { Root = root };

            ContainerMemory? read = ContainerMemory.Read(files, "/pod/container");
            Assert.Equal(new ContainerMemory(1L << 30, 700), read);

            // A tighter limit below binds instead, with its own usage.
            System.IO.File.WriteAllText(Path.Combine(root, "pod", "container", "memory.max"), "536870912\n");
            Assert.Equal(new ContainerMemory(1L << 29, 900), ContainerMemory.Read(files, "/pod/container"));

            // No limit anywhere is none.
            Assert.Null(ContainerMemory.Read(files with { Limit = "memory.none" }, "/pod/container"));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>
    /// What everything in a container uses counts whole against a heap that is the container's share, and against a heap
    /// held to less only past the room that leaves: a process of 2 GiB of addresses, or of a heap limit of its own, in a
    /// container of 16 GiB that uses 2.
    /// </summary>
    [Fact]
    public void TheContainersRestCountsPastTheRoomAHeapHeldToLessLeaves()
    {
        const long Gib = 1L << 30;
        Assert.Equal(2 * Gib, QueryMemoryBudget.AgainstHeap(2 * Gib, 16 * Gib, 12 * Gib));
        Assert.Equal(2 * Gib, QueryMemoryBudget.AgainstHeap(2 * Gib, 16 * Gib, 16 * Gib));
        Assert.Equal(0, QueryMemoryBudget.AgainstHeap(2 * Gib, 16 * Gib, 2 * Gib));
        Assert.Equal(0, QueryMemoryBudget.AgainstHeap(10 * Gib, 16 * Gib, 2 * Gib));
        Assert.Equal(3 * Gib, QueryMemoryBudget.AgainstHeap(13 * Gib, 16 * Gib, 2 * Gib));
    }

    /// <summary>
    /// The collector of a 32-bit process on Linux keeps the low 32 bits of a container's limit: told by the remainder it
    /// names, and by nothing else. The container is then judged by its own limit, full from nine tenths of it.
    /// </summary>
    [Fact]
    public void ALimitTheCollectorCutTo32BitsIsReadFromTheContainer()
    {
        const long Gib = 1L << 30;
        ContainerMemory container = new ContainerMemory(14_338_224_128, 1_714_920_243);
        Assert.Same(container, VortexMemory.CutLimit(1_453_322_240, container));
        Assert.Null(VortexMemory.CutLimit(14_338_224_128, container));
        Assert.Null(VortexMemory.CutLimit(2 * Gib, container));
        Assert.Null(VortexMemory.CutLimit(1_453_322_240, null));

        // A limit of 4 GiB at the most is read whole, and one of a multiple of it, whose low bits are none, as no limit.
        Assert.Null(VortexMemory.CutLimit(3 * Gib, new ContainerMemory(3 * Gib, Gib)));
        Assert.Null(VortexMemory.CutLimit(16 * Gib, new ContainerMemory(8 * Gib, Gib)));

        Assert.False(VortexMemory.NearlyFull(container));
        Assert.False(VortexMemory.NearlyFull(new ContainerMemory(10 * Gib, (9 * Gib) - 1)));
        Assert.True(VortexMemory.NearlyFull(new ContainerMemory(10 * Gib, 9 * Gib)));
    }
}
