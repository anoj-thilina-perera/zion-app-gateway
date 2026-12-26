using System.Globalization;

namespace Zion.AppGateway;

/// <param name="Since">The list has every request since then.</param>
/// <param name="Requests">The newest first.</param>
public sealed record RecentRequestList(DateTimeOffset Since, IReadOnlyList<RecentRequest> Requests);

/// <summary>The most recent requests of this gateway instance, in memory only.</summary>
public sealed class RecentRequests(TimeProvider time, int keeps)
{
    public const string Setting = "Gateway:RecentRequests";
    private const int Default = 1000;
    private const int Most = 5000;

    private static readonly TimeSpan LongestAge = TimeSpan.FromMinutes(60);

    private readonly object _gate = new();
    private readonly Queue<RecentRequest> _requests = new();

    // The start of the program, the last Clear, or the newest request that had to make room for another.
    private DateTimeOffset _completeSince = time.GetUtcNow();
    private long _lastId;

    public int Keeps => keeps;

    public bool IsOn => keeps > 0;

    public static RecentRequests From(IConfiguration configuration, TimeProvider time)
    {
        var text = configuration[Setting];
        if (string.IsNullOrWhiteSpace(text))
        {
            return new RecentRequests(time, Default);
        }

        if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var keeps) || keeps > Most)
        {
            throw new InvalidOperationException(
                $"{Setting} is '{text}'. Use a whole number from 0 to {Most}. 0 turns the list off.");
        }

        return new RecentRequests(time, keeps);
    }

    /// <summary>Sets the id and the time of the request itself.</summary>
    public void Add(RecentRequest request)
    {
        if (!IsOn)
        {
            return;
        }

        var now = time.GetUtcNow();
        lock (_gate)
        {
            RemoveOld(now);
            if (_requests.Count == keeps)
            {
                CompleteSince(_requests.Dequeue().At);
            }

            _requests.Enqueue(request with { Id = ++_lastId, At = now });
        }
    }

    public RecentRequestList Read()
    {
        var now = time.GetUtcNow();
        lock (_gate)
        {
            RemoveOld(now);
            var oldest = now - LongestAge;
            return new RecentRequestList(_completeSince > oldest ? _completeSince : oldest, [.. _requests.Reverse()]);
        }
    }

    public void Clear()
    {
        var now = time.GetUtcNow();
        lock (_gate)
        {
            _requests.Clear();
            CompleteSince(now);
        }
    }

    private void RemoveOld(DateTimeOffset now)
    {
        while (_requests.TryPeek(out var oldest) && now - oldest.At > LongestAge)
        {
            _requests.Dequeue();
        }
    }

    // The clock can go back a little, but the list never becomes complete again for an earlier time.
    private void CompleteSince(DateTimeOffset at)
    {
        if (at > _completeSince)
        {
            _completeSince = at;
        }
    }
}
