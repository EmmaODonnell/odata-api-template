using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using ODataApi.FunctionApp.Security.Authentication;

namespace ODataApi.FunctionApp.Tests;

/// <summary>Locally signed tokens and issuers that mirror the two Entra registrations.</summary>
internal sealed class TestTokens
{
    public const string InternalTenantId = "00000000-0000-0000-0000-00000000a001";
    public const string InternalClientId = "00000000-0000-0000-0000-00000000b001";
    public const string ExternalTenantId = "00000000-0000-0000-0000-00000000c001";
    public const string ExternalClientId = "0b5a9d6e-3c1f-4c55-9f0e-7a1d2b3c4d5e";
    public const string CallerAppId = "11111111-2222-3333-4444-555555555555";

    public static readonly string InternalIssuer = $"https://login.microsoftonline.com/{InternalTenantId}/v2.0";
    public static readonly string ExternalIssuer = $"https://{ExternalTenantId}.ciamlogin.com/{ExternalTenantId}/v2.0";

    public RsaSecurityKey InternalKey { get; } = CreateKey("internal-key");
    public RsaSecurityKey ExternalKey { get; } = CreateKey("external-key");

    public static IConfiguration Configuration(params (string Key, string? Value)[] values)
    {
        // Later values override earlier ones, so tests can replace a single default setting.
        var data = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in values)
        {
            data[key] = value;
        }

        return new ConfigurationBuilder().AddInMemoryCollection(data).Build();
    }

    public static IConfiguration BothIssuersConfiguration(params (string Key, string? Value)[] extra)
    {
        return Configuration(
            [
                ("Auth:Internal:TenantId", InternalTenantId),
                ("Auth:Internal:ClientId", InternalClientId),
                ("Auth:External:TenantId", ExternalTenantId),
                ("Auth:External:ClientId", ExternalClientId),
                .. extra,
            ]);
    }

    public ApiTokenValidator CreateValidator(
        IConfiguration? configuration = null,
        IConfigurationManager<OpenIdConnectConfiguration>? internalKeys = null,
        IConfigurationManager<OpenIdConnectConfiguration>? externalKeys = null)
    {
        var settings = ApiAuthenticationSettings.Load(configuration ?? BothIssuersConfiguration());
        var issuers = settings.Issuers.Select(issuer => new TrustedTokenIssuer(
            issuer,
            issuer.Name == ApiAuthenticationSettings.InternalIssuerName
                ? internalKeys ?? StaticKeys(InternalKey)
                : externalKeys ?? StaticKeys(ExternalKey)));
        return new ApiTokenValidator(issuers, settings.RequiredScope, NullLogger<ApiTokenValidator>.Instance, settings.GatewayObjectId);
    }

    public static IConfigurationManager<OpenIdConnectConfiguration> StaticKeys(params SecurityKey[] keys)
    {
        var configuration = new OpenIdConnectConfiguration();
        foreach (var key in keys)
        {
            configuration.SigningKeys.Add(key);
        }

        return new StaticConfigurationManager<OpenIdConnectConfiguration>(configuration);
    }

    public string Internal(Action<Dictionary<string, object>>? customize = null, SecurityKey? key = null, DateTime? expires = null)
    {
        return Create(InternalIssuer, InternalClientId, InternalTenantId, key ?? InternalKey, customize, expires);
    }

    public string External(Action<Dictionary<string, object>>? customize = null, SecurityKey? key = null, DateTime? expires = null)
    {
        return Create(ExternalIssuer, ExternalClientId, ExternalTenantId, key ?? ExternalKey, customize, expires);
    }

    public static string Create(
        string issuer,
        string audience,
        string tenantId,
        SecurityKey key,
        Action<Dictionary<string, object>>? customize = null,
        DateTime? expires = null)
    {
        var claims = new Dictionary<string, object>
        {
            ["iss"] = issuer,
            ["aud"] = audience,
            ["tid"] = tenantId,
            ["oid"] = "aaaaaaaa-0000-0000-0000-000000000001",
            ["azp"] = CallerAppId,
            ["scp"] = "access_as_user",
            ["preferred_username"] = "user@example.test",
        };
        customize?.Invoke(claims);

        var now = DateTime.UtcNow;
        var expiresAt = expires ?? now.AddMinutes(30);
        var descriptor = new SecurityTokenDescriptor
        {
            Claims = claims,
            IssuedAt = expiresAt.AddHours(-1),
            NotBefore = expiresAt.AddHours(-1),
            Expires = expiresAt,
            SigningCredentials = new SigningCredentials(key, SecurityAlgorithms.RsaSha256),
        };

        return new JsonWebTokenHandler { SetDefaultTimesOnTokenCreation = false }.CreateToken(descriptor);
    }

    public static string Unsigned(string issuer, string audience, string tenantId)
    {
        static string Encode(string json) => Base64UrlEncoder.Encode(Encoding.UTF8.GetBytes(json));
        var exp = DateTimeOffset.UtcNow.AddMinutes(30).ToUnixTimeSeconds();
        var header = Encode("""{"alg":"none","typ":"JWT"}""");
        var payload = Encode(
            $$"""{"iss":"{{issuer}}","aud":"{{audience}}","tid":"{{tenantId}}","scp":"access_as_user","exp":{{exp}}}""");
        return $"{header}.{payload}.";
    }

    private static RsaSecurityKey CreateKey(string keyId)
    {
        return new RsaSecurityKey(RSA.Create(2048)) { KeyId = keyId };
    }
}
