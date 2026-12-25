namespace Zion.AppGateway;

/// <summary>How many requests a client made in the current minute and on the current day (UTC).</summary>
public sealed record ApiUsage(int Minute, int Day);

/// <summary>The limit a request went over, and how long until it can work again.</summary>
public sealed record ApiLimit(int Requests, string Per, TimeSpan RetryAfter);

/// <summary>
/// The clients in use and their request counts. The counts are in memory, so each gateway
/// instance counts on its own, and a restart starts at zero.
/// </summary>
public sealed class ApiClients(TimeProvider time)
{
    private readonly object _gate = new();
    private readonly Dictionary<string, Counter> _counters = new(StringComparer.OrdinalIgnoreCase);
    private volatile ClientsInUse _inUse = new([], new Dictionary<string, ApiClient>(StringComparer.OrdinalIgnoreCase));

    public IReadOnlyList<ApiClient> All => _inUse.All;

    /// <summary>Replaces all clients. Clients that stay keep their counts.</summary>
    public void Use(IReadOnlyList<ApiClient> clients)
    {
        var byHash = new Dictionary<string, ApiClient>(StringComparer.OrdinalIgnoreCase);
        foreach (var client in clients)
        {
            foreach (var hash in client.KeyHashes)
            {
                byHash[hash] = client;
            }
        }

        lock (_gate)
        {
            var names = clients.Select(client => client.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var name in _counters.Keys.Where(key => !names.Contains(key)).ToList())
            {
                _counters.Remove(name);
            }

            // One swap, so another thread never sees half of a change.
            _inUse = new ClientsInUse(clients, byHash);
        }
    }

    /// <summary>The client this key belongs to, or null when nobody has it.</summary>
    public ApiClient? Find(string key) => _inUse.ByHash.GetValueOrDefault(ApiKey.Hash(key));

    /// <summary>Counts a request. When it goes over a limit, it isn't counted and the limit is returned.</summary>
    public ApiLimit? Count(ApiClient client)
    {
        var counter = CounterFor(client);
        var now = time.GetUtcNow().ToUniversalTime();
        lock (counter)
        {
            ResetWindows(counter, now);
            var minuteReached = client.RequestsPerMinute is { } perMinute && counter.MinuteCount >= perMinute;
            var dayReached = client.RequestsPerDay is { } perDay && counter.DayCount >= perDay;
            if (minuteReached && dayReached)
            {
                // Waiting for the next minute would not help when the day is used up too.
                return DayLimit(client, now);
            }

            if (minuteReached)
            {
                return new ApiLimit(client.RequestsPerMinute!.Value, "minute", StartOfMinute(now).AddMinutes(1) - now);
            }

            if (dayReached)
            {
                return DayLimit(client, now);
            }

            counter.MinuteCount++;
            counter.DayCount++;
            return null;
        }
    }

    public ApiUsage UsageOf(ApiClient client)
    {
        var now = time.GetUtcNow().ToUniversalTime();
        var counter = CounterFor(client);
        lock (counter)
        {
            var minute = counter.MinuteStart == StartOfMinute(now) ? counter.MinuteCount : 0;
            var day = counter.Day == DateOnly.FromDateTime(now.UtcDateTime) ? counter.DayCount : 0;
            return new ApiUsage(minute, day);
        }
    }

    private static void ResetWindows(Counter counter, DateTimeOffset now)
    {
        var minute = StartOfMinute(now);
        if (counter.MinuteStart != minute)
        {
            counter.MinuteStart = minute;
            counter.MinuteCount = 0;
        }

        var day = DateOnly.FromDateTime(now.UtcDateTime);
        if (counter.Day != day)
        {
            counter.Day = day;
            counter.DayCount = 0;
        }
    }

    private static ApiLimit DayLimit(ApiClient client, DateTimeOffset now) =>
        new(client.RequestsPerDay!.Value, "day", EndOfDay(now) - now);

    private static DateTimeOffset StartOfMinute(DateTimeOffset now) =>
        new(now.Year, now.Month, now.Day, now.Hour, now.Minute, 0, TimeSpan.Zero);

    private static DateTimeOffset EndOfDay(DateTimeOffset now) =>
        new DateTimeOffset(now.Year, now.Month, now.Day, 0, 0, 0, TimeSpan.Zero).AddDays(1);

    private Counter CounterFor(ApiClient client)
    {
        lock (_gate)
        {
            if (!_counters.TryGetValue(client.Name, out var counter))
            {
                counter = new Counter();
                _counters[client.Name] = counter;
            }

            return counter;
        }
    }

    private sealed class Counter
    {
        public DateTimeOffset MinuteStart { get; set; }
        public int MinuteCount { get; set; }
        public DateOnly Day { get; set; }
        public int DayCount { get; set; }
    }

    private sealed record ClientsInUse(IReadOnlyList<ApiClient> All, Dictionary<string, ApiClient> ByHash);
}
