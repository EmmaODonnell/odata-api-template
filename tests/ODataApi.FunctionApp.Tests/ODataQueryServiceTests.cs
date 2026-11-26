using System.Net;
using System.Text.Json.Serialization;
using System.Text.Json;
using System.Text;
using Azure.Core;
using Microsoft.Extensions.Logging.Abstractions;
using ODataApi.FunctionApp.Services.OData;
using ODataApi.FunctionApp.Pipeline;
using ODataApi.FunctionApp.Security.Authorization;
using Xunit;
using ODataApi.FunctionApp.Config;

namespace ODataApi.FunctionApp.Tests;

/// <summary>The service of service-config: every Dataverse list operation, run against the shipped configs with a fake Dataverse.</summary>
public sealed class ODataQueryServiceTests
{
    private const string AccountA = "2057255e-9550-e511-80c6-0050569d45ae";
    private const string AccountB = "3f1c2a4b-1111-4c55-9f0e-7a1d2b3c4d5e";

    private readonly FakeCe _dataverse = new();
    private readonly List<TimeSpan> _waits = [];

    [Fact]
    public async Task Caller_parameters_become_the_configured_odata_filter()
    {
        _dataverse.Respond(Rows(1));

        var response = await List("listTasks", $"accountIds={AccountA}&accountIds={AccountB}&state=open&search=o'brien&dueTo=2026-11-17");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var filter = _dataverse.Filter();
        Assert.Contains($"(_regardingobjectid_value eq {AccountA} or _regardingobjectid_value eq {AccountB})", filter);
        Assert.Contains("statecode eq 0", filter);
        Assert.Contains("contains(subject,'o''brien')", filter); // quote escaped
        Assert.Contains("scheduledend lt 2026-11-18T00:00:00Z", filter); // dueTo includes the whole day
        Assert.Contains("$orderby=scheduledend desc,activityid asc", Uri.UnescapeDataString(_dataverse.LastUri));
        Assert.StartsWith("https://dataverse.example/api/data/v9.2/tasks?", _dataverse.LastUri);
    }

    [Fact]
    public async Task Page_two_skips_the_first_page_and_reports_the_total()
    {
        _dataverse.Respond(Rows(4, count: 9));

        var response = await List("listContacts", $"accountIds={AccountA}&page=2&pageSize=2");

        Assert.Contains("$top=4", _dataverse.LastUri);
        using var body = JsonDocument.Parse(response.ReadBody());
        Assert.Equal(["row-3", "row-4"], body.RootElement.GetProperty("data").EnumerateArray().Select(item => item.GetString()));
        var pagination = body.RootElement.GetProperty("pagination");
        Assert.Equal(2, pagination.GetProperty("page").GetInt32());
        Assert.Equal(9, pagination.GetProperty("totalItems").GetInt32());
        Assert.Equal(5, pagination.GetProperty("totalPages").GetInt32());
    }

    [Theory]
    [InlineData("listTasks", "", "accountIds is required.")] // required by the contract
    [InlineData("listTasks", "accountIds=not-a-guid", "accountIds must be a valid GUID.")]
    [InlineData("listTasks", $"accountIds={AccountA}&state=done", "state must be one of: closed, open.")] // not in Values
    [InlineData("listTasks", $"accountIds={AccountA}&dueFrom=17/11/2026", "dueFrom must use the yyyy-MM-dd format.")]
    [InlineData("listAccounts", "parentAccountId=not-a-guid", "parentAccountId must be a valid GUID.")]
    [InlineData("listContacts", $"accountIds={AccountA}&email=a&email=b", "email takes one value.")]
    [InlineData("listContacts", $"accountIds={AccountA}&pageSize=201", "INVALID_PAGINATION")]
    [InlineData("listContacts", $"accountIds={AccountA}&page=26&pageSize=200", "INVALID_PAGINATION")] // beyond 5000 rows
    public async Task Invalid_parameters_return_400_without_calling_dataverse(string operationId, string query, string expectedCode)
    {
        var response = await List(operationId, query);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains(expectedCode, response.ReadBody());
        Assert.Equal(0, _dataverse.Calls);
    }

    [Fact]
    public async Task Customer_scope_is_anded_with_the_callers_filters()
    {
        _dataverse.Respond(Rows(1));
        var scope = Scope("listContacts", "_parentcustomerid_value", AccountA);

        await List("listContacts", $"accountIds={AccountB}", scope);

        var filter = _dataverse.Filter();
        Assert.Contains($"_parentcustomerid_value eq {AccountB} and (_parentcustomerid_value eq {AccountA})", filter);
    }

    [Fact]
    public async Task Empty_customer_scope_returns_an_empty_page_without_calling_dataverse()
    {
        var response = await List("listContacts", $"accountIds={AccountA}", Scope("listContacts", "_parentcustomerid_value"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(0, _dataverse.Calls);
        Assert.Contains("\"totalItems\":0", response.ReadBody());
    }

    [Fact]
    public async Task Scope_for_a_different_entity_is_refused()
    {
        var response = await List("listAccounts", $"parentAccountId={AccountA}", Scope("listContacts", "_parentcustomerid_value", AccountA));

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Equal(0, _dataverse.Calls);
    }

    [Fact]
    public async Task Throttled_requests_wait_for_retry_after_then_succeed()
    {
        _dataverse.Respond(HttpStatusCode.TooManyRequests, retryAfterSeconds: 2);
        _dataverse.Respond(Rows(1));

        var response = await List("listAccounts", $"parentAccountId={AccountA}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(2, _dataverse.Calls);
        Assert.Equal([TimeSpan.FromSeconds(2)], _waits);
    }

    [Fact]
    public async Task Still_throttled_after_the_retries_returns_503()
    {
        for (var i = 0; i <= ODataQueryService.MaxThrottleRetries; i++)
        {
            _dataverse.Respond(HttpStatusCode.TooManyRequests, retryAfterSeconds: 60);
        }

        var response = await List("listAccounts", $"parentAccountId={AccountA}");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Contains("ODATA_THROTTLED", response.ReadBody());
        Assert.Equal(ODataQueryService.MaxThrottleRetries + 1, _dataverse.Calls);
        Assert.All(_waits, wait => Assert.Equal(ODataQueryService.MaxThrottleWait, wait)); // capped
    }

    [Fact]
    public async Task Dataverse_failure_returns_502()
    {
        _dataverse.Respond(HttpStatusCode.BadRequest);

        var response = await List("listAccounts", $"parentAccountId={AccountA}");

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.Contains("ODATA_REQUEST_FAILED", response.ReadBody());
    }

    [Fact]
    public async Task Row_the_handler_cannot_map_returns_502()
    {
        _dataverse.Respond(Rows(1));
        var service = CreateService();
        var request = Request("listAccounts", $"parentAccountId={AccountA}");

        var response = (FakeHttpResponseData)await service.ListAsync<TestRow, string>(
            request,
            (_, _) => throw new JsonException("missing name"),
            CancellationToken.None);

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.Contains("ODATA_RESPONSE_INVALID", response.ReadBody());
    }

    [Fact]
    public async Task Field_mapped_listContacts_end_to_end_asks_dataverse_for_the_mapped_fields_and_returns_the_contract_shape()
    {
        _dataverse.Respond("""
            {
              "@odata.count": 1,
              "value": [{
                "contactid": "c22ec3b7-7d6f-4b16-8037-3f5ff67d1cbc", "firstname": "Sample", "lastname": "Manager",
                "emailaddress1": "manager@example.com", "telephone1": null,
                "parentcustomerid_account": { "accountid": "43c90f66-67e0-4e90-b274-1a7727742866", "accountnumber": "ACC-001", "name": "Harbour City Legal" }
              }]
            }
            """);
        var response = (FakeHttpResponseData)await CreateService().HandleAsync(
            Request("listContacts", $"accountIds={AccountA}"), CancellationToken.None);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var uri = Uri.UnescapeDataString(_dataverse.LastUri);
        Assert.Contains("$select=contactid,emailaddress1,firstname,jobtitle,lastname,telephone1&", uri);
        Assert.Contains("$expand=parentcustomerid_account($select=accountid,accountnumber,name)", uri);
        using var body = JsonDocument.Parse(response.ReadBody());
        Assert.True(System.Text.Json.Nodes.JsonNode.DeepEquals(
            System.Text.Json.Nodes.JsonNode.Parse("""
                [{
                  "contactId": "c22ec3b7-7d6f-4b16-8037-3f5ff67d1cbc", "email": "manager@example.com",
                  "firstName": "Sample", "lastName": "Manager",
                  "account": { "accountId": "43c90f66-67e0-4e90-b274-1a7727742866", "accountNumber": "ACC-001", "name": "Harbour City Legal" }
                }]
                """),
            System.Text.Json.Nodes.JsonNode.Parse(body.RootElement.GetProperty("data").GetRawText())), response.ReadBody());
        Assert.Equal(1, body.RootElement.GetProperty("pagination").GetProperty("totalItems").GetInt32());
    }

    private async Task<FakeHttpResponseData> List(string operationId, string query, AuthorizationScope? scope = null)
    {
        var request = Request(operationId, query, scope);
        return (FakeHttpResponseData)await CreateService().ListAsync<TestRow, string>(
            request,
            (_, row) => row.Id ?? throw new JsonException("missing id"),
            CancellationToken.None);
    }

    private ODataQueryService CreateService()
    {
        var configuration = ShippedConfig.Configuration(
            ("DataverseUrl", "https://dataverse.example/api/data/v9.2/"),
            ("DataverseScope", "https://dataverse.example/.default"));
        return new ODataQueryService(
            new HttpClient(_dataverse),
            configuration,
            ServiceConfig.Load(configuration, ShippedConfig.OpenApiPath),
            NullLogger<ODataQueryService>.Instance,
            _ => new FakeCredential(),
            (wait, _) =>
            {
                _waits.Add(wait);
                return Task.CompletedTask;
            });
    }

    private static ODataApiOperationRequest Request(string operationId, string query, AuthorizationScope? scope = null)
    {
        var context = new FakeFunctionContext();
        if (scope is not null)
        {
            context.Items[AuthorizationScope.FunctionContextItemKey] = scope;
        }

        var httpRequest = new FakeHttpRequestData(context) { RequestUrl = new Uri($"https://localhost/v1/x?{query}") };
        return new ODataApiOperationRequest(operationId, "GET", "/x", httpRequest, context, new Dictionary<string, string>());
    }

    private static AuthorizationScope Scope(string operationId, string field, params string[] ids) =>
        new(
            operationId,
            new Dictionary<string, IReadOnlyList<Guid>> { [field] = ids.Select(Guid.Parse).ToArray() });

    private static string Rows(int rows, int? count = null) => JsonSerializer.Serialize(new Dictionary<string, object>
    {
        ["@odata.count"] = count ?? rows,
        ["value"] = Enumerable.Range(1, rows).Select(i => new { id = $"row-{i}" }).ToArray()
    });

    private sealed class TestRow
    {
        [JsonPropertyName("id")]
        public string? Id { get; set; }
    }

    private sealed class FakeCredential : TokenCredential
    {
        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            new("test-token", DateTimeOffset.UtcNow.AddHours(1));

        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            ValueTask.FromResult(GetToken(requestContext, cancellationToken));
    }

    private sealed class FakeCe : HttpMessageHandler
    {
        private readonly Queue<Func<HttpResponseMessage>> _responses = new();

        public int Calls { get; private set; }

        public string LastUri { get; private set; } = string.Empty;

        public void Respond(string json) => _responses.Enqueue(() => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        });

        public void Respond(HttpStatusCode status, int? retryAfterSeconds = null) => _responses.Enqueue(() =>
        {
            var response = new HttpResponseMessage(status) { Content = new StringContent("{}") };
            if (retryAfterSeconds is { } seconds)
            {
                response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(seconds));
            }

            return response;
        });

        public string Filter()
        {
            var query = System.Web.HttpUtility.ParseQueryString(new Uri(LastUri).Query);
            return query["$filter"] ?? string.Empty;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            LastUri = request.RequestUri!.AbsoluteUri;
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            return Task.FromResult(_responses.Dequeue()());
        }
    }
}
