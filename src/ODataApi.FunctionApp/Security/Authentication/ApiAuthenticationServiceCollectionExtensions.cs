using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;

namespace ODataApi.FunctionApp.Security.Authentication;

public static class ApiAuthenticationServiceCollectionExtensions
{
    /// <summary>
    /// Registers bearer-token validation for the configured API app registrations. Settings are
    /// read and checked immediately, so a misconfigured app fails at startup instead of serving
    /// requests.
    /// </summary>
    public static IServiceCollection AddODataApiAuthentication(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        var settings = ApiAuthenticationSettings.Load(configuration);

        services.AddSingleton(settings);
        services.AddSingleton(serviceProvider =>
        {
            var issuers = settings.Issuers.Select(issuer => new TrustedTokenIssuer(
                issuer,
                new ConfigurationManager<OpenIdConnectConfiguration>(
                    issuer.MetadataAddress,
                    new OpenIdConnectConfigurationRetriever(),
                    new HttpDocumentRetriever { RequireHttps = true })));

            return new ApiTokenValidator(
                issuers,
                settings.RequiredScope,
                serviceProvider.GetRequiredService<ILogger<ApiTokenValidator>>(),
                settings.GatewayObjectId);
        });

        return services;
    }
}
