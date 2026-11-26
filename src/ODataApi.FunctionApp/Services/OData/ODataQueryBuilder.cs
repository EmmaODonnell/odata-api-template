using System.Collections.Specialized;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using ODataApi.FunctionApp.Security.Authorization;
using ODataApi.FunctionApp.Config;
using ODataApi.FunctionApp.Mapping;

namespace ODataApi.FunctionApp.Services.OData;

/// <summary>The requested page. Dataverse has no <c>$skip</c>: fetch every row up to the end of the page, then skip in memory.</summary>
public sealed record ODataPage(int Number, int Size)
{
    public int Top => Number * Size;

    public int Skip => (Number - 1) * Size;
}

/// <summary>
/// What one call brings: the system's API URL, the caller's query string and the customer's scope (null = staff, unrestricted).
/// <see cref="Page"/> is read from the query string by <see cref="ODataQueryBuilder.BuildODataQuery"/> before the elements run.
/// </summary>
public sealed record ODataRequest(Uri ApiUrl, NameValueCollection QueryParams, AuthorizationScope? Scope)
{
    public ODataPage Page { get; init; } = new(1, ODataQueryBuilder.DefaultPageSize);
}

/// <summary>
/// One element of the URL, as derived for this call. <see cref="Text"/> null = this operation has none (nothing is added).
/// <see cref="IsQueryOption"/>: joined with <c>?</c>/<c>&amp;</c> (false for the URL and path).
/// </summary>
public sealed record ODataElement(string? Text, bool IsQueryOption = true)
{
    public static readonly ODataElement None = new((string?)null);

    /// <summary>The customer may see no rows at all, so the service doesn't call Dataverse.</summary>
    public bool NoVisibleRows { get; init; }

    public ODataQueryError? Error { get; init; }

    public static ODataElement Fail(HttpStatusCode statusCode, string code, string message) =>
        new((string?)null) { Error = new ODataQueryError(statusCode, code, message) };
}

/// <summary>Why a call could not become a query: a caller error (400) or a configuration error (500). <see cref="Element"/>: which one failed.</summary>
public sealed record ODataQueryError(HttpStatusCode StatusCode, string Code, string Message, string? Element = null);

/// <summary>The built query: the full URL, the page (step 7 skips to it) and whether the customer may see no rows at all, or the error.</summary>
public sealed record ODataQuery(Uri? Uri, ODataPage Page, bool NoVisibleRows, ODataQueryError? Error)
{
    [MemberNotNullWhen(true, nameof(Uri))]
    [MemberNotNullWhen(false, nameof(Error))]
    public bool Succeeded => Error is null;
}

/// <summary>Derives one element of the URL from the operation's OData settings and this call.</summary>
public delegate ODataElement DeriveODataElement(OperationODataConfig odata, ODataRequest request);

/// <summary>
/// Builds the OData query for <see cref="ODataQueryService"/>, per call, from an operation's <see cref="OperationConfig"/>:
/// one <c>Derive…</c> step per element of the URL, in URL order. Every step has the same shape (the operation's
/// <see cref="OperationODataConfig"/> + this call →
/// element), and a step whose config is empty adds nothing, so an operation only gets the elements it needs.
/// <code>
/// BuildODataQuery(operation, request)
///   0 ReadODataPage        page, pageSize (≤ MaxRows)                 → request.Page
///   DeriveODataElements:
///   1 DeriveODataUrl       https://&lt;org&gt;.crm.dynamics.com/api/data/v9.2             the system's API URL (DataverseUrl)
///   2 DeriveODataPath      /contacts                                 EntitySet
///   3 DeriveODataSelect    $select=…&amp;$expand=…                      Select (contract field → Dataverse column)
///   4 DeriveODataFilter    $filter=…                                 Filter templates + caller values (BindODataValue), AND scope
///   5 DeriveODataOrderBy   $orderby=…                                OrderBy
///   6 DeriveODataPage      $count=true&amp;$top=…                       request.Page
/// </code>
/// Pure: no HTTP, no logging. Startup runs the same steps once per operation with sample values (a dry run in
/// <see cref="ValidateConfig"/>), so a broken config stops the host instead of failing a caller's request.
/// The caller's text never becomes OData syntax: each value is parsed or escaped by its placeholder type.
/// </summary>
public static partial class ODataQueryBuilder
{
    public const int DefaultPageSize = 50;
    public const int MaxPageSize = 200;

    /// <summary>The placeholders a Filter template can use, one kind per template; each says how the caller's value is made safe.</summary>
    public const string GuidPlaceholder = "{guid}";
    public const string TextPlaceholder = "{text}";
    public const string DayPlaceholder = "{day}";
    public const string NextDayPlaceholder = "{nextDay}";
    public const string CodePlaceholder = "{code}";
    public static readonly IReadOnlyList<string> Placeholders = [GuidPlaceholder, TextPlaceholder, DayPlaceholder, NextDayPlaceholder, CodePlaceholder];

    /// <summary>The elements of the URL, in URL order.</summary>
    public static readonly IReadOnlyList<(string Name, DeriveODataElement Derive)> DeriveODataElements =
    [
        ("Url", DeriveODataUrl),
        ("Path", DeriveODataPath),
        ("Select", DeriveODataSelect),
        ("Filter", DeriveODataFilter),
        ("OrderBy", DeriveODataOrderBy),
        ("Page", DeriveODataPage)
    ];

    /// <summary>
    /// Steps 4–5 of a request: the full URL for one call, element by element, from the operation's
    /// <see cref="OperationConfig.OData"/> settings. <paramref name="operationId"/> is only used to check the customer's scope is for it.
    /// </summary>
    public static ODataQuery BuildODataQuery(string operationId, OperationODataConfig odata, ODataRequest request)
    {
        if (request.Scope is { } scope && !string.Equals(scope.OperationId, operationId, StringComparison.OrdinalIgnoreCase))
        {
            return new ODataQuery(null, request.Page, false, new ODataQueryError(
                HttpStatusCode.InternalServerError,
                "QUERY_NOT_CONFIGURED",
                $"The authorization scope is for '{scope.OperationId}', but the operation is '{operationId}'.",
                "Scope"));
        }

        var page = ReadODataPage(odata, request.QueryParams);
        if (page.Error is { } invalidPage)
        {
            return new ODataQuery(null, request.Page, false, invalidPage with { Element = "Page" });
        }

        request = request with { Page = page.Page! };
        var uri = new System.Text.StringBuilder();
        var options = 0;
        var noVisibleRows = false;
        foreach (var (name, derive) in DeriveODataElements)
        {
            var element = derive(odata, request);
            if (element.Error is { } error)
            {
                return new ODataQuery(null, request.Page, false, error with { Element = name });
            }

            noVisibleRows |= element.NoVisibleRows;
            if (element.Text is null)
            {
                continue;
            }

            if (element.IsQueryOption)
            {
                uri.Append(options++ == 0 ? '?' : '&');
            }

            uri.Append(element.Text);
        }

        return new ODataQuery(new Uri(uri.ToString()), request.Page, noVisibleRows, null);
    }

    /// <summary>1. The system's API URL, without a trailing slash.</summary>
    public static ODataElement DeriveODataUrl(OperationODataConfig odata, ODataRequest request) =>
        new(request.ApiUrl.AbsoluteUri.TrimEnd('/'), IsQueryOption: false);

    /// <summary>2. The entity set the operation reads.</summary>
    public static ODataElement DeriveODataPath(OperationODataConfig odata, ODataRequest request) =>
        new($"/{odata.Request.EntitySet}", IsQueryOption: false);

    /// <summary>3. <c>$select</c> and <c>$expand</c> from the Dataverse columns in Select (<see cref="SplitColumnPaths"/>). None when there's no Select.</summary>
    public static ODataElement DeriveODataSelect(OperationODataConfig odata, ODataRequest request)
    {
        if (odata.Response.Select.Count == 0)
        {
            return ODataElement.None;
        }

        try
        {
            var (select, expand) = SplitColumnPaths(ColumnPaths(odata));
            var text = $"$select={string.Join(",", select)}";
            return new(expand is null ? text : $"{text}&$expand={expand}");
        }
        catch (InvalidOperationException exception)
        {
            return ODataElement.Fail(HttpStatusCode.InternalServerError, "QUERY_NOT_CONFIGURED", exception.Message);
        }
    }

    /// <summary>The Dataverse columns an operation reads: each Select column, then its Fallback columns, in config order.</summary>
    public static IEnumerable<string> ColumnPaths(OperationODataConfig odata) =>
        odata.Response.Select.SelectMany(pair => odata.Response.Fallback.TryGetValue(pair.Key, out var fallback) ? [pair.Value, .. fallback] : new[] { pair.Value });

    /// <summary>
    /// 4. <c>$filter</c>: each Filter template the caller sent a value for (<see cref="BindODataFilter"/>; several values
    /// are ORed), ANDed with the customer's scope (<c>&lt;scope field&gt; eq &lt;resourceId&gt;</c> for each granted
    /// resource, ORed). None when there are no terms (staff, no caller filters). Whether a parameter is required or may
    /// repeat, and a <c>{code}</c> parameter's API value → Dataverse codes, were settled before this (<c>MapContractToOData</c>).
    /// </summary>
    public static ODataElement DeriveODataFilter(OperationODataConfig odata, ODataRequest request)
    {
        var terms = new List<string>();
        foreach (var (name, template) in odata.Request.Filter)
        {
            if (CheckTemplate(template) is { } problem)
            {
                return ODataElement.Fail(HttpStatusCode.InternalServerError, "QUERY_NOT_CONFIGURED", $"Filter:{name}: {problem}");
            }

            var values = (request.QueryParams.GetValues(name) ?? [])
                .Select(value => value?.Trim())
                .Where(value => !string.IsNullOrEmpty(value))
                .Select(value => value!)
                .ToArray();

            if (values.Length == 0)
            {
                continue;
            }

            if (BindODataFilter(template, values) is not { } term)
            {
                return ODataElement.Fail(HttpStatusCode.BadRequest, InvalidParameterCode, InvalidValueMessage(name, template));
            }

            terms.Add(term);
        }

        var noVisibleRows = false;
        if (request.Scope is { } scope)
        {
            if (scope.IsEmpty)
            {
                noVisibleRows = true;
            }
            else
            {
                terms.Add(scope.ToODataFilter());
            }
        }

        return terms.Count == 0
            ? ODataElement.None with { NoVisibleRows = noVisibleRows }
            : new($"$filter={Uri.EscapeDataString(string.Join(" and ", terms))}") { NoVisibleRows = noVisibleRows };
    }

    /// <summary>5. <c>$orderby</c>. None when the operation has no OrderBy.</summary>
    public static ODataElement DeriveODataOrderBy(OperationODataConfig odata, ODataRequest request) =>
        odata.Request.OrderBy.Length == 0 ? ODataElement.None : new($"$orderby={string.Join(",", odata.Request.OrderBy)}");

    /// <summary>6. The total count, and every row up to the end of the page (Dataverse has no <c>$skip</c>; step 7 skips in memory).</summary>
    public static ODataElement DeriveODataPage(OperationODataConfig odata, ODataRequest request) =>
        new($"$count=true&$top={request.Page.Top.ToString(CultureInfo.InvariantCulture)}");

    /// <summary>0. <c>page</c> and <c>pageSize</c> from the query string; the page may not reach past the operation's MaxRows.</summary>
    public static (ODataPage? Page, ODataQueryError? Error) ReadODataPage(OperationODataConfig odata, NameValueCollection queryParams)
    {
        if (!TryGetPositiveInt(queryParams["page"], 1, out var number) ||
            !TryGetPositiveInt(queryParams["pageSize"], DefaultPageSize, out var size) ||
            size > MaxPageSize ||
            (long)number * size > odata.Request.MaxRows)
        {
            return (null, new ODataQueryError(
                HttpStatusCode.BadRequest,
                "INVALID_PAGINATION",
                $"Page and pageSize must be positive, pageSize must not exceed {MaxPageSize}, and page multiplied by pageSize must not exceed {odata.Request.MaxRows}."));
        }

        return (new ODataPage(number, size), null);
    }

    /// <summary>
    /// The Dataverse columns → <c>$select</c> and <c>$expand</c>. <c>field</c> is a field of the entity, <c>a/field</c> a field of
    /// the table reached through navigation property <c>a</c>, <c>a/b/field</c> one level further. Paths through the same
    /// navigation property share one expand, and a field read twice is selected once. Every level must select at least one
    /// of its own fields: without <c>$select</c>, Dataverse returns every column of that table.
    /// <code>
    /// [ "contactid", "parentcustomerid_account/name" ]
    ///   → Select = [ contactid ],  Expand = "parentcustomerid_account($select=name)"
    /// </code>
    /// </summary>
    /// <exception cref="InvalidOperationException">A level selects none of its own fields.</exception>
    public static (IReadOnlyList<string> Select, string? Expand) SplitColumnPaths(IEnumerable<string> columnPaths)
    {
        var select = new List<string>();
        var expanded = new List<ExpandedTable>();
        foreach (var path in columnPaths)
        {
            var segments = path.Split('/');
            if (segments.Length == 1)
            {
                AddOnce(select, segments[0]);
                continue;
            }

            var table = ExpandTable(expanded, segments[0]);
            foreach (var navigation in segments[1..^1])
            {
                table = ExpandTable(table.Expanded, navigation);
            }

            AddOnce(table.Select, segments[^1]);
        }

        if (select.Count == 0)
        {
            throw new InvalidOperationException("Select must map at least one field of the entity itself, or Dataverse returns all its columns.");
        }

        foreach (var table in expanded)
        {
            table.RequireOwnField();
        }

        return (select, expanded.Count == 0 ? null : string.Join(",", expanded.Select(table => table.ToExpandString())));
    }

    /// <summary>The code of every 400 for a query parameter the caller sent wrong.</summary>
    public const string InvalidParameterCode = "INVALID_QUERY_PARAMETER";

    // The 400 message, from what the template's placeholder accepts.
    private static string InvalidValueMessage(string name, string template) =>
        template.Contains(GuidPlaceholder, StringComparison.Ordinal) ? $"{name} must be a valid GUID."
        : template.Contains(DayPlaceholder, StringComparison.Ordinal) || template.Contains(NextDayPlaceholder, StringComparison.Ordinal)
            ? $"{name} must use the yyyy-MM-dd format."
        : $"{name} is invalid.";

    // A template is OData written by config, with exactly one kind of placeholder for the caller's value. Null = fine.
    private static string? CheckTemplate(string template)
    {
        var placeholders = PlaceholderPattern().Matches(template).Select(match => match.Value).Distinct(StringComparer.Ordinal).ToArray();
        if (placeholders.Length != 1 || !Placeholders.Contains(placeholders[0]))
        {
            return $"the template must use exactly one of {string.Join(", ", Placeholders)} (it can repeat).";
        }

        return template.Contains($"'{TextPlaceholder}'", StringComparison.Ordinal)
            ? $"write {TextPlaceholder} without quotes; the value is escaped and quoted for you."
            : null;
    }

    // The caller's value(s) → the template's OData term: each value bound, ORed. Null = a value its placeholder rejects (→ 400).
    private static string? BindODataFilter(string template, string[] values)
    {
        var bound = new List<string>();
        foreach (var value in values.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (BindODataValue(template, value) is not { } term)
            {
                return null;
            }

            if (!bound.Contains(term, StringComparer.Ordinal))
            {
                bound.Add(term);
            }
        }

        return Group(string.Join(" or ", bound));
    }

    // One value into its placeholder, made safe by the placeholder's type. Null = the value is invalid.
    //   {guid}    must parse as a GUID                  → 2057255e-…
    //   {text}    escaped and quoted                    → 'O''Brien'
    //   {day}     yyyy-MM-dd, start of that day (UTC)   → 2026-06-18T00:00:00Z
    //   {nextDay} yyyy-MM-dd, start of the next day     → 2026-06-19T00:00:00Z  (so "lt {nextDay}" includes the day)
    //   {code}    a whole number: a Dataverse choice code, from mapping-config.json Values (MapContractToOData) → 2
    private static string? BindODataValue(string template, string value)
    {
        if (template.Contains(GuidPlaceholder, StringComparison.Ordinal))
        {
            return Guid.TryParse(value, out var id) ? template.Replace(GuidPlaceholder, id.ToString("D"), StringComparison.Ordinal) : null;
        }

        if (template.Contains(TextPlaceholder, StringComparison.Ordinal))
        {
            return template.Replace(TextPlaceholder, $"'{value.Replace("'", "''", StringComparison.Ordinal)}'", StringComparison.Ordinal);
        }

        if (template.Contains(CodePlaceholder, StringComparison.Ordinal))
        {
            return int.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var code)
                ? template.Replace(CodePlaceholder, code.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
                : null;
        }

        if (!DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
        {
            return null;
        }

        if (template.Contains(NextDayPlaceholder, StringComparison.Ordinal))
        {
            return date == DateOnly.MaxValue ? null : template.Replace(NextDayPlaceholder, Instant(date.AddDays(1)), StringComparison.Ordinal);
        }

        return template.Replace(DayPlaceholder, Instant(date), StringComparison.Ordinal);
    }

    private static string Instant(DateOnly date) => $"{date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}T00:00:00Z";

    // Terms are ANDed together, so a term with an "or" outside brackets and quotes gets brackets.
    private static string Group(string term)
    {
        var depth = 0;
        var quoted = false;
        for (var i = 0; i < term.Length; i++)
        {
            switch (term[i])
            {
                case '\'':
                    quoted = !quoted; // an escaped '' toggles twice
                    break;
                case '(' when !quoted:
                    depth++;
                    break;
                case ')' when !quoted:
                    depth--;
                    break;
                case ' ' when !quoted && depth == 0 && string.CompareOrdinal(term, i, " or ", 0, 4) == 0:
                    return $"({term})";
            }
        }

        return term;
    }

    // Get-or-add by navigation property name (case-insensitive, like Dataverse).
    private static ExpandedTable ExpandTable(List<ExpandedTable> tables, string navigationProperty)
    {
        var table = tables.Find(existing => string.Equals(existing.Name, navigationProperty, StringComparison.OrdinalIgnoreCase));
        if (table is null)
        {
            table = new ExpandedTable(navigationProperty);
            tables.Add(table);
        }

        return table;
    }

    private static void AddOnce(List<string> fields, string field)
    {
        if (!fields.Contains(field, StringComparer.OrdinalIgnoreCase))
        {
            fields.Add(field);
        }
    }

    private static bool TryGetPositiveInt(string? value, int defaultValue, out int result)
    {
        if (string.IsNullOrEmpty(value))
        {
            result = defaultValue;
            return true;
        }

        return int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out result) && result > 0;
    }

    [GeneratedRegex(@"\{[^{}]*\}")]
    private static partial Regex PlaceholderPattern();

    // One related table, read through a navigation property: name($select=a,b;$expand=child(…)).
    private sealed class ExpandedTable(string name)
    {
        public string Name { get; } = name;

        public List<string> Select { get; } = [];

        public List<ExpandedTable> Expanded { get; } = [];

        // Names were validated as plain identifiers when the config loaded, so nothing needs escaping.
        public string ToExpandString()
        {
            var options = new List<string> { $"$select={string.Join(",", Select)}" };
            if (Expanded.Count > 0)
            {
                options.Add($"$expand={string.Join(",", Expanded.Select(table => table.ToExpandString()))}");
            }

            return $"{Name}({string.Join(";", options)})";
        }

        public void RequireOwnField()
        {
            if (Select.Count == 0)
            {
                throw new InvalidOperationException(
                    $"'{Name}' is only used to reach other tables. Map at least one of its own fields, or Dataverse returns all its columns.");
            }

            foreach (var table in Expanded)
            {
                table.RequireOwnField();
            }
        }
    }
}
