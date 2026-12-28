using System;
using Vorticity.Arrays;
using Vorticity.Buffers;
using Vorticity.Compute;
using Vorticity.Types;
using Xunit;

namespace Vorticity.Tests.Compute;

/// <summary>What the kernels read under an extension, and the offsets a zone of an id is given.</summary>
public sealed class StorageAndZonesTests
{
    /// <summary>
    /// The kernels read an extension over an extension at its storage, as a column and the zone pruner do: one level
    /// alone, it reached them as an extension and a <see cref="NotSupportedException"/>.
    /// </summary>
    [Fact]
    public void AnExtensionOverAnExtensionIsReadAtItsStorage()
    {
        DTypeArena types = new DTypeArena();
        CanonicalArena arena = new CanonicalArena();
        DType i64 = types.Primitive(PType.I64, Nullability.NonNullable);
        VortexBuffer values = arena.Allocate(8, 8, out Span<byte> bytes);
        bytes.Clear();
        int storage = arena.AddPrimitive(i64, 1, Validity.NonNullable, PType.I64, values);
        DType inner = types.Extension("test.inner", i64, default);
        DType outer = types.Extension("test.outer", inner, default);
        int once = arena.AddExtension(inner, 1, storage);
        int twice = arena.AddExtension(outer, 1, once);

        Assert.Equal(storage, ComparisonKernels.Unwrap(arena, twice));
        Assert.Equal(storage, ComparisonKernels.Unwrap(arena, once));
        Assert.Equal(storage, ComparisonKernels.Unwrap(arena, storage));
    }

    /// <summary>
    /// Two zones made under one id with other rules get offsets of their own, where the second read the first's; the same
    /// zone asked again gets the offsets kept for it.
    /// </summary>
    [Fact]
    public void TwoZonesOfOneIdAndOtherRulesKeepTheirOwnOffsets()
    {
        string id = "Test/Same-" + Guid.NewGuid().ToString("N");
        TimeZoneInfo two = TimeZoneInfo.CreateCustomTimeZone(id, TimeSpan.FromHours(2), "Two", "Two");
        TimeZoneInfo five = TimeZoneInfo.CreateCustomTimeZone(id, TimeSpan.FromHours(5), "Five", "Five");

        ZoneOffsets first = ZoneOffsets.For(two);
        Assert.Same(first, ZoneOffsets.For(two));
        Assert.NotSame(first, ZoneOffsets.For(five));
    }
    /// <summary>
    /// The instants of a column read with their zone's offset kept from one to the next are those the zone gives each: every
    /// zone of the system, from 1900 to 2100, in order and in none, and a tick either side of its changes.
    /// </summary>
    [Fact]
    public void AColumnsInstantsAreEachAtTheirZonesOffset()
    {
        Random random = new Random(45);
        long first = new DateTime(1900, 1, 1, 0, 0, 0, DateTimeKind.Utc).Ticks;
        long last = new DateTime(2100, 1, 1, 0, 0, 0, DateTimeKind.Utc).Ticks;
        foreach (TimeZoneInfo zone in TimeZoneInfo.GetSystemTimeZones())
        {
            VortexType type = VortexType.Timestamp(TimeUnit.Nanoseconds, zone.Id);
            if (type.ZoneInfo.BaseUtcOffset != zone.BaseUtcOffset)
            {
                continue;
            }

            Temporal.Zoneds column = Temporal.Zoneds.Of(type);
            long at = random.NextInt64(first, last);
            for (int i = 0; i < 400; i++)
            {
                at = i % 8 == 0 ? random.NextInt64(first, last) : Math.Min(at + random.NextInt64(TimeSpan.TicksPerDay * 40), last);
                long change = Change(type.ZoneInfo, at, at + (TimeSpan.TicksPerDay * 30));
                foreach (long ticks in (long[])[at, change - 1, change])
                {
                    long stored = (ticks - DateTime.UnixEpoch.Ticks) * 100;
                    DateTimeOffset expected = Temporal.Zoneds.One(type, stored, 0);
                    DateTimeOffset read = column.Convert(stored, 0);
                    Assert.True(expected.EqualsExact(read), $"{zone.Id}: {read:O} for {expected:O}");
                }
            }
        }
    }

    // .NET gives Sydney its winter offset for the last eleven hours of 2037, which end at midnight: the midnights around them
    // have one offset. Every zone, the hours around each new year.
    [Fact]
    public void AnOffsetThatLastsLessThanADayIsTheZonesToo()
    {
        foreach (TimeZoneInfo zone in TimeZoneInfo.GetSystemTimeZones())
        {
            VortexType type = VortexType.Timestamp(TimeUnit.Microseconds, zone.Id);
            Temporal.Zoneds column = Temporal.Zoneds.Of(type);
            ZoneCursor cursor = default;
            for (int year = 1950; year < 2060; year++)
            {
                DateTime start = new DateTime(year, 1, 1, 0, 0, 0, DateTimeKind.Utc);
                for (int hour = -36; hour <= 36; hour += 3)
                {
                    long stored = (start.AddHours(hour).Ticks - DateTime.UnixEpoch.Ticks) / TimeSpan.TicksPerMicrosecond;
                    foreach (long at in (long[])[stored - 1, stored])
                    {
                        DateTimeOffset expected = Temporal.Zoneds.One(type, at, 0);
                        Assert.True(expected.EqualsExact(column.Convert(at, 0)), $"{zone.Id}: {expected:O}");
                        Assert.Equal(expected.Offset.TotalMicroseconds, ZoneOffsets.For(type.ZoneInfo).OffsetAt(at, 1_000_000, ref cursor));
                    }
                }
            }
        }
    }

    // Windows says that a zone changes its offset at 23:59:59.999, Haiti's among them: a millisecond before the second a year's
    // changes are kept at.
    [Fact]
    public void AnOffsetThatChangesWithinASecondIsTheZonesToo()
    {
        TimeZoneInfo.TransitionTime Midnight(int month, int day) =>
            TimeZoneInfo.TransitionTime.CreateFixedDateRule(new DateTime(1, 1, 1, 23, 59, 59, 999), month, day);
        TimeZoneInfo zone = TimeZoneInfo.CreateCustomTimeZone("Within a second", TimeSpan.FromHours(-5), "Within a second", "Winter", "Summer",
            [TimeZoneInfo.AdjustmentRule.CreateAdjustmentRule(DateTime.MinValue.Date, DateTime.MaxValue.Date, TimeSpan.FromHours(1), Midnight(4, 2), Midnight(10, 29))]);
        VortexType type = VortexType.Timestamp(TimeUnit.Microseconds, "UTC");
        Temporal.Zoneds column = Temporal.Zoneds.Of(type, zone);
        for (int year = 1980; year < 2040; year++)
        {
            foreach ((int month, int day) in ((int, int)[])[(4, 2), (10, 28)])
            {
                long from = new DateTime(year, month, day, 0, 0, 0, DateTimeKind.Utc).Ticks;
                long change = Change(zone, from, from + (TimeSpan.TicksPerDay * 3));
                Assert.NotEqual(0, change % TimeSpan.TicksPerSecond);
                long second = change - (change % TimeSpan.TicksPerSecond);
                foreach (long ticks in (long[])[second - 10, second, change - 10, change, change + 10, second + TimeSpan.TicksPerSecond, change - 10, second])
                {
                    Assert.True(TemporalUnits.TryZoned(ticks, zone, out DateTimeOffset expected));
                    DateTimeOffset read = column.Convert((ticks - DateTime.UnixEpoch.Ticks) / TimeSpan.TicksPerMicrosecond, 0);
                    Assert.True(expected.EqualsExact(read), $"{read:O} for {expected:O}");
                }
            }
        }
    }

    /// <summary>The first tick in (<paramref name="from"/>, <paramref name="to"/>] whose offset is that of <paramref name="to"/>.</summary>
    private static long Change(TimeZoneInfo zone, long from, long to)
    {
        TimeSpan after = zone.GetUtcOffset(new DateTime(to, DateTimeKind.Utc));
        while (to - from > 1)
        {
            long middle = from + ((to - from) / 2);
            if (zone.GetUtcOffset(new DateTime(middle, DateTimeKind.Utc)) == after)
            {
                to = middle;
            }
            else
            {
                from = middle;
            }
        }

        return to;
    }
}
