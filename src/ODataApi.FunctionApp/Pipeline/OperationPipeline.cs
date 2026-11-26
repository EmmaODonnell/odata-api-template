using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.DependencyInjection;

namespace ODataApi.FunctionApp.Pipeline;

/// <summary>
/// What every generated endpoint calls. Runs the steps in a fixed order:
/// authenticate → authorize → dispatch. The order is set here, in code, not by registration order:
/// authorize needs the principal, and nothing may reach a backend before both have run.
/// </summary>
public sealed class OperationPipeline
{
    private readonly OperationStepDelegate _run;

    public OperationPipeline(AuthenticateStep authenticate, AuthorizeStep authorize, DispatchStep dispatch)
    {
        Steps = [authenticate, authorize, dispatch];

        // The last step answers every request it reaches, so nothing runs after it.
        OperationStepDelegate run = (_, _) =>
            throw new InvalidOperationException("The pipeline ended without a response.");
        foreach (var step in Steps.Reverse())
        {
            var next = run;
            run = (request, cancellationToken) => step.InvokeAsync(request, next, cancellationToken);
        }

        _run = run;
    }

    public IReadOnlyList<IOperationStep> Steps { get; }

    public Task<HttpResponseData> RunAsync(ODataApiOperationRequest request, CancellationToken cancellationToken) =>
        _run(request, cancellationToken);
}

public static class OperationPipelineServiceCollectionExtensions
{
    public static IServiceCollection AddODataApiPipeline(this IServiceCollection services)
    {
        services.AddSingleton<AuthenticateStep>();
        services.AddSingleton<AuthorizeStep>();
        services.AddSingleton<DispatchStep>();
        services.AddSingleton<OperationPipeline>();
        return services;
    }
}
