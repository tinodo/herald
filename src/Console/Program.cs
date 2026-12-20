using Herald.Archive.Storage;
using Herald.OperatorConsole;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

Host.CreateDefaultBuilder(args)
    .ConfigureFunctionsWorkerDefaults(worker =>
        worker.UseMiddleware<ConsoleGuardMiddleware>())
    .ConfigureServices((context, services) =>
    {
        IConfiguration configuration = context.Configuration;

        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(
            new HttpClient(
                new SocketsHttpHandler
                {
                    AllowAutoRedirect = false,
                })
            {
                Timeout = TimeSpan.FromSeconds(30),
            });
        services.AddSingleton<IStorageTokenProvider,
            ManagedIdentityTokenProvider>();
        services.AddSingleton<IBearerTokenSource>(provider =>
            new ManagedIdentityTokenSource(
                provider.GetRequiredService<IStorageTokenProvider>()));
        services.AddSingleton<IStorageReader>(provider =>
            new HttpStorageReader(
                provider.GetRequiredService<HttpClient>(),
                provider.GetRequiredService<IBearerTokenSource>(),
                StorageEndpoints.Parse(
                    configuration["Console:HeraldBlobServiceUri"],
                    "blob"),
                StorageEndpoints.Parse(
                    configuration["Console:HeraldQueueServiceUri"],
                    "queue")));
        services.AddSingleton(
            ConsoleAccessOptions.FromSettings(
                configuration["WEBSITE_AUTH_ENABLED"],
                configuration["Console:AllowedObjectIds"]));
        services.AddSingleton<ConsoleGuard>();
        services.AddSingleton<IFeedReader>(provider =>
            new ArchiveFeedReader(
                provider.GetRequiredService<IStorageReader>(),
                configuration["Herald:ArchiveContainer"]
                    ?? "herald-archive"));
        services.AddSingleton<IRegistryReader>(provider =>
            new BlobRegistryReader(
                provider.GetRequiredService<IStorageReader>(),
                configuration["Herald:RegistryContainer"]
                    ?? "herald-registry"));
        services.AddSingleton<IQueueInspector>(provider =>
            new QueueInspector(
                provider.GetRequiredService<IStorageReader>()));
        services.AddSingleton(
            PortalLinks.FromConfiguration(configuration));
        services.AddSingleton<ConsoleService>();
    })
    .Build()
    .Run();
