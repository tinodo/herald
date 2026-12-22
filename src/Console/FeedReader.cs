using System.Globalization;
using System.Text.Json;

namespace Herald.OperatorConsole;

// What the console shows about one archived event. The full resource ID is
// deliberately not part of it: it carries the subscription and resource group,
// which the console never needs, so it is dropped here on the server rather
// than hidden in the browser.
public sealed record FeedEvent(
    string Id,
    string Type,
    string Operation,
    string ResourceName,
    string ResourceType,
    string ObservedAt,
    bool DeploymentRecord);

// HourlyCounts has one entry for each of the last 24 hours, oldest first: how
// many events were archived in that hour. It is counted from the listing the
// reader already reads in full, so it costs no extra blob reads.
public sealed record FeedListing(
    IReadOnlyList<FeedEvent> Items,
    int Examined,
    bool Truncated,
    int ArchivedToday,
    IReadOnlyList<int>? HourlyCounts = null);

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
    private const int MaximumName = 256;
    private const string ProvidersMarker = "/providers/";
    private const string DeploymentsSegment =
        "/providers/Microsoft.Resources/deployments/";
    private const string UnnamedResource = "(unnamed resource)";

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
                ResourceNameOf(subject),
                resourceType,
                observed,
                subject.Contains(
                    DeploymentsSegment,
                    StringComparison.OrdinalIgnoreCase));
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    // Only the name of the changed resource leaves this method. A subject
    // without a provider segment is a resource group or a subscription: the
    // group's own name is shown, a subscription ID never is.
    public static string ResourceNameOf(string subject)
    {
        int providers = subject.LastIndexOf(
            ProvidersMarker,
            StringComparison.OrdinalIgnoreCase);
        string[] segments = providers >= 0
            ? subject[(providers + ProvidersMarker.Length)..].Split('/')
            : subject.Split('/', StringSplitOptions.RemoveEmptyEntries);
        bool resourceGroup = providers < 0
            && segments.Length == 4
            && segments[0].Equals(
                "subscriptions",
                StringComparison.OrdinalIgnoreCase)
            && segments[2].Equals(
                "resourceGroups",
                StringComparison.OrdinalIgnoreCase);
        string name = resourceGroup
            ? segments[3]
            : providers >= 0
                ? segments[^1]
                : string.Empty;
        if (name.Length == 0)
        {
            return UnnamedResource;
        }

        return name.Length <= MaximumName ? name : name[..MaximumName];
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
    public const int ActivityHours = 24;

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
        int[] hourly = new int[ActivityHours];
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

                if (back <= 1)
                {
                    CountHour(hourly, now, item.LastModified);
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
            archivedToday,
            hourly);
    }

    // The last entry is the hour that ends now. A blob stamped a little in
    // the future (clock skew between machines) counts in that last hour.
    private static void CountHour(
        int[] hours,
        DateTimeOffset now,
        DateTimeOffset modified)
    {
        double ago = (now - modified).TotalHours;
        if (ago is < 0 and > -1)
        {
            ago = 0;
        }

        if (ago < 0 || ago >= hours.Length)
        {
            return;
        }

        hours[hours.Length - 1 - (int)ago]++;
    }
}
