using Microsoft.Extensions.Logging;

namespace Herald.OperatorConsole;

public sealed record QueueSection(
    bool Ok,
    IReadOnlyList<QueueDepth> Items);

public sealed record FeedSection(
    bool Ok,
    int Examined,
    bool Truncated,
    int ArchivedToday,
    IReadOnlyList<FeedEvent> Items,
    IReadOnlyList<int> HourlyCounts);

public sealed record RegistryView(
    string EntryId,
    string ConsumerId,
    int Revision,
    string DestinationType,
    string DestinationName,
    int ResourceGroups,
    int ResourceTypes,
    IReadOnlyList<string> Operations,
    IReadOnlyList<string> EventTypes,
    bool Enabled,
    string ReviewedAt,
    string ReviewExpiresAt,
    bool ReviewExpired);

public sealed record RegistrySection(
    bool Ok,
    int Unreadable,
    bool Truncated,
    IReadOnlyList<RegistryView> Items);

public sealed record ConsoleSnapshot(
    DateTimeOffset GeneratedAt,
    QueueSection Queues,
    FeedSection Feed,
    RegistrySection Registry,
    ConsoleLinks Links);

public sealed class ConsoleService(
    IFeedReader feed,
    IRegistryReader registry,
    IQueueInspector queues,
    PortalLinks links,
    TimeProvider timeProvider,
    ILogger<ConsoleService> logger)
{
    public const int FeedLimit = 30;

    private static readonly TimeSpan CacheLifetime =
        TimeSpan.FromSeconds(10);

    private readonly SemaphoreSlim gate = new(1, 1);
    private (DateTimeOffset At, ConsoleSnapshot Snapshot)? cache;

    public async Task<ConsoleSnapshot> GetSnapshotAsync(
        CancellationToken cancellationToken)
    {
        if (TryGetCached(out ConsoleSnapshot? hit))
        {
            return hit!;
        }

        await gate.WaitAsync(cancellationToken);
        try
        {
            if (TryGetCached(out hit))
            {
                return hit!;
            }

            DateTimeOffset now = timeProvider.GetUtcNow();
            Task<FeedSection> feedTask =
                ReadFeedAsync(now, cancellationToken);
            Task<RegistrySection> registryTask =
                ReadRegistryAsync(now, cancellationToken);
            Task<QueueSection> queueTask =
                ReadQueuesAsync(cancellationToken);
            await Task.WhenAll(feedTask, registryTask, queueTask);
            var snapshot = new ConsoleSnapshot(
                now,
                queueTask.Result,
                feedTask.Result,
                registryTask.Result,
                links.Build());
            cache = (now, snapshot);
            return snapshot;
        }
        finally
        {
            gate.Release();
        }
    }

    private bool TryGetCached(out ConsoleSnapshot? snapshot)
    {
        (DateTimeOffset At, ConsoleSnapshot Snapshot)? current = cache;
        if (current is { } value
            && timeProvider.GetUtcNow() - value.At < CacheLifetime)
        {
            snapshot = value.Snapshot;
            return true;
        }

        snapshot = null;
        return false;
    }

    private async Task<FeedSection> ReadFeedAsync(
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        try
        {
            FeedListing listing = await feed.ListAsync(
                FeedLimit,
                now,
                cancellationToken);
            return new FeedSection(
                true,
                listing.Examined,
                listing.Truncated,
                listing.ArchivedToday,
                listing.Items
                    .OrderByDescending(item => item.ObservedAt)
                    .ToArray(),
                listing.HourlyCounts ?? []);
        }
        catch (Exception exception)
            when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception, "Feed listing failed.");
            return new FeedSection(false, 0, false, 0, [], []);
        }
    }

    private async Task<RegistrySection> ReadRegistryAsync(
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        try
        {
            RegistryListing listing =
                await registry.ListAsync(cancellationToken);
            return new RegistrySection(
                true,
                listing.Unreadable,
                listing.Truncated,
                listing.Items
                    .Select(entry => new RegistryView(
                        entry.EntryId,
                        entry.ConsumerId,
                        entry.Revision,
                        entry.DestinationType,
                        entry.DestinationName,
                        entry.ResourceGroups,
                        entry.ResourceTypes,
                        entry.Operations,
                        entry.EventTypes,
                        entry.Enabled,
                        entry.ReviewedAt,
                        entry.ReviewExpiresAt,
                        RegistryEntryParser.IsExpired(
                            entry.ReviewExpiresAt,
                            now)))
                    .ToArray());
        }
        catch (Exception exception)
            when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception, "Registry listing failed.");
            return new RegistrySection(false, 0, false, []);
        }
    }

    private async Task<QueueSection> ReadQueuesAsync(
        CancellationToken cancellationToken)
    {
        try
        {
            return new QueueSection(
                true,
                await queues.GetDepthsAsync(cancellationToken));
        }
        catch (Exception exception)
            when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception, "Queue inspection failed.");
            return new QueueSection(false, []);
        }
    }
}
