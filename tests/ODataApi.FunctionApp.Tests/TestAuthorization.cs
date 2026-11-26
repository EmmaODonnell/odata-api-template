using Microsoft.Extensions.Configuration;
using ODataApi.FunctionApp.Security.Authorization;
using ODataApi.FunctionApp.Config;

namespace ODataApi.FunctionApp.Tests;

/// <summary>Service configs for tests: the same shape as request-config.json (no Select), plus an export operation.</summary>
internal static class TestAuthorization
{
    public const string AccountA = "2057255e-9550-e511-80c6-0050569d45ae";
    public const string AccountB = "3f1c2a4b-1111-4c55-9f0e-7a1d2b3c4d5e";
    public const string SiteA = "9a8b7c6d-2222-4c55-9f0e-7a1d2b3c4d5e";

    public static readonly (string Key, string? Value)[] Defaults =
    [
        ("ServiceConfig:EnforcedIssuers:0", "external"),
        ("ServiceConfig:Systems:Dataverse:Service", "OData"),
        ("ServiceConfig:Systems:Dataverse:BaseUrlSetting", "DataverseUrl"),
        ("ServiceConfig:Systems:Dataverse:ScopeSetting", "DataverseScope"),
        ("ServiceConfig:Systems:Dataverse:TenantIdSetting", "DataverseTenantId"),
        ("ServiceConfig:Systems:Dataverse:ClientIdSetting", "DataverseClientId"),
        ("ServiceConfig:Systems:Dataverse:ClientSecretSetting", "DataverseClientSecret"),
        ("ServiceConfig:Operations:listAppointments:System", "Dataverse"),
        ("ServiceConfig:Operations:listAppointments:OData:Request:EntitySet", "appointments"),
        ("ServiceConfig:Operations:listAppointments:Scope:Account", "_regardingobjectid_value"),
        ("ServiceConfig:Operations:listAppointments:Permissions:0", "appointments.read"),
        ("ServiceConfig:Operations:exportTasks:System", "Dataverse"),
        ("ServiceConfig:Operations:exportTasks:OData:Request:EntitySet", "tasks"),
        ("ServiceConfig:Operations:exportTasks:Scope:Account", "_regardingobjectid_value"),
        ("ServiceConfig:Operations:exportTasks:Scope:Site", "_owningbusinessunit_value"),
        ("ServiceConfig:Operations:exportTasks:Permissions:0", "tasks.read"),
        ("ServiceConfig:Operations:exportTasks:Permissions:1", "tasks.export"),
    ];

    public static IConfiguration Configuration(params (string Key, string? Value)[] extra) =>
        TestTokens.Configuration([.. Defaults, .. extra]);

    public static ApiAuthorizationPolicy Policy(params (string Key, string? Value)[] extra) =>
        new(ServiceConfig.Load(Configuration(extra)));
}
