using Herald.Archive;
using Herald.Archive.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

Host.CreateDefaultBuilder(args)
    .ConfigureFunctionsWorkerDefaults()
    .ConfigureServices(services =>
    {
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(
            new HttpClient
            {
                Timeout = TimeSpan.FromSeconds(30),
            });
        services.AddSingleton<IStorageTokenProvider,
            ManagedIdentityTokenProvider>();
        services.AddSingleton<AzureBlobArchiveStore>();
        services.AddSingleton<ICanonicalArchiveStore>(
            provider => provider
                .GetRequiredService<AzureBlobArchiveStore>());
        services.AddSingleton<IRegistryStore>(
            provider => provider
                .GetRequiredService<AzureBlobArchiveStore>());
        services.AddSingleton<IReplayPublisher,
            AzureQueueReplayPublisher>();
        services.AddSingleton<ArchiveEventProcessor>();
        services.AddSingleton(provider =>
            new ReplayProcessor(
                provider.GetRequiredService<IRegistryStore>(),
                provider.GetRequiredService<ICanonicalArchiveStore>(),
                provider.GetRequiredService<IReplayPublisher>(),
                provider.GetRequiredService<TimeProvider>(),
                ParseReplayLimit(
                    Environment.GetEnvironmentVariable(
                        "Herald__MaximumReplayEvents"))));
    })
    .Build()
    .Run();

static int ParseReplayLimit(string? value)
{
    if (value is null)
    {
        return ReplayProcessor.DefaultMaximumReplayEvents;
    }

    if (
        !int.TryParse(
            value,
            System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture,
            out int result) ||
        result is < 1 or > 10_000)
    {
        throw new InvalidOperationException(
            "Herald__MaximumReplayEvents is outside 1..10000.");
    }

    return result;
}
