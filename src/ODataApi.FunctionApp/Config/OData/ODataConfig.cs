using ODataApi.FunctionApp.Services.OData;
using ODataApi.FunctionApp.Mapping;

namespace ODataApi.FunctionApp.Config;

// The OData side of an operation: written by people in the three JSON files beside this one, keyed by the contract's
// names. request-config.json fills Request; column-config.json and mapping-config.json fill Response.

/// <summary>The named value conversions a response field can use (mapping-config.json <c>Transform</c>).</summary>
public static class ColumnTransforms
{
    /// <summary>Country name → ISO two-letter code (in <see cref="MapODataToContract"/>).</summary>
    public const string CountryCode = "CountryCode";

    public static readonly IReadOnlySet<string> Names = new HashSet<string>(StringComparer.Ordinal) { CountryCode };
}

/// <summary>
/// The OData request: what becomes the URL, keyed by the contract's query parameter names. request-config.json.
/// <code>"OData": { "Request": { "EntitySet": …, "Filter": { "accountIds": "_parentcustomerid_value eq {guid}" }, "OrderBy": [ … ] } }</code>
/// </summary>
public sealed record ODataRequestConfig
{
    /// <summary>The path: the entity set the operation reads.</summary>
    public string EntitySet { get; init; } = "";

    /// <summary>
    /// Contract query parameter → a <c>$filter</c> term: OData with one placeholder for the caller's value, which also says how
    /// the value is made safe (<c>{guid}</c>, <c>{text}</c>, <c>{day}</c>, <c>{nextDay}</c>, <c>{code}</c>; see
    /// <see cref="ODataQueryBuilder.DeriveODataFilter"/>). Several values are ORed.
    /// </summary>
    public Dictionary<string, string> Filter { get; init; } = new(StringComparer.Ordinal);

    public string[] OrderBy { get; init; } = [];
    public int MaxRows { get; init; } = ServiceConfig.DefaultMaxRows;
}

/// <summary>
/// The OData response: which Dataverse columns fill which contract fields, and how. column-config.json (Select, Fallback and the
/// field lists) and mapping-config.json (Transform, Default). Select and Fallback also give <c>$select</c>/<c>$expand</c>.
/// </summary>
public sealed record ODataResponseConfig
{
    /// <summary>Contract field (<c>a.b</c>) → the Dataverse column it comes from (<c>a/b</c> = through navigation property <c>a</c>).</summary>
    public Dictionary<string, string> Select { get; init; } = new(StringComparer.Ordinal);

    /// <summary>Contract field → more Dataverse columns, tried in order when its <see cref="Select"/> column has no value.</summary>
    public Dictionary<string, string[]> Fallback { get; init; } = new(StringComparer.Ordinal);

    /// <summary>Contract fields Dataverse doesn't hold.</summary>
    public string[] Unmapped { get; init; } = [];

    /// <summary>Optional contract objects left out when Dataverse only half-fills them, instead of a 502.</summary>
    public string[] LeaveOutIfIncomplete { get; init; } = [];

    /// <summary>Contract fields required here although the contract makes them optional (a row without one fails).</summary>
    public string[] RequiredFields { get; init; } = [];

    /// <summary>Contract field → a named conversion of its Dataverse value (<see cref="ColumnTransforms"/>). mapping-config.json.</summary>
    public Dictionary<string, string> Transform { get; init; } = new(StringComparer.Ordinal);

    /// <summary>Contract field → the value used when Dataverse has none. mapping-config.json.</summary>
    public Dictionary<string, string> Default { get; init; } = new(StringComparer.Ordinal);
}

/// <summary>The OData side of an operation, written in config: <see cref="Request"/> → the URL, <see cref="Response"/> → the fields. <see cref="ODataQueryBuilder"/> is given only this.</summary>
public sealed record OperationODataConfig
{
    public ODataRequestConfig Request { get; init; } = new();
    public ODataResponseConfig Response { get; init; } = new();
}
