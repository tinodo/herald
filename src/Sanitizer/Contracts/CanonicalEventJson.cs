using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Herald.Runtime.Contracts;

internal sealed class CanonicalContractException(string message)
    : Exception(message);

internal sealed record CanonicalEvent(
    string Id,
    string Source,
    string Type,
    string? Subject,
    DateTimeOffset Time,
    string SubscriptionId,
    string? ResourceGroup,
    string? ResourceType,
    string? Operation,
    DateTimeOffset? OccurredAt,
    int? ConnectionGeneration);

internal sealed record ArmResource(
    string SubscriptionId,
    string ResourceGroup,
    string ResourceType);

internal static class CanonicalEventJson
{
    public const int MaxEventBytes = 64 * 1024;
    public const int MaxUnknownFields = 8;
    public const string ChangedEventType = "feed.resource.changed.v2";
    public const string DeletedEventType = "feed.resource.deleted.v2";
    public const string ConnectedEventType =
        "feed.subscription.connected.v2";

    private const int MaxUnknownValueBytes = 4096;
    private const string CloudEventSpecVersion = "1.0";
    private const string JsonContentType = "application/json";

    private static readonly Regex UuidPattern = new(
        "^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-" +
        "[0-9a-f]{4}-[0-9a-f]{12}$",
        RegexOptions.CultureInvariant);

    private static readonly Regex SourcePattern = new(
        "^urn:herald:subscription:(" +
        "[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-" +
        "[0-9a-f]{4}-[0-9a-f]{12})$",
        RegexOptions.CultureInvariant);

    private static readonly Regex CloudEventIdPattern = new(
        "^[A-Za-z0-9][A-Za-z0-9._:-]{0,199}$",
        RegexOptions.CultureInvariant);

    private static readonly Regex ExtensionNamePattern = new(
        "^[a-z][a-z0-9]{0,31}$",
        RegexOptions.CultureInvariant);

    private static readonly Regex DataExtensionNamePattern = new(
        "^[A-Za-z][A-Za-z0-9_]{0,63}$",
        RegexOptions.CultureInvariant);

    private static readonly Regex ResourceGroupPattern = new(
        "^[A-Za-z0-9][A-Za-z0-9._()-]{0,79}$",
        RegexOptions.CultureInvariant);

    private static readonly Regex ArmProviderPattern = new(
        "^[A-Za-z][A-Za-z0-9]*(?:-[A-Za-z0-9]+)*" +
        "(?:\\.[A-Za-z][A-Za-z0-9]*(?:-[A-Za-z0-9]+)*)+$",
        RegexOptions.CultureInvariant);

    private static readonly Regex ArmTypePattern = new(
        "^[A-Za-z][A-Za-z0-9]*(?:-[A-Za-z0-9]+)*$",
        RegexOptions.CultureInvariant);

    private static readonly Regex ArmNamePattern = new(
        "^[A-Za-z0-9][A-Za-z0-9._()-]*$",
        RegexOptions.CultureInvariant);

    private static readonly HashSet<string> ResourceEnvelopeKeys =
        new(StringComparer.Ordinal)
        {
            "specversion",
            "id",
            "source",
            "type",
            "subject",
            "time",
            "datacontenttype",
            "data",
        };

    private static readonly HashSet<string> ControlEnvelopeKeys =
        new(StringComparer.Ordinal)
        {
            "specversion",
            "id",
            "source",
            "type",
            "time",
            "datacontenttype",
            "data",
        };

    private static readonly HashSet<string> ResourceDataKeys =
        new(StringComparer.Ordinal)
        {
            "subscriptionId",
            "resourceType",
            "operation",
            "outcome",
            "occurredAt",
            "observedAt",
        };

    private static readonly HashSet<string> ControlDataKeys =
        new(StringComparer.Ordinal)
        {
            "subscriptionId",
            "connectionGeneration",
            "connectedAt",
        };

    private static readonly HashSet<string> ReservedControlFields =
        new(StringComparer.OrdinalIgnoreCase)
        {
            "subject",
            "resourceId",
            "resourceType",
            "operation",
            "outcome",
            "occurredAt",
            "observedAt",
        };

    public static CanonicalEvent Parse(
        string json,
        bool allowUnknownExtensions = false)
    {
        if (Encoding.UTF8.GetByteCount(json) > MaxEventBytes)
        {
            throw new CanonicalContractException(
                "The event exceeds the 64 KiB contract limit.");
        }

        using JsonDocument document = JsonGuard.Parse(json);
        JsonElement root = document.RootElement;
        JsonGuard.RequireObject(root, "$");
        string eventType = JsonGuard.GetRequiredString(root, "type", "$");
        bool resourceEvent = eventType is ChangedEventType or
            DeletedEventType;
        bool controlEvent = eventType == ConnectedEventType;
        if (!resourceEvent && !controlEvent)
        {
            throw new CanonicalContractException(
                "The event type is not admitted by the v2 contract.");
        }

        HashSet<string> envelopeKeys = resourceEvent
            ? ResourceEnvelopeKeys
            : ControlEnvelopeKeys;
        HashSet<string> dataKeys = resourceEvent
            ? ResourceDataKeys
            : ControlDataKeys;
        if (allowUnknownExtensions)
        {
            ValidateUnknownFields(
                root,
                envelopeKeys,
                ExtensionNamePattern,
                "$",
                forbiddenFields: controlEvent
                    ? ReservedControlFields
                    : null);
        }
        else
        {
            JsonGuard.RequireExactKeys(root, envelopeKeys, "$");
        }

        JsonGuard.RequireValue(
            root,
            "specversion",
            CloudEventSpecVersion,
            "$.specversion");
        JsonGuard.RequireValue(
            root,
            "datacontenttype",
            JsonContentType,
            "$.datacontenttype");

        string id = JsonGuard.RequireString(
            JsonGuard.GetRequired(root, "id", "$"),
            "$.id",
            200,
            CloudEventIdPattern);
        string source = JsonGuard.RequireString(
            JsonGuard.GetRequired(root, "source", "$"),
            "$.source",
            128);
        Match sourceMatch = SourcePattern.Match(source);
        if (!sourceMatch.Success)
        {
            throw new CanonicalContractException(
                "The CloudEvent source is outside the subscription shape.");
        }

        string sourceSubscription = ParseUuid(
            sourceMatch.Groups[1].Value,
            "$.source.subscriptionId");
        DateTimeOffset eventTime = JsonGuard.GetRequiredUtcTime(
            root,
            "time",
            "$.time");
        JsonElement data = JsonGuard.GetRequired(root, "data", "$");
        JsonGuard.RequireObject(data, "$.data");
        if (allowUnknownExtensions)
        {
            ValidateUnknownFields(
                data,
                dataKeys,
                DataExtensionNamePattern,
                "$.data",
                forbiddenFields: controlEvent
                    ? ReservedControlFields
                    : null);
        }
        else
        {
            JsonGuard.RequireExactKeys(data, dataKeys, "$.data");
        }

        if (resourceEvent)
        {
            return ParseResourceEvent(
                root,
                data,
                eventType,
                id,
                source,
                sourceSubscription,
                eventTime);
        }

        return ParseControlEvent(
            data,
            id,
            source,
            sourceSubscription,
            eventTime);
    }

    public static CanonicalEvent CreateResourceEvent(
        string id,
        string subscriptionId,
        string subject,
        string eventType,
        string operation,
        DateTimeOffset occurredAt,
        DateTimeOffset observedAt)
    {
        string json = SerializeUnchecked(
            new CanonicalEvent(
                id,
                $"urn:herald:subscription:{ParseUuid(subscriptionId, "$.subscriptionId")}",
                eventType,
                subject,
                observedAt,
                subscriptionId,
                null,
                null,
                operation,
                occurredAt,
                null));
        return Parse(json);
    }

    public static CanonicalEvent CreateConnectedEvent(
        string subscriptionId,
        int connectionGeneration,
        DateTimeOffset connectedAt)
    {
        string canonicalSubscription = ParseUuid(
            subscriptionId,
            "$.subscriptionId");
        DateTimeOffset normalizedTime = NormalizeUtcTime(connectedAt);
        string timestamp = FormatUtcTime(normalizedTime);
        string id =
            "subscription-" +
            ConnectionEventHash(
                canonicalSubscription,
                connectionGeneration,
                timestamp);
        return new CanonicalEvent(
            id,
            $"urn:herald:subscription:{canonicalSubscription}",
            ConnectedEventType,
            null,
            normalizedTime,
            canonicalSubscription,
            null,
            null,
            null,
            null,
            connectionGeneration);
    }

    public static string Serialize(CanonicalEvent value)
    {
        string json = SerializeUnchecked(value);
        Parse(json);
        return json;
    }

    public static string HashDeduplicationKey(CanonicalEvent value)
    {
        byte[] hash = SHA256.HashData(
            Encoding.UTF8.GetBytes(
                JsonSerializer.Serialize(
                    new[]
                    {
                        value.Source,
                        value.Id,
                    })));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    // Azure reports one resource ID in more than one casing. A change made by
    // a template deployment carries ".../resourcegroups/...", a command-line
    // change carries ".../resourceGroups/...", and the documented example of
    // a write event uses the first form. Resource IDs are case-insensitive,
    // so the intake rewrites the fixed words and the subscription UUID to the
    // form this contract publishes and leaves every name and type exactly as
    // Azure sent it. ParseArmResource stays strict: it checks the result.
    public static string NormalizeArmId(string resourceId)
    {
        string[] parts = resourceId.Split('/');
        if (parts.Length < 2 || parts[0].Length != 0)
        {
            return resourceId;
        }

        FixWord(parts, 1, "subscriptions");
        if (parts.Length > 2)
        {
            parts[2] = NormalizeUuid(parts[2]);
        }

        FixWord(parts, 3, "resourceGroups");
        FixWord(parts, 5, "providers");
        return string.Join('/', parts);
    }

    public static string NormalizeUuid(string value)
    {
        return Guid.TryParseExact(value, "D", out _)
            ? value.ToLowerInvariant()
            : value;
    }

    private static void FixWord(string[] parts, int index, string word)
    {
        if (
            index < parts.Length &&
            Ascii.IsValid(parts[index]) &&
            parts[index].Equals(word, StringComparison.OrdinalIgnoreCase))
        {
            parts[index] = word;
        }
    }

    public static ArmResource ParseArmResource(string resourceId)
    {
        JsonGuard.RequirePrintableAscii(
            resourceId,
            "$.subject",
            1,
            1024);
        string[] parts = resourceId.TrimStart('/').Split('/');
        if (
            !resourceId.StartsWith("/", StringComparison.Ordinal) ||
            resourceId.StartsWith("//", StringComparison.Ordinal) ||
            parts.Length < 8 ||
            parts[0] != "subscriptions" ||
            parts[2] != "resourceGroups" ||
            parts[4] != "providers" ||
            parts.Any(part => string.IsNullOrEmpty(part) ||
                part is "." or ".."))
        {
            throw new CanonicalContractException(
                "The subject is not a canonical resource-group ARM ID.");
        }

        string subscriptionId = ParseUuid(
            parts[1],
            "$.subject.subscriptionId");
        string resourceGroup = JsonGuard.RequirePattern(
            parts[3],
            ResourceGroupPattern,
            "$.subject.resourceGroup",
            80);
        string provider = JsonGuard.RequirePattern(
            parts[5],
            ArmProviderPattern,
            "$.subject.provider",
            128);
        List<string> typeParts = [];
        for (int index = 6; index < parts.Length; index += 2)
        {
            if (
                index + 1 >= parts.Length ||
                parts[index].Equals(
                    "providers",
                    StringComparison.OrdinalIgnoreCase) ||
                !ArmTypePattern.IsMatch(parts[index]) ||
                !ArmNamePattern.IsMatch(parts[index + 1]))
            {
                throw new CanonicalContractException(
                    "The subject has an unsupported provider path.");
            }

            typeParts.Add(parts[index]);
        }

        if (typeParts.Count == 0)
        {
            throw new CanonicalContractException(
                "The subject does not identify a resource.");
        }

        string resourceType = provider + "/" + string.Join('/', typeParts);
        if (resourceType.Length > 160)
        {
            throw new CanonicalContractException(
                "The resource type exceeds the contract limit.");
        }

        return new ArmResource(
            subscriptionId,
            resourceGroup,
            resourceType);
    }

    public static string ParseUuid(string value, string where)
    {
        if (
            value.Length != 36 ||
            !UuidPattern.IsMatch(value) ||
            !Guid.TryParseExact(value, "D", out Guid parsed) ||
            parsed.ToString("D") != value)
        {
            throw new CanonicalContractException(
                $"{where} is not a lowercase canonical UUID.");
        }

        return value;
    }

    public static DateTimeOffset NormalizeUtcTime(DateTimeOffset value)
    {
        return new DateTimeOffset(
            value.UtcDateTime.Year,
            value.UtcDateTime.Month,
            value.UtcDateTime.Day,
            value.UtcDateTime.Hour,
            value.UtcDateTime.Minute,
            value.UtcDateTime.Second,
            TimeSpan.Zero);
    }

    public static string FormatUtcTime(DateTimeOffset value)
    {
        return NormalizeUtcTime(value).ToString(
            "yyyy-MM-dd'T'HH:mm:ss'Z'",
            CultureInfo.InvariantCulture);
    }

    public static bool MatchesFilter(
        CanonicalEvent value,
        IReadOnlySet<string> eventTypes,
        IReadOnlySet<string> resourceGroups,
        IReadOnlySet<string> resourceTypes)
    {
        if (!eventTypes.Contains(value.Type))
        {
            return false;
        }

        if (value.Type == ConnectedEventType)
        {
            return true;
        }

        return value.ResourceGroup is not null &&
            value.ResourceType is not null &&
            resourceGroups.Contains(value.ResourceGroup) &&
            resourceTypes.Contains(value.ResourceType);
    }

    private static CanonicalEvent ParseResourceEvent(
        JsonElement root,
        JsonElement data,
        string eventType,
        string id,
        string source,
        string sourceSubscription,
        DateTimeOffset eventTime)
    {
        string subject = JsonGuard.RequireString(
            JsonGuard.GetRequired(root, "subject", "$"),
            "$.subject",
            1024);
        ArmResource arm = ParseArmResource(subject);
        string dataSubscription = ParseUuid(
            JsonGuard.GetRequiredString(
                data,
                "subscriptionId",
                "$.data"),
            "$.data.subscriptionId");
        string resourceType = JsonGuard.RequireString(
            JsonGuard.GetRequired(data, "resourceType", "$.data"),
            "$.data.resourceType",
            160);
        if (
            dataSubscription != sourceSubscription ||
            arm.SubscriptionId != dataSubscription ||
            arm.ResourceType != resourceType)
        {
            throw new CanonicalContractException(
                "The source, subject, and resource data do not agree.");
        }

        string operation = JsonGuard.GetRequiredString(
            data,
            "operation",
            "$.data");
        bool operationMatches =
            eventType == ChangedEventType
                ? operation is "write" or "action"
                : operation == "delete";
        if (!operationMatches)
        {
            throw new CanonicalContractException(
                "The operation does not match the event type.");
        }

        JsonGuard.RequireValue(
            data,
            "outcome",
            "Succeeded",
            "$.data.outcome");
        DateTimeOffset occurredAt = JsonGuard.GetRequiredUtcTime(
            data,
            "occurredAt",
            "$.data.occurredAt");
        DateTimeOffset observedAt = JsonGuard.GetRequiredUtcTime(
            data,
            "observedAt",
            "$.data.observedAt");
        if (occurredAt > observedAt || eventTime != observedAt)
        {
            throw new CanonicalContractException(
                "The occurrence, observation, and CloudEvent times disagree.");
        }

        return new CanonicalEvent(
            id,
            source,
            eventType,
            subject,
            observedAt,
            dataSubscription,
            arm.ResourceGroup,
            resourceType,
            operation,
            occurredAt,
            null);
    }

    private static CanonicalEvent ParseControlEvent(
        JsonElement data,
        string id,
        string source,
        string sourceSubscription,
        DateTimeOffset eventTime)
    {
        string dataSubscription = ParseUuid(
            JsonGuard.GetRequiredString(
                data,
                "subscriptionId",
                "$.data"),
            "$.data.subscriptionId");
        if (dataSubscription != sourceSubscription)
        {
            throw new CanonicalContractException(
                "The control event source and data subscription differ.");
        }

        int generation = JsonGuard.GetRequiredPositiveInt32(
            data,
            "connectionGeneration",
            "$.data.connectionGeneration");
        DateTimeOffset connectedAt = JsonGuard.GetRequiredUtcTime(
            data,
            "connectedAt",
            "$.data.connectedAt");
        if (connectedAt != eventTime)
        {
            throw new CanonicalContractException(
                "The control event and connection times differ.");
        }

        string expectedId =
            "subscription-" +
            ConnectionEventHash(
                dataSubscription,
                generation,
                FormatUtcTime(connectedAt));
        if (id != expectedId)
        {
            throw new CanonicalContractException(
                "The subscription control event ID is not deterministic.");
        }

        return new CanonicalEvent(
            id,
            source,
            ConnectedEventType,
            null,
            connectedAt,
            dataSubscription,
            null,
            null,
            null,
            null,
            generation);
    }

    private static string SerializeUnchecked(CanonicalEvent value)
    {
        bool resourceEvent = value.Type is ChangedEventType or
            DeletedEventType;
        string? subject = value.Subject;
        if (resourceEvent && subject is null)
        {
            throw new CanonicalContractException(
                "A resource event requires a subject.");
        }

        ArmResource? resource = subject is null
            ? null
            : ParseArmResource(subject);
        string subscriptionId = ParseUuid(
            value.SubscriptionId,
            "$.data.subscriptionId");
        if (resource is not null && resource.SubscriptionId != subscriptionId)
        {
            throw new CanonicalContractException(
                "The event subject has a different subscription.");
        }

        using MemoryStream stream = new();
        using (Utf8JsonWriter writer = new(stream))
        {
            writer.WriteStartObject();
            writer.WriteString(
                "specversion",
                CloudEventSpecVersion);
            writer.WriteString("id", value.Id);
            writer.WriteString("source", value.Source);
            writer.WriteString("type", value.Type);
            if (subject is not null)
            {
                writer.WriteString("subject", subject);
            }

            writer.WriteString("time", FormatUtcTime(value.Time));
            writer.WriteString(
                "datacontenttype",
                JsonContentType);
            writer.WriteStartObject("data");
            writer.WriteString("subscriptionId", subscriptionId);
            if (resourceEvent)
            {
                writer.WriteString(
                    "resourceType",
                    value.ResourceType ?? resource?.ResourceType);
                writer.WriteString("operation", value.Operation);
                writer.WriteString("outcome", "Succeeded");
                writer.WriteString(
                    "occurredAt",
                    FormatUtcTime(
                        value.OccurredAt ??
                        throw new CanonicalContractException(
                            "The occurrence time is required.")));
                writer.WriteString(
                    "observedAt",
                    FormatUtcTime(value.Time));
            }
            else
            {
                int generation = value.ConnectionGeneration ??
                    throw new CanonicalContractException(
                        "The connection generation is required.");
                if (generation < 1)
                {
                    throw new CanonicalContractException(
                        "The connection generation must be positive.");
                }

                writer.WriteNumber(
                    "connectionGeneration",
                    generation);
                writer.WriteString(
                    "connectedAt",
                    FormatUtcTime(value.Time));
            }

            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        string json = Encoding.UTF8.GetString(stream.ToArray());
        if (Encoding.UTF8.GetByteCount(json) > MaxEventBytes)
        {
            throw new CanonicalContractException(
                "The serialized event exceeds 64 KiB.");
        }

        return json;
    }

    private static void ValidateUnknownFields(
        JsonElement value,
        IReadOnlySet<string> knownFields,
        Regex fieldPattern,
        string where,
        IReadOnlySet<string>? forbiddenFields)
    {
        int unknownCount = 0;
        foreach (JsonProperty property in value.EnumerateObject())
        {
            if (
                property.Name is "dataschema" or "data_base64")
            {
                throw new CanonicalContractException(
                    $"{where} contains a non-canonical CloudEvent field.");
            }

            if (knownFields.Contains(property.Name))
            {
                continue;
            }

            unknownCount++;
            if (
                forbiddenFields?.Contains(property.Name) == true ||
                !fieldPattern.IsMatch(property.Name))
            {
                throw new CanonicalContractException(
                    $"{where} contains a forbidden extension field.");
            }

            ValidateBoundedUnknown(property.Value, $"{where}.{property.Name}");
        }

        if (unknownCount > MaxUnknownFields)
        {
            throw new CanonicalContractException(
                $"{where} contains too many extension fields.");
        }
    }

    private static void ValidateBoundedUnknown(
        JsonElement value,
        string where,
        int depth = 0)
    {
        if (
            depth > 4 ||
            Encoding.UTF8.GetByteCount(value.GetRawText()) >
                MaxUnknownValueBytes)
        {
            throw new CanonicalContractException(
                $"{where} is not a bounded extension value.");
        }

        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (JsonProperty child in value.EnumerateObject())
                {
                    JsonGuard.RequirePrintableAscii(
                        child.Name,
                        where,
                        1,
                        80);
                    ValidateBoundedUnknown(
                        child.Value,
                        where + "." + child.Name,
                        depth + 1);
                }

                break;
            case JsonValueKind.Array:
                int index = 0;
                foreach (JsonElement child in value.EnumerateArray())
                {
                    ValidateBoundedUnknown(
                        child,
                        $"{where}[{index}]",
                        depth + 1);
                    index++;
                }

                break;
            case JsonValueKind.String:
                string text = value.GetString() ?? string.Empty;
                if (
                    text.Length > MaxUnknownValueBytes ||
                    text.Any(character =>
                        character < 0x20 ||
                        character > 0x7e))
                {
                    throw new CanonicalContractException(
                        $"{where} has an unsupported extension string.");
                }

                break;
            case JsonValueKind.Number:
            case JsonValueKind.True:
            case JsonValueKind.False:
            case JsonValueKind.Null:
                break;
            default:
                throw new CanonicalContractException(
                    $"{where} has an unsupported extension value.");
        }
    }

    private static string ConnectionEventHash(
        string subscriptionId,
        int generation,
        string connectedAt)
    {
        byte[] hash = SHA256.HashData(
            Encoding.UTF8.GetBytes(
                $"{subscriptionId.ToLowerInvariant()}|" +
                $"{generation}|{connectedAt}"));
        return Convert.ToHexString(hash)
            .ToLowerInvariant()[..32];
    }
}

internal static class JsonGuard
{
    private static readonly Regex UtcTimePattern = new(
        "^[0-9]{4}-[0-9]{2}-[0-9]{2}T" +
        "[0-9]{2}:[0-9]{2}:[0-9]{2}Z$",
        RegexOptions.CultureInvariant);

    public static JsonDocument Parse(string value)
    {
        try
        {
            JsonDocument document = JsonDocument.Parse(
                value,
                new JsonDocumentOptions
                {
                    AllowTrailingCommas = false,
                    CommentHandling = JsonCommentHandling.Disallow,
                    MaxDepth = 16,
                });
            try
            {
                RejectDuplicateProperties(
                    document.RootElement,
                    0);
                return document;
            }
            catch
            {
                document.Dispose();
                throw;
            }
        }
        catch (CanonicalContractException)
        {
            throw;
        }
        catch (JsonException error)
        {
            throw new CanonicalContractException(
                $"The value is not valid bounded JSON: {error.Message}");
        }
    }

    public static void RequireObject(JsonElement value, string where)
    {
        if (value.ValueKind != JsonValueKind.Object)
        {
            throw new CanonicalContractException(
                $"{where} must be an object.");
        }
    }

    public static JsonElement GetRequired(
        JsonElement value,
        string name,
        string where)
    {
        if (!value.TryGetProperty(name, out JsonElement result))
        {
            throw new CanonicalContractException(
                $"{where}.{name} is required.");
        }

        return result;
    }

    public static string GetRequiredString(
        JsonElement value,
        string name,
        string where)
    {
        return RequireString(
            GetRequired(value, name, where),
            where + "." + name,
            256);
    }

    public static DateTimeOffset GetRequiredUtcTime(
        JsonElement value,
        string name,
        string where)
    {
        return ParseUtcTime(
            GetRequiredString(value, name, where),
            where);
    }

    public static int GetRequiredPositiveInt32(
        JsonElement value,
        string name,
        string where)
    {
        JsonElement element = GetRequired(value, name, where);
        if (
            element.ValueKind != JsonValueKind.Number ||
            !element.TryGetInt32(out int result) ||
            result < 1)
        {
            throw new CanonicalContractException(
                $"{where} must be a positive integer.");
        }

        return result;
    }

    public static string RequireString(
        JsonElement value,
        string where,
        int maximum,
        Regex? pattern = null)
    {
        if (value.ValueKind != JsonValueKind.String)
        {
            throw new CanonicalContractException(
                $"{where} must be a string.");
        }

        string result = value.GetString() ?? string.Empty;
        RequirePrintableAscii(result, where, 1, maximum);
        if (pattern is not null && !pattern.IsMatch(result))
        {
            throw new CanonicalContractException(
                $"{where} does not match its contract.");
        }

        return result;
    }

    public static string RequirePattern(
        string value,
        Regex pattern,
        string where,
        int maximum)
    {
        RequirePrintableAscii(value, where, 1, maximum);
        if (!pattern.IsMatch(value))
        {
            throw new CanonicalContractException(
                $"{where} does not match its contract.");
        }

        return value;
    }

    public static void RequirePrintableAscii(
        string value,
        string where,
        int minimum,
        int maximum)
    {
        if (
            value.Length < minimum ||
            value.Length > maximum ||
            value != value.Trim() ||
            value.Any(character =>
                character < 0x20 ||
                character > 0x7e))
        {
            throw new CanonicalContractException(
                $"{where} is outside its printable ASCII bounds.");
        }
    }

    public static void RequireValue(
        JsonElement value,
        string name,
        string expected,
        string where)
    {
        if (
            !value.TryGetProperty(name, out JsonElement property) ||
            property.ValueKind != JsonValueKind.String ||
            property.GetString() != expected)
        {
            throw new CanonicalContractException(
                $"{where} has an unsupported value.");
        }
    }

    public static void RequireExactKeys(
        JsonElement value,
        IReadOnlySet<string> expected,
        string where)
    {
        HashSet<string> actual = value
            .EnumerateObject()
            .Select(property => property.Name)
            .ToHashSet(StringComparer.Ordinal);
        if (!actual.SetEquals(expected))
        {
            throw new CanonicalContractException(
                $"{where} contains fields outside the exact contract.");
        }
    }

    public static DateTimeOffset ParseUtcTime(
        string value,
        string where)
    {
        RequirePrintableAscii(value, where, 20, 20);
        if (
            !UtcTimePattern.IsMatch(value) ||
            !DateTimeOffset.TryParseExact(
                value,
                "yyyy-MM-dd'T'HH:mm:ss'Z'",
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal |
                    DateTimeStyles.AdjustToUniversal,
                out DateTimeOffset result))
        {
            throw new CanonicalContractException(
                $"{where} must be an explicit UTC time.");
        }

        return result;
    }

    private static void RejectDuplicateProperties(
        JsonElement value,
        int depth)
    {
        if (depth > 16)
        {
            throw new CanonicalContractException(
                "The JSON value is too deeply nested.");
        }

        if (value.ValueKind == JsonValueKind.Object)
        {
            HashSet<string> names = new(StringComparer.Ordinal);
            foreach (JsonProperty property in value.EnumerateObject())
            {
                if (!names.Add(property.Name))
                {
                    throw new CanonicalContractException(
                        "The JSON value contains a duplicate property.");
                }

                RejectDuplicateProperties(property.Value, depth + 1);
            }
        }
        else if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement child in value.EnumerateArray())
            {
                RejectDuplicateProperties(child, depth + 1);
            }
        }
    }
}
