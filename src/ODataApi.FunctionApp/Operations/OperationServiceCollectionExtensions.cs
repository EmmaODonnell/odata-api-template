using Microsoft.Extensions.DependencyInjection;
using ODataApi.FunctionApp.Features.Health;

namespace ODataApi.FunctionApp.Operations;

public static class OperationServiceCollectionExtensions
{
    /// <summary>
    /// The hand-written operations (features). The configured services (e.g. <c>AddODataService()</c>) are added
    /// separately in Program.cs. <see cref="Pipeline.DispatchStep"/> picks one per operationId.
    /// </summary>
    public static IServiceCollection AddODataApiFeatures(this IServiceCollection services)
    {
        services.AddHealthFeature();
        return services;
    }
}
