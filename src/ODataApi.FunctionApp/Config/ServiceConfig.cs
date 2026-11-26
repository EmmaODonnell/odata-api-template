using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using ODataApi.FunctionApp.Security.Authentication;
using ODataApi.FunctionApp.Mapping;

namespace ODataApi.FunctionApp.Config;

// The CONFIG half of service-config, read once at startup. The SERVICE half (Services/, e.g.
// Services/OData/ODataQueryService + ODataQueryBuilder) only reads the records below.
//
// Three flat files for people, one record for the code. All fill the same section, ServiceConfig, so .NET merges each
// operation's parts before it is mapped. Each file answers one question:
//
//   Config/OData/request-config.json   which rows    Systems, and per operation: System, Permissions, Scope,
//                                              OData:Request { EntitySet, Filter (parameter → template), OrderBy, MaxRows }
//   Config/OData/column-config.json    which fields  per operation: ContractHash,
//                                              OData:Response { Select, Fallback, Unmapped, LeaveOutIfIncomplete, RequiredFields }
//   Config/OData/mapping-config.json   which values  per operation: Values (API value ↔ Dataverse codes, both directions),
//                                              OData:Response { Transform, Default }
//                                        └──── merged ────► one OperationConfig per operation
//
// Two sides, each with a request and a response half, each in its own folder with its records:
//   Config/Contract/  OperationContractConfig  FROM openapi.json (OpenApiReader), never in JSON: Request = query parameters, Response = item
//   Config/OData/     OperationODataConfig     written in config, keyed by the contract's names: Request = the URL, Response = the fields
// This file joins them into one OperationConfig per operation (Load, WithOpenApiContract); ValidateConfig.cs proves them.
//
// Every entry is a plain value under a key that says what it is, so the binder maps the JSON as written: no short/long
// forms, no rewriting. Each entry's name is its dictionary key (operationId, system, parameter, contract path).
// Loading (startup, once), in ServiceConfig.Load:
//   1. Map       the .NET config binder; an unknown key is an error
//   2. Contract  each operation's response item and query parameters, from the contract snapshot
//   3. Validate  Config/ValidateConfig.cs proof-checks the result: rules, a dry run of each operation's OData, the contract.
//                Any mistake throws with its file and JSON path, so the host does not start

/// <summary>
/// A backend system: the service that talks to it (<see cref="Service"/>, e.g. <c>OData</c>, added in Program.cs) and the
/// names of the app settings holding its URL, token scope and client credentials. The values stay in app settings / Key Vault.
/// </summary>
public sealed record SystemConfig
{
    public string Service { get; init; } = "";
    public string BaseUrlSetting { get; init; } = "";
    public string ScopeSetting { get; init; } = "";
    public string TenantIdSetting { get; init; } = "";
    public string ClientIdSetting { get; init; } = "";
    public string ClientSecretSetting { get; init; } = "";
}

/// <summary>
/// Everything about one operation. An operation with <c>OData:Response:Select</c> is run by the service its system names;
/// one without it only gives a feature its <see cref="Permissions"/> and <see cref="Scope"/>.
/// <code>
///                     Request                                  Response
/// Contract (snapshot) query parameters: required, array, enum  the item: fields, types, enums
/// OData    (config)   EntitySet, Filter, OrderBy, MaxRows       Select, Fallback, Unmapped, …, Transform, Default
/// Values   (config)   API value → Dataverse codes                ←→   Dataverse code → API value
/// </code>
/// </summary>
public sealed record OperationConfig
{
    // request-config.json
    public string System { get; init; } = "";

    /// <summary>What a customer needs. None = customers are denied (deny by default).</summary>
    public string[] Permissions { get; init; } = [];

    /// <summary>Per claim scope (<c>Account</c>, …), the field holding that scope's resource ID: the customer's row filter.</summary>
    public Dictionary<string, string> Scope { get; init; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The OData side, written in config: request (request-config.json) and response (column- and mapping-config.json).</summary>
    public OperationODataConfig OData { get; init; } = new();

    /// <summary>
    /// mapping-config.json. Name → API value → the Dataverse codes it stands for. The name is a Filter parameter, a Select field, or
    /// both, and the one table works both ways: request <c>state=inactive</c> → codes 1, 2 (<see cref="MapContractToOData"/>);
    /// response code 2 → <c>inactive</c> (<see cref="MapODataToContract"/>). It bridges the request and response, so it sits here.
    /// </summary>
    public Dictionary<string, Dictionary<string, int[]>> Values { get; init; } = new(StringComparer.Ordinal);

    /// <summary>column-config.json. The contract version these columns were reviewed against; <c>npm run functions:check</c> compares it.</summary>
    public string? ContractHash { get; init; }

    /// <summary>The contract side, from the contract snapshot at startup (never in JSON).</summary>
    public OperationContractConfig Contract { get; init; } = new();
}

/// <summary>The service config: the three files, merged.</summary>
public sealed record ServiceConfig
{
    public const string SectionName = "ServiceConfig";
    public const string RequestFileName = "request-config.json";
    public const string ColumnFileName = "column-config.json";
    public const string MappingFileName = "mapping-config.json";
    public static readonly IReadOnlyList<string> FileNames = [RequestFileName, ColumnFileName, MappingFileName];

    /// <summary>Where the three files are, under the app folder.</summary>
    public static readonly string FileFolder = Path.Combine("Config", "OData");
    public const int DefaultMaxRows = 5000;

    /// <summary>Issuers whose callers are limited to their permission assignments, as written. Read <see cref="IssuersToEnforce"/>.</summary>
    public string[] EnforcedIssuers { get; init; } = [];

    /// <summary><see cref="EnforcedIssuers"/>, or <c>external</c> when none are listed. (Not a property default: the binder adds
    /// configured items to a default array instead of replacing it.)</summary>
    public IReadOnlyList<string> IssuersToEnforce => EnforcedIssuers.Length > 0 ? EnforcedIssuers : [ApiAuthenticationSettings.ExternalIssuerName];
    /// <summary>The key is the system's name (<c>Dataverse</c>); an operation's <c>System</c> names it.</summary>
    public Dictionary<string, SystemConfig> Systems { get; init; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The key is the operationId (<c>listContacts</c>).</summary>
    public Dictionary<string, OperationConfig> Operations { get; init; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The operations a configured service runs (operationId → config): the ones with <c>OData:Response:Select</c>.</summary>
    public IEnumerable<KeyValuePair<string, OperationConfig>> ServiceOperations => Operations.Where(pair => pair.Value.OData.Response.Select.Count > 0);

    public SystemConfig SystemOf(OperationConfig operation) => Systems[operation.System];

    /// <summary>The operation's system's API URL, from the app setting it names (e.g. <c>DataverseUrl</c>). Null when missing or not a URL.</summary>
    public Uri? ApiUrl(OperationConfig operation, IConfiguration configuration) =>
        Uri.TryCreate(configuration[SystemOf(operation).BaseUrlSetting], UriKind.Absolute, out var apiUrl) ? apiUrl : null;

    public static ServiceConfig Load(IConfiguration configuration, string? openApiPath = null)
    {
        // 1. Map
        ValidateConfig.ContractNotInConfig(configuration);
        var config = ConfigReader.Bind<ServiceConfig>(configuration, SectionName, string.Join(" / ", FileNames));

        // 2. Contract, 3. Validate (Config/ValidateConfig.cs): rules, the dry run, then the contract
        ValidateConfig.Request(config);
        var openApi = config.ServiceOperations.Any()
            ? OpenApiReader.Load(openApiPath ?? OpenApiReader.DefaultPath)
            : null;
        var operations = new Dictionary<string, OperationConfig>(StringComparer.OrdinalIgnoreCase);
        foreach (var (operationId, operation) in config.Operations)
        {
            if (operation.OData.Response.Select.Count == 0)
            {
                operations[operationId] = operation;
                continue;
            }

            ValidateConfig.Columns(operationId, operation);
            ValidateConfig.Mapping(operationId, operation);
            ValidateConfig.DryRunODataQuery(operationId, operation); // the OData first: it doesn't need the contract
            operations[operationId] = WithOpenApiContract(operationId, operation, openApi!);
            ValidateConfig.AgainstContract(operationId, operations[operationId]);
        }

        return config with { Operations = operations };
    }

    // The contract side of this operation (query parameters and response item), from openapi.json.
    private static OperationConfig WithOpenApiContract(string operationId, OperationConfig operation, JsonObject openApi)
    {
        try
        {
            return operation with
            {
                Contract = new OperationContractConfig
                {
                    Request = OpenApiReader.ReadRequest(openApi, operationId),
                    Response = OpenApiReader.ReadResponse(openApi, operationId)
                }
            };
        }
        catch (InvalidOperationException exception) when (!exception.Message.StartsWith(ColumnFileName, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"{ColumnFileName}: Operations:{operationId}: {exception.Message}", exception);
        }
    }
}

// ───────────────────────────── Shared helpers and registration ─────────────────────────────

internal static class ConfigReader
{
    /// <summary>JSON → record by the config binder. A key the record doesn't have, or a value of the wrong type, throws.</summary>
    public static T Bind<T>(IConfiguration configuration, string sectionName, string label) where T : new()
    {
        try
        {
            return configuration.GetSection(sectionName).Get<T>(options => options.ErrorOnUnknownConfiguration = true) ?? new T();
        }
        catch (InvalidOperationException exception)
        {
            // The binder nests the useful message (the key and value) under generic ones.
            var detail = exception;
            for (Exception? inner = exception; inner is not null; inner = inner.InnerException)
            {
                if (inner is InvalidOperationException candidate && !candidate.Message.Contains("binding has failed", StringComparison.Ordinal))
                {
                    detail = candidate;
                    break;
                }
            }

            throw new InvalidOperationException($"{label}: {detail.Message}", exception);
        }
    }
}

public static class ServiceConfigServiceCollectionExtensions
{
    /// <summary>
    /// Loads and checks the service config now, in <c>ConfigureServices</c>, so a config mistake stops the host from starting.
    /// The JSON files (<see cref="ServiceConfig.FileNames"/>) are added to the configuration in <c>Program.cs</c>.
    /// </summary>
    public static IServiceCollection AddODataApiConfig(this IServiceCollection services, IConfiguration configuration, string? openApiPath = null) =>
        services.AddSingleton(ServiceConfig.Load(configuration, openApiPath));
}
