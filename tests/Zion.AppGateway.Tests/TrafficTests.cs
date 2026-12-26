using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting.Internal;
using Yarp.ReverseProxy.Configuration;
using Yarp.ReverseProxy.Forwarder;
using Yarp.ReverseProxy.Model;

namespace Zion.AppGateway.Tests;

/// <summary>Checks of the request counts, rows and percentiles.</summary>
public sealed class TrafficTests
{
    private static readonly DateTimeOffset Start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Counts_each_status_group()
    {
        var traffic = new Traffic(NewClock());
        int[] statuses = [200, 301, 401, 403, 404, 429, 499, 500, 502, 504];
        foreach (var status in statuses)
        {
            traffic.Add("api", "backend", status, TimeSpan.FromMilliseconds(5));
        }

        var row = Assert.Single(traffic.Rows());
        Assert.Equal(10, row.Requests);
        Assert.Equal(2, row.Denied);
        Assert.Equal(1, row.Limited);
        Assert.Equal(3, row.Failed);
    }

    [Fact]
    public void Two_answers_on_one_route_are_two_rows()
    {
        var traffic = new Traffic(NewClock());
        traffic.Add("api", "first", 200, null);
        traffic.Add("api", "second", 200, null);

        var rows = traffic.Rows();
        Assert.Equal(2, rows.Count);
        Assert.Equal(1, rows.Single(row => row.AnsweredBy == "first").Requests);
        Assert.Equal(1, rows.Single(row => row.AnsweredBy == "second").Requests);
    }

    [Fact]
    public void Names_in_another_case_are_one_row()
    {
        var traffic = new Traffic(NewClock());
        traffic.Add("api", "Backend", 200, null);
        traffic.Add("API", "backend", 404, null);

        var row = Assert.Single(traffic.Rows());
        Assert.Equal(2, row.Requests);
    }

    [Fact]
    public void Rows_sort_by_route_then_answer()
    {
        var traffic = new Traffic(NewClock());
        traffic.Add("beta", "one", 200, null);
        traffic.Add("alpha", "zed", 200, null);
        traffic.Add("alpha", "abe", 200, null);

        var rows = traffic.Rows();
        Assert.Equal(["alpha/abe", "alpha/zed", "beta/one"], rows.Select(row => $"{row.Route}/{row.AnsweredBy}"));
    }

    [Fact]
    public void No_rows_at_the_start()
    {
        var traffic = new Traffic(NewClock());
        Assert.Empty(traffic.Rows());
    }

    [Fact]
    public void Window_keeps_fourteen_minutes()
    {
        var clock = NewClock();
        var traffic = new Traffic(clock);
        traffic.Add("api", "backend", 200, null);
        traffic.Add("other", "backend", 200, null);

        clock.Now = Start.AddMinutes(14);
        var rows = traffic.Rows();
        Assert.Equal(2, rows.Count);
        Assert.All(rows, row => Assert.Equal(1, row.Requests));

        clock.Now = Start.AddMinutes(15);
        traffic.Add("api", "backend", 200, null);
        var row = Assert.Single(traffic.Rows());
        Assert.Equal("api", row.Route);
        Assert.Equal(1, row.Requests);
    }

    [Fact]
    public void Long_pause_starts_again()
    {
        var clock = NewClock();
        var traffic = new Traffic(clock);
        traffic.Add("api", "backend", 200, null);
        clock.Now = Start.AddDays(3);
        traffic.Add("api", "backend", 404, null);

        var row = Assert.Single(traffic.Rows());
        Assert.Equal(1, row.Requests);
    }

    [Fact]
    public void Equal_times_have_the_same_percentiles()
    {
        var traffic = new Traffic(NewClock());
        for (var index = 0; index < 100; index++)
        {
            traffic.Add("api", "backend", 200, TimeSpan.FromMilliseconds(120));
        }

        var row = Assert.Single(traffic.Rows());
        AssertNear(row.P50, 120);
        AssertNear(row.P95, 120);
        AssertNear(row.P99, 120);
    }

    [Fact]
    public void Slow_tail_shows_in_p99()
    {
        var traffic = new Traffic(NewClock());
        for (var index = 0; index < 98; index++)
        {
            traffic.Add("api", "backend", 200, TimeSpan.FromMilliseconds(10));
        }

        traffic.Add("api", "backend", 200, TimeSpan.FromSeconds(2));
        traffic.Add("api", "backend", 200, TimeSpan.FromSeconds(2));

        var row = Assert.Single(traffic.Rows());
        AssertNear(row.P50, 10);
        AssertNear(row.P95, 10);
        AssertNear(row.P99, 2000);
    }

    [Fact]
    public void One_single_request_has_times()
    {
        var traffic = new Traffic(NewClock());
        traffic.Add("api", "backend", 200, TimeSpan.FromMilliseconds(50));

        var row = Assert.Single(traffic.Rows());
        AssertNear(row.P50, 50);
        AssertNear(row.P95, 50);
        AssertNear(row.P99, 50);
    }

    [Fact]
    public void Zero_milliseconds_is_the_first_group()
    {
        var traffic = new Traffic(NewClock());
        traffic.Add("api", "backend", 200, TimeSpan.Zero);

        var row = Assert.Single(traffic.Rows());
        var half = TimeSpan.FromMilliseconds(0.5);
        Assert.Equal(half, row.P50);
        Assert.Equal(half, row.P95);
        Assert.Equal(half, row.P99);
    }

    [Fact]
    public void Ten_minutes_stay_in_the_window()
    {
        var clock = NewClock();
        var traffic = new Traffic(clock);
        for (var minute = 0; minute < 10; minute++)
        {
            clock.Now = Start.AddMinutes(minute);
            traffic.Add("api", "backend", 200, null);
        }

        clock.Now = Start.AddMinutes(14);
        Assert.Equal(10, Assert.Single(traffic.Rows()).Requests);
        clock.Now = Start.AddMinutes(15);
        Assert.Equal(9, Assert.Single(traffic.Rows()).Requests);
    }

    [Fact]
    public void P95_leaves_out_exactly_the_slowest_five_of_a_hundred()
    {
        var traffic = new Traffic(NewClock());
        for (var i = 0; i < 100; i++)
        {
            traffic.Add("api", "backend", 200, TimeSpan.FromMilliseconds(i < 95 ? 10 : 2000));
        }

        var row = Assert.Single(traffic.Rows());
        Assert.InRange(row.P95!.Value.TotalMilliseconds, 8.8, 11.2);
        Assert.InRange(row.P99!.Value.TotalMilliseconds, 1760, 2240);
    }

    [Fact]
    public void Times_from_before_the_window_are_gone()
    {
        var clock = NewClock();
        var traffic = new Traffic(clock);
        traffic.Add("api", "backend", 200, TimeSpan.FromSeconds(2));

        clock.Now = Start.AddMinutes(15);
        traffic.Add("api", "backend", 200, TimeSpan.FromMilliseconds(10));

        var row = Assert.Single(traffic.Rows());
        Assert.Equal(1, row.Requests);
        Assert.InRange(row.P99!.Value.TotalMilliseconds, 8.8, 11.2);
    }

    [Theory]
    [InlineData(200, true)]
    [InlineData(101, false)]
    public void A_websocket_counts_but_has_no_time(int status, bool hasTime)
    {
        var traffic = new Traffic(NewClock());
        var route = new RouteModel(new RouteConfig { RouteId = "chat" }, null, HttpTransformer.Default);
        var context = new DefaultHttpContext();
        context.SetEndpoint(new Endpoint(null, new EndpointMetadataCollection(route), null));
        context.Response.StatusCode = status;

        NewRecorder(traffic).Record(context, TimeSpan.FromMinutes(5), null);

        var row = Assert.Single(traffic.Rows());
        Assert.Equal(1, row.Requests);
        Assert.Equal(hasTime, row.P50 is not null);
    }

    [Fact]
    public void Null_elapsed_counts_without_times()
    {
        var traffic = new Traffic(NewClock());
        traffic.Add("api", "gateway", 401, null);
        traffic.Add("api", "gateway", 200, null);

        var row = Assert.Single(traffic.Rows());
        Assert.Equal(2, row.Requests);
        Assert.Equal(1, row.Denied);
        Assert.Null(row.P50);
        Assert.Null(row.P95);
        Assert.Null(row.P99);
    }

    [Fact]
    public async Task Many_threads_lose_nothing()
    {
        var traffic = new Traffic(NewClock());
        var tasks = new Task[8];
        for (var worker = 0; worker < tasks.Length; worker++)
        {
            tasks[worker] = Task.Run(() =>
            {
                for (var index = 0; index < 5000; index++)
                {
                    traffic.Add("api", "backend", 200, TimeSpan.FromMilliseconds(5));
                }
            });
        }

        await Task.WhenAll(tasks);
        Assert.Equal(40_000, Assert.Single(traffic.Rows()).Requests);
    }

    [Fact]
    public void Clock_going_back_does_not_throw()
    {
        var clock = NewClock();
        var traffic = new Traffic(clock);
        clock.Now = Start.AddMinutes(10);
        traffic.Add("api", "backend", 200, null);
        clock.Now = Start.AddMinutes(5);
        traffic.Add("api", "backend", 200, null);

        Assert.True(Assert.Single(traffic.Rows()).Requests >= 1);

        clock.Now = Start.AddMinutes(10);
        traffic.Add("api", "backend", 200, null);
        Assert.NotEmpty(traffic.Rows());
    }

    private static TrafficRecorder NewRecorder(Traffic traffic) =>
        new(traffic, new RecentRequests(NewClock(), 0), AdminAccess.From(new ConfigurationBuilder().Build(), new HostingEnvironment()));

    private static Clock NewClock() => new() { Now = Start };

    private static void AssertNear(TimeSpan? value, double milliseconds)
    {
        Assert.NotNull(value);
        Assert.InRange(value.Value.TotalMilliseconds, milliseconds * 0.88, milliseconds * 1.12);
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; }

        public override DateTimeOffset GetUtcNow() => Now;
    }
}
