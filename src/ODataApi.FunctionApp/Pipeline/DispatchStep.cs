using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Logging;
using ODataApi.FunctionApp.Operations;
using ODataApi.FunctionApp.Security.Authorization;
using ODataApi.FunctionApp.Services;
using ODataApi.FunctionApp.Config;

namespace ODataApi.FunctionApp.Pipeline;

/// <summary>
/// Last step: picks what runs this operationId, then runs it. Built once at startup (Program.cs resolves it):
/// <list type="bullet">
/// <item><b>Service-config:</b> each operation with <c>Select</c> (<c>Config/OData/column-config.json</c>) → the service its system names
/// (<c>request-config.json</c>: operation → System → <c>Service</c>, e.g. <c>OData</c>), from the services
/// added in Program.cs (<see cref="IConfiguredService"/>).</item>
/// <item><b>Feature:</b> hand-written code (<see cref="IFeature"/>), e.g. the health check.</item>
/// <item>Anything else → <see cref="NotImplementedOperation"/> (501).</item>
/// </list>
/// An operation that is both, two features for one operation, or a system naming a service that wasn't added stops
/// the host from starting. Refuses a customer scope the chosen operation would not apply (deny by default).
/// </summary>
public sealed class DispatchStep : IOperationStep
{
    private readonly IReadOnlyDictionary<string, IOperation> _operations;
    private readonly ILogger<DispatchStep> _logger;

    public DispatchStep(
        IEnumerable<IFeature> features,
        ServiceConfig serviceConfig,
        IEnumerable<IConfiguredService> services,
        ILogger<DispatchStep> logger)
    {
        var operations = new Dictionary<string, IOperation>(StringComparer.OrdinalIgnoreCase);
        foreach (var feature in features)
        {
            if (!operations.TryAdd(feature.OperationId, feature))
            {
                throw Invalid($"More than one feature handles '{feature.OperationId}'.");
            }
        }

        // The basket: the services added in Program.cs, by name.
        var basket = services.ToDictionary(service => service.ServiceName, StringComparer.OrdinalIgnoreCase);
        foreach (var (operationId, operation) in serviceConfig.ServiceOperations)
        {
            var system = serviceConfig.SystemOf(operation);
            if (!basket.TryGetValue(system.Service, out var service))
            {
                throw Invalid($"system '{operation.System}' uses service '{system.Service}', which isn't added in Program.cs (e.g. AddODataService()).");
            }

            if (!operations.TryAdd(operationId, service))
            {
                throw Invalid($"'{operationId}' is both a feature and in Config/{ServiceConfig.ColumnFileName}. Pick one.");
            }
        }

        _operations = operations;
        _logger = logger;
    }

    /// <summary>Features only, no service-config. For tests of the pipeline.</summary>
    internal DispatchStep(IEnumerable<IFeature> features, ILogger<DispatchStep> logger)
        : this(
            features,
            new ServiceConfig(),
            [],
            logger)
    {
    }

    /// <summary>What runs <paramref name="operationId"/>: a feature, a configured service, or 501.</summary>
    public IOperation Resolve(string operationId) =>
        _operations.TryGetValue(operationId, out var operation) ? operation : NotImplementedOperation.Instance;

    public async Task<HttpResponseData> InvokeAsync(ODataApiOperationRequest request, OperationStepDelegate next, CancellationToken cancellationToken)
    {
        var operation = Resolve(request.OperationId);

        if (request.AuthorizationScope is not null && operation is not IAppliesAuthorizationScope)
        {
            _logger.LogError(
                "Operation {OperationId} has an authorization policy but what runs it does not apply the authorization scope. Request {CorrelationId} denied.",
                request.OperationId,
                request.CorrelationId);
            return await AuthorizeStep.PermissionDeniedAsync(request, cancellationToken);
        }

        return await operation.HandleAsync(request, cancellationToken);
    }

    private static InvalidOperationException Invalid(string message) => new($"Operations: {message}");
}
