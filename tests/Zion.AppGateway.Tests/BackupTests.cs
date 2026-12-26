using System.Text;

namespace Zion.AppGateway.Tests;

public sealed class BackupTests
{
    private const string Minimal =
        "{\"format\":\"zion-app-gateway-backup\",\"formatVersion\":1,\"version\":\"0007\",\"createdAt\":\"2026-12-26T14:00:00+00:00\",\"removed\":[],\"files\":{\"routes.dev.json\":\"{}\",\"routes.qa.json\":\"{}\"}}";

    private const string ExpectedJson =
        "{\n" +
        "  \"format\": \"zion-app-gateway-backup\",\n" +
        "  \"formatVersion\": 1,\n" +
        "  \"version\": \"0007\",\n" +
        "  \"createdAt\": \"2026-12-26T14:00:00+00:00\",\n" +
        "  \"removed\": [\n" +
        "    \"routes.dev.json: A:Set\"\n" +
        "  ],\n" +
        "  \"files\": {\n" +
        "    \"services.json\": \"{\\\"a\\\":1}\",\n" +
        "    \"routes.dev.json\": \"{\\\"route\\\":true}\",\n" +
        "    \"routes.qa.json\": \"{}\"\n" +
        "  }\n" +
        "}";

    private static readonly DateTimeOffset Time = new(2026, 12, 26, 14, 0, 0, TimeSpan.Zero);

    public static IEnumerable<object[]> Cuts()
    {
        var json = Sample().ToJson();
        for (var length = 7; length < json.Length; length += 7)
        {
            yield return [length];
        }
    }

    [Fact]
    public void A_small_backup_is_written_as_the_expected_json()
    {
        Assert.Equal(ExpectedJson, Encoding.UTF8.GetString(Sample().ToJson()));
    }

    [Fact]
    public void Comments_crlf_accents_quotes_and_an_emoji_read_back_the_same()
    {
        var dev = "{\r\n  // a comment\r\n  \"x\": \"é < > \\\"quoted\\\" 😀\"\r\n}\r\n";
        var backup = new Backup(
            "0007",
            Time,
            [],
            new Dictionary<string, byte[]>
            {
                ["routes.dev.json"] = Encoding.UTF8.GetBytes(dev),
                ["routes.qa.json"] = Encoding.UTF8.GetBytes("{}"),
            });

        var read = Backup.Read(backup.ToJson());

        Assert.Equal(backup.Version, read.Version);
        Assert.Equal(backup.CreatedAt, read.CreatedAt);
        Assert.Equal(backup.Removed, read.Removed);
        Assert.Equal(["routes.dev.json", "routes.qa.json"], read.Files.Keys);
        Assert.Equal(dev, Encoding.UTF8.GetString(read.Files["routes.dev.json"]));
    }

    [Fact]
    public void Secrets_are_removed_and_listed_with_the_file_name()
    {
        var files = new Dictionary<string, byte[]>
        {
            ["routes.dev.json"] = Encoding.UTF8.GetBytes("{\"A\":{\"Password\":\"hush\"},\"keep\":\"yes\"}"),
            ["routes.qa.json"] = Encoding.UTF8.GetBytes("{}"),
        };

        var backup = Backup.Of("0007", files, Time);

        Assert.Equal(["routes.dev.json: A:Password"], backup.Removed);
        var dev = Encoding.UTF8.GetString(backup.Files["routes.dev.json"]);
        Assert.Contains(SecretValues.Placeholder, dev);
        Assert.DoesNotContain("hush", dev);
        Assert.Contains("\"yes\"", dev);
    }

    [Fact]
    public void Byte_order_marks_are_left_out_and_allowed()
    {
        var marked = new byte[] { 0xEF, 0xBB, 0xBF, (byte)'{', (byte)'}' };
        var files = new Dictionary<string, byte[]>
        {
            ["routes.dev.json"] = marked,
            ["routes.qa.json"] = Encoding.UTF8.GetBytes("{}"),
        };

        var backup = Backup.Of("0007", files, Time);
        var json = Sample().ToJson();

        Assert.Equal("{}", Encoding.UTF8.GetString(backup.Files["routes.dev.json"]));
        Assert.Equal("0007", Backup.Read(new byte[] { 0xEF, 0xBB, 0xBF }.Concat(json).ToArray()).Version);
    }

    [Fact]
    public void Anything_else_than_a_backup_is_refused()
    {
        var duplicate = Minimal.Replace(
            "\"format\":\"zion-app-gateway-backup\",",
            "\"format\":\"zion-app-gateway-backup\",\"format\":\"zion-app-gateway-backup\",");
        var comment = Minimal.Insert(1, "/* comment */");

        foreach (var json in new[]
        {
            "not json",
            "[]",
            "{\"formatVersion\":1}",
            Minimal.Replace("zion-app-gateway-backup", "other"),
            Minimal.Replace("\"removed\":[]", "\"removed\":[\"half a character: \\ud83d\"]"),
            Minimal.Replace("\"routes.dev.json\":\"{}\"", "\"routes.dev.json\":\"\\ud83d\""),
            duplicate,
            comment,
        })
        {
            Assert.Equal("This file isn't a backup of the gateway.", Refusal(json));
        }
    }

    [Fact]
    public void A_backup_larger_than_5_mb_is_refused()
    {
        var json = Sample().ToJson();
        var large = new byte[(5 * 1024 * 1024) + 1];
        json.CopyTo(large, 0);
        Array.Fill(large, (byte)' ', json.Length, large.Length - json.Length);

        Assert.Equal("The backup is larger than 5 MB.", Refusal(large));
    }

    [Fact]
    public void Format_version_2_is_refused_with_its_number()
    {
        var json = Minimal.Replace("\"formatVersion\":1", "\"formatVersion\":2");

        Assert.Equal("This backup has format version 2. This gateway reads only version 1.", Refusal(json));
    }

    [Fact]
    public void A_format_version_that_is_not_a_whole_number_is_not_a_backup()
    {
        Assert.Equal("This file isn't a backup of the gateway.", Refusal(Minimal.Replace("\"formatVersion\":1", "\"formatVersion\":1.5")));
        Assert.Equal("This file isn't a backup of the gateway.", Refusal(Minimal.Replace("\"formatVersion\":1", "\"formatVersion\":\"1\"")));
        Assert.Equal("This file isn't a backup of the gateway.", Refusal(Minimal.Replace("\"formatVersion\":1,", "")));
    }

    [Fact]
    public void A_missing_or_wrong_property_names_itself()
    {
        var noFiles = Minimal.Replace(
            "\"files\":{\"routes.dev.json\":\"{}\",\"routes.qa.json\":\"{}\"}", "\"files\":[]");
        var cases = new (string Json, string Name)[]
        {
            (Minimal.Replace("\"version\":\"0007\",", ""), "version"),
            (Minimal.Replace("\"0007\"", "\"7\""), "version"),
            (Minimal.Replace("\"createdAt\":\"2026-12-26T14:00:00+00:00\",", ""), "createdAt"),
            (Minimal.Replace("2026-12-26T14:00:00+00:00", "yesterday"), "createdAt"),
            (Minimal.Replace("\"removed\":[]", "\"removed\":{}"), "removed"),
            (Minimal.Replace("\"removed\":[]", "\"removed\":[1]"), "removed"),
            (noFiles, "files"),
            (Minimal.Replace("\"routes.dev.json\":\"{}\"", "\"routes.dev.json\":1"), "routes.dev.json"),
            (Minimal.Replace("\"routes.dev.json\":\"{}\",", ""), "routes.dev.json"),
            (Minimal.Replace(",\"routes.qa.json\":\"{}\"", ""), "routes.qa.json"),
            (Minimal.Replace("\"files\":{", "\"files\":{\"services.json\":null,"), "services.json"),
        };

        foreach (var (json, name) in cases)
        {
            Assert.Equal($"The backup is damaged: '{name}' is missing or wrong.", Refusal(json));
        }
    }

    [Theory]
    [InlineData("../services.json")]
    [InlineData("Services.json")]
    [InlineData("version.json")]
    public void A_file_with_another_name_is_refused(string name)
    {
        var json = Minimal.Replace("\"files\":{", $"\"files\":{{\"{name}\":\"x\",");

        Assert.Equal("The backup is damaged: it has other files than services.json, routes.dev.json, routes.qa.json.", Refusal(json));
    }

    [Fact]
    public void A_version_with_broken_json_has_no_backup()
    {
        var files = new Dictionary<string, byte[]> { ["routes.dev.json"] = "{"u8.ToArray(), ["routes.qa.json"] = "{}"u8.ToArray() };

        var refusal = Assert.Throws<FormatException>(() => Backup.Of("0007", files, Time));

        Assert.Equal("There's no backup of version 0007, because its routes.dev.json isn't valid JSON.", refusal.Message);
    }

    [Fact]
    public void Extra_properties_are_ignored()
    {
        var json = Minimal.Insert(1, "\"note\":\"kept\",");

        Assert.Equal("0007", Backup.Read(Encoding.UTF8.GetBytes(json)).Version);
    }

    [Theory]
    [MemberData(nameof(Cuts))]
    public void A_backup_cut_after_every_7th_byte_is_refused(int length)
    {
        var json = Sample().ToJson();

        Assert.Throws<FormatException>(() => Backup.Read(json[..length]));
    }

    [Fact]
    public void Random_bytes_only_give_FormatException()
    {
        var random = new Random(123456);
        for (var i = 0; i < 500; i++)
        {
            var bytes = new byte[random.Next(0, 200)];
            random.NextBytes(bytes);

            Assert.Throws<FormatException>(() => Backup.Read(bytes));
        }
    }

    private static Backup Sample() => new(
        "0007",
        Time,
        ["routes.dev.json: A:Set"],
        new Dictionary<string, byte[]>
        {
            ["services.json"] = Encoding.UTF8.GetBytes("{\"a\":1}"),
            ["routes.dev.json"] = Encoding.UTF8.GetBytes("{\"route\":true}"),
            ["routes.qa.json"] = Encoding.UTF8.GetBytes("{}"),
        });

    private static string Refusal(string json) =>
        Assert.Throws<FormatException>(() => Backup.Read(Encoding.UTF8.GetBytes(json))).Message;

    private static string Refusal(byte[] json) =>
        Assert.Throws<FormatException>(() => Backup.Read(json)).Message;
}
