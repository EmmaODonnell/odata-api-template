using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using ODataApi.FunctionApp.Operations;
using ODataApi.FunctionApp.Pipeline;
using ODataApi.FunctionApp.Security.Authentication;
using ODataApi.FunctionApp.Security.Authorization;
using ODataApi.FunctionApp.Services.OData;
using ODataApi.FunctionApp.Config;

var host = new HostBuilder()
    .ConfigureFunctionsWorkerDefaults()
    .ConfigureAppConfiguration(configuration =>
    {
        // The config of service-config. The three files in Config/OData fill the ServiceConfig section; Config/ServiceConfig.cs maps it:
        //   request-config.json  per operation: system, entity set, permissions, scope, Filter templates, order
        //   column-config.json   per operation: Select (contract field → Dataverse column), Fallback, Unmapped, …
        //   mapping-config.json  per operation: Values (API value ↔ Dataverse codes, both ways), Transform, Default
        foreach (var file in ServiceConfig.FileNames)
        {
            configuration.AddJsonFile(Path.Combine(AppContext.BaseDirectory, ServiceConfig.FileFolder, file), optional: false, reloadOnChange: false);
        }
    })
    .ConfigureServices((context, services) =>
    {
        services.AddSingleton<HttpClient>();
        // Both configs are loaded and checked here: a config mistake stops the host from starting.
        services.AddODataApiConfig(context.Configuration);
        services.AddODataApiAuthentication(context.Configuration);
        services.AddODataApiAuthorization();
        // The basket of services: each runs the operations whose system names it in request-config.json
        // (Systems:<system>:Service). Add one per protocol the systems need.
        services.AddODataService();
        // Hand-written operations (features).
        services.AddODataApiFeatures();
        services.AddODataApiPipeline();
    })
    .Build();

// Build the operation table now, so a wiring mistake (a system's service not added, an operation that is both a
// feature and in column-config.json) stops the host from starting instead of failing the first request.
_ = host.Services.GetRequiredService<DispatchStep>();

host.Run();
