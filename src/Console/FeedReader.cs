using System.Globalization;
using System.Text.Json;

namespace Herald.OperatorConsole;

public sealed record FeedEvent(
    string Id,
    string Type,
    string Operation,
    string Subject,
    string ResourceType,
    string ObservedAt);

public sealed record FeedListing(
    IReadOnlyList<FeedEvent> Items,
    int Examined,
    bool Truncated,
    int ArchivedToday);

public interface IFeedReader
{
    Task<FeedListing> ListAsync(
        int maximum,
        DateTimeOffset now,
        CancellationToken cancellationToken);
}

public static class FeedEventParser
{
    private const int MaximumText = 1024;

    public static bool TryParse(
        ReadOnlyMemory<byte> json,
        out FeedEvent? item)
    {
        item = null;
        try
        {
            using JsonDocument document = JsonDocument.Parse(json);
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !TryText(root, "id", out string id)
                || !TryText(root, "type", out string type)
                || type is not (
                    "feed.resource.changed.v2"
                    or "feed.resource.deleted.v2")
                || !TryText(root, "subject", out string subject)
                || !root.TryGetProperty("data", out JsonElement data)
                || !TryText(data, "operation", out string operation)
                || !TryText(data, "resourceType", out string resourceType)
                || !TryText(data, "observedAt", out string observed))
            {
                return false;
            }

            item = new FeedEvent(
                id,
                type,
                operation,
                subject,
                resourceType,
                observed);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool TryText(
        JsonElement element,
        string name,
        out string value)
    {
        value = string.Empty;
        if (element.ValueKind != JsonValueKind.Object
            || !element.TryGetProperty(name, out JsonElement property)
            || property.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        string? text = property.GetString();
        if (string.IsNullOrEmpty(text) || text.Length > MaximumText)
        {
            return false;
        }

        value = text;
        return true;
    }
}

// Reads Herald's own archive of canonical events. Archive blobs are named
// canonical/yyyy/MM/dd/<hash>.ndjson and hold one event each.
public sealed class ArchiveFeedReader(
    IStorageReader storage,
    string container) : IFeedReader
{
    public const int MaxBlobBytes = 70 * 1024;
    public const int MaxScan = 50_000;
    public const int MaxList = 100;

    private const int MaxDaysBack = 6;
    private const int Parallelism = 6;

    public async Task<FeedListing> ListAsync(
        int maximum,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (maximum is < 1 or > MaxList)
        {
            throw new ArgumentOutOfRangeException(nameof(maximum));
        }

        var newest = new NewestBlobs(maximum);
        int examined = 0;
        int archivedToday = 0;
        bool truncated = false;
        DateTime today = now.UtcDateTime.Date;
        for (int back = 0; back <= MaxDaysBack && !truncated; back++)
        {
            // Today and yesterday are always read in full: an event is
            // archived shortly after it happens, so across midnight the
            // newest blobs can sit under either day.
            if (back >= 2 && newest.Count >= maximum)
            {
                break;
            }

            string prefix = "canonical/" + today.AddDays(-back).ToString(
                "yyyy/MM/dd",
                CultureInfo.InvariantCulture) + "/";
            await foreach (BlobEntry item in storage
                .ListBlobsAsync(container, prefix, cancellationToken)
                .WithCancellation(cancellationToken))
            {
                if (examined >= MaxScan)
                {
                    truncated = true;
                    break;
                }

                examined++;
                if (back == 0)
                {
                    archivedToday++;
                }

                if (item.Length is > 0 and <= MaxBlobBytes)
                {
                    newest.Add(item.Name, item.LastModified);
                }
            }
        }

        (string Name, DateTimeOffset Modified)[] selected = newest.Newest();
        var parsed = new FeedEvent?[selected.Length];
        await Parallel.ForEachAsync(
            Enumerable.Range(0, selected.Length),
            new ParallelOptions
            {
                MaxDegreeOfParallelism = Parallelism,
                CancellationToken = cancellationToken,
            },
            async (index, token) =>
            {
                try
                {
                    byte[]? content = await storage.ReadBlobAsync(
                        container,
                        selected[index].Name,
                        MaxBlobBytes,
                        token);
                    if (content is not null
                        && FeedEventParser.TryParse(
                            content,
                            out FeedEvent? item))
                    {
                        parsed[index] = item;
                    }
                }
                catch (Exception exception)
                    when (exception is InvalidOperationException
                        or HttpRequestException
                        || (exception is OperationCanceledException
                            && !token.IsCancellationRequested))
                {
                    parsed[index] = null;
                }
            });

        return new FeedListing(
            parsed.OfType<FeedEvent>().ToArray(),
            examined,
            truncated,
            archivedToday);
    }
}
