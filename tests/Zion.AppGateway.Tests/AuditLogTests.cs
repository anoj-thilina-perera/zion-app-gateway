using System.Globalization;

namespace Zion.AppGateway.Tests;

public sealed class AuditLogTests : IDisposable
{
    private static readonly DateTimeOffset Start = new DateTimeOffset(2026, 12, 26, 11, 42, 0, TimeSpan.Zero).AddTicks(1234567);
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "zion-audit-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_folder)) { Directory.Delete(_folder, recursive: true); }
    }

    [Fact]
    public void Add_stores_readable_json_with_all_members_even_when_null()
    {
        var log = new AuditLog(_folder, new FixedTime(Start));
        var changes = new[] { new RouteChange("services.json", "service", "orders-api", "added"), new RouteChange("routes.dev.json", "file", "routes.dev.json", "layout") };
        var id = log.Add(AuditLog.Published, "0002", "0001", "admin key anna", "é <note>", changes);
        Assert.Matches(@"^20261226T1142001234567Z-[0-9a-f]{8}$", id);
        var text = File.ReadAllText(Path.Combine(_folder, id + ".json"));
        Assert.StartsWith("{\n  \"at\": \"2026-12-26T11:42:00.1234567+00:00\"", text);
        Assert.All(
            new[] { "\"action\": \"published\"", "\"version\": \"0002\"", "\"before\": \"0001\"", "\"who\": \"admin key anna\"", "\"note\": \"é <note>\"", "\"file\": \"services.json\"", "\"kind\": \"service\"", "\"name\": \"orders-api\"", "\"what\": \"layout\"" },
            part => Assert.Contains(part, text));
        Assert.DoesNotContain(id, text);
        var entry = Assert.Single(log.Read(null, 10).Entries);
        Assert.Equal(id, entry.Id);
        Assert.Equal(Start, entry.At);
        Assert.Equal((AuditLog.Published, "0002", "0001", "admin key anna", "é <note>"), (entry.Action, entry.Version, entry.Before, entry.Who, entry.Note));
        Assert.Equal(changes, entry.Changes);
        Assert.False(entry.IsDamaged);
        var empty = new AuditLog(_folder, new FixedTime(Start.AddSeconds(1))).Add(AuditLog.Used, "0001", null, "anna", null, null);
        var emptyText = File.ReadAllText(Path.Combine(_folder, empty + ".json"));
        Assert.Contains("\"action\": \"used\"", emptyText);
        Assert.All(new[] { "\"before\": null", "\"note\": null", "\"changes\": null" }, part => Assert.Contains(part, emptyText));
    }
    [Fact]
    public void Read_returns_no_records_when_the_folder_is_missing()
    {
        var page = new AuditLog(_folder).Read(null, 10);
        Assert.Equal((0, false), (page.Entries.Count, page.HasMore));
    }
    [Fact]
    public void Read_ignores_files_that_are_not_records()
    {
        var log = new AuditLog(_folder, new FixedTime(Start));
        var id = log.Add(AuditLog.Published, "0001", null, "anna", null, null);
        Assert.All(
            new[] { "notes.txt", "new-abc.json", "20261226T1142001234567Z-ABCDEF12.json", "20261226T1142001234567Z-ab12cd3.json", "20261226T1142001234567-ab12cd34.json" },
            name => File.WriteAllText(Path.Combine(_folder, name), "{}"));
        var page = log.Read(null, 10);
        Assert.Equal(id, Assert.Single(page.Entries).Id);
        Assert.False(page.HasMore);
    }
    [Fact]
    public void Read_returns_newest_records_and_pages_with_before()
    {
        var ids = AddRecords(7, out var log);
        var first = log.Read(null, 3);
        var second = log.Read(first.Entries[^1].Id, 3);
        var third = log.Read(second.Entries[^1].Id, 3);
        Assert.Equal(ids.AsEnumerable().Reverse(), first.Entries.Concat(second.Entries).Concat(third.Entries).Select(entry => entry.Id));
        Assert.Equal((3, 3, 1), (first.Entries.Count, second.Entries.Count, third.Entries.Count));
        Assert.Equal((true, true, false), (first.HasMore, second.HasMore, third.HasMore));
        Assert.Equal(ids.Take(3).Reverse(), log.Read(ids[3], 10).Entries.Select(entry => entry.Id));
        Assert.False(log.Read(null, 7).HasMore);
    }
    [Theory]
    [InlineData(0)]
    [InlineData(-3)]
    public void Count_below_one_throws(int count) => Assert.Throws<ArgumentOutOfRangeException>(() => new AuditLog(_folder).Read(null, count));
    [Fact]
    public void Read_treats_older_than_as_plain_text()
    {
        var ids = AddRecords(3, out var log);
        Assert.Empty(log.Read("../../etc/passwd", 10).Entries);
        Assert.Empty(log.Read("", 10).Entries);
        Assert.Equal(ids.AsEnumerable().Reverse(), log.Read("9999", 10).Entries.Select(entry => entry.Id));
    }
    [Fact]
    public void Damaged_records_are_shown_between_healthy_ones()
    {
        var clock = new FixedTime(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var log = new AuditLog(_folder, clock);
        var first = log.Add(AuditLog.Published, "0001", null, "anna", null, null);
        WriteRecord("20260101T0000010000000Z-aaaaaaaa", "not json");
        WriteRecord("20260101T0000020000000Z-bbbbbbbb", """{"at":"2026-01-01T00:00:02+00:00","action":"published","version":5,"who":"anna"}""");
        WriteRecord("20260101T0000030000000Z-cccccccc", """{"at":"2026-01-01T00:00:03+00:00","action":"published","version":"0001"}""");
        WriteRecord("20260101T0000040000000Z-dddddddd", """{"at":"2026-01-01T00:00:04+00:00","action":"published","version":"0001","who":"anna","changes":"no"}""");
        clock.Now = clock.Now.AddSeconds(5);
        var last = log.Add(AuditLog.Used, "0001", "0000", "bob", "note", null);
        var page = log.Read(null, 10);
        Assert.Equal(
            new[] { last, "20260101T0000040000000Z-dddddddd", "20260101T0000030000000Z-cccccccc", "20260101T0000020000000Z-bbbbbbbb", "20260101T0000010000000Z-aaaaaaaa", first },
            page.Entries.Select(entry => entry.Id));
        Assert.False(page.HasMore);
        Assert.False(page.Entries[0].IsDamaged);
        Assert.Equal("note", page.Entries[0].Note);
        Assert.False(page.Entries[^1].IsDamaged);
        Assert.All(page.Entries.Skip(1).Take(4), entry => AssertDamaged(entry, entry.At));
        Assert.Equal(new DateTimeOffset(2026, 1, 1, 0, 0, 4, TimeSpan.Zero), page.Entries[1].At);
    }

    [Theory]
    [InlineData("""{"at":"2026-01-01T00:00:00+00:00","version":"0001","who":"anna"}""")]
    [InlineData("""{"at":"2026-01-01T00:00:00+00:00","action":"published","who":"anna"}""")]
    [InlineData("""{"at":"2026-01-01T00:00:00+00:00","action":"published","version":"0001"}""")]
    [InlineData("""{"action":"published","version":"0001","who":"anna"}""")]
    [InlineData("""{"at":7,"action":"published","version":"0001","who":"anna"}""")]
    [InlineData("""{"at":"2026-01-01T00:00:00+00:00","action":"published","version":"0001","who":"anna","before":7}""")]
    [InlineData("""{"at":"2026-01-01T00:00:00+00:00","action":"published","version":"0001","who":"anna","changes":[{"file":"a"}]}""")]
    public void A_record_missing_or_with_a_wrong_field_is_damaged(string json)
    {
        WriteRecord("20260101T0000000000000Z-ab12cd34", json);
        var entry = Assert.Single(new AuditLog(_folder).Read(null, 10).Entries);
        Assert.Equal("20260101T0000000000000Z-ab12cd34", entry.Id);
        AssertDamaged(entry, new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
    }

    [Fact]
    public void A_damaged_record_with_an_impossible_time_uses_min_value()
    {
        WriteRecord("20261326T1142001234567Z-ab12cd34", "{}");
        var entry = Assert.Single(new AuditLog(_folder).Read(null, 10).Entries);
        Assert.Equal("20261326T1142001234567Z-ab12cd34", entry.Id);
        AssertDamaged(entry, DateTimeOffset.MinValue);
    }

    [Fact]
    public void Unknown_members_in_a_record_are_ignored()
    {
        WriteRecord("20260101T0000000000000Z-ab12cd34", """{"at":"2026-01-01T00:00:00+00:00","action":"used","version":"0001","who":"anna","extra":{"deep":true},"other":5}""");
        var entry = Assert.Single(new AuditLog(_folder).Read(null, 10).Entries);
        Assert.False(entry.IsDamaged);
        Assert.Equal(AuditLog.Used, entry.Action); Assert.Equal("0001", entry.Version); Assert.Equal("anna", entry.Who);
        Assert.Equal(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), entry.At);
        Assert.Null(entry.Before); Assert.Null(entry.Note); Assert.Null(entry.Changes);
    }

    [Fact]
    public void Remove_deletes_a_record_and_allows_a_missing_one()
    {
        var log = new AuditLog(_folder, new FixedTime(Start));
        var id = log.Add(AuditLog.Published, "0001", null, "anna", null, null);
        log.Remove(id); log.Remove(id); log.Remove("../../etc/passwd");
        Assert.Empty(log.Read(null, 10).Entries);
        Assert.Empty(Directory.GetFiles(_folder));
    }

    [Fact]
    public void A_record_deleted_between_listing_and_reading_is_left_out()
    {
        var log = new AuditLog(_folder, new FixedTime(Start));
        var id = log.Add(AuditLog.Published, "0001", null, "anna", null, null);
        File.CreateSymbolicLink(Path.Combine(_folder, "20260101T0000000000000Z-aaaaaaaa.json"), Path.Combine(_folder, "gone.json"));
        var page = log.Read(null, 10);
        Assert.Equal(id, Assert.Single(page.Entries).Id);
        Assert.False(page.HasMore);
    }

    [Fact]
    public void Read_reads_only_the_files_it_returns_and_propagates_access_errors()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var ids = AddRecords(3, out var log);
        var oldest = Path.Combine(_folder, ids[0] + ".json");
        File.SetUnixFileMode(oldest, UnixFileMode.None);
        try
        {
            var page = log.Read(null, 2);
            Assert.Equal((2, true), (page.Entries.Count, page.HasMore));
            Assert.Throws<UnauthorizedAccessException>(() => log.Read(null, 3));
        }
        finally
        {
            File.SetUnixFileMode(oldest, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    [Fact]
    public async Task Add_calls_from_many_tasks_all_survive_at_the_same_time()
    {
        var log = new AuditLog(_folder, new FixedTime(Start));
        var ids = await Task.WhenAll(Enumerable.Range(0, 40).Select(_ => Task.Run(() => log.Add(AuditLog.Published, "0001", null, "anna", null, null))));
        Assert.Equal(40, ids.Distinct().Count());
        var page = log.Read(null, 50);
        Assert.Equal((40, false), (page.Entries.Count, page.HasMore));
        Assert.All(ids, id => Assert.True(File.Exists(Path.Combine(_folder, id + ".json"))));
        Assert.All(page.Entries, entry => Assert.False(entry.IsDamaged));
    }

    [Fact]
    public void Add_without_a_time_provider_uses_the_system_clock()
    {
        var before = DateTimeOffset.UtcNow.AddSeconds(-2);
        var id = new AuditLog(_folder).Add(AuditLog.Published, "0001", null, "anna", null, null);
        var after = DateTimeOffset.UtcNow.AddSeconds(2);
        var time = DateTimeOffset.ParseExact(id[..23], "yyyyMMdd'T'HHmmssfffffff'Z'", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);
        Assert.InRange(time, before, after);
    }

    private List<string> AddRecords(int count, out AuditLog log)
    {
        var clock = new FixedTime(Start);
        log = new AuditLog(_folder, clock);
        var ids = new List<string>();
        for (var index = 0; index < count; index++)
        {
            clock.Now = Start.AddSeconds(index);
            ids.Add(log.Add(AuditLog.Published, "0001", null, "anna", null, null));
        }
        return ids;
    }

    private void WriteRecord(string id, string json)
    {
        Directory.CreateDirectory(_folder);
        File.WriteAllText(Path.Combine(_folder, id + ".json"), json);
    }

    private static void AssertDamaged(AuditEntry entry, DateTimeOffset at) =>
        Assert.Equal(new AuditEntry(entry.Id, at, null, null, null, null, null, null, IsDamaged: true), entry);

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
