// The failures a path of comfort lets go: counted by where, so that one that repeats shows, and never an out-of-memory.
using System;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Dataset;
using Vorticity.IO;
using Xunit;

namespace Vorticity.Tests.Diagnostics;

public sealed class SwallowedFailuresTests
{
    /// <summary>
    /// A failure the body of a catch lets go is counted under its site and its type, and a cancellation, the end the work
    /// asked for, counts nothing.
    /// </summary>
    [Fact]
    public void AFailureLetGoInTheBodyIsCountedByItsSiteAndItsType()
    {
        const string Site = "tests.let_go";
        using Counted counted = new Counted("vortex.failures.swallowed", Site);

        VortexTelemetry.LetGo(new IOException("A read ahead that failed."), Site);
        VortexTelemetry.LetGo(new OperationCanceledException(), Site);

        Assert.Equal(1, counted.Count);
        Assert.Equal([typeof(IOException).FullName!], counted.Types);
    }

    /// <summary>
    /// A task nobody waits for any more, awaited without throwing: its failure is counted, its cancellation is the end its
    /// flow asked for and counts nothing, and an out-of-memory goes on.
    /// </summary>
    [Fact]
    public async Task ATaskEndedCountsItsFailureNeverItsCancellationAndThrowsAnOutOfMemory()
    {
        const string Site = "tests.ended";
        using Counted counted = new Counted("vortex.failures.swallowed", Site);

        Task failed = Task.FromException(new IOException("A read nobody waits for."));
        Task cancelled = Task.FromCanceled(new CancellationToken(canceled: true));
        Task outOfMemory = Task.FromException(new OutOfMemoryException());
        foreach (Task task in new[] { failed, cancelled, outOfMemory, Task.CompletedTask })
        {
            await task.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
        }

        VortexTelemetry.Ended(failed, Site);
        VortexTelemetry.Ended(cancelled, Site);
        VortexTelemetry.Ended(Task.CompletedTask, Site);
        Assert.Throws<OutOfMemoryException>(() => VortexTelemetry.Ended(outOfMemory, Site));
        Assert.Throws<OutOfMemoryException>(() => VortexTelemetry.Ended(outOfMemory));
        VortexTelemetry.Ended(failed);

        Assert.Equal(1, counted.Count);
    }

    /// <summary>A store that refuses to delete what a job wrote and nothing names leaves it to the vacuum, and is counted.</summary>
    [Fact]
    public async Task ADeleteTheStoreRefusesIsCountedAndLeftToTheVacuum()
    {
        using Counted counted = new Counted("vortex.failures.swallowed", "dataset.delete_unnamed");
        await using MemoryObjectStore store = new MemoryObjectStore();
        await using VortexDataset dataset = await VortexDataset.CreateAsync(store, MemoryReportTests.Call.Schema, cancellationToken: TestContext.Current.CancellationToken);
        store.Fails = (operation, _) => operation == ObjectOperation.Delete;

        await dataset.DeleteUnnamedAsync(["data/unnamed.vortex"], TestContext.Current.CancellationToken);

        Assert.True(counted.Count >= 1, "the refused delete is counted");
    }

    /// <summary>A file the system will not delete is counted under its site, and the caller goes on.</summary>
    [Fact]
    public void AFileTheSystemKeepsIsCountedAndNotThrown()
    {
        const string Site = "tests.left_behind";
        using Counted counted = new Counted("vortex.files.left_behind", Site);
        string directory = Directory.CreateTempSubdirectory("vorticity-leftovers-").FullName;
        string file = Path.Combine(directory, "kept");
        System.IO.File.WriteAllBytes(file, [1, 2, 3]);
        FileStream? held = null;
        try
        {
            // Unix refuses to unlink in a directory that may not be written, Windows a file held open without sharing.
            if (OperatingSystem.IsWindows())
            {
                held = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.None);
            }
            else
            {
                System.IO.File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            }

            Assert.False(Leftovers.TryDelete(file, Site));
            Assert.True(System.IO.File.Exists(file));
            Assert.Equal(1, counted.Count);
        }
        finally
        {
            held?.Dispose();
            if (!OperatingSystem.IsWindows())
            {
                System.IO.File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }

        Assert.True(Leftovers.TryDelete(file, Site));
        Assert.True(Leftovers.TryDeleteDirectory(directory, Site));
        Assert.True(Leftovers.TryDeleteDirectory(directory, Site));
        Assert.True(Leftovers.TryDelete(file, Site));
        Assert.Equal(1, counted.Count);
    }

    /// <summary>What one instrument of the library's counts under one site, and the types it was tagged with.</summary>
    internal sealed class Counted : IDisposable
    {
        private readonly MeterListener _listener;
        private readonly object _gate = new object();
        private readonly List<string> _types = [];
        private long _count;

        internal Counted(string instrument, string site)
        {
            _listener = new MeterListener
            {
                InstrumentPublished = (published, listening) =>
                {
                    if (published.Name == instrument)
                    {
                        listening.EnableMeasurementEvents(published);
                    }
                },
            };
            _listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
            {
                string? type = null;
                bool ours = false;
                foreach (KeyValuePair<string, object?> tag in tags)
                {
                    ours |= tag.Key == "vortex.site" && site.Equals(tag.Value);
                    type = tag.Key == "exception.type" ? tag.Value as string : type;
                }

                if (ours)
                {
                    lock (_gate)
                    {
                        _count += value;
                        if (type is not null)
                        {
                            _types.Add(type);
                        }
                    }
                }
            });
            _listener.Start();
        }

        internal long Count
        {
            get
            {
                lock (_gate)
                {
                    return _count;
                }
            }
        }

        internal string[] Types
        {
            get
            {
                lock (_gate)
                {
                    return [.. _types];
                }
            }
        }

        public void Dispose() => _listener.Dispose();
    }
}
