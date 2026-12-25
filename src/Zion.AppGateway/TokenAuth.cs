namespace Zion.AppGateway;

/// <summary>Configuration names for token checks. Off until an authority (Keycloak realm) is set.</summary>
public static class TokenAuth
{
    /// <summary>Authorization policy applied to routes with Metadata "RequireToken": "true".</summary>
    public const string PolicyName = "gateway-token";

    public static bool IsEnabled(IConfiguration configuration) =>
        !string.IsNullOrWhiteSpace(configuration["Gateway:Auth:Authority"]);
}
