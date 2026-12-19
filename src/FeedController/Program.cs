using Herald.FeedController;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

Host.CreateDefaultBuilder(args)
    .ConfigureFunctionsWorkerDefaults()
    .ConfigureServices(services =>
    {
        services.AddSingleton(
            new EventGridBatchProcessor(
                TimeProvider.System,
                ParseConnectionGeneration(
                    Environment.GetEnvironmentVariable(
                        "Herald__ConnectionGeneration"))));
    })
    .Build()
    .Run();

static int ParseConnectionGeneration(string? value)
{
    return int.TryParse(
        value,
        System.Globalization.NumberStyles.None,
        System.Globalization.CultureInfo.InvariantCulture,
        out int generation) &&
        generation > 0
        ? generation
        : 1;
}
