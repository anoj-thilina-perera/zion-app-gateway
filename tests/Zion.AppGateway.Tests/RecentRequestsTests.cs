using Microsoft.Extensions.Configuration;

namespace Zion.AppGateway.Tests;

public sealed class RecentRequestsTests
{
    private static readonly DateTimeOffset Start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void From_uses_1000_without_a_value(string? value)
    {
        var requests = FromSetting(value);
        Assert.Equal(1000, requests.Keeps);
        Assert.True(requests.IsOn);
    }

    [Theory]
    [InlineData("0", 0)]
    [InlineData("25", 25)]
    [InlineData("5000", 5000)]
    public void From_reads_the_setting(string value, int expected)
    {
        var requests = FromSetting(value);
        Assert.Equal(expected, requests.Keeps);
        Assert.Equal(expected > 0, requests.IsOn);
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("-1")]
    [InlineData("5001")]
    [InlineData("1.5")]
    public void From_rejects_a_bad_value(string value)
    {
        var error = Assert.Throws<InvalidOperationException>(() => FromSetting(value));
        Assert.Equal(
            $"Gateway:RecentRequests is '{value}'. Use a whole number from 0 to 5000. 0 turns the list off.",
            error.Message);
    }

    [Fact]
    public void Add_sets_the_id_and_the_time()
    {
        var clock = NewClock();
        var requests = new RecentRequests(clock, 10);
        clock.Now = Start.AddSeconds(5);
        requests.Add(Request());
        var stored = Assert.Single(requests.Read().Requests);
        Assert.Equal(1, stored.Id);
        Assert.Equal(Start.AddSeconds(5), stored.At);
    }

    [Fact]
    public void Read_lists_newest_first_and_returns_a_copy()
    {
        var clock = NewClock();
        var requests = new RecentRequests(clock, 10);
        for (var second = 0; second < 3; second++)
        {
            clock.Now = Start.AddSeconds(second);
            requests.Add(Request());
        }
        var before = requests.Read();
        requests.Add(Request());
        Assert.Equal([3L, 2L, 1L], before.Requests.Select(stored => stored.Id));
        Assert.Equal(4, requests.Read().Requests.Count);
    }

    [Fact]
    public void Full_list_removes_the_oldest_and_moves_since()
    {
        var clock = NewClock();
        var requests = new RecentRequests(clock, 2);
        for (var minute = 1; minute <= 3; minute++)
        {
            clock.Now = Start.AddMinutes(minute);
            requests.Add(Request());
        }
        var list = requests.Read();
        Assert.Equal([3L, 2L], list.Requests.Select(stored => stored.Id));
        Assert.Equal(Start.AddMinutes(1), list.Since);
    }

    [Fact]
    public void Clear_empties_and_moves_since()
    {
        var clock = NewClock();
        var requests = new RecentRequests(clock, 10);
        requests.Add(Request());
        clock.Now = Start.AddMinutes(5);
        requests.Clear();
        var list = requests.Read();
        Assert.Empty(list.Requests);
        Assert.Equal(Start.AddMinutes(5), list.Since);
        requests.Add(Request());
        Assert.Equal(2, Assert.Single(requests.Read().Requests).Id);
    }

    [Fact]
    public void Since_starts_at_creation_then_at_most_sixty_minutes_ago()
    {
        var clock = NewClock();
        var requests = new RecentRequests(clock, 10);
        clock.Now = Start.AddMinutes(1);
        Assert.Equal(Start, requests.Read().Since);
        clock.Now = Start.AddHours(3);
        Assert.Equal(Start.AddHours(2), requests.Read().Since);
    }

    [Fact]
    public void Sixty_minutes_keeps_and_one_tick_more_drops()
    {
        var clock = NewClock();
        var requests = new RecentRequests(clock, 10);
        requests.Add(Request());
        clock.Now = Start.AddMinutes(59);
        requests.Add(Request());
        clock.Now = Start.AddHours(1);
        Assert.Equal([2L, 1L], requests.Read().Requests.Select(stored => stored.Id));
        clock.Now = Start.AddHours(1).AddTicks(1);
        Assert.Equal([2L], requests.Read().Requests.Select(stored => stored.Id));
    }

    [Fact]
    public void Old_requests_are_removed_on_add()
    {
        var clock = NewClock();
        var requests = new RecentRequests(clock, 10);
        requests.Add(Request());
        clock.Now = Start.AddHours(2);
        requests.Add(Request());
        Assert.Equal([2L], requests.Read().Requests.Select(stored => stored.Id));
    }

    [Fact]
    public void Zero_turns_the_list_off()
    {
        var requests = new RecentRequests(NewClock(), 0);
        requests.Add(Request());
        var list = requests.Read();
        Assert.False(requests.IsOn);
        Assert.Empty(list.Requests);
        Assert.Equal(Start, list.Since);
    }

    [Fact]
    public void Since_never_goes_back_when_the_clock_does()
    {
        var clock = NewClock();
        var requests = new RecentRequests(clock, 1);
        clock.Now = Start.AddMinutes(10);
        requests.Clear();
        clock.Now = Start.AddMinutes(9);
        requests.Add(Request());
        requests.Add(Request());

        Assert.Equal(Start.AddMinutes(10), requests.Read().Since);
    }

    [Fact]
    public void Clock_going_back_keeps_the_newest_requests()
    {
        var clock = NewClock();
        var requests = new RecentRequests(clock, 10);
        clock.Now = Start.AddMinutes(10);
        requests.Add(Request());
        clock.Now = Start.AddMinutes(9);
        requests.Add(Request());
        Assert.Equal([2L, 1L], requests.Read().Requests.Select(stored => stored.Id));
        clock.Now = Start.AddMinutes(10);
        requests.Add(Request());
        Assert.Equal(3, requests.Read().Requests.Count);
    }

    [Fact]
    public async Task Reads_stay_ordered_while_threads_add()
    {
        var requests = new RecentRequests(NewClock(), 1000);
        var done = 0;
        var reader = Task.Run(() =>
        {
            while (Volatile.Read(ref done) == 0)
            {
                AssertValid(requests.Read());
            }
        });
        var writers = Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
        {
            for (var index = 0; index < 500; index++)
            {
                requests.Add(Request());
            }
        })).ToArray();
        await Task.WhenAll(writers);
        Volatile.Write(ref done, 1);
        await reader;
        var list = requests.Read();
        AssertValid(list);
        Assert.Equal(1000, list.Requests.Count);
        Assert.Equal(4000, list.Requests[0].Id);
        Assert.Equal(3001, list.Requests[^1].Id);
    }

    private static void AssertValid(RecentRequestList list)
    {
        Assert.True(list.Requests.Count <= 1000);
        for (var index = 1; index < list.Requests.Count; index++)
        {
            Assert.Equal(list.Requests[index - 1].Id - 1, list.Requests[index].Id);
        }
    }

    private static RecentRequests FromSetting(string? value) =>
        RecentRequests.From(
            new ConfigurationBuilder().AddInMemoryCollection(value is null ? [] : new Dictionary<string, string?> { [RecentRequests.Setting] = value }).Build(),
            NewClock());

    private static RecentRequest Request() =>
        new(0, default, "GET", "/dev/shop/api/orders/[hidden]", 502, 12.3, "dev-shop-api", "dev", "dev-shop-api",
            "https://shop-api-dev.example.com/", "mobile", "RequestTimedOut", "0HNABC:00000001", null);

    private static Clock NewClock() => new() { Now = Start };

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; }

        public override DateTimeOffset GetUtcNow() => Now;
    }
}
