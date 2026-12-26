using System.Text;
using System.Text.Json;

namespace Zion.AppGateway.Tests;

public sealed class SecretValuesTests
{
    [Theory]
    [InlineData("Password")]
    [InlineData("pass_word")]
    [InlineData("Passwd")]
    [InlineData("Secret")]
    [InlineData("Token")]
    [InlineData("Credential")]
    [InlineData("ConnectionString")]
    [InlineData("ApiKey")]
    [InlineData("AccessKey")]
    [InlineData("PrivateKey")]
    [InlineData("AccountKey")]
    public void A_value_named_like_a_secret_is_removed(string name)
    {
        var result = Remove($$"""{"{{name}}": "value-1"}""");

        Assert.Equal($$"""{"{{name}}": "{{SecretValues.Placeholder}}"}""", Text(result.Text));
        Assert.Equal([name], result.Places);
    }

    [Fact]
    public void True_false_empty_and_null_are_never_removed()
    {
        var json = """
            {"RequireToken": "true", "RequireApiKey": "TRUE", "Password": "false", "Secret": "", "Token": null, "Credential": true}
            """;

        var result = Remove(json);

        Assert.Equal(json, Text(result.Text));
        Assert.Empty(result.Places);
    }

    [Fact]
    public void A_number_named_like_a_secret_is_removed()
    {
        var result = Remove("""{"Password": 12345}""");

        Assert.Equal($$"""{"Password": "{{SecretValues.Placeholder}}"}""", Text(result.Text));
        Assert.Equal(["Password"], result.Places);
    }

    [Fact]
    public void Both_copies_of_a_repeated_property_are_removed()
    {
        var result = Remove("""{"Token": "first", "Token": "second"}""");

        Assert.Equal(
            $$"""{"Token": "{{SecretValues.Placeholder}}", "Token": "{{SecretValues.Placeholder}}"}""",
            Text(result.Text));
        Assert.Equal(["Token", "Token"], result.Places);
    }

    [Fact]
    public void Array_items_are_removed_under_the_name_of_their_array()
    {
        var result = Remove("""{"Passwords": ["one", ["two", "three"]]}""");

        Assert.Equal(
            $$"""{"Passwords": ["{{SecretValues.Placeholder}}", ["{{SecretValues.Placeholder}}", "{{SecretValues.Placeholder}}"]]}""",
            Text(result.Text));
        Assert.Equal(["Passwords:0", "Passwords:1:0", "Passwords:1:1"], result.Places);
    }

    [Fact]
    public void An_existing_placeholder_stays_and_is_listed()
    {
        var json = $$"""{"Password": "{{SecretValues.Placeholder}}", "Other": "{{SecretValues.Placeholder}}"}""";

        var result = Remove(json);

        Assert.Equal(json, Text(result.Text));
        Assert.Equal(["Password", "Other"], result.Places);
    }

    [Fact]
    public void Transform_values_with_secret_headers_are_removed()
    {
        var json = """
            {
              "ReverseProxy": {
                "Routes": {
                  "dev-shop-api": {
                    "Transforms": [
                      { "Set": "Bearer abc", "RequestHeader": "Authorization" },
                      { "Set": "value-1", "ResponseHeader": "X-Session-Id" },
                      { "Append": "42", "QueryValueParameter": "Key" },
                      { "Set": "value-2", "RequestHeader": "code" },
                      { "Set": "value-3", "ResponseTrailer": "Sig" },
                      { "Set": "value-4", "RequestHeader": "Auth" }
                    ]
                  }
                }
              }
            }
            """;

        var result = Remove(json);

        var prefix = "ReverseProxy:Routes:dev-shop-api:Transforms:";
        Assert.Equal(
            [
                $"{prefix}0:Set", $"{prefix}1:Set", $"{prefix}2:Append", $"{prefix}3:Set", $"{prefix}4:Set", $"{prefix}5:Set",
            ],
            result.Places);
        Assert.Equal(6, Text(result.Text).Split(SecretValues.Placeholder).Length - 1);
    }

    [Fact]
    public void Transform_values_for_harmless_headers_stay()
    {
        var json = """
            {
              "Transforms": [
                { "Set": "https", "RequestHeader": "X-Forwarded-Proto" },
                { "Set": "max-age=31536000; includeSubDomains", "ResponseHeader": "Strict-Transport-Security" },
                { "Set": "short", "QueryValueParameter": "page" }
              ]
            }
            """;

        var result = Remove(json);

        Assert.Equal(json, Text(result.Text));
        Assert.Empty(result.Places);
    }

    [Fact]
    public void Transform_values_that_look_like_tokens_are_removed()
    {
        var json = """
            {
              "Transforms": [
                { "Set": "Bearer abc" },
                { "Set": "Basic abc" },
                { "Set": "abcdefghij1234567890" },
                { "Set": "short" },
                { "Set": "abcdefghijklmnopqrstuvwx" },
                { "Set": "12345678901234567890" },
                { "Set": "abcdefghij123456789" }
              ]
            }
            """;

        var result = Remove(json);

        Assert.Equal(
            ["Transforms:0:Set", "Transforms:1:Set", "Transforms:2:Set"],
            result.Places);
    }

    [Fact]
    public void Set_before_request_header_and_escaped_names_are_handled()
    {
        var json = """{"Transforms": [{"S\u0065t": "value-1", "REQUESTHEADER": "Cookie"}]}""";

        var result = Remove(json);

        Assert.Equal(
            $$"""{"Transforms": [{"S\u0065t": "{{SecretValues.Placeholder}}", "REQUESTHEADER": "Cookie"}]}""",
            Text(result.Text));
        Assert.Equal(["Transforms:0:Set"], result.Places);
    }

    [Fact]
    public void An_address_with_a_password_is_removed_wherever_it_is()
    {
        var result = Remove("""{"WebProxy": {"Address": "http://anna:hush@proxy.example.com/"}, "Address": "https://api.example.com/@anna"}""");

        Assert.Equal(["WebProxy:Address"], result.Places);
        Assert.DoesNotContain("hush", Text(result.Text));
    }

    [Fact]
    public void Clients_keys_are_never_removed()
    {
        var json = """
            {
              "Clients": {
                "token-api": {
                  "Keys": [
                    "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855",
                    "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef"
                  ]
                }
              }
            }
            """;

        var result = Remove(json);

        Assert.Equal(json, Text(result.Text));
        Assert.Empty(result.Places);
    }

    [Fact]
    public void Everything_else_is_kept_byte_for_byte()
    {
        var source =
            "\uFEFF{ // password is here\r\n"
            + "\t\"Tri\u0063ky\": \"é\", /* token */\r\n"
            + "\t\"Password\": \"secret-value\",\t\r\n"
            + "\t\"Routes\": { \"token-api\": { \"Path\": \"/é\" } },\r\n"
            + "}";
        var expected = source.Replace("secret-value", SecretValues.Placeholder, StringComparison.Ordinal);

        var result = Remove(source);

        Assert.Equal(Encoding.UTF8.GetBytes(expected), result.Text);
        Assert.Equal(["Password"], result.Places);
    }

    [Theory]
    [InlineData("")]
    [InlineData("{")]
    [InlineData("""{"Password": }""")]
    [InlineData("""{"Password": "x"} extra""")]
    [InlineData("[1,,2]")]
    public void Broken_json_throws(string json)
    {
        Assert.ThrowsAny<JsonException>(() => SecretValues.Remove(Encoding.UTF8.GetBytes(json)));
    }

    [Theory]
    [InlineData("services.json")]
    [InlineData("routes.dev.json")]
    [InlineData("routes.qa.json")]
    public void The_files_of_this_repo_have_no_removed_values(string name)
    {
        var file = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, name));

        var result = SecretValues.Remove(file);

        Assert.Equal(file, result.Text);
        Assert.Empty(result.Places);
    }

    private static (byte[] Text, IReadOnlyList<string> Places) Remove(string json) =>
        SecretValues.Remove(Encoding.UTF8.GetBytes(json));

    private static string Text(byte[] text) => Encoding.UTF8.GetString(text);
}
