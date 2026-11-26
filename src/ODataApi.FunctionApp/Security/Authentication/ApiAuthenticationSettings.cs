using Microsoft.Extensions.Configuration;

namespace ODataApi.FunctionApp.Security.Authentication;

/// <summary>
/// One Entra app registration whose access tokens the API accepts. Each trusted issuer is an
/// exact (issuer, audience, tenant) triple; tokens are never accepted by mixing values from
/// different issuers.
/// </summary>
public sealed record TrustedTokenIssuerSettings(
    string Name,
    string TenantId,
    string Audience,
    string Issuer,
    string MetadataAddress,
    IReadOnlySet<string> AllowedClientAppIds);

/// <param name="GatewayObjectId">
/// Object ID of the API gateway's (APIM) managed identity, or null when there is no gateway. A
/// workforce-tenant token with this <c>oid</c> is the gateway calling on behalf of the user whose
/// token it forwards in <see cref="ApiTokenValidator.ClientAuthorizationHeaderName"/>. When set,
/// customer (external) tokens are accepted only through the gateway.
/// </param>
public sealed record ApiAuthenticationSettings(
    string RequiredScope,
    IReadOnlyList<TrustedTokenIssuerSettings> Issuers,
    string? GatewayObjectId = null)
{
    public const string SectionName = "Auth";
    public const string DefaultRequiredScope = "access_as_user";
    public const string DefaultExternalAuthorityHost = "contoso.ciamlogin.com";
    public const string InternalIssuerName = "internal";
    public const string ExternalIssuerName = "external";

    /// <summary>
    /// Reads the <c>Auth</c> configuration section. Fails closed: a partially configured issuer,
    /// a malformed value, or no configured issuer at all throws, so the host does not start.
    /// </summary>
    /// <remarks>
    /// App setting names (double underscore is the configuration separator):
    /// <list type="bullet">
    /// <item><c>Auth__Internal__TenantId</c>, <c>Auth__Internal__ClientId</c> — workforce tenant API registration.</item>
    /// <item><c>Auth__External__TenantId</c>, <c>Auth__External__ClientId</c>, optional <c>Auth__External__AuthorityHost</c> — External ID (CIAM) API registration.</item>
    /// <item>Optional <c>Auth__Internal__AllowedClientAppIds</c> / <c>Auth__External__AllowedClientAppIds</c> — comma-separated calling app IDs (<c>azp</c>/<c>appid</c>).</item>
    /// <item>Optional <c>Auth__RequiredScope</c> — defaults to <c>access_as_user</c>.</item>
    /// <item>Optional <c>Auth__Gateway__ObjectId</c> — the APIM managed identity's object ID (requires Auth:Internal).</item>
    /// </list>
    /// </remarks>
    public static ApiAuthenticationSettings Load(IConfiguration configuration)
    {
        var section = configuration.GetSection(SectionName);
        var requiredScope = Normalize(section["RequiredScope"]) ?? DefaultRequiredScope;
        if (requiredScope.Any(char.IsWhiteSpace))
        {
            throw new InvalidOperationException("Auth:RequiredScope must be a single scope value.");
        }

        var issuers = new List<TrustedTokenIssuerSettings>();

        var internalSection = section.GetSection("Internal");
        if (IsConfigured(internalSection, "TenantId", "ClientId", "AllowedClientAppIds"))
        {
            var tenantId = RequireGuid(internalSection, "Internal", "TenantId");
            var authority = $"https://login.microsoftonline.com/{tenantId}/v2.0";
            issuers.Add(new TrustedTokenIssuerSettings(
                InternalIssuerName,
                tenantId,
                RequireGuid(internalSection, "Internal", "ClientId"),
                Issuer: authority,
                MetadataAddress: $"{authority}/.well-known/openid-configuration",
                ReadClientAppIds(internalSection, "Internal")));
        }

        var externalSection = section.GetSection("External");
        if (IsConfigured(externalSection, "TenantId", "ClientId", "AllowedClientAppIds"))
        {
            var tenantId = RequireGuid(externalSection, "External", "TenantId");
            var authorityHost = Normalize(externalSection["AuthorityHost"]) ?? DefaultExternalAuthorityHost;
            if (Uri.CheckHostName(authorityHost) != UriHostNameType.Dns ||
                !authorityHost.EndsWith(".ciamlogin.com", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    "Auth:External:AuthorityHost must be a *.ciamlogin.com host name without scheme or path.");
            }

            issuers.Add(new TrustedTokenIssuerSettings(
                ExternalIssuerName,
                tenantId,
                RequireGuid(externalSection, "External", "ClientId"),
                // External ID (CIAM) v2 access tokens use the tenant-ID host form of the issuer,
                // independent of the custom/domain authority host used to sign in.
                Issuer: $"https://{tenantId}.ciamlogin.com/{tenantId}/v2.0",
                MetadataAddress: $"https://{authorityHost.ToLowerInvariant()}/{tenantId}/v2.0/.well-known/openid-configuration",
                ReadClientAppIds(externalSection, "External")));
        }

        if (issuers.Count == 0)
        {
            throw new InvalidOperationException(
                "No API token issuer is configured. Set Auth:Internal and/or Auth:External TenantId and ClientId.");
        }

        if (issuers.Count == 2 &&
            string.Equals(issuers[0].TenantId, issuers[1].TenantId, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Auth:Internal and Auth:External must use different tenants.");
        }

        string? gatewayObjectId = null;
        var gatewaySection = section.GetSection("Gateway");
        if (IsConfigured(gatewaySection, "ObjectId"))
        {
            gatewayObjectId = RequireGuid(gatewaySection, "Gateway", "ObjectId");
            if (!issuers.Any(issuer => issuer.Name == InternalIssuerName))
            {
                // The gateway's managed identity lives in the workforce tenant.
                throw new InvalidOperationException("Auth:Gateway requires Auth:Internal to be configured.");
            }
        }

        return new ApiAuthenticationSettings(requiredScope, issuers, gatewayObjectId);
    }

    private static bool IsConfigured(IConfigurationSection section, params string[] keys)
    {
        return keys.Any(key => Normalize(section[key]) is not null);
    }

    private static string RequireGuid(IConfigurationSection section, string issuerName, string key)
    {
        var value = Normalize(section[key]);
        if (value is null || !Guid.TryParse(value, out var parsed))
        {
            throw new InvalidOperationException($"Auth:{issuerName}:{key} must be a GUID.");
        }

        return parsed.ToString("D");
    }

    private static IReadOnlySet<string> ReadClientAppIds(IConfigurationSection section, string issuerName)
    {
        var value = Normalize(section["AllowedClientAppIds"]);
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (value is null)
        {
            return result;
        }

        foreach (var item in value.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!Guid.TryParse(item, out var parsed))
            {
                throw new InvalidOperationException(
                    $"Auth:{issuerName}:AllowedClientAppIds must contain only comma-separated GUIDs.");
            }

            result.Add(parsed.ToString("D"));
        }

        return result;
    }

    private static string? Normalize(string? value)
    {
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }
}
