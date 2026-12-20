namespace Herald.OperatorConsole;

public sealed record QueueDepth(
    string Name,
    int ApproximateMessages,
    bool Exists,
    bool Failed = false);

public interface IQueueInspector
{
    Task<IReadOnlyList<QueueDepth>> GetDepthsAsync(
        CancellationToken cancellationToken);
}

// Reports only message counts. Message bodies are never read: a message that
// was moved to a failed queue can predate sanitization.
public sealed class QueueInspector(IStorageReader storage) : IQueueInspector
{
    public static readonly (string Name, bool Failed)[] Queues =
    [
        ("raw-events", false),
        ("herald-ingest", false),
        ("herald-canonical", false),
        ("raw-events-poison", true),
        ("herald-ingest-poison", true),
        ("herald-canonical-poison", true),
    ];

    public async Task<IReadOnlyList<QueueDepth>> GetDepthsAsync(
        CancellationToken cancellationToken)
    {
        Task<QueueDepth>[] reads = Queues
            .Select(queue => ReadAsync(
                queue.Name,
                queue.Failed,
                cancellationToken))
            .ToArray();
        return await Task.WhenAll(reads);
    }

    private async Task<QueueDepth> ReadAsync(
        string name,
        bool failed,
        CancellationToken cancellationToken)
    {
        int? depth = await storage.GetQueueDepthAsync(
            name,
            cancellationToken);
        return new QueueDepth(name, depth ?? 0, depth is not null, failed);
    }
}
