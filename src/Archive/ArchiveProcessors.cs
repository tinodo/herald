using Herald.Runtime.Contracts;

namespace Herald.Archive;

public interface ICanonicalArchiveStore
{
    Task StoreAsync(
        string canonicalEvent,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<string>> ReadWindowAsync(
        DateTimeOffset fromInclusive,
        DateTimeOffset toExclusive,
        int maximumEvents,
        CancellationToken cancellationToken);
}

public interface IRegistryStore
{
    Task<string> ReadAsync(
        string registryEntryId,
        CancellationToken cancellationToken);
}

public interface IReplayPublisher
{
    Task PublishAsync(
        ReplayDestination destination,
        ReplayRetryPolicy retry,
        string canonicalEvent,
        CancellationToken cancellationToken);
}

public sealed record ReplayExecutionResult(
    string ReplayId,
    string ConsumerId,
    int EventCount);

public sealed class ArchiveEventProcessor(
    ICanonicalArchiveStore archive)
{
    public async Task<string> ArchiveAsync(
        string queuedEvent,
        CancellationToken cancellationToken)
    {
        CanonicalEvent canonical = CanonicalEventJson.Parse(queuedEvent);
        string sanitized = CanonicalEventJson.Serialize(canonical);
        await archive.StoreAsync(sanitized, cancellationToken);
        return sanitized;
    }
}

public sealed class ReplayProcessor(
    IRegistryStore registry,
    ICanonicalArchiveStore archive,
    IReplayPublisher publisher,
    TimeProvider timeProvider)
{
    public const int DefaultMaximumReplayEvents = 1024;

    public ReplayProcessor(
        IRegistryStore registry,
        ICanonicalArchiveStore archive,
        IReplayPublisher publisher,
        TimeProvider timeProvider,
        int maximumReplayEvents)
        : this(
            registry,
            archive,
            publisher,
            timeProvider)
    {
        MaximumReplayEvents = maximumReplayEvents;
        if (maximumReplayEvents is < 1 or > 10_000)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maximumReplayEvents),
                "The replay limit must be between 1 and 10000.");
        }
    }

    public int MaximumReplayEvents { get; init; } =
        DefaultMaximumReplayEvents;

    public async Task<ReplayExecutionResult> ReplayAsync(
        string commandJson,
        CancellationToken cancellationToken)
    {
        string registryEntryId =
            ReplayAuthorization.ReadRegistryEntryId(commandJson);
        string registryJson = await registry.ReadAsync(
            registryEntryId,
            cancellationToken);
        AuthorizedReplay replay = ReplayAuthorization.Authorize(
            commandJson,
            registryJson,
            timeProvider.GetUtcNow());

        // The initial runtime supports the existing Storage Queue
        // destination only; every other destination fails closed.
        if (replay.Destination.Type != "storage_queue")
        {
            throw new ReplayAuthorizationException(
                "This Herald runtime only replays to Storage Queue " +
                "destinations.");
        }

        IReadOnlyList<string> archived = await archive.ReadWindowAsync(
            replay.FromInclusive,
            replay.ToExclusive,
            MaximumReplayEvents,
            cancellationToken);
        if (archived.Count > MaximumReplayEvents)
        {
            throw new ReplayAuthorizationException(
                "The replay contains more events than the bounded limit.");
        }

        HashSet<string> eventTypes =
            new(replay.Scope.EventTypes, StringComparer.Ordinal);
        HashSet<string> operations =
            new(replay.Operations, StringComparer.Ordinal);
        HashSet<string> resourceGroups =
            new(
                replay.Scope.ResourceGroups,
                StringComparer.OrdinalIgnoreCase);
        HashSet<string> resourceTypes =
            new(
                replay.Scope.ResourceTypes,
                StringComparer.OrdinalIgnoreCase);
        List<string> admitted = [];
        foreach (string archivedEvent in archived)
        {
            CanonicalEvent canonical =
                CanonicalEventJson.Parse(archivedEvent);
            if (
                canonical.SubscriptionId != replay.Scope.SubscriptionId ||
                canonical.Time < replay.FromInclusive ||
                canonical.Time >= replay.ToExclusive ||
                !CanonicalEventJson.MatchesFilter(
                    canonical,
                    eventTypes,
                    resourceGroups,
                    resourceTypes) ||
                (canonical.Operation is not null &&
                    !operations.Contains(canonical.Operation)))
            {
                continue;
            }

            admitted.Add(
                CanonicalEventJson.Serialize(canonical));
        }

        if (admitted.Count > MaximumReplayEvents)
        {
            throw new ReplayAuthorizationException(
                "The authorized replay exceeds its bounded event limit.");
        }

        foreach (string canonical in admitted)
        {
            await publisher.PublishAsync(
                replay.Destination,
                replay.Retry,
                canonical,
                cancellationToken);
        }

        return new ReplayExecutionResult(
            replay.ReplayId,
            replay.ConsumerId,
            admitted.Count);
    }
}
