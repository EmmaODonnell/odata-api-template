using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Azure.Core;
using Azure.Identity;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ODataApi.FunctionApp.Contract;
using ODataApi.FunctionApp.Operations;
using ODataApi.FunctionApp.Pipeline;
using ODataApi.FunctionApp.Security.Authorization;
using ODataApi.FunctionApp.Config;
using ODataApi.FunctionApp.Mapping;

namespace ODataApi.FunctionApp.Services.OData;

/// <summary>
/// A <b>service</b> of service-config, for systems with an OData API (Dataverse today; F&amp;O or any Dynamics/OData API by config).
/// It runs every operation in <see cref="ServiceConfig"/> with <c>Select</c> (<c>Config/OData/column-config.json</c>) whose system
/// names it (<c>Config/OData/request-config.json</c>, <c>Systems:&lt;system&gt;:Service = "OData"</c>).
/// Put it in the basket with <see cref="ODataServiceCollectionExtensions.AddODataService"/>.
/// <code>
/// 1. read the claim        &lt;system&gt;|&lt;scope&gt;|&lt;resourceId&gt;|&lt;permission&gt;   ┐ in the pipeline, before this service:
/// 2. match the system      assignments for the entity's system          │ AuthenticateStep (1), AuthorizeStep (2, 3)
/// 3. check the permission  listContacts requires contacts.read          ┘ → request.AuthorizationScope
/// 2. system → API URL      Dataverse → DataverseUrl + entity set        ┐
/// 4. $filter               scope field eq resourceId + caller filters   │
/// 5. $select / $expand     contract fields → system columns             │ here, in HandleAsync
/// 6. send to the system    token, throttling retries, errors            │
/// 7. rows → contract       one contract item per row                    ┘
/// </code>
/// </summary>
public sealed partial class ODataQueryService : IConfiguredService, IAppliesAuthorizationScope
{
    /// <summary>The name a system gives in <c>request-config.json</c> (<c>Systems:&lt;system&gt;:Service</c>) to be run by this service.</summary>
    public const string Name = "OData";

    // Paging (no $skip: rows up to the page end are fetched, then skipped in memory) and throttling (429 + Retry-After)
    // follow Dataverse's OData API. F&O paging and throttling may need reimplementing; for now, assume they're the same.
    internal const int MaxThrottleRetries = 3;
    internal static readonly TimeSpan MaxThrottleWait = TimeSpan.FromSeconds(10);

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly HttpClient _httpClient;
    private readonly IConfiguration _configuration;
    private readonly ServiceConfig _serviceConfig;
    private readonly ILogger<ODataQueryService> _logger;
    private readonly Func<string, TokenCredential?> _credentialFor;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;

    [ActivatorUtilitiesConstructor]
    public ODataQueryService(
        HttpClient httpClient,
        IConfiguration configuration,
        ServiceConfig serviceConfig,
        ILogger<ODataQueryService> logger)
        : this(httpClient, configuration, serviceConfig, logger, CreateCredentials(configuration, serviceConfig), Task.Delay)
    {
    }

    internal ODataQueryService(
        HttpClient httpClient,
        IConfiguration configuration,
        ServiceConfig serviceConfig,
        ILogger<ODataQueryService> logger,
        Func<string, TokenCredential?> credentialFor,
        Func<TimeSpan, CancellationToken, Task> delay)
    {
        _httpClient = httpClient;
        _configuration = configuration;
        _serviceConfig = serviceConfig;
        _logger = logger;
        _credentialFor = credentialFor;
        _delay = delay;
    }

    public string ServiceName => Name;

    /// <summary>Runs <paramref name="request"/>'s operation: steps 2 and 4–7 (steps 1–3 already ran in the pipeline).</summary>
    public Task<HttpResponseData> HandleAsync(ODataApiOperationRequest request, CancellationToken cancellationToken) =>
        ListAsync<JsonElement, JsonObject>(request, MapODataToContract.Response, cancellationToken);

    // The steps, with step 7's row conversion passed in: tests drive it with simple rows.
    internal async Task<HttpResponseData> ListAsync<TRow, TItem>(
        ODataApiOperationRequest request,
        Func<OperationConfig, TRow, TItem> toContractItem,
        CancellationToken cancellationToken)
    {
        // Steps 1–3 already ran in the pipeline, for every operation:
        //   1. AuthenticateStep read the permissionAssignments claim, <system>|<scope>|<resourceId>|<permission>,
        //      e.g. Dataverse|Account|2057255e-…|contacts.read.
        //   2. AuthorizeStep kept the assignments for this operation's system (Operations:<operationId>:System, e.g. Dataverse).
        //   3. AuthorizeStep checked the operation's Permissions (request-config.json, e.g. listContacts → contacts.read) and
        //      put the granted resource IDs, per scope field, on request.AuthorizationScope (null = staff, unrestricted).

        // This operation's config: the three files, merged (rows, fields, values).
        if (!_serviceConfig.Operations.TryGetValue(request.OperationId, out var operation) || operation.OData.Response.Select.Count == 0)
        {
            _logger.LogError("{OperationId} has no OData:Select in {ColumnFile}.", request.OperationId, ServiceConfig.ColumnFileName);
            return await Error(request, HttpStatusCode.InternalServerError, "QUERY_NOT_CONFIGURED", "This operation's query is not configured.", cancellationToken);
        }

        // Step 2: system → API URL. operation → System (Dataverse) → Systems:Dataverse:BaseUrlSetting (DataverseUrl) → app setting.
        var apiUrl = _serviceConfig.ApiUrl(operation, _configuration);
        if (apiUrl is null)
        {
            _logger.LogError("No API URL for {OperationId}: the app setting named by its system's BaseUrlSetting is missing or not a URL.", request.OperationId);
            return await Error(request, HttpStatusCode.InternalServerError, "ODATA_CONFIGURATION_MISSING", "The Dataverse API URL, scope, or client credentials are not configured.", cancellationToken);
        }

        // Step 4: the query string against the contract (required, single or repeated) and mapping-config.json's Values
        // (state=inactive → state=1, state=2), by MapContractToOData.
        var (queryParams, problem) = MapContractToOData.Request(
            operation, System.Web.HttpUtility.ParseQueryString(request.HttpRequest.Url.Query));
        if (problem is not null)
        {
            return await Error(request, HttpStatusCode.BadRequest, MapContractToOData.ErrorCode, problem, cancellationToken);
        }

        // Steps 4–5: the OData query, derived element by element for this call by ODataQueryBuilder.BuildODataQuery:
        //   1 DeriveODataUrl      the API URL (step 2)
        //   2 DeriveODataPath     /contacts (EntitySet)
        //   3 DeriveODataSelect   $select/$expand from Select (account.name → $expand=parentcustomerid_account($select=name))
        //   4 DeriveODataFilter   each Filter template the caller sent a value for (accountIds → … eq <guid>), ANDed with the
        //                         scope's field for this operation (Scope: Account → _parentcustomerid_value) eq each granted resourceId
        //   5 DeriveODataOrderBy  OrderBy
        //   6 DeriveODataPage     $count=true&$top= (page, pageSize)
        var query = ODataQueryBuilder.BuildODataQuery(request.OperationId, operation.OData, new ODataRequest(apiUrl, queryParams!, request.AuthorizationScope));
        if (!query.Succeeded)
        {
            var invalid = query.Error;
            if (invalid.StatusCode == HttpStatusCode.InternalServerError)
            {
                _logger.LogError("Query for {OperationId} could not be assembled: {Reason}", request.OperationId, invalid.Message);
                return await Error(request, invalid.StatusCode, invalid.Code, "This operation's query is not configured.", cancellationToken);
            }

            return await Error(request, invalid.StatusCode, invalid.Code, invalid.Message, cancellationToken);
        }

        var page = query.Page;
        if (query.NoVisibleRows)
        {
            return await Respond(request, Array.Empty<TItem>(), page, 0, cancellationToken); // the customer may see no rows: don't ask Dataverse
        }

        var requestUri = query.Uri;

        // Step 6: send the URL to the system, with a token from the credential and scope its settings name
        // (Systems:<system>:ScopeSetting, ClientIdSetting, …), retrying while it throttles.
        var system = _serviceConfig.SystemOf(operation);
        var scope = _configuration[system.ScopeSetting];
        var credential = _credentialFor(operation.System);
        if (string.IsNullOrWhiteSpace(scope) || credential is null)
        {
            return await Error(
                request,
                HttpStatusCode.InternalServerError,
                "ODATA_CONFIGURATION_MISSING",
                "The Dataverse API URL, scope, or client credentials are not configured.",
                cancellationToken);
        }

        AccessToken token;
        try
        {
            token = await credential.GetTokenAsync(new TokenRequestContext([scope]), cancellationToken);
        }
        catch (AuthenticationFailedException)
        {
            _logger.LogError("Failed to acquire an access token for the Dataverse API.");
            return await Error(request, HttpStatusCode.BadGateway, "ODATA_AUTHENTICATION_FAILED", "The API could not authenticate to the Dataverse API.", cancellationToken);
        }

        using var odataResponse = await SendWithRetryAsync(requestUri, token.Token, request.CorrelationId, cancellationToken);

        if (odataResponse.StatusCode == HttpStatusCode.TooManyRequests)
        {
            _logger.LogWarning(
                "Dataverse throttled {OperationId} after {Retries} retries. CorrelationId={CorrelationId}",
                request.OperationId,
                MaxThrottleRetries,
                request.CorrelationId);
            return await Error(request, HttpStatusCode.ServiceUnavailable, "ODATA_THROTTLED", "The Dataverse API is busy. Try again shortly.", cancellationToken);
        }

        if (!odataResponse.IsSuccessStatusCode)
        {
            var odataError = await ReadCeErrorDetailsAsync(odataResponse, cancellationToken);
            _logger.LogError(
                "Dataverse query for {OperationId} failed. StatusCode={StatusCode}, ErrorCode={ODataErrorCode}, ErrorMessage={ODataErrorMessage}, InnerErrorMessage={ODataInnerErrorMessage}, ServiceRequestId={ServiceRequestId}, CorrelationId={CorrelationId}, ResponseBodyTruncated={ResponseBodyTruncated}",
                request.OperationId,
                (int)odataResponse.StatusCode,
                SanitizeForLog(odataError.Code),
                SanitizeForLog(odataError.Message),
                SanitizeForLog(odataError.InnerMessage),
                SanitizeForLog(GetServiceRequestId(odataResponse)),
                SanitizeForLog(request.CorrelationId),
                odataError.Truncated);
            return await Error(
                request,
                HttpStatusCode.BadGateway,
                "ODATA_REQUEST_FAILED",
                $"The Dataverse API returned status code {(int)odataResponse.StatusCode}.",
                cancellationToken);
        }

        ODataList<TRow>? odataResult;
        try
        {
            await using var stream = await odataResponse.Content.ReadAsStreamAsync(cancellationToken);
            odataResult = await JsonSerializer.DeserializeAsync<ODataList<TRow>>(stream, JsonOptions, cancellationToken);
        }
        catch (JsonException)
        {
            return await Error(request, HttpStatusCode.BadGateway, "ODATA_RESPONSE_INVALID", "The Dataverse API returned an invalid list.", cancellationToken);
        }

        if (odataResult?.Value is null || odataResult.Count is null or < 0 or > int.MaxValue)
        {
            return await Error(
                request,
                HttpStatusCode.BadGateway,
                "ODATA_RESPONSE_INVALID",
                "The Dataverse API response did not contain the expected list and total count.",
                cancellationToken);
        }

        // Step 7: Dataverse rows → the contract. Each row on the requested page becomes one contract item (MapODataToContract),
        // then the contract's list envelope: { data, pagination }.
        TItem[] items;
        try
        {
            items = odataResult.Value.Skip(page.Skip).Take(page.Size).Select(row => toContractItem(operation, row)).ToArray();
        }
        catch (JsonException exception)
        {
            _logger.LogError(
                "Dataverse response for {OperationId} could not be mapped. CorrelationId={CorrelationId}, Reason={Reason}",
                request.OperationId,
                request.CorrelationId,
                SanitizeForLog(exception.Message));
            return await Error(
                request,
                HttpStatusCode.BadGateway,
                "ODATA_RESPONSE_INVALID",
                "The Dataverse API returned a record missing required fields or with an unmapped value.",
                cancellationToken);
        }

        return await Respond(request, items, page, (int)odataResult.Count.Value, cancellationToken);
    }

    private async Task<HttpResponseMessage> SendWithRetryAsync(Uri requestUri, string accessToken, string correlationId, CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            using var httpRequest = new HttpRequestMessage(HttpMethod.Get, requestUri);
            httpRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            httpRequest.Headers.TryAddWithoutValidation("Prefer", "odata.include-annotations=\"*\"");

            var response = await _httpClient.SendAsync(httpRequest, cancellationToken);
            if (response.StatusCode != HttpStatusCode.TooManyRequests || attempt >= MaxThrottleRetries)
            {
                return response;
            }

            var wait = GetRetryAfter(response);
            _logger.LogWarning(
                "Dataverse throttled the request (429); retrying in {WaitSeconds}s. Attempt={Attempt}, CorrelationId={CorrelationId}",
                wait.TotalSeconds,
                attempt + 1,
                correlationId);
            response.Dispose();
            await _delay(wait, cancellationToken);
        }
    }

    internal static TimeSpan GetRetryAfter(HttpResponseMessage response)
    {
        var retryAfter = response.Headers.RetryAfter;
        var wait = retryAfter?.Delta
            ?? (retryAfter?.Date is { } date ? date - DateTimeOffset.UtcNow : TimeSpan.FromSeconds(1));
        if (wait < TimeSpan.Zero)
        {
            wait = TimeSpan.Zero;
        }

        return wait > MaxThrottleWait ? MaxThrottleWait : wait;
    }

    // One credential per system this service runs, by system name (its key under Systems), from the app settings the
    // system names. Built once, here.
    private static Func<string, TokenCredential?> CreateCredentials(IConfiguration configuration, ServiceConfig serviceConfig)
    {
        var credentials = new Dictionary<string, TokenCredential?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (systemName, system) in serviceConfig.Systems.Where(pair => string.Equals(pair.Value.Service, Name, StringComparison.OrdinalIgnoreCase)))
        {
            var clientId = configuration[system.ClientIdSetting];
            var tenantId = configuration[system.TenantIdSetting];
            var clientSecret = configuration[system.ClientSecretSetting];
            credentials[systemName] = Guid.TryParse(clientId, out _) && Guid.TryParse(tenantId, out _) && !string.IsNullOrWhiteSpace(clientSecret)
                ? new ClientSecretCredential(tenantId, clientId, clientSecret)
                : null;
        }

        return systemName => credentials.GetValueOrDefault(systemName);
    }

    private static async Task<HttpResponseData> Respond<TItem>(
        ODataApiOperationRequest request,
        IReadOnlyList<TItem> items,
        ODataPage page,
        int totalItems,
        CancellationToken cancellationToken)
    {
        var body = new ListResponse<TItem>
        {
            Data = items,
            Pagination = new ListPagination
            {
                Page = page.Number,
                PageSize = page.Size,
                TotalItems = totalItems,
                TotalPages = totalItems == 0 ? 0 : (int)Math.Ceiling((double)totalItems / page.Size)
            }
        };

        var response = request.HttpRequest.CreateResponse(HttpStatusCode.OK);
        response.Headers.Add("Content-Type", "application/json; charset=utf-8");
        await JsonSerializer.SerializeAsync(response.Body, body, JsonOptions, cancellationToken);
        return response;
    }

    private static Task<HttpResponseData> Error(
        ODataApiOperationRequest request,
        HttpStatusCode statusCode,
        string code,
        string message,
        CancellationToken cancellationToken) =>
        ApiErrorResponse.CreateAsync(request, statusCode, code, message, cancellationToken);

    private static async Task<ODataErrorDetails> ReadCeErrorDetailsAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        const int maxResponseCharacters = 8192;
        await using var responseStream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var reader = new StreamReader(responseStream);
        var buffer = new char[1024];
        var content = new StringBuilder();
        var truncated = false;

        while (content.Length < maxResponseCharacters)
        {
            var read = await reader.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, maxResponseCharacters - content.Length)), cancellationToken);
            if (read == 0)
            {
                break;
            }

            content.Append(buffer, 0, read);
        }

        if (content.Length == maxResponseCharacters)
        {
            truncated = await reader.ReadAsync(buffer.AsMemory(0, 1), cancellationToken) > 0;
        }

        try
        {
            using var document = JsonDocument.Parse(content.ToString());
            if (!document.RootElement.TryGetProperty("error", out var error))
            {
                return new ODataErrorDetails(null, null, null, truncated);
            }

            string? innerMessage = null;
            if (error.TryGetProperty("innererror", out var innerError) || error.TryGetProperty("innerError", out innerError))
            {
                innerMessage = GetJsonString(innerError, "message");
            }

            return new ODataErrorDetails(GetJsonString(error, "code"), GetJsonString(error, "message"), innerMessage, truncated);
        }
        catch (JsonException)
        {
            return new ODataErrorDetails(null, null, null, truncated);
        }
    }

    private static string? GetJsonString(JsonElement element, string propertyName) =>
        element.ValueKind == JsonValueKind.Object &&
        element.TryGetProperty(propertyName, out var property) &&
        property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : null;

    private static string? GetServiceRequestId(HttpResponseMessage response)
    {
        foreach (var headerName in new[] { "REQ_ID", "x-ms-service-request-id", "x-ms-correlation-request-id" })
        {
            if (response.Headers.TryGetValues(headerName, out var values))
            {
                return values.FirstOrDefault();
            }
        }

        return null;
    }

    // Dataverse error text can echo filter values (IDs, search text): redact GUIDs, flatten, and cap the length.
    private static string? SanitizeForLog(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var sanitized = GuidPattern().Replace(value, "[redacted-guid]");
        sanitized = WhitespacePattern().Replace(sanitized, " ");
        return sanitized.Length <= 1024 ? sanitized : sanitized[..1024];
    }

    [GeneratedRegex(@"(?i)\b[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}\b")]
    private static partial Regex GuidPattern();

    [GeneratedRegex(@"[\r\n\t]+")]
    private static partial Regex WhitespacePattern();

    private sealed class ODataList<TRow>
    {
        [JsonPropertyName("value")]
        public List<TRow>? Value { get; set; }

        [JsonPropertyName("@odata.count")]
        public long? Count { get; set; }
    }

    private sealed record ODataErrorDetails(string? Code, string? Message, string? InnerMessage, bool Truncated);
}

public static class ODataServiceCollectionExtensions
{
    /// <summary>
    /// Puts the OData service in the basket: every system with <c>"Service": "OData"</c> in request-config.json is then run by
    /// <see cref="ODataQueryService"/>. A system naming a service that isn't added stops the host at startup.
    /// </summary>
    public static IServiceCollection AddODataService(this IServiceCollection services)
    {
        services.AddSingleton<ODataQueryService>();
        services.AddSingleton<IConfiguredService>(provider => provider.GetRequiredService<ODataQueryService>());
        return services;
    }
}
