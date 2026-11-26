using ODataApi.FunctionApp.Security.Authentication;
using Xunit;
using static ODataApi.FunctionApp.Tests.TestTokens;

namespace ODataApi.FunctionApp.Tests;

public sealed class ApiAuthenticationSettingsTests
{
    [Fact]
    public void Both_issuers_use_exact_issuer_audience_and_metadata()
    {
        var settings = ApiAuthenticationSettings.Load(BothIssuersConfiguration());

        Assert.Equal("access_as_user", settings.RequiredScope);
        var internalIssuer = Assert.Single(settings.Issuers, issuer => issuer.Name == "internal");
        Assert.Equal(InternalIssuer, internalIssuer.Issuer);
        Assert.Equal(InternalClientId, internalIssuer.Audience);
        Assert.Equal(
            $"https://login.microsoftonline.com/{InternalTenantId}/v2.0/.well-known/openid-configuration",
            internalIssuer.MetadataAddress);

        var externalIssuer = Assert.Single(settings.Issuers, issuer => issuer.Name == "external");
        Assert.Equal(ExternalIssuer, externalIssuer.Issuer);
        Assert.Equal(ExternalClientId, externalIssuer.Audience);
        Assert.Equal(
            $"https://contoso.ciamlogin.com/{ExternalTenantId}/v2.0/.well-known/openid-configuration",
            externalIssuer.MetadataAddress);
    }

    [Fact]
    public void One_issuer_is_enough()
    {
        var settings = ApiAuthenticationSettings.Load(Configuration(
            ("Auth:Internal:TenantId", InternalTenantId),
            ("Auth:Internal:ClientId", InternalClientId),
            ("Auth:External:TenantId", ""),
            ("Auth:External:ClientId", " ")));

        Assert.Equal("internal", Assert.Single(settings.Issuers).Name);
    }

    [Fact]
    public void No_issuer_fails_closed()
    {
        Assert.Throws<InvalidOperationException>(() => ApiAuthenticationSettings.Load(Configuration()));
    }

    [Theory]
    [InlineData("Auth:External:ClientId", null)]
    [InlineData("Auth:External:ClientId", "not-a-guid")]
    [InlineData("Auth:External:TenantId", "contoso.onmicrosoft.com")]
    [InlineData("Auth:External:AuthorityHost", "https://contoso.ciamlogin.com/")]
    [InlineData("Auth:External:AuthorityHost", "login.microsoftonline.com")]
    [InlineData("Auth:External:AllowedClientAppIds", "abc")]
    [InlineData("Auth:RequiredScope", "access_as_user other")]
    public void Partial_or_malformed_configuration_fails_closed(string key, string? value)
    {
        var configuration = BothIssuersConfiguration((key, value));

        Assert.Throws<InvalidOperationException>(() => ApiAuthenticationSettings.Load(configuration));
    }

    [Fact]
    public void Same_tenant_for_both_issuers_is_rejected()
    {
        var configuration = BothIssuersConfiguration(("Auth:External:TenantId", InternalTenantId));

        Assert.Throws<InvalidOperationException>(() => ApiAuthenticationSettings.Load(configuration));
    }

    [Fact]
    public void Allowed_client_app_ids_are_parsed()
    {
        var settings = ApiAuthenticationSettings.Load(
            BothIssuersConfiguration(("Auth:External:AllowedClientAppIds", $" {CallerAppId} ; {ExternalClientId} ")));

        var externalIssuer = Assert.Single(settings.Issuers, issuer => issuer.Name == "external");
        Assert.Equal(2, externalIssuer.AllowedClientAppIds.Count);
        Assert.Contains(CallerAppId, externalIssuer.AllowedClientAppIds);
    }
}
