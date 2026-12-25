namespace Zion.AppGateway;

/// <summary>The requests of one route in the last 15 minutes. The times are null when nothing was measured.</summary>
public sealed record TrafficRow(
    string Route, string AnsweredBy, int Requests, int Denied, int Limited, int Failed, TimeSpan? P50, TimeSpan? P95, TimeSpan? P99);

/// <summary>Counts requests per route and answer, and how long they took, for the last 15 minutes.</summary>
public sealed class Traffic(TimeProvider time)
{
    private const int PartCount = 15;
    private static readonly double[] Borders = BuildBorders();
    private readonly object _gate = new();
    private readonly Dictionary<(string Route, string AnsweredBy), Part[]> _entries = new(KeyComparer.Instance);

    /// <param name="elapsed">Null for a connection that stays open, which counts but has no useful time.</param>
    public void Add(string route, string answeredBy, int status, TimeSpan? elapsed)
    {
        var minute = MinuteOf(time.GetUtcNow());
        var group = elapsed is { } duration ? GroupOf(duration) : -1;
        lock (_gate)
        {
            var key = (route, answeredBy);
            if (!_entries.TryGetValue(key, out var parts))
            {
                parts = NewParts();
                _entries[key] = parts;
            }

            var part = parts[SlotOf(minute)];
            if (part.Minute != minute)
            {
                part.Reset(minute);
            }

            part.Requests++;
            switch (status)
            {
                case 401 or 403:
                    part.Denied++;
                    break;
                case 429:
                    part.Limited++;
                    break;
                case >= 500:
                    part.Failed++;
                    break;
            }

            if (group >= 0)
            {
                part.Times[group]++;
            }
        }
    }

    /// <summary>One row per route and answer that had requests, by name.</summary>
    public IReadOnlyList<TrafficRow> Rows()
    {
        var current = MinuteOf(time.GetUtcNow());
        lock (_gate)
        {
            return _entries
                .Select(entry => RowOf(entry.Key, entry.Value, current))
                .OfType<TrafficRow>()
                .OrderBy(row => row.Route, StringComparer.OrdinalIgnoreCase)
                .ThenBy(row => row.AnsweredBy, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
    }

    private static long MinuteOf(DateTimeOffset now) => now.UtcDateTime.Ticks / TimeSpan.TicksPerMinute;

    private static int SlotOf(long minute) => (int)(minute % PartCount);

    private static double[] BuildBorders()
    {
        var borders = new List<double> { 1.0 };
        while (borders[^1] < 300_000)
        {
            borders.Add(borders[^1] * 1.25);
        }

        return [.. borders];
    }

    private static int GroupOf(TimeSpan elapsed)
    {
        var milliseconds = elapsed.TotalMilliseconds;
        if (milliseconds <= Borders[0])
        {
            return 0;
        }

        var index = Array.BinarySearch(Borders, milliseconds);
        return index < 0 ? ~index : index;
    }

    private static TimeSpan? Percentile(int[] times, int count, double percentile)
    {
        if (count == 0)
        {
            return null;
        }

        var target = (int)Math.Ceiling(count * percentile);
        var running = 0;
        for (var group = 0; group < times.Length; group++)
        {
            running += times[group];
            if (running >= target)
            {
                return MiddleOf(group);
            }
        }

        return MiddleOf(times.Length - 1);
    }

    private static TimeSpan MiddleOf(int group) =>
        group == 0 ? TimeSpan.FromMilliseconds(0.5)
        : group >= Borders.Length ? TimeSpan.FromMilliseconds(300_000)
        : TimeSpan.FromMilliseconds(Math.Sqrt(Borders[group - 1] * Borders[group]));

    private static TrafficRow? RowOf((string Route, string AnsweredBy) key, Part[] parts, long currentMinute)
    {
        var firstMinute = currentMinute - (PartCount - 1);
        var live = parts.Where(part => part.Minute >= firstMinute && part.Minute <= currentMinute).ToList();
        if (live.Count == 0)
        {
            return null;
        }

        var times = Enumerable.Range(0, Borders.Length + 1).Select(group => live.Sum(part => part.Times[group])).ToArray();
        var measured = times.Sum();
        return new TrafficRow(
            key.Route, key.AnsweredBy, live.Sum(part => part.Requests), live.Sum(part => part.Denied),
            live.Sum(part => part.Limited), live.Sum(part => part.Failed),
            Percentile(times, measured, 0.50), Percentile(times, measured, 0.95), Percentile(times, measured, 0.99));
    }

    private static Part[] NewParts() => [.. Enumerable.Range(0, PartCount).Select(_ => new Part())];

    private sealed class Part
    {
        public long Minute = long.MinValue;
        public int Requests, Denied, Limited, Failed;
        public int[] Times = new int[Borders.Length + 1];

        public void Reset(long minute)
        {
            Minute = minute;
            Requests = Denied = Limited = Failed = 0;
            Array.Clear(Times);
        }
    }

    private sealed class KeyComparer : IEqualityComparer<(string Route, string AnsweredBy)>
    {
        public static readonly KeyComparer Instance = new();

        public bool Equals((string Route, string AnsweredBy) left, (string Route, string AnsweredBy) right) =>
            StringComparer.OrdinalIgnoreCase.Equals(left.Route, right.Route)
            && StringComparer.OrdinalIgnoreCase.Equals(left.AnsweredBy, right.AnsweredBy);

        public int GetHashCode((string Route, string AnsweredBy) key) =>
            HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(key.Route),
                StringComparer.OrdinalIgnoreCase.GetHashCode(key.AnsweredBy));
    }
}
