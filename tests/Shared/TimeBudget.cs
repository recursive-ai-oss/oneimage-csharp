using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using Xunit;

namespace OneImage.TestSupport;

/// <summary>
/// Time limits for tests that guard against a hang or a runaway algorithm (hostile input, quadratic blowups).
/// A fixed wall-clock bound fails on a slow or busy machine for no reason, so each bound is a figure tuned on a fast
/// machine multiplied by how much slower this process is running right now, measured with a small fixed workload.
/// The runaway cases these tests exist for take minutes or never finish, so they stay far above any scaled bound.
/// </summary>
internal static class TimeBudget
{
    /// <summary>The whole-test limit for loops that run many small cases: far above any honest run, below a real hang.</summary>
    public static readonly TimeSpan Backstop = TimeSpan.FromMinutes(10);

    // How long the calibration workload takes on the machine the tuned bounds were written on.
    private const double ReferenceMilliseconds = 13.0;
    private const double MaxSlowdown = 200;

    /// <summary>How many times slower than the reference machine this process is at the moment of the call (at least 1).</summary>
    public static double Slowdown()
    {
        double best = double.MaxValue;
        for (int run = 0; run < 3; run++)
        {
            long t0 = Stopwatch.GetTimestamp();
            Spin();
            best = Math.Min(best, Stopwatch.GetElapsedTime(t0).TotalMilliseconds);
        }

        return Math.Clamp(best / ReferenceMilliseconds, 1.0, MaxSlowdown);
    }

    /// <summary>Asserts <paramref name="elapsed"/> is within <paramref name="tuned"/>, stretched by the current slowdown.</summary>
    public static void AssertWithin(TimeSpan elapsed, TimeSpan tuned, string? what = null)
    {
        double slowdown = Slowdown();
        TimeSpan bound = tuned * slowdown;
        string? log = Environment.GetEnvironmentVariable("ONEIMAGE_TIMEBUDGET_LOG");
        if (log is not null)
        {
            File.AppendAllText(log, $"{what}\t{elapsed.TotalMilliseconds:F0} ms\ttuned {tuned.TotalMilliseconds:F0} ms\tslowdown {slowdown:F2}\n");
        }

        Assert.True(elapsed <= bound, $"{what}: took {elapsed}, limit {bound} ({tuned} x slowdown {slowdown:F1})");
    }

    /// <summary>
    /// Asserts that work which should grow linearly with its input does: <paramref name="large"/> handles <paramref name="sizeRatio"/>
    /// times the input of <paramref name="small"/>, and may take at most three times the linear expectation (quadratic growth would
    /// take <paramref name="sizeRatio"/> times the linear figure). Both run in the same process, so machine speed cancels out.
    /// The small run is timed twice (the first includes JIT) and a slow large run is repeated once before it counts, so a
    /// stall on a busy machine does not fail it while real super-linear growth fails both times.
    /// </summary>
    public static void AssertLinear(Action small, Action large, int sizeRatio, string what)
    {
        double smallMs = Math.Min(Time(small), Time(small));
        double limitMs = (3.0 * sizeRatio * smallMs) + 1000;
        double largeMs = Time(large);
        if (largeMs > limitMs)
        {
            largeMs = Math.Min(largeMs, Time(large));
        }

        Assert.True(largeMs <= limitMs, $"{what}: 1/{sizeRatio} size took {smallMs:F0} ms, full size {largeMs:F0} ms, limit {limitMs:F0} ms");
        Assert.True(largeMs < Backstop.TotalMilliseconds, $"{what}: took {largeMs:F0} ms");
    }

    private static double Time(Action a)
    {
        long t0 = Stopwatch.GetTimestamp();
        a();
        return Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
    }

    // Integer arithmetic with dependent loads, like the parsers and rasterizers under test.
    private static void Spin()
    {
        uint[] table = new uint[1 << 16];
        uint x = 12345;
        for (int i = 0; i < table.Length; i++)
        {
            x = (x * 1664525) + 1013904223;
            table[i] = x;
        }

        uint acc = 0;
        for (int i = 0; i < 4_000_000; i++)
        {
            acc = (acc * 31) + table[(acc ^ (uint)i) & 0xFFFF];
        }

        GC.KeepAlive(table);
        if (acc == 1)
        {
            Thread.Yield();
        }
    }
}
