using System.Diagnostics;
using System.Text;

namespace Zion.AppGateway.Tests;

public sealed class PathMaskTests
{
    [Theory]
    [InlineData("shop")]
    [InlineData("api")]
    [InlineData("v2")]
    [InlineData("orders")]
    [InlineData("123456")]
    [InlineData("a123456b")]
    [InlineData("order-lines-2026")]
    [InlineData("2026-12-26")]
    [InlineData("12-34-5678")]
    [InlineData("123-456-78a")]
    [InlineData("index-BkX3v9aQ.js")]
    [InlineData("Bestellübersicht")]
    [InlineData("0f8fad5b-d9cb-469f-a165-abcdefabcd0")]
    [InlineData("abc123def456ghi")]
    [InlineData("100%")]
    [InlineData("v2-abcdefghijklmnopqrs")]
    [InlineData("aB3-dE6_gH9-jK2_mN5-pQ8")]
    [InlineData("OrderLines-ForExport-ToFiles")]
    [InlineData("ORDER-LINES-2026-EXPORT-42")]
    [InlineData("abc.ORDER-LINES-2026-EXPORT-42")]
    public void Ordinary_parts_stay(string part) => Assert.Equal(part, PathMask.Hide(part));

    [Theory]
    [InlineData("user@example.com")]
    [InlineData("key=value")]
    [InlineData("a;b")]
    [InlineData("1234567")]
    [InlineData("a1234567b")]
    [InlineData("123-456-789")]
    [InlineData("0f8fad5b-d9cb-469f-a165-70867728950e")]
    [InlineData("0F8FAD5B-D9CB-469F-A165-70867728950E")]
    [InlineData("id-0f8fad5b-d9cb-469f-a165-70867728950e-x")]
    [InlineData("abc123def456ghij")]
    [InlineData("0f8fad5b-d9cb-469f-a165-7086a728950e")]
    [InlineData("id-0f8fad5b-d9cb-469f-a165-7086a728950e")]
    [InlineData("aB3-dE6_gH9-jK2_mN5-pQ8_")]
    [InlineData("anna%40example.com")]
    public void Secrets_are_hidden(string part) => Assert.Equal("[hidden]", PathMask.Hide(part));

    [Theory]
    [InlineData(15, true, false)]
    [InlineData(16, true, true)]
    [InlineData(16, false, false)]
    [InlineData(31, false, false)]
    [InlineData(32, false, true)]
    public void Long_runs_are_hidden_at_their_limit(int length, bool withDigit, bool hidden)
    {
        var part = withDigit ? new string('a', length - 1) + "1" : new string('a', length);
        Assert.Equal(hidden, PathMask.Hide(part) == "[hidden]");
    }

    [Theory]
    [InlineData(80, false)]
    [InlineData(81, true)]
    public void Long_parts_are_hidden_above_eighty(int length, bool hidden)
    {
        var part = string.Concat(Enumerable.Repeat("a-", length / 2)) + (length % 2 == 0 ? "" : "a");
        Assert.Equal(hidden, PathMask.Hide(part) == "[hidden]");
    }

    [Theory]
    [InlineData("main.4f3a2b1c9d8e7f6a5b4c.js", "[hidden].js")]
    [InlineData("font.abcdef0123456789.woff2", "[hidden].woff2")]
    [InlineData("1234567.js", "[hidden].js")]
    [InlineData("main.4f3a2b1c9d8e7f6a5b4c.a1", "[hidden].a1")]
    [InlineData("main.4f3a2b1c9d8e7f6a5b4c.abcdef", "[hidden]")]
    [InlineData("main.4f3a2b1c9d8e7f6a5b4c.12345", "[hidden]")]
    [InlineData("x@y.z.js", "[hidden]")]
    [InlineData("1234567.a-b", "[hidden]")]
    public void File_extensions_stay_when_hiding(string part, string expected) => Assert.Equal(expected, PathMask.Hide(part));

    [Theory]
    [InlineData("", "")]
    [InlineData("/", "/")]
    [InlineData("//", "//")]
    [InlineData("/shop//api/", "/shop//api/")]
    [InlineData("/dev/shop/api/orders/user@example.com", "/dev/shop/api/orders/[hidden]")]
    public void Slashes_and_empty_parts_stay(string path, string expected) => Assert.Equal(expected, PathMask.Hide(path));

    [Theory]
    [InlineData("/api/orders/eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.eyJzdWIiOiIxMjM0NTY3ODkwIiwibmFtZSI6IkpvaG4iLCJpYXQiOjE1MTYyMzkwMjJ9.SflKxwRJSMeKKF2QT4fwpMeJf36POk6yJV_adQssw5c")]
    [InlineData("/api/orders/abc_def-ghi_jkl-mno_pqr-stu_vwx-yz0123456789ABCDEF")]
    public void Tokens_are_hidden(string path) => Assert.Equal("/api/orders/[hidden]", PathMask.Hide(path));

    [Fact]
    public void Long_paths_are_cut_after_199_characters()
    {
        var path = "/dev/shop/api/orders/" + new string('a', 81) + ".js/" + string.Join('/', Enumerable.Repeat("segment", 30));
        var masked = PathMask.Hide(path);
        Assert.Equal(200, masked.Length);
        Assert.EndsWith("…", masked);
        Assert.StartsWith("/dev/shop/api/orders/[hidden].js/segment/", masked);
    }

    [Fact]
    public void Cutting_keeps_surrogate_pairs_whole()
    {
        var prefix = string.Concat(Enumerable.Repeat("/a", 99));
        var masked = PathMask.Hide(prefix + "😀tail");
        Assert.Equal(prefix + "…", masked);
    }

    [Theory]
    [InlineData("a\uD83D")]
    [InlineData("\uDE00a")]
    [InlineData("\uD83D")]
    public void Half_surrogate_pairs_stay(string part) => Assert.Equal(part, PathMask.Hide(part));

    [Theory]
    [InlineData('a')]
    [InlineData('1')]
    public void Megabyte_parts_are_masked_in_time(char character)
    {
        var path = new string(character, 1_000_000);
        var watch = Stopwatch.StartNew();
        var masked = PathMask.Hide(path);
        watch.Stop();
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2));
        Assert.Equal("[hidden]", masked);
    }

    [Fact]
    public void Megabyte_of_short_parts_is_masked_in_time()
    {
        var builder = new StringBuilder(1_000_000);
        while (builder.Length < 1_000_000)
        {
            builder.Append("/a1");
        }

        var path = builder.ToString();
        var watch = Stopwatch.StartNew();
        var masked = PathMask.Hide(path);
        watch.Stop();
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2));
        Assert.Equal(200, masked.Length);
        Assert.EndsWith("…", masked);
        Assert.StartsWith("/a1/a1/", masked);
    }

    [Theory]
    [InlineData(199, 199)]
    [InlineData(200, 200)]
    [InlineData(201, 200)]
    [InlineData(5000, 200)]
    public void A_path_of_only_slashes_is_cut_at_200(int slashes, int length)
    {
        var masked = PathMask.Hide(new string('/', slashes));

        Assert.Equal(length, masked.Length);
        Assert.Equal(slashes > 200, masked.EndsWith('…'));
    }

    [Fact]
    public void Random_texts_never_throw_and_keep_their_slashes()
    {
        const string alphabet = "/abcXYZ019@=;.-_+() ü\uD83D\uDE00";
        var random = new Random(20261226);
        for (var round = 0; round < 2000; round++)
        {
            var builder = new StringBuilder();
            var length = random.Next(0, 300);
            for (var index = 0; index < length; index++)
            {
                builder.Append(alphabet[random.Next(alphabet.Length)]);
            }

            var text = builder.ToString();
            var masked = PathMask.Hide(text);
            if (!masked.EndsWith('…'))
            {
                Assert.Equal(text.Count(character => character == '/'), masked.Count(character => character == '/'));
            }
        }
    }
}
