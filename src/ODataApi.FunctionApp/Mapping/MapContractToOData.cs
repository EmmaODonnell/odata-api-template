using System.Collections.Specialized;
using System.Globalization;
using ODataApi.FunctionApp.Config;

namespace ODataApi.FunctionApp.Mapping;

/// <summary>
/// Step 4 of <see cref="OData.ODataQueryService"/>, before the OData is built: the caller's query string, checked against
/// the contract and mapped to Dataverse values. The request half of mapping-config.json; <see cref="MapODataToContract"/> is the
/// response half, using the same <see cref="OperationConfig.Values"/> table the other way.
/// <code>
/// ?accountIds=a&amp;state=inactive
///   1 contract   accountIds is required and may repeat; state takes one value   (OperationConfig.Parameters)
///   2 values     state=inactive → state=1, state=2                              (OperationConfig.Values)
///   → accountIds=a&amp;state=1&amp;state=2   (the Filter template "statecode eq {code}" ORs the codes)
/// </code>
/// Pure: no HTTP, no logging. A problem is a message for a 400 (<c>INVALID_QUERY_PARAMETER</c>).
/// </summary>
public static class MapContractToOData
{
    public const string ErrorCode = "INVALID_QUERY_PARAMETER";

    /// <summary>The query string with every mapped value replaced by its Dataverse codes, or why it is invalid.</summary>
    public static (NameValueCollection? Parameters, string? Problem) Request(OperationConfig operation, NameValueCollection queryParams)
    {
        // 1. What the contract says about each parameter.
        foreach (var (name, parameter) in operation.Contract.Request.Parameters)
        {
            var values = ValuesOf(queryParams, name);
            if (parameter.Required && values.Length == 0)
            {
                return (null, $"{name} is required.");
            }

            if (!parameter.IsArray && values.Length > 1)
            {
                return (null, $"{name} takes one value.");
            }
        }

        // 2. Each value the caller picks from a Values table → the Dataverse codes it stands for.
        var mapped = new NameValueCollection(queryParams);
        foreach (var (name, table) in operation.Values.Where(pair => operation.OData.Request.Filter.ContainsKey(pair.Key)))
        {
            var values = ValuesOf(queryParams, name);
            if (values.Length == 0)
            {
                continue;
            }

            mapped.Remove(name);
            foreach (var value in values)
            {
                if (!table.TryGetValue(value, out var codes))
                {
                    return (null, $"{name} must be one of: {string.Join(", ", table.Keys)}.");
                }

                foreach (var code in codes)
                {
                    mapped.Add(name, code.ToString(CultureInfo.InvariantCulture));
                }
            }
        }

        return (mapped, null);
    }

    // The values sent for one parameter, trimmed; blanks don't count.
    private static string[] ValuesOf(NameValueCollection queryParams, string name) =>
        (queryParams.GetValues(name) ?? [])
            .Select(value => value?.Trim())
            .Where(value => !string.IsNullOrEmpty(value))
            .Select(value => value!)
            .ToArray();
}
