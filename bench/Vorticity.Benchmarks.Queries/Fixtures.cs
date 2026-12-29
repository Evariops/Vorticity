using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace Vorticity.Benchmarks.Queries;

/// <summary>
/// The files the queries read, written once by this library's writer and kept under
/// ~/.cache/vorticity/queries: the same bytes on every run, so two runs compare the code and not the
/// data.
/// </summary>
internal static class Fixtures
{
    internal static readonly string[] Cities = ["Paris", "Lyon", "Marseille", "Toulouse", "Nice", "Nantes", "Strasbourg", "Lille"];

    internal static readonly string[] Endpoints =
    [
        "/api/users", "/api/orders", "/api/cart", "/api/search", "/api/login", "/api/logout", "/api/items",
        "/api/payments", "/api/shipping", "/api/reviews", "/api/stock", "/api/admin", "/health", "/metrics",
    ];

    /// <summary>The distinct users of the request log: a key that rarely repeats in a batch.</summary>
    internal const int Users = 1_000_000;

    private static readonly string[] s_things = ["shoes", "a table", "garden chairs", "a red lamp", "tickets", "hotels", "a used bicycle"];

    private static readonly DateTime Start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private static string Directory
    {
        get
        {
            string root = Environment.GetEnvironmentVariable("VORTICITY_QUERIES_CORPUS")
                ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache", "vorticity", "queries");
            System.IO.Directory.CreateDirectory(root);
            return root;
        }
    }

    /// <summary>The readings file of <paramref name="rows"/> rows, written on first use.</summary>
    internal static async ValueTask<string> ReadingsAsync(int rows)
    {
        string path = Path.Combine(Directory, $"readings-{rows}.vortex");
        if (System.IO.File.Exists(path))
        {
            return path;
        }

        string partial = path + ".partial";
        await using (VortexFileWriter writer = VortexSession.Default.CreateWriter<Reading>(partial))
        {
            Reading[] block = new Reading[writer.BlockRows];
            for (int first = 0; first < rows; first += block.Length)
            {
                int count = Math.Min(block.Length, rows - first);
                for (int i = 0; i < count; i++)
                {
                    int row = first + i;
                    block[i] = new Reading(row / 1_000, row % 50 == 0 ? null : 10.0 + (row % 400 / 10.0), Cities[row / 7 % Cities.Length]);
                }

                await writer.WriteAsync<Reading>(block.AsSpan(0, count)).ConfigureAwait(false);
            }

            await writer.CompleteAsync().ConfigureAwait(false);
        }

        System.IO.File.Move(partial, path, overwrite: true);
        return path;
    }

    /// <summary>The request log of <paramref name="rows"/> rows, one a second, written on first use.</summary>
    internal static async ValueTask<string> RequestsAsync(int rows)
    {
        string path = Path.Combine(Directory, $"requests-{rows}.vortex");
        if (System.IO.File.Exists(path))
        {
            return path;
        }

        string partial = path + ".partial";
        await using (VortexFileWriter writer = VortexSession.Default.CreateWriter<Request>(partial))
        {
            Request[] block = new Request[writer.BlockRows];
            for (int first = 0; first < rows; first += block.Length)
            {
                int count = Math.Min(block.Length, rows - first);
                for (int i = 0; i < count; i++)
                {
                    int row = first + i;
                    ulong mix = Mix((ulong)row);
                    int duration = (int)(mix % 2_000);
                    block[i] = new Request(
                        Start.AddSeconds(row),
                        (int)((mix >> 20) % Users),
                        Endpoints[(int)((mix >> 40) % (ulong)Endpoints.Length)],
                        (mix >> 50) % 50 == 0 ? 500 : 200,
                        duration,
                        duration + ((mix >> 8) % 1_000 / 1_000.0));
                }

                await writer.WriteAsync<Request>(block.AsSpan(0, count)).ConfigureAwait(false);
            }

            await writer.CompleteAsync().ConfigureAwait(false);
        }

        System.IO.File.Move(partial, path, overwrite: true);
        return path;
    }

    /// <summary>
    /// Keys of 4, 100, 1 000, 100 000 and 1 000 000 values in a scattered order, stored canonical:
    /// what a table of keys, a merge and a top-k on the key are judged on, whatever the encodings.
    /// The two largest are a permutation of the row numbers, each value as many times as the others.
    /// </summary>
    internal static ValueTask<string> DrawsAsync(int rows) => WriteOnceAsync($"draws-{rows}.vortex", rows, canonical: true, row =>
    {
        ulong mix = Mix((ulong)row);
        int scattered = (int)((long)row * 7_919 % 1_000_000);
        return new Draw(
            (int)(mix % 4), (int)((mix >> 8) % 100), (int)((mix >> 16) % 1_000), scattered % 100_000, scattered,
            (long)((mix >> 24) % 10_000), (mix >> 12) % 100_000 / 100.0);
    });

    /// <summary>A key one row in three holds, the other rows over a million rare keys: a hot key and a long tail.</summary>
    internal static ValueTask<string> SkewedAsync(int rows) => WriteOnceAsync($"skewed-{rows}.vortex", rows, canonical: true, row =>
    {
        ulong mix = Mix((ulong)row);
        return new Keyed(mix % 10 < 3 ? 0 : 1 + (int)((mix >> 8) % 1_000_000), (long)((mix >> 32) % 1_000));
    });

    /// <summary>Two hundred thousand keys, each seen about twenty times: the cardinality where routing a key costs at each of its rows.</summary>
    internal static ValueTask<string> MediumAsync(int rows) => WriteOnceAsync($"medium-{rows}.vortex", rows, canonical: true, row =>
    {
        ulong mix = Mix((ulong)row);
        return new Keyed((int)((mix >> 8) % 200_000), (long)((mix >> 32) % 1_000));
    });

    /// <summary>
    /// A key that rises with the rows, a value four rows, each up to 2 500 late: zones that overlap
    /// their neighbours, a key nearly sorted that the statistics do not say is, stored canonical.
    /// </summary>
    internal static ValueTask<string> LateAsync(int rows) => WriteOnceAsync($"late-{rows}.vortex", rows, canonical: true, row =>
    {
        ulong mix = Mix((ulong)row);
        return new Keyed((row / 4) + (int)(mix % 2_500), (long)((mix >> 32) % 1_000));
    });

    /// <summary>
    /// The matrix's keys in no order: each key column uniform over its 10ⁿ values, the tenfold key
    /// over a tenth of the rows, the unique key a permutation of the row numbers spread over the
    /// integers, as identifiers are; stored canonical.
    /// </summary>
    internal static ValueTask<string> RandomSpreadAsync(int rows, VortexEdition? edition = null) => WriteOnceAsync($"spread-random-{rows}{Suffix(edition)}.vortex", rows, canonical: true, row =>
    {
        ulong a = Mix((ulong)row);
        ulong b = Mix(a);
        ulong c = Mix(b);
        return new Spread(
            (int)(a % 1_000), (int)((a >> 32) % 10_000), (int)(b % 100_000), (int)((b >> 32) % 1_000_000), (int)(c % 10_000_000),
            (int)((c >> 32) % (ulong)Math.Max(1, rows / 10)), unchecked((int)((uint)row * 2_654_435_761u)), (long)(Mix(c) % 10_000), Mix(c) % 100_000 / 100.0);
    }, edition);

    /// <summary>
    /// The rows of db-benchmark's group by (its <c>groupby-datagen.R</c>, N rows, K groups, no nulls, not
    /// sorted), drawn by the same laws from the bench's own stream rather than R's: <c>id1</c> and
    /// <c>id2</c> among <c>sprintf("id%03d", 1:K)</c>, <c>id3</c> among <c>sprintf("id%010d", 1:(N/K))</c>,
    /// <c>id4</c> and <c>id5</c> in 1..K, <c>id6</c> in 1..N/K, <c>v1</c> in 1..5, <c>v2</c> in 1..15,
    /// <c>v3</c> uniform over [0, 100) rounded to six decimals; stored canonical. The same shape as the
    /// published files, not the same bytes: both sides of a comparison read this file.
    /// </summary>
    internal static ValueTask<string> GroupByAsync(int rows, int k, VortexEdition? edition = null)
    {
        int many = Math.Max(1, rows / k);
        string[] few = [.. Enumerable.Range(1, k).Select(i => string.Create(CultureInfo.InvariantCulture, $"id{i:D3}"))];
        string[] ids = [.. Enumerable.Range(1, many).Select(i => string.Create(CultureInfo.InvariantCulture, $"id{i:D10}"))];
        return WriteOnceAsync($"groupby-{rows}-{k}{Suffix(edition)}.vortex", rows, canonical: true, row =>
        {
            ulong a = Mix((ulong)row);
            ulong b = Mix(a);
            ulong c = Mix(b);
            ulong d = Mix(c);
            double v3 = Math.Round((Mix(d) >> 11) * (100.0 / (1UL << 53)), 6);
            return new GroupByRow(
                few[(int)(a % (ulong)k)], few[(int)((a >> 32) % (ulong)k)], ids[(int)(b % (ulong)many)],
                (int)((b >> 32) % (ulong)k) + 1, (int)(c % (ulong)k) + 1, (int)((c >> 32) % (ulong)many) + 1,
                (int)(d % 5) + 1, (int)((d >> 32) % 15) + 1, v3);
        }, edition);
    }

    /// <summary>
    /// What a fixture's name adds for a file written at an older edition: the edition, <c>-core2025.10</c>
    /// for <see cref="VortexEdition.Core20251000"/>, which has no zone maps and which other readers
    /// read; nothing for the library's own.
    /// </summary>
    internal static string Suffix(VortexEdition? edition)
    {
        if (edition is not { } target)
        {
            return string.Empty;
        }

        string name = VortexEditions.Name(target);
        return "-" + (name.EndsWith(".0", StringComparison.Ordinal) ? name[..^2] : name);
    }

    /// <summary>
    /// The matrix's keys in the order of the rows: each key column the row number modulo its 10ⁿ
    /// values, so that a key comes back every 10ⁿ rows in the same order, the tenfold key modulo a
    /// tenth of the rows, the unique key the row number; stored canonical.
    /// </summary>
    internal static ValueTask<string> OrderedSpreadAsync(int rows) => WriteOnceAsync($"spread-ordered-{rows}.vortex", rows, canonical: true, row =>
    {
        ulong mix = Mix((ulong)row);
        return new Spread(
            row % 1_000, row % 10_000, row % 100_000, row % 1_000_000, row % 10_000_000, row % Math.Max(1, rows / 10), row,
            (long)(mix % 10_000), mix % 100_000 / 100.0);
    });

    /// <summary>
    /// The matrix's keys at a regular stride, in no order: the random file's keys shifted left by
    /// 22 bits, as identifiers whose sequence field is zero, every one a multiple of 2²²; stored canonical.
    /// </summary>
    internal static ValueTask<string> StridedSpreadAsync(int rows, VortexEdition? edition = null) => WriteOnceAsync($"spread-strided-{rows}{Suffix(edition)}.vortex", rows, canonical: true, row =>
    {
        ulong a = Mix((ulong)row);
        ulong b = Mix(a);
        ulong c = Mix(b);
        return new Strided(
            (long)(a % 1_000) << 22, (long)((a >> 32) % 10_000) << 22, (long)(b % 100_000) << 22, (long)((b >> 32) % 1_000_000) << 22,
            (long)(c % 10_000_000) << 22, (long)(Mix(c) % 10_000), Mix(c) % 100_000 / 100.0);
    }, edition);

    /// <summary>
    /// Keys of a skewed popularity: a Zipf law of exponent 1.1 over a million values, drawn by its
    /// cumulative weights; and a thousand hot keys that change every sixteenth of the rows, half of
    /// the rows on them and half on a million others; stored canonical.
    /// </summary>
    internal static ValueTask<string> SkewsAsync(int rows)
    {
        const int Values = 1_000_000;
        double[] cumulative = new double[Values];
        double total = 0;
        for (int k = 0; k < Values; k++)
        {
            total += 1.0 / Math.Pow(k + 1, 1.1);
            cumulative[k] = total;
        }

        int phase = Math.Max(1, rows / 16);
        return WriteOnceAsync($"skews-{rows}.vortex", rows, canonical: true, row =>
        {
            ulong a = Mix((ulong)row);
            ulong b = Mix(a);
            int zipf = Array.BinarySearch(cumulative, (a >> 11) * (1.0 / (1UL << 53)) * total);
            int drift = (b & 1) == 0 ? (row / phase * 1_000) + (int)((b >> 1) % 1_000) : 1_000_000 + (int)((b >> 32) % Values);
            return new Skews(zipf < 0 ? ~zipf : zipf, drift, (long)(Mix(b) % 1_000));
        });
    }

    /// <summary>
    /// Text keys: a URL of 45 bytes among a million, a UUID among a million, a small integer of a
    /// hundred values, and an integer key of a million values, each drawn apart; stored canonical.
    /// </summary>
    internal static ValueTask<string> PagesAsync(int rows) => WriteOnceAsync($"pages-{rows}.vortex", rows, canonical: true, row =>
    {
        ulong a = Mix((ulong)row);
        ulong b = Mix(a);
        ulong c = Mix(b);
        ulong id = Mix(b % 1_000_000);
        ulong low = Mix(id);
        return new Page(
            string.Create(System.Globalization.CultureInfo.InvariantCulture, $"https://example.com/catalog/item-{a % 1_000_000:D7}/view"),
            new Guid((uint)id, (ushort)(id >> 32), (ushort)(id >> 48), (byte)low, (byte)(low >> 8), (byte)(low >> 16), (byte)(low >> 24), (byte)(low >> 32), (byte)(low >> 40), (byte)(low >> 48), (byte)(low >> 56)),
            (int)(c % 100), (int)((c >> 32) % 1_000_000), (long)(Mix(c) % 1_000));
    });

    /// <summary>
    /// Keys whose cardinality changes as the rows go, stored canonical: <c>Rising</c>, 10³ values over the
    /// first quarter of the rows, then 10⁷; <c>Falling</c>, the other way round; <c>Session</c>, a session
    /// of two consecutive rows, ten million of them, hashed to 64 bits, which a key of the first rows
    /// alone reads as few.
    /// </summary>
    internal static ValueTask<string> PhasesAsync(int rows) => WriteOnceAsync($"phases-{rows}.vortex", rows, canonical: true, row =>
    {
        ulong a = Mix((ulong)row);
        ulong b = Mix(a);
        bool early = row < rows / 4;
        int few = (int)(a % 1_000);
        int many = (int)(b % 10_000_000);
        return new Phases(early ? few : many, early ? many : few, (long)Mix((ulong)(row / 2)), (long)((a >> 40) % 1_000));
    });

    /// <summary>Visits of ten million users over 365 days, the days in order, a user drawn at random for each; stored canonical.</summary>
    internal static ValueTask<string> VisitsAsync(int rows) => WriteOnceAsync($"visits-{rows}.vortex", rows, canonical: true, row =>
        new Visit((int)(Mix((ulong)row) % 10_000_000), (int)((long)row * 365 / rows)));

    /// <summary>
    /// Hits of a hundred tenants, a second apart: a visitor in two rows, an item in four, a url in fourteen, some of them seen
    /// far more than others; one hit in ten comes with a phrase searched. Written as a host writes them, compressed.
    /// </summary>
    internal static ValueTask<string> HitsAsync(int rows) => WriteOnceAsync($"hits-{rows}.vortex", rows, canonical: false, row =>
    {
        ulong a = Mix((ulong)row);
        ulong b = Mix(a);
        ulong c = Mix(b);
        double skew = (a >> 11) * (1.0 / (1UL << 53));
        long url = (long)(skew * skew * skew * (rows / 14));
        long phrase = (long)(skew * skew * (rows / 100));
        return new Hit(
            (int)(b % 100),
            string.Create(CultureInfo.InvariantCulture, $"https://shop-{url % 97}.example.com/{(url % 3 == 0 ? "search" : "catalog")}/{url}/{url % 13}"),
            c % 10 != 0 ? string.Empty : string.Create(CultureInfo.InvariantCulture, $"{s_things[phrase % s_things.Length]} {(phrase % 7 == 0 ? "near" : "for")} {phrase}"),
            string.Create(CultureInfo.InvariantCulture, $"v{Mix(b % (ulong)Math.Max(1, rows / 2)):x16}"),
            (int)(c % (ulong)Math.Max(1, rows / 4)),
            (int)(100 * -Math.Log(1 - ((c >> 11) * (1.0 / (1UL << 53))))),
            row,
            (b >> 32) % 50 == 0 ? 500 : (b >> 32) % 9 == 0 ? 404 : 200,
            (long)(Mix(c) % 100_000));
    });

    /// <summary>A text key of a million values, each as often as the others, in a scattered order, stored canonical.</summary>
    internal static ValueTask<string> NamesAsync(int rows) => WriteOnceAsync($"names-{rows}.vortex", rows, canonical: true, row =>
        new Named(string.Create(System.Globalization.CultureInfo.InvariantCulture, $"user-{(long)row * 7_919 % 1_000_000:D7}"), (long)(Mix((ulong)row) % 1_000)));

    /// <summary>The names of <see cref="NamesAsync"/> among a thousand: a text key whose groups stay in cache, stored canonical.</summary>
    internal static ValueTask<string> FewNamesAsync(int rows) => WriteOnceAsync($"names-1e3-{rows}.vortex", rows, canonical: true, row =>
        new Named(string.Create(System.Globalization.CultureInfo.InvariantCulture, $"user-{(long)row * 7_919 % 1_000:D7}"), (long)(Mix((ulong)row) % 1_000)));

    /// <summary>
    /// The readings of the readings file of <paramref name="rows"/> rows as a dataset of
    /// <paramref name="objects"/> objects of equal rows, written on first use in a directory; with
    /// <paramref name="deleted"/>, Paris's rows deleted, an eighth of every object.
    /// </summary>
    internal static async ValueTask<string> ReadingsDatasetAsync(int rows, int objects, bool deleted)
    {
        string path = Path.Combine(Directory, $"readings-{rows}-{objects}{(deleted ? "-deleted" : string.Empty)}.dataset");
        if (System.IO.Directory.Exists(path))
        {
            return path;
        }

        string partial = path + ".partial";
        if (System.IO.Directory.Exists(partial))
        {
            System.IO.Directory.Delete(partial, recursive: true);
        }

        string file = await ReadingsAsync(rows).ConfigureAwait(false);
        await using (Vorticity.Dataset.FileObjectStore store = new Vorticity.Dataset.FileObjectStore(partial))
        {
            await using Vorticity.Dataset.VortexDataset dataset = await Vorticity.Dataset.VortexDataset.CreateAsync(
                store, Reading.Schema, new Vorticity.Dataset.DatasetOptions()).ConfigureAwait(false);
            await using VortexFile open = await VortexFile.OpenAsync(file).ConfigureAwait(false);
            for (int o = 0; o < objects; o++)
            {
                RowRange slice = new RowRange(rows * (long)o / objects, rows * (long)(o + 1) / objects);
                await dataset.AppendAsync(open.Scan<Reading>().Rows(slice).ToBatchesAsync()).ConfigureAwait(false);
            }

            if (deleted)
            {
                await dataset.DeleteAsync<Reading>(r => r.City == "Paris").ConfigureAwait(false);
            }
        }

        System.IO.Directory.Move(partial, path);
        return path;
    }

    /// <summary>
    /// The rows of the spread file in no order of <paramref name="rows"/> rows as a dataset of
    /// <paramref name="objects"/> objects of equal rows, every column canonical as the file's, written on
    /// first use in a directory.
    /// </summary>
    internal static async ValueTask<string> SpreadDatasetAsync(int rows, int objects)
    {
        string path = Path.Combine(Directory, $"spread-random-{rows}-{objects}-canonical.dataset");
        if (System.IO.Directory.Exists(path))
        {
            return path;
        }

        string partial = path + ".partial";
        if (System.IO.Directory.Exists(partial))
        {
            System.IO.Directory.Delete(partial, recursive: true);
        }

        string file = await RandomSpreadAsync(rows).ConfigureAwait(false);
        await using (Vorticity.Dataset.FileObjectStore store = new Vorticity.Dataset.FileObjectStore(partial))
        {
            await using Vorticity.Dataset.VortexDataset dataset = await Vorticity.Dataset.VortexDataset.CreateAsync(
                store, Spread.Schema, new Vorticity.Dataset.DatasetOptions { Write = new VortexWriteOptions { Compression = CompressionProfile.None } }).ConfigureAwait(false);
            await using VortexFile open = await VortexFile.OpenAsync(file).ConfigureAwait(false);
            for (int o = 0; o < objects; o++)
            {
                RowRange slice = new RowRange(rows * (long)o / objects, rows * (long)(o + 1) / objects);
                await dataset.AppendAsync(open.Scan<Spread>().Rows(slice).ToBatchesAsync()).ConfigureAwait(false);
            }
        }

        System.IO.Directory.Move(partial, path);
        return path;
    }

    /// <summary>The file <paramref name="name"/> of <paramref name="rows"/> rows made by <paramref name="row"/>, written on first use; every column canonical when <paramref name="canonical"/>.</summary>
    private static async ValueTask<string> WriteOnceAsync<T>(string name, int rows, bool canonical, Func<int, T> row, VortexEdition? edition = null)
        where T : IVortexRecord<T>
    {
        string path = Path.Combine(Directory, name);
        if (System.IO.File.Exists(path))
        {
            return path;
        }

        string partial = path + ".partial";
        VortexWriteOptions options = canonical ? new VortexWriteOptions { Compression = CompressionProfile.None } : new VortexWriteOptions();
        if (edition is { } target)
        {
            options = options with { TargetEdition = target };
        }
        await using (VortexFileWriter writer = VortexSession.Default.CreateWriter<T>(partial, options))
        {
            T[] block = new T[writer.BlockRows];
            for (int first = 0; first < rows; first += block.Length)
            {
                int count = Math.Min(block.Length, rows - first);
                for (int i = 0; i < count; i++)
                {
                    block[i] = row(first + i);
                }

                await writer.WriteAsync<T>(block.AsSpan(0, count)).ConfigureAwait(false);
            }

            await writer.CompleteAsync().ConfigureAwait(false);
        }

        System.IO.File.Move(partial, path, overwrite: true);
        return path;
    }

    /// <summary>SplitMix64: a fixed, well-spread stream from the row number.</summary>
    private static ulong Mix(ulong x)
    {
        x += 0x9E3779B97F4A7C15UL;
        x = (x ^ (x >> 30)) * 0xBF58476D1CE4E5B9UL;
        x = (x ^ (x >> 27)) * 0x94D049BB133111EBUL;
        return x ^ (x >> 31);
    }
}
