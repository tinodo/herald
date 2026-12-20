using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Herald.OperatorConsole;

// A summary of one registry entry. It deliberately leaves out the
// subscription, the resource group names and the full destination resource
// ID: an operator needs to know who is registered, where events go and
// whether the review is current, not the inventory behind it.
public sealed record RegistryEntry(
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
    string ReviewExpiresAt);

public sealed record RegistryListing(
    IReadOnlyList<RegistryEntry> Items,
    int Unreadable,
    bool Truncated);

public interface IRegistryReader
{
    Task<RegistryListing> ListAsync(CancellationToken cancellationToken);
}

public static class RegistryEntryParser
{
    private static readonly string[] DestinationTypes =
    [
        "storage_queue",
        "service_bus_queue",
        "service_bus_topic",
        "event_hub",
    ];

    private static readonly Regex Identifier = new(
        "^[A-Za-z0-9][A-Za-z0-9._-]{0,127}$",
        RegexOptions.CultureInvariant);

    private static readonly Regex Token = new(
        "^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$",
        RegexOptions.CultureInvariant);

    private static readonly Regex DestinationSegment = new(
        "^[A-Za-z0-9][A-Za-z0-9._()-]{0,127}$",
        RegexOptions.CultureInvariant);

    private static readonly Regex Instant = new(
        "^[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}Z$",
        RegexOptions.CultureInvariant);

    public static bool TryParse(
        ReadOnlyMemory<byte> json,
        out RegistryEntry? entry)
    {
        entry = null;
        try
        {
            using JsonDocument document = JsonDocument.Parse(json);
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("schemaVersion", out JsonElement schema)
                || !schema.TryGetInt32(out int schemaVersion)
                || schemaVersion != 1
                || !TryIdentifier(root, "entryId", out string entryId)
                || !TryIdentifier(root, "consumerId", out string consumerId)
                || !root.TryGetProperty("revision", out JsonElement revisionValue)
                || !revisionValue.TryGetInt32(out int revision)
                || revision < 1
                || !TryInstant(root, "reviewedAt", out string reviewedAt)
                || !TryInstant(root, "reviewExpiresAt", out string expiresAt)
                || !root.TryGetProperty("enabled", out JsonElement enabledValue)
                || enabledValue.ValueKind
                    is not (JsonValueKind.True or JsonValueKind.False)
                || !root.TryGetProperty("scope", out JsonElement scope)
                || scope.ValueKind != JsonValueKind.Object
                || !TryList(scope, "resourceGroups", null, out List<string> groups)
                || !TryList(scope, "resourceTypes", null, out List<string> types)
                || !TryList(scope, "operations", Token, out List<string> operations)
                || !TryList(scope, "eventTypes", Token, out List<string> eventTypes)
                || !root.TryGetProperty("destination", out JsonElement destination)
                || !TryDestination(
                    destination,
                    out string destinationType,
                    out string destinationName))
            {
                return false;
            }

            entry = new RegistryEntry(
                entryId,
                consumerId,
                revision,
                destinationType,
                destinationName,
                groups.Count,
                types.Count,
                operations,
                eventTypes,
                enabledValue.GetBoolean(),
                reviewedAt,
                expiresAt);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public static bool IsExpired(string reviewExpiresAt, DateTimeOffset now)
    {
        return !DateTimeOffset.TryParseExact(
                reviewExpiresAt,
                "yyyy-MM-dd'T'HH:mm:ss'Z'",
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal
                    | DateTimeStyles.AdjustToUniversal,
                out DateTimeOffset expires)
            || expires <= now;
    }

    private static bool TryIdentifier(
        JsonElement element,
        string name,
        out string value)
    {
        return TryString(element, name, Identifier, out value);
    }

    private static bool TryInstant(
        JsonElement element,
        string name,
        out string value)
    {
        return TryString(element, name, Instant, out value);
    }

    private static bool TryString(
        JsonElement element,
        string name,
        Regex pattern,
        out string value)
    {
        value = string.Empty;
        if (!element.TryGetProperty(name, out JsonElement property)
            || property.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        string? text = property.GetString();
        if (text is null || !pattern.IsMatch(text))
        {
            return false;
        }

        value = text;
        return true;
    }

    private static bool TryList(
        JsonElement element,
        string name,
        Regex? pattern,
        out List<string> values)
    {
        values = [];
        if (!element.TryGetProperty(name, out JsonElement property)
            || property.ValueKind != JsonValueKind.Array
            || property.GetArrayLength() is < 1 or > 50)
        {
            return false;
        }

        foreach (JsonElement item in property.EnumerateArray())
        {
            string? text = item.ValueKind == JsonValueKind.String
                ? item.GetString()
                : null;
            if (string.IsNullOrEmpty(text)
                || text.Length > 200
                || (pattern is not null && !pattern.IsMatch(text)))
            {
                return false;
            }

            values.Add(text);
        }

        return true;
    }

    private static bool TryDestination(
        JsonElement destination,
        out string type,
        out string name)
    {
        type = string.Empty;
        name = string.Empty;
        if (destination.ValueKind != JsonValueKind.Object
            || !destination.TryGetProperty("type", out JsonElement typeValue)
            || typeValue.ValueKind != JsonValueKind.String
            || !destination.TryGetProperty("resourceId", out JsonElement idValue)
            || idValue.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        string? candidateType = typeValue.GetString();
        string? resourceId = idValue.GetString();
        if (candidateType is null
            || !DestinationTypes.Contains(candidateType, StringComparer.Ordinal)
            || resourceId is null
            || resourceId.Length > 1024)
        {
            return false;
        }

        string segment = resourceId[(resourceId.LastIndexOf('/') + 1)..];
        if (!DestinationSegment.IsMatch(segment))
        {
            return false;
        }

        type = candidateType;
        name = segment;
        return true;
    }
}

// Reads Herald's subscriber registry (registry/<entryId>.json). The entries
// authorize scoped replay to a consumer; they are shown as stored.
public sealed class BlobRegistryReader(
    IStorageReader storage,
    string container) : IRegistryReader
{
    public const int MaxBlobBytes = 64 * 1024;
    public const int MaxEntries = 100;
    public const int MaxScan = 1000;

    private const int Parallelism = 6;
    private const string Prefix = "registry/";

    public async Task<RegistryListing> ListAsync(
        CancellationToken cancellationToken)
    {
        var names = new List<string>();
        bool truncated = false;
        int examined = 0;
        await foreach (BlobEntry item in storage
            .ListBlobsAsync(container, Prefix, cancellationToken)
            .WithCancellation(cancellationToken))
        {
            if (examined >= MaxScan)
            {
                truncated = true;
                break;
            }

            examined++;
            if (item.Name.EndsWith(".json", StringComparison.Ordinal)
                && item.Length is > 0 and <= MaxBlobBytes)
            {
                names.Add(item.Name);
            }
        }

        string[] selected = names
            .Order(StringComparer.Ordinal)
            .Take(MaxEntries)
            .ToArray();
        truncated |= names.Count > selected.Length;
        var parsed = new RegistryEntry?[selected.Length];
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
                        selected[index],
                        MaxBlobBytes,
                        token);
                    if (content is not null
                        && RegistryEntryParser.TryParse(
                            content,
                            out RegistryEntry? entry))
                    {
                        parsed[index] = entry;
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

        RegistryEntry[] items = parsed
            .OfType<RegistryEntry>()
            .OrderBy(entry => entry.ConsumerId, StringComparer.Ordinal)
            .ThenBy(entry => entry.EntryId, StringComparer.Ordinal)
            .ToArray();
        return new RegistryListing(
            items,
            selected.Length - items.Length,
            truncated);
    }
}
