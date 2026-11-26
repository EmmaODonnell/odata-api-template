using System.Security.Claims;
using ODataApi.FunctionApp.Security.Authentication;
using ODataApi.FunctionApp.Security.Authorization;
using Xunit;
using static ODataApi.FunctionApp.Tests.TestAuthorization;
using ODataApi.FunctionApp.Config;

namespace ODataApi.FunctionApp.Tests;

/// <summary>request-config.json and the policy that turns assignments into a decision and an OData filter.</summary>
public sealed class ApiAuthorizationTests
{
    private static ApiPrincipal Principal(string issuer, params string[] assignments) => new(
        issuer,
        TestTokens.ExternalTenantId,
        "aaaaaaaa-0000-0000-0000-000000000001",
        TestTokens.CallerAppId,
        new HashSet<string> { "access_as_user" },
        new ClaimsIdentity(),
        assignments.Select(value => PermissionAssignment.TryParse(value, out var a) ? a! : throw new ArgumentException(value)).ToArray());

    [Fact]
    public void Staff_are_unrestricted()
    {
        var decision = Policy().Authorize(Principal("internal"), "listAppointments");

        Assert.Equal(AuthorizationOutcome.Unrestricted, decision.Outcome);
        Assert.Null(decision.Scope);
    }

    [Fact]
    public void Customer_is_scoped_to_granted_accounts()
    {
        var decision = Policy().Authorize(
            Principal("external", $"Dataverse|Account|{AccountA}|appointments.read", $"Dataverse|Account|{AccountB}|appointments.read"),
            "listAppointments");

        Assert.Equal(AuthorizationOutcome.Scoped, decision.Outcome);
        Assert.Equal(
            $"(_regardingobjectid_value eq {AccountA} or _regardingobjectid_value eq {AccountB})",
            decision.Scope!.ToODataFilter());
    }

    [Fact]
    public void Customer_without_the_permission_is_denied()
    {
        var decision = Policy().Authorize(Principal("external", $"Dataverse|Account|{AccountA}|tasks.read"), "listAppointments");

        Assert.Equal(AuthorizationOutcome.Denied, decision.Outcome);
    }

    [Fact]
    public void Customer_with_no_assignments_is_denied()
    {
        Assert.Equal(AuthorizationOutcome.Denied, Policy().Authorize(Principal("external"), "listAppointments").Outcome);
    }

    [Fact]
    public void Operation_without_a_policy_is_denied_for_customers()
    {
        var decision = Policy().Authorize(Principal("external", $"Dataverse|Account|{AccountA}|appointments.read"), "getInvoice");

        Assert.Equal(AuthorizationOutcome.Denied, decision.Outcome);
    }

    [Fact]
    public void Operation_without_permissions_is_denied_for_customers()
    {
        var policy = Policy(
            ("ServiceConfig:Operations:listTasks:System", "Dataverse"),
            ("ServiceConfig:Operations:listTasks:OData:Request:EntitySet", "tasks"),
            ("ServiceConfig:Operations:listTasks:Scope:Account", "_regardingobjectid_value"));

        var decision = policy.Authorize(Principal("external", $"Dataverse|Account|{AccountA}|tasks.read"), "listTasks");

        Assert.Equal(AuthorizationOutcome.Denied, decision.Outcome);
    }

    [Theory]
    [InlineData("OTHER|Account")]
    [InlineData("Dataverse|Site")]
    public void Assignment_for_another_system_or_unmapped_scope_does_not_count(string systemAndScope)
    {
        var decision = Policy().Authorize(Principal("external", $"{systemAndScope}|{AccountA}|appointments.read"), "listAppointments");

        Assert.Equal(AuthorizationOutcome.Denied, decision.Outcome);
    }

    [Fact]
    public void Export_requires_every_permission_on_the_same_resource()
    {
        var decision = Policy().Authorize(
            Principal(
                "external",
                $"Dataverse|Account|{AccountA}|tasks.read",
                $"Dataverse|Account|{AccountA}|tasks.export",
                $"Dataverse|Account|{AccountB}|tasks.read",
                $"Dataverse|Site|{SiteA}|tasks.read"),
            "exportTasks");

        Assert.Equal(AuthorizationOutcome.Scoped, decision.Outcome);
        Assert.Equal($"(_regardingobjectid_value eq {AccountA})", decision.Scope!.ToODataFilter());
    }

    [Fact]
    public void Permissions_on_different_resources_give_an_empty_scope()
    {
        var decision = Policy().Authorize(
            Principal("external", $"Dataverse|Account|{AccountA}|tasks.read", $"Dataverse|Account|{AccountB}|tasks.export"),
            "exportTasks");

        Assert.Equal(AuthorizationOutcome.Scoped, decision.Outcome);
        Assert.True(decision.Scope!.IsEmpty);
        Assert.Throws<InvalidOperationException>(() => decision.Scope.ToODataFilter());
    }

    [Fact]
    public void Staff_can_be_enforced_by_config()
    {
        var policy = Policy(("ServiceConfig:EnforcedIssuers:1", "internal"));

        Assert.Equal(AuthorizationOutcome.Denied, policy.Authorize(Principal("internal"), "listAppointments").Outcome);
    }

    [Fact]
    public void Api_url_comes_from_the_setting_the_operations_system_names()
    {
        var configuration = Configuration(("DataverseUrl", "https://dataverse.example.test/api/data/v9.2/"));
        var config = ServiceConfig.Load(configuration);

        Assert.Equal(
            "https://dataverse.example.test/api/data/v9.2/",
            config.ApiUrl(config.Operations["listAppointments"], configuration)!.AbsoluteUri);
    }

    [Theory]
    [InlineData("ServiceConfig:Operations:listAppointments:Scope:Account", "_regardingobjectid_value or 1 eq 1")]
    [InlineData("ServiceConfig:Operations:listAppointments:OData:Request:EntitySet", "appointments?$top=1")]
    [InlineData("ServiceConfig:Operations:listAppointments:System", "UNKNOWN")]
    [InlineData("ServiceConfig:Operations:listAppointments:Sytem", "Dataverse")] // a typo: unknown keys are errors
    [InlineData("ServiceConfig:Systems:Dataverse:Service", "")]
    [InlineData("ServiceConfig:Systems:Dataverse:ScopeSetting", "")]
    [InlineData("ServiceConfig:Operations:listAppointments:Permissions:0", "appointments read")]
    [InlineData("ServiceConfig:EnforcedIssuers:0", "everyone")]
    public void Invalid_configuration_fails_at_startup(string key, string value)
    {
        Assert.Throws<InvalidOperationException>(() => ServiceConfig.Load(Configuration((key, value))));
    }
}
