using System.Net;
using ODataApi.FunctionApp.Services.OData;
using ODataApi.FunctionApp.Security.Authorization;
using Xunit;
using ODataApi.FunctionApp.Config;
using ODataApi.FunctionApp.Mapping;

namespace ODataApi.FunctionApp.Tests;

/// <summary>
/// The pure OData half of the service, step by step: Url, Path, Select (Dataverse paths → $select/$expand), Filter (templates +
/// caller values + scope), OrderBy, Page, and the full URL, from the shipped config.
/// </summary>
public sealed class ODataQueryBuilderTests
{
    private const string AccountA = "2057255e-9550-e511-80c6-0050569d45ae";
    private const string AccountB = "3f1c2a4b-1111-4c55-9f0e-7a1d2b3c4d5e";
    private static readonly Uri ApiUrl = new("https://dataverse.example/api/data/v9.2/");

    [Fact]
    public void Entity_fields_are_selected_and_related_tables_expanded_with_their_own_select()
    {
        var selectExpand = ODataQueryBuilder.SplitColumnPaths(
        [
            "contactid",
            "parentcustomerid_account/name",
            "owninguser/fullname",
            "owninguser/businessunitid/name",
            "parentcustomerid_account/accountid",
            "jobtitle"
        ]);

        Assert.Equal(["contactid", "jobtitle"], selectExpand.Select);
        Assert.Equal(
            "parentcustomerid_account($select=name,accountid)," +
            "owninguser($select=fullname;$expand=businessunitid($select=name))",
            selectExpand.Expand);
    }

    [Fact]
    public void Paths_through_the_same_table_share_one_expand_and_a_field_read_twice_is_selected_once()
    {
        var selectExpand = ODataQueryBuilder.SplitColumnPaths(["contactid", "Account/name", "account/name", "account/accountid", "contactid"]);

        Assert.Equal(["contactid"], selectExpand.Select);
        Assert.Equal("Account($select=name,accountid)", selectExpand.Expand);
    }

    [Fact]
    public void No_related_tables_means_no_expand()
    {
        Assert.Null(ODataQueryBuilder.SplitColumnPaths(["contactid", "lastname"]).Expand);
    }

    [Theory]
    [InlineData(new[] { "account/name" }, "at least one field of the entity itself")]
    [InlineData(new[] { "contactid", "account/owner/name" }, "'account' is only used to reach other tables")]
    public void Every_level_must_select_one_of_its_own_fields_or_dataverse_returns_all_columns(string[] paths, string expected)
    {
        var exception = Assert.Throws<InvalidOperationException>(() => ODataQueryBuilder.SplitColumnPaths(paths));

        Assert.Contains(expected, exception.Message);
    }

    [Fact]
    public void Shipped_listContacts_config_produces_this_odata()
    {
        var (uri, page) = Assemble("listContacts", $"accountIds={AccountA}&search=smith&page=2&pageSize=10");

        Assert.Equal(
            // 1 Url, 2 Path, 3 Select (derived from Select; configuration reads keys in sorted order), 4 Filter, 5 OrderBy, 6 Page.
            "https://dataverse.example/api/data/v9.2/contacts" +
            "?$select=contactid,emailaddress1,firstname,jobtitle,lastname,telephone1" +
            "&$expand=parentcustomerid_account($select=accountid,accountnumber,name)" +
            $"&$filter=_parentcustomerid_value eq {AccountA} and (contains(fullname,'smith') or contains(emailaddress1,'smith'))" +
            "&$orderby=lastname asc,firstname asc,contactid asc" +
            "&$count=true&$top=20",
            Uri.UnescapeDataString(uri.AbsoluteUri));
        Assert.Equal(10, page.Skip);
    }

    [Fact]
    public void Caller_text_is_escaped_never_odata()
    {
        var operation = ShippedConfig.Load().Operations["listContacts"];

        var filter = ODataQueryBuilder.DeriveODataFilter(operation.OData, Request($"accountIds={AccountA}&email=x' or 1 eq 1 or 'a"));
        Assert.Contains("emailaddress1 eq 'x'' or 1 eq 1 or ''a'", Uri.UnescapeDataString(filter.Text!));
    }

    [Fact]
    public void A_parameter_the_contract_requires_is_required_before_any_odata_is_built()
    {
        var operation = ShippedConfig.Load().Operations["listContacts"];

        Assert.Equal("accountIds is required.", MapContractToOData.Request(operation, Params("")).Problem);
    }

    [Fact]
    public void A_mapped_value_becomes_its_dataverse_codes_and_an_unknown_one_is_refused()
    {
        var operation = ShippedConfig.Load().Operations["listTasks"];

        var (mapped, _) = MapContractToOData.Request(operation, Params($"accountIds={AccountA}&state=closed"));
        Assert.Equal(["1", "2"], mapped!.GetValues("state")!);
        Assert.Equal(
            "state must be one of: closed, open.",
            MapContractToOData.Request(operation, Params($"accountIds={AccountA}&state=done")).Problem);
    }

    [Fact]
    public void Empty_customer_scope_means_no_visible_rows()
    {
        var scope = new AuthorizationScope(
            "listContacts",
            new Dictionary<string, IReadOnlyList<Guid>> { ["_parentcustomerid_value"] = [] });
        var operation = ShippedConfig.Load().Operations["listContacts"];

        var filter = ODataQueryBuilder.DeriveODataFilter(operation.OData, Request($"accountIds={AccountA}") with { Scope = scope });
        Assert.Null(filter.Error);
        Assert.True(filter.NoVisibleRows);
    }

    [Fact]
    public void A_step_with_no_config_adds_nothing()
    {
        var operation = new OperationConfig
        {
            OData = new()
            {
                Request = new() { EntitySet = "things" },
                Response = new() { Select = new() { ["thingId"] = "thingid" } }
            }
        };

        var query = ODataQueryBuilder.BuildODataQuery("listX", operation.OData, Request(""));
        Assert.True(query.Succeeded);
        Assert.Equal("https://dataverse.example/api/data/v9.2/things?$select=thingid&$count=true&$top=50", query.Uri.AbsoluteUri);
    }

    [Theory]
    [InlineData("listTasks", "dueFrom=2026-06-18", "scheduledend ge 2026-06-18T00:00:00Z")]
    [InlineData("listTasks", "dueTo=2026-06-18", "scheduledend lt 2026-06-19T00:00:00Z")]
    [InlineData("listTasks", "state=closed", "(statecode eq 1 or statecode eq 2)")]
    [InlineData("listTasks", "priority=high", "prioritycode eq 2")]
    [InlineData("listAccounts", "parentAccountId=" + AccountA, "_parentaccountid_value eq " + AccountA)]
    [InlineData("listContacts", "accountIds=" + AccountA + "&accountIds=" + AccountB, "(_parentcustomerid_value eq " + AccountA + " or _parentcustomerid_value eq " + AccountB + ")")]
    public void Each_placeholder_fills_its_template(string operationId, string queryString, string expected)
    {
        var accountIds = operationId == "listTasks" ? $"accountIds={AccountA}&" : operationId == "listAccounts" ? "" : "";
        var filter = Uri.UnescapeDataString(Filter(operationId, accountIds + queryString)!);

        Assert.Contains(expected, filter);
    }

    [Theory]
    [InlineData("listTasks", "dueFrom=18/06/2026", "dueFrom must use the yyyy-MM-dd format.")] // {day}
    [InlineData("listTasks", "state=done", "state must be one of: closed, open.")] // not in Values
    [InlineData("listContacts", "accountIds=" + AccountA + "&email=a&email=b", "email takes one value.")] // not an array in the contract
    [InlineData("listAccounts", "parentAccountId=" + AccountA + "&parentAccountId=" + AccountB, "parentAccountId takes one value.")]
    [InlineData("listContacts", "accountIds=not-a-guid", "accountIds must be a valid GUID.")] // {guid}
    public void A_value_the_contract_or_its_placeholder_rejects_is_a_400(string operationId, string queryString, string expected)
    {
        var withAccounts = operationId == "listTasks" ? $"accountIds={AccountA}&{queryString}" : queryString;
        var operation = ShippedConfig.Load().Operations[operationId];

        var (mapped, problem) = MapContractToOData.Request(operation, Params(withAccounts));
        var error = mapped is null ? null : ODataQueryBuilder.DeriveODataFilter(operation.OData, Request(withAccounts) with { QueryParams = mapped }).Error;
        Assert.Equal(expected, problem ?? error?.Message);
        Assert.True(problem is not null || error is { StatusCode: HttpStatusCode.BadRequest, Code: ODataQueryBuilder.InvalidParameterCode });
    }

    private static (Uri Uri, ODataPage Page) Assemble(string operationId, string queryString)
    {
        var operation = ShippedConfig.Load().Operations[operationId];
        var query = ODataQueryBuilder.BuildODataQuery(operationId, operation.OData, Request(queryString));
        Assert.True(query.Succeeded, query.Error?.Message);
        return (query.Uri, query.Page);
    }

    // The request side as the service runs it: MapContractToOData (contract + Values), then the Filter element.
    private static string? Filter(string operationId, string queryString)
    {
        var operation = ShippedConfig.Load().Operations[operationId];
        var (mapped, problem) = MapContractToOData.Request(operation, Params(queryString));
        Assert.Null(problem);
        var filter = ODataQueryBuilder.DeriveODataFilter(operation.OData, Request(queryString) with { QueryParams = mapped! });
        Assert.Null(filter.Error);
        return filter.Text;
    }

    private static System.Collections.Specialized.NameValueCollection Params(string queryString) =>
        System.Web.HttpUtility.ParseQueryString(queryString);

    private static ODataRequest Request(string queryString) => new(ApiUrl, Params(queryString), Scope: null);

    [Fact]
    public void Each_element_is_derived_in_url_order()
    {
        Assert.Equal(["Url", "Path", "Select", "Filter", "OrderBy", "Page"], ODataQueryBuilder.DeriveODataElements.Select(element => element.Name));
    }

    [Fact]
    public void A_failing_element_names_itself()
    {
        var query = ODataQueryBuilder.BuildODataQuery("listContacts", ShippedConfig.Load().Operations["listContacts"].OData, Request("accountIds=not-a-guid"));

        Assert.False(query.Succeeded);
        Assert.Equal("Filter", query.Error.Element);
        Assert.Equal(ODataQueryBuilder.InvalidParameterCode, query.Error.Code);
    }
}
