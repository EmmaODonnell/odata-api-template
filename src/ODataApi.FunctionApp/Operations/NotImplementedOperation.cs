using System.Net;
using System.Text.Json.Nodes;
using System.Text.Json;
using Microsoft.Azure.Functions.Worker.Http;
using ODataApi.FunctionApp.Pipeline;
using ODataApi.FunctionApp.Config;
using ODataApi.FunctionApp.Contract;

namespace ODataApi.FunctionApp.Operations;

/// <summary>
/// The answer for a contract operation that is neither service-config nor a feature: 501, or the contract's
/// example when <c>ODATA_API_DEMO_MODE</c> is on. One instance serves every such operation.
/// </summary>
public sealed class NotImplementedOperation : IOperation
{
    public static readonly NotImplementedOperation Instance = new();

    private const string DemoModeEnvironmentVariable = "ODATA_API_DEMO_MODE";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly Lazy<JsonObject?> OpenApi = new(LoadOpenApi);

    public async Task<HttpResponseData> HandleAsync(ODataApiOperationRequest request, CancellationToken cancellationToken)
    {
        if (IsDemoModeEnabled() && TryGetDemoExample(request.OperationId, out var statusCode, out var example))
        {
            var response = request.HttpRequest.CreateResponse(statusCode);
            response.Headers.Add("Content-Type", "application/json; charset=utf-8");
            await JsonSerializer.SerializeAsync(response.Body, example, JsonOptions, cancellationToken);
            return response;
        }

        return await ApiErrorResponse.CreateAsync(
            request.HttpRequest,
            request.CorrelationId,
            HttpStatusCode.NotImplemented,
            "OPERATION_NOT_IMPLEMENTED",
            $"Operation '{request.OperationId}' is in the API contract but has not been implemented yet.",
            cancellationToken);
    }

    private static bool IsDemoModeEnabled()
    {
        return bool.TryParse(Environment.GetEnvironmentVariable(DemoModeEnvironmentVariable), out var enabled) && enabled;
    }

    private static JsonObject? LoadOpenApi()
    {
        // Demo mode only: no snapshot means no examples, not a failure.
        return File.Exists(OpenApiReader.DefaultPath) ? OpenApiReader.Load(OpenApiReader.DefaultPath) : null;
    }

    private static bool TryGetDemoExample(string operationId, out HttpStatusCode statusCode, out JsonNode? example)
    {
        statusCode = HttpStatusCode.OK;
        example = null;

        var paths = OpenApi.Value?["paths"] as JsonObject;
        if (paths is null)
        {
            return false;
        }

        foreach (var path in paths)
        {
            if (path.Value is not JsonObject operations)
            {
                continue;
            }

            foreach (var method in operations)
            {
                if (method.Value is not JsonObject operation ||
                    !string.Equals(operation["operationId"]?.GetValue<string>(), operationId, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                return TryGetExampleFromOperation(operation, out statusCode, out example);
            }
        }

        return false;
    }

    private static bool TryGetExampleFromOperation(JsonObject operation, out HttpStatusCode statusCode, out JsonNode? example)
    {
        statusCode = HttpStatusCode.OK;
        example = null;

        if (operation["responses"] is not JsonObject responses)
        {
            return false;
        }

        foreach (var responseEntry in responses)
        {
            if (!int.TryParse(responseEntry.Key, out var numericStatus) || numericStatus < 200 || numericStatus > 299)
            {
                continue;
            }

            if (responseEntry.Value?["content"] is not JsonObject content)
            {
                continue;
            }

            var mediaType = content["application/json"] as JsonObject ?? content.FirstOrDefault().Value as JsonObject;
            if (mediaType is null)
            {
                continue;
            }

            example = mediaType["example"];
            if (example is null && mediaType["examples"] is JsonObject examples)
            {
                example = examples.FirstOrDefault().Value?["value"];
            }

            if (example is null)
            {
                continue;
            }

            statusCode = (HttpStatusCode)numericStatus;
            return true;
        }

        return false;
    }
}
