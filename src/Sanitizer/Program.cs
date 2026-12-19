using Herald.Sanitizer;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

Host.CreateDefaultBuilder(args)
    .ConfigureFunctionsWorkerDefaults()
    .ConfigureServices(services =>
        services.AddSingleton<CanonicalEventSanitizer>())
    .Build()
    .Run();
