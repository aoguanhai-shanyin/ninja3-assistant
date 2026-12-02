using System.Diagnostics;

namespace Ninja3Worker;

internal sealed class Timing
{
    private readonly long[] buckets = new long[1002];

    public void Record(long start, long end)
    {
        long milliseconds = (long)Math.Ceiling(Stopwatch.GetElapsedTime(start, end).TotalMilliseconds);
        Interlocked.Increment(ref buckets[(int)Math.Clamp(milliseconds, 0, buckets.Length - 1)]);
    }

    public TimingSummary Snapshot()
    {
        Span<long> counts = stackalloc long[buckets.Length];
        long total = 0;
        for (int i = 0; i < counts.Length; i++)
            total += counts[i] = Volatile.Read(ref buckets[i]);
        if (total == 0)
            return new(0, null, null, 0);

        return new(total, Percentile(counts, .95, total), Percentile(counts, .99, total), counts[^1]);

        static int? Percentile(ReadOnlySpan<long> counts, double fraction, long total)
        {
            long rank = (long)Math.Ceiling(total * fraction);
            for (int i = 0; i < counts.Length; i++)
            {
                rank -= counts[i];
                if (rank <= 0)
                    return i == counts.Length - 1 ? null : i;
            }
            return null;
        }
    }
}

internal readonly record struct TimingSummary(long Count, int? P95Ms, int? P99Ms, long Over1000Ms);
