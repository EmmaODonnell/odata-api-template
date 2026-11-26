using System.Collections.Specialized;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using ODataApi.FunctionApp.Security.Authentication;
using ODataApi.FunctionApp.Security.Authorization;
using ODataApi.FunctionApp.Services.OData;
using static ODataApi.FunctionApp.Config.ServiceConfig;

namespace ODataApi.FunctionApp.Config;

/// <summary>
/// Proof-checks the three JSON files once they're mapped (<see cref="ServiceConfig.Load"/>). Nothing here changes the
/// config: a mistake throws with its file and JSON path, so the host doesn't start.
/// <code>
/// ValidateConfig.ContractNotInConfig  before mapping: no JSON sets the contract side
/// ValidateConfig.Request          request-config.json: systems, permissions, scope, EntitySet, OrderBy, MaxRows, filter names
/// ValidateConfig.Columns          column-config.json: Select, Fallback, RequiredFields; only safe names reach $select
/// ValidateConfig.Mapping          mapping-config.json: each Values / Transform / Default entry names a Filter or Select entry
/// ValidateConfig.DryRunODataQuery the request's own code (ODataQueryBuilder.BuildODataQuery) once, with sample values
/// ValidateConfig.AgainstContract  the config ↔ the contract snapshot, both ways
/// </code>
/// </summary>
internal static partial class ValidateConfig
{
    // ── before mapping: the contract side is loaded, never written (the binder's own error for it would be cryptic) ──
    public static void ContractNotInConfig(IConfiguration configuration)
    {
        foreach (var operation in configuration.GetSection($"{SectionName}:{nameof(Operations)}").GetChildren())
        {
            Rule(!operation.GetSection(nameof(OperationConfig.Contract)).Exists(), string.Join(" / ", FileNames),
                $"Operations:{operation.Key}:Contract comes from openapi.json (Generated/openapi.json); it can't be set in config.");
        }
    }

    // ── request-config.json ──
    public static void Request(ServiceConfig config)
    {
        foreach (var issuer in config.EnforcedIssuers)
        {
            RequestRule(issuer is ApiAuthenticationSettings.InternalIssuerName or ApiAuthenticationSettings.ExternalIssuerName,
                $"EnforcedIssuers contains '{issuer}'; use 'internal' and/or 'external'.");
        }

        foreach (var (name, system) in config.Systems)
        {
            var path = $"Systems:{name}";
            RequestRule(PermissionAssignment.IsName(name), $"'{name}' is not a valid system name.");
            foreach (var (key, value) in new[]
            {
                ("Service", system.Service), ("BaseUrlSetting", system.BaseUrlSetting), ("ScopeSetting", system.ScopeSetting),
                ("TenantIdSetting", system.TenantIdSetting), ("ClientIdSetting", system.ClientIdSetting), ("ClientSecretSetting", system.ClientSecretSetting)
            })
            {
                RequestRule(!string.IsNullOrWhiteSpace(value), $"{path}:{key} is required.");
            }
        }

        foreach (var (operationId, operation) in config.Operations)
        {
            var path = $"Operations:{operationId}";
            RequestRule(IdentifierPattern().IsMatch(operationId), $"'{operationId}' is not a valid operation id.");
            RequestRule(!string.IsNullOrWhiteSpace(operation.System), $"{path}:System is required. Is {operationId} in {RequestFileName}?");
            RequestRule(config.Systems.ContainsKey(operation.System), $"{path}:System '{operation.System}' is not defined under Systems.");

            // Names written into OData queries must be plain identifiers, so config can't inject query text.
            RequestRule(ODataNamePattern().IsMatch(operation.OData.Request.EntitySet), $"{path}:OData:Request:EntitySet must be a plain OData identifier.");
            RequestRule(operation.Scope.Count > 0, $"{path} must map at least one scope to a field under Scope.");
            foreach (var (scope, field) in operation.Scope)
            {
                RequestRule(PermissionAssignment.IsName(scope), $"'{scope}' is not a valid scope name.");
                RequestRule(field is not null && ODataNamePattern().IsMatch(field), $"{path}:Scope:{scope} must be a plain OData identifier.");
            }

            RequestRule(operation.Permissions.All(PermissionAssignment.IsName), $"{path}:Permissions must list permission names.");
            foreach (var item in operation.OData.Request.OrderBy)
            {
                RequestRule(OrderByPattern().IsMatch(item), $"{path}:OData:Request:OrderBy '{item}' must be '<field>' or '<field> asc|desc'.");
            }

            RequestRule(operation.OData.Request.MaxRows is >= 1 and <= DefaultMaxRows, $"{path}:OData:Request:MaxRows must be between 1 and {DefaultMaxRows}.");

            // Filter and OrderBy only mean something to the service, which runs the operations with OData:Select.
            RequestRule(operation.OData.Response.Select.Count > 0 || (operation.OData.Request.Filter.Count == 0 && operation.OData.Request.OrderBy.Length == 0),
                $"{operationId} has Filter or OrderBy, but no Select in {ColumnFileName}.");

            foreach (var (name, template) in operation.OData.Request.Filter)
            {
                var filterPath = $"{path}:OData:Request:Filter:{name}";
                RequestRule(IdentifierPattern().IsMatch(name) && !name.Equals("page", StringComparison.OrdinalIgnoreCase) && !name.Equals("pageSize", StringComparison.OrdinalIgnoreCase),
                    $"{filterPath}: '{name}' is not a valid parameter name (page and pageSize are built in).");
                RequestRule(template == template.Trim(), $"{filterPath}: the template has spaces before or after it.");

                // The template itself is checked by DryRunODataQuery (ODataQueryBuilder.DeriveODataFilter), the code requests run.
            }
        }
    }

    // ── column-config.json ──
    public static void Columns(string operationId, OperationConfig operation)
    {
        var path = $"Operations:{operationId}";
        ColumnRule(operation.ContractHash is null || ContractHashPattern().IsMatch(operation.ContractHash),
            $"{path}:ContractHash must be 'sha256:' followed by 64 lowercase hex characters.");

        foreach (var contractPath in operation.OData.Response.Select.Keys.Concat(operation.OData.Response.Unmapped).Concat(operation.OData.Response.LeaveOutIfIncomplete).Concat(operation.OData.Response.RequiredFields))
        {
            ColumnRule(ContractPathPattern().IsMatch(contractPath), $"{path}: '{contractPath}' must be a contract field name or path (a.b).");
        }

        foreach (var (contractPath, column) in operation.OData.Response.Select)
        {
            // Written into $select/$expand, so only plain identifiers (optionally a/b).
            var columnPath = $"{path}:OData:Response:Select:{contractPath}";
            ColumnRule(!string.IsNullOrWhiteSpace(column), $"{columnPath} must name a Dataverse field. List contract fields Dataverse doesn't hold under Unmapped.");
            ColumnRule(FieldPathPattern().IsMatch(column), $"{columnPath} '{column}' must be an OData field name or navigation path (a/b).");
        }

        foreach (var (contractPath, columns) in operation.OData.Response.Fallback)
        {
            var fallbackPath = $"{path}:OData:Response:Fallback:{contractPath}";
            ColumnRule(operation.OData.Response.Select.ContainsKey(contractPath), $"{fallbackPath}: '{contractPath}' is not under Select; a fallback follows a Select column.");
            ColumnRule(columns.Length > 0, $"{fallbackPath} must list at least one Dataverse field.");
            foreach (var column in columns)
            {
                ColumnRule(column is not null && FieldPathPattern().IsMatch(column), $"{fallbackPath} '{column}' must be an OData field name or navigation path (a/b).");
            }
        }

        foreach (var required in operation.OData.Response.RequiredFields)
        {
            ColumnRule(operation.OData.Response.Select.ContainsKey(required), $"{path}:OData:Response:RequiredFields: '{required}' is not under Select.");
        }
    }

    // ── mapping-config.json ──
    public static void Mapping(string operationId, OperationConfig operation)
    {
        var path = $"Operations:{operationId}";
        foreach (var (name, table) in operation.Values)
        {
            var valuesPath = $"{path}:Values:{name}";
            var isFilter = operation.OData.Request.Filter.TryGetValue(name, out var template);
            MappingRule(isFilter || operation.OData.Response.Select.ContainsKey(name), $"{valuesPath}: '{name}' is not a Filter parameter or a Select field.");
            MappingRule(!isFilter || template!.Contains(ODataQueryBuilder.CodePlaceholder, StringComparison.Ordinal),
                $"{valuesPath}: the Filter template for '{name}' must use {ODataQueryBuilder.CodePlaceholder}, where the Dataverse codes go.");
            MappingRule(table.Count > 0, $"{valuesPath} must list at least one value.");

            var seen = new Dictionary<int, string>();
            foreach (var (apiValue, codes) in table)
            {
                MappingRule(!string.IsNullOrWhiteSpace(apiValue) && apiValue == apiValue.Trim(), $"{valuesPath}: '{apiValue}' is not a valid value.");
                MappingRule(codes.Length > 0, $"{valuesPath}:{apiValue} must list at least one Dataverse code.");
                foreach (var code in codes)
                {
                    // Read backwards for responses, so each code may stand for one value only.
                    MappingRule(seen.TryAdd(code, apiValue), $"{valuesPath}: code {code} is listed under both '{seen.GetValueOrDefault(code)}' and '{apiValue}'.");
                }
            }
        }

        foreach (var (name, template) in operation.OData.Request.Filter)
        {
            MappingRule(!template.Contains(ODataQueryBuilder.CodePlaceholder, StringComparison.Ordinal) || operation.Values.ContainsKey(name),
                $"{path}:Values: '{name}' uses {ODataQueryBuilder.CodePlaceholder} in {RequestFileName}, so it needs a Values table here.");
        }

        foreach (var (contractPath, transform) in operation.OData.Response.Transform)
        {
            MappingRule(operation.OData.Response.Select.ContainsKey(contractPath), $"{path}:OData:Response:Transform: '{contractPath}' is not under Select.");
            MappingRule(ColumnTransforms.Names.Contains(transform),
                $"{path}:OData:Response:Transform:{contractPath} '{transform}' is not one of {string.Join(", ", ColumnTransforms.Names)}.");
            MappingRule(!operation.Values.ContainsKey(contractPath), $"{path}: '{contractPath}' has Values and a Transform; use one.");
        }

        foreach (var contractPath in operation.OData.Response.Default.Keys)
        {
            MappingRule(operation.OData.Response.Select.ContainsKey(contractPath), $"{path}:OData:Response:Default: '{contractPath}' is not under Select.");
        }
    }

    // ── the dry run: the request's own code, once, with a sample value for every filter ──
    private static readonly Uri DryRunApiUrl = new("https://dry-run.invalid/api/");

    public static void DryRunODataQuery(string operationId, OperationConfig operation)
    {
        var queryParams = new NameValueCollection();
        foreach (var (name, template) in operation.OData.Request.Filter)
        {
            queryParams.Add(name, SampleValue(template));
        }

        var query = ODataQueryBuilder.BuildODataQuery(operationId, operation.OData, new ODataRequest(DryRunApiUrl, queryParams, Scope: null));
        if (!query.Succeeded)
        {
            var file = query.Error.Element == "Select" ? ColumnFileName : RequestFileName;
            throw new InvalidOperationException($"{file}: Operations:{operationId}: {query.Error.Message}");
        }
    }

    // A value each placeholder accepts, so only a broken config can fail the dry run.
    private static string SampleValue(string template) =>
        template.Contains(ODataQueryBuilder.GuidPlaceholder, StringComparison.Ordinal) ? "00000000-0000-0000-0000-000000000001"
        : template.Contains(ODataQueryBuilder.DayPlaceholder, StringComparison.Ordinal) ||
          template.Contains(ODataQueryBuilder.NextDayPlaceholder, StringComparison.Ordinal) ? "2000-01-01"
        : template.Contains(ODataQueryBuilder.CodePlaceholder, StringComparison.Ordinal) ? "0"
        : "sample";

    // ── the config ↔ the contract, both directions, so a contract change the config doesn't follow stops the host:
    // each Select / Unmapped / LeaveOutIfIncomplete entry is in the contract, each contract field is covered, and each
    // Filter is a query parameter of the contract ──
    public static void AgainstContract(string operationId, OperationConfig operation)
    {
        var path = $"Operations:{operationId}";
        var contract = new Dictionary<string, ContractProperty>(StringComparer.Ordinal);
        Flatten(operation.Contract.Response.Item, "", contract);

        foreach (var contractPath in operation.OData.Response.Select.Keys)
        {
            ColumnRule(contract.TryGetValue(contractPath, out var property), $"{path}: Select:'{contractPath}' is not a field of the contract response.");
            ColumnRule(property!.IsLeaf,
                $"{path}: Select:'{contractPath}' is an {(property.IsArray ? "array" : "object")} in the contract. Map its fields (a.b), or list it under Unmapped.");

            // Values, a Transform and a Default produce strings: the contract field must take a string, and one of its enum values.
            var produced = (operation.Values.GetValueOrDefault(contractPath)?.Keys.ToArray() ?? [])
                .Concat(operation.OData.Response.Default.TryGetValue(contractPath, out var fallback) ? [fallback] : Array.Empty<string>())
                .ToArray();
            MappingRule((produced.Length == 0 && !operation.OData.Response.Transform.ContainsKey(contractPath)) || property.Type is null or "string",
                $"{path}: '{contractPath}' is a contract {property.Type}, so it can't take Values, a Transform or a Default.");
            if (property.Enum is { Count: > 0 } allowed && produced.FirstOrDefault(value => !allowed.Contains(value, StringComparer.Ordinal)) is { } notAllowed)
            {
                MappingRule(false, $"{path}: '{contractPath}' produces '{notAllowed}', which the contract doesn't allow ({string.Join(", ", allowed)}).");
            }
        }

        foreach (var unmapped in operation.OData.Response.Unmapped)
        {
            ColumnRule(contract.TryGetValue(unmapped, out var property), $"{path}: Unmapped:'{unmapped}' is not a field of the contract response.");
            ColumnRule(!property!.Required, $"{path}: Unmapped:'{unmapped}' is required by the contract, so it must be mapped.");
            ColumnRule(!operation.OData.Response.Select.Keys.Any(contractPath => Covers(unmapped, contractPath)), $"{path}: Unmapped:'{unmapped}' is also mapped under Select.");
        }

        foreach (var leaveOut in operation.OData.Response.LeaveOutIfIncomplete)
        {
            ColumnRule(contract.TryGetValue(leaveOut, out var property) && property.Object is not null && !property.Required,
                $"{path}: LeaveOutIfIncomplete:'{leaveOut}' must be an optional object of the contract response.");
        }

        foreach (var (contractPath, property) in contract)
        {
            var unmapped = operation.OData.Response.Unmapped.Any(entry => Covers(entry, contractPath));
            ColumnRule(property.IsLeaf ? operation.OData.Response.Select.ContainsKey(contractPath) || unmapped : property.Object is not null || unmapped,
                $"{path}: the contract field '{contractPath}' has no mapping. Add it to Select, or to Unmapped if Dataverse doesn't hold it.");

            // A required object must have something mapped inside it, or every row would fail.
            ColumnRule(property is not { Required: true, Object: not null } || operation.OData.Response.Select.Keys.Any(key => key.StartsWith(contractPath + ".", StringComparison.Ordinal)),
                $"{path}: the contract requires '{contractPath}', but none of its fields are mapped.");
        }

        // The request side: a Filter is a contract query parameter, and a mapped one only offers values the contract allows.
        foreach (var name in operation.OData.Request.Filter.Keys)
        {
            RequestRule(operation.Contract.Request.Parameters.TryGetValue(name, out var parameter), $"{path}:OData:Request:Filter: '{name}' is not a query parameter of {operationId} in the contract.");
            if (parameter!.Enum is { Count: > 0 } allowed && operation.Values.TryGetValue(name, out var table) &&
                table.Keys.FirstOrDefault(value => !allowed.Contains(value, StringComparer.Ordinal)) is { } notAllowed)
            {
                MappingRule(false, $"{path}:Values:{name}: '{notAllowed}' is not a value the contract allows for {name} ({string.Join(", ", allowed)}).");
            }
        }
    }

    // ancestor "a" covers "a" and "a.b", not "ab".
    private static bool Covers(string ancestor, string path) =>
        path == ancestor || path.StartsWith(ancestor + ".", StringComparison.Ordinal);

    private static void Flatten(ContractObjectShape shape, string prefix, Dictionary<string, ContractProperty> result)
    {
        foreach (var property in shape.Properties)
        {
            result[prefix + property.Name] = property;
            if (property.Object is { } child)
            {
                Flatten(child, prefix + property.Name + ".", result);
            }
        }
    }

    private static void RequestRule(bool holds, string message) => Rule(holds, RequestFileName, message);

    private static void ColumnRule(bool holds, string message) => Rule(holds, ColumnFileName, message);

    private static void MappingRule(bool holds, string message) => Rule(holds, MappingFileName, message);

    private static void Rule(bool holds, string fileName, string message)
    {
        if (!holds)
        {
            throw new InvalidOperationException($"{fileName}: {message}");
        }
    }

    [GeneratedRegex("^[A-Za-z][A-Za-z0-9]{0,99}$")]
    private static partial Regex IdentifierPattern();

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]{0,127}$")]
    private static partial Regex ODataNamePattern();

    // Field names and paths are written into OData queries, so only plain identifiers (optionally a/b) are allowed.
    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]{0,127}(/[A-Za-z_][A-Za-z0-9_]{0,127}){0,3}$")]
    private static partial Regex FieldPathPattern();

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]{0,127}(/[A-Za-z_][A-Za-z0-9_]{0,127}){0,3}( (asc|desc))?$")]
    private static partial Regex OrderByPattern();

    [GeneratedRegex("^[A-Za-z][A-Za-z0-9_]{0,63}(\\.[A-Za-z][A-Za-z0-9_]{0,63}){0,3}$")]
    private static partial Regex ContractPathPattern();

    [GeneratedRegex("^sha256:[0-9a-f]{64}$")]
    private static partial Regex ContractHashPattern();
}
