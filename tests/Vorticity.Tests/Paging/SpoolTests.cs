// Pages set aside: read back in the order they came and as they were filled, wherever they lay meanwhile, in clear or
// sealed; and a file that uses its places again rather than grow.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Paging;
using Xunit;

namespace Vorticity.Tests.Paging;

public sealed class SpoolTests : IDisposable
{
    private const int Page = 4096;

    private readonly string _directory = TestScratch.Create("spools-");

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Pages_come_back_in_order_and_as_they_were(bool seals)
    {
        // Eight times what the memory holds, with a page still being filled as the first ones are read.
        MemoryEngine engine = new MemoryEngine(16 * Page, Page);
        ScratchBudget disk = new ScratchBudget(1 << 30);
        using (Work work = engine.Begin(new PageFileOptions(_directory, seals, disk)))
        {
            Spool spool = work.NewSpool();
            using Workspace writer = work.Open(new TotalsByKey.Nothing());
            using Workspace reader = work.Open(new TotalsByKey.Nothing());
            for (int page = 0; page < 128; page++)
            {
                await AddAsync(writer, spool, page);
            }

            Assert.Equal(128, spool.Count);
            Assert.True(engine.State.Written >= 112);
            for (int page = 0; page < 128; page++)
            {
                Assert.Equal(page, await TakeAsync(spool, reader));
            }

            Assert.True((await spool.TakeAsync(reader, Token)).IsNone);
            Assert.Equal(0, spool.Used);
            long length = work.File.Length;
            Assert.Equal(length, disk.ReservedBytes);

            for (int page = 0; page < 100; page++)
            {
                await AddAsync(writer, spool, page);
            }

            Assert.Equal(length, work.File.Length);
        }

        Assert.Equal(0, disk.ReservedBytes);
        Assert.Equal(0, engine.State.Taken);
        Assert.InRange(engine.State.Peak, 1, engine.Ceiling);
        Assert.Empty(Directory.EnumerateFiles(_directory));
    }

    [Fact]
    public async Task The_last_page_to_come_leaves_first_and_only_what_is_needed()
    {
        MemoryEngine engine = new MemoryEngine(16 * Page, Page);
        using Work work = engine.Begin(new PageFileOptions(_directory));
        Spool spool = work.NewSpool();
        using Workspace writer = work.Open(new TotalsByKey.Nothing());
        for (int page = 0; page < 12; page++)
        {
            await AddAsync(writer, spool, page);
        }

        Assert.Equal(0, engine.State.Written);
        using Workspace asks = work.Open(new TotalsByKey.Nothing());
        List<Block> rented = [];
        while (rented.Count < 7)
        {
            using Step step = await asks.StepAsync(Token);
            if (step.TryRentPage(out Block page))
            {
                rented.Add(page);
            }
        }

        // Of sixteen pages, one is kept for who lays a state out.
        Assert.Equal(4, engine.State.Written);
        Assert.Equal(4, work.File.Pages);
        using (Step step = await asks.StepAsync(Token))
        {
            foreach (Block page in rented)
            {
                Block done = page;
                step.Return(ref done);
            }
        }

        // The first eight never left, and are read without the disk.
        using Workspace reader = work.Open(new TotalsByKey.Nothing());
        for (int page = 0; page < 8; page++)
        {
            Assert.Equal(page, await TakeAsync(spool, reader));
            Assert.Equal(4, work.File.Pages);
        }

        for (int page = 8; page < 12; page++)
        {
            Assert.Equal(page, await TakeAsync(spool, reader));
        }

        Assert.Equal(0, work.File.Pages);
    }

    [Fact]
    public async Task Only_the_blocks_of_the_same_work_are_set_aside()
    {
        MemoryEngine engine = new MemoryEngine(16 * Page, Page);
        using Work work = engine.Begin();
        using Work other = engine.Begin();
        Spool spool = work.NewSpool();
        Spool elsewhere = other.NewSpool();
        using Workspace space = work.Open(new TotalsByKey.Nothing());
        using Step step = await space.StepAsync(Token);
        Assert.True(step.TryRent(100, out Block small));
        Assert.True(step.TryRentPage(out Block page));

        Assert.True(Refuses(step, elsewhere, page));
        Assert.Equal(0, elsewhere.Count);

        // One smaller than a page goes as well: what a page hardly filled is copied to.
        spool.Add(in step, ref small, 60);
        Assert.Equal((1, 60), (spool.Count, spool.Used));
    }

    [Fact]
    public async Task A_page_written_and_read_back_is_what_it_was_and_unreadable_in_between()
    {
        ScratchBudget disk = new ScratchBudget(Page);
        using PageFile file = new PageFile(new PageFileOptions(_directory, Seals: true, disk), Page);
        byte[] page = [.. Enumerable.Range(0, Page).Select(at => (byte)(at * 7))];
        byte[] kept = [.. page];

        PageAddress? address = await file.WriteAsync(page);
        Assert.NotNull(address);
        Assert.NotEqual(kept, page);
        await Assert.ThrowsAsync<VortexMemoryException>(async () => await file.WriteAsync(new byte[Page]));
        await file.ReadAsync(address.Value, page, Token);
        Assert.Equal(kept, page);

        // The same place under another number: what lay there before does not open.
        file.Free(address.Value);
        PageAddress? next = await file.WriteAsync(page);
        Assert.Equal(address.Value.Slot, next!.Value.Slot);
        await Assert.ThrowsAsync<VortexEncryptionException>(async () => await file.ReadAsync(address.Value, page, Token));

        file.Dispose();
        Assert.Null(await file.WriteAsync(page));
        Assert.Equal(0, disk.ReservedBytes);
    }

    private static bool Refuses(in Step step, Spool spool, Block page)
    {
        try
        {
            spool.Add(step, ref page, 1);
            return false;
        }
        catch (ArgumentException)
        {
            return true;
        }
    }

    private static async Task AddAsync(Workspace writer, Spool spool, int number)
    {
        for (bool added = false; !added;)
        {
            using Step step = await writer.StepAsync(Token);
            added = step.TryRentPage(out Block page);
            if (added)
            {
                int used = Page - number;
                step.Span(page)[..used].Fill((byte)number);
                spool.Add(step, ref page, used);
                Assert.True(page.IsEmpty);
            }
        }
    }

    private static async Task<int> TakeAsync(Spool spool, Workspace reader)
    {
        SpooledPage taken = await spool.TakeAsync(reader, Token);
        using Step step = await reader.StepAsync(Token);
        Block page = taken.Page;
        ReadOnlySpan<byte> bytes = step.Span(page)[..taken.Used];
        int number = bytes[0];
        Assert.Equal(Page - number, bytes.Length);
        Assert.Equal(-1, bytes.IndexOfAnyExcept((byte)number));
        step.Return(ref page);
        return number;
    }
}
