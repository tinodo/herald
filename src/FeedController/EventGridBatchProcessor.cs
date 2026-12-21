using System.Globalization;
using System.Text;
using System.Text.Json;
using Herald.Runtime.Contracts;

namespace Herald.FeedController;

public sealed class EventGridInputException(string message)
    : Exception(message);

// The one refusal that time can undo: Azure's clock and this host's clock
// disagree by a moment, so a change looks as if it happened after it was seen.
// It is a fault and not a refusal, so Azure sends the change again.
public sealed class EventGridClockException(string message)
    : Exception(message);

public sealed record EventGridBatchResult(
    System.Net.HttpStatusCode StatusCode,
    string ResponseJson,
    IReadOnlyList<string> QueueMessages);

public sealed class EventGridBatchProcessor
{
    public const int MaxBodyBytes = 256 * 1024;
    public const int MaxBatchEvents = 64;
    public const string QueueName = "herald-ingest";

    private const int MaxEventBytes = 64 * 1024;
    private const int MaxUnknownFields = 8;
    private const int MaxUnknownValueBytes = 4096;
    private const string ValidationEventType =
        "Microsoft.EventGrid.SubscriptionValidationEvent";

    private static readonly HashSet<string> KnownEnvelopeFields =
        new(StringComparer.Ordinal)
        {
            "id",
            "topic",
            "subject",
            "eventType",
            "eventTime",
            "data",
            "dataVersion",
            "metadataVersion",
        };

    private static readonly HashSet<string> KnownValidationDataFields =
        new(StringComparer.Ordinal)
        {
            "validationCode",
            "validationUrl",
        };

    private static readonly HashSet<string> KnownActivityDataFields =
        new(StringComparer.Ordinal)
        {
            "authorization",
            "claims",
            "caller",
            "correlationId",
            "httpRequest",
            "resourceProvider",
            "resourceUri",
            "operationName",
            "status",
            "subscriptionId",
            "tenantId",
            "properties",
            "resourceGroupName",
            "resourceType",
            "scope",
            "action",
            "description",
        };

    private readonly TimeProvider timeProvider;
    private readonly int connectionGeneration;

    public EventGridBatchProcessor(TimeProvider timeProvider)
        : this(timeProvider, 1)
    {
    }

    public EventGridBatchProcessor(
        TimeProvider timeProvider,
        int connectionGeneration)
    {
        if (connectionGeneration < 1)
        {
            throw new ArgumentOutOfRangeException(
                nameof(connectionGeneration),
                "The connection generation must be positive.");
        }

        this.timeProvider = timeProvider;
        this.connectionGeneration = connectionGeneration;
    }

    public EventGridBatchResult Process(ReadOnlyMemory<byte> body)
    {
        try
        {
            return ProcessCore(body);
        }
        catch (CanonicalContractException error)
        {
            throw new EventGridInputException(error.Message);
        }
    }

    private EventGridBatchResult ProcessCore(ReadOnlyMemory<byte> body)
    {
        if (body.Length is 0 or > MaxBodyBytes)
        {
            throw new EventGridInputException(
                "The Event Grid body is outside its byte bound.");
        }

        string json;
        try
        {
            json = new UTF8Encoding(
                encoderShouldEmitUTF8Identifier: false,
                throwOnInvalidBytes: true).GetString(body.Span);
        }
        catch (DecoderFallbackException)
        {
            throw new EventGridInputException(
                "The Event Grid body is not UTF-8.");
        }

        using JsonDocument document = ParseInput(json);
        JsonElement root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Array)
        {
            throw new EventGridInputException(
                "The Event Grid body must be an array.");
        }

        JsonElement[] events = root.EnumerateArray().ToArray();
        if (events is { Length: 0 } or { Length: > MaxBatchEvents })
        {
            throw new EventGridInputException(
                "The Event Grid batch count is outside its bound.");
        }

        bool containsValidation = events.Any(IsValidationEvent);
        if (containsValidation)
        {
            if (events.Length != 1)
            {
                throw new EventGridInputException(
                    "A subscription validation event must be delivered alone.");
            }

            return ProcessValidationEvent(events[0]);
        }

        List<string> messages = new(events.Length);
        foreach (JsonElement eventValue in events)
        {
            messages.Add(ProcessActivityEvent(eventValue));
        }

        return new EventGridBatchResult(
            System.Net.HttpStatusCode.Accepted,
            """{"accepted":true}""",
            messages);
    }

    private EventGridBatchResult ProcessValidationEvent(JsonElement value)
    {
        ValidateEnvelope(value, KnownValidationDataFields);
        string eventType = GetRequiredString(value, "eventType");
        if (eventType != ValidationEventType)
        {
            throw new EventGridInputException(
                "The validation event type is unsupported.");
        }

        string topic = GetRequiredString(value, "topic", 1024);
        string subscriptionId = ParseTopicSubscription(topic);
        DateTimeOffset connectedAt = ParseEventGridTime(value);
        JsonElement data = GetRequiredObject(value, "data");
        string validationCode = RequireTrimmedPrintableString(
            data,
            "validationCode",
            128);

        CanonicalEvent control = CanonicalEventJson.CreateConnectedEvent(
            subscriptionId,
            connectionGeneration,
            connectedAt);
        string response = SerializeValidationResponse(validationCode);
        return new EventGridBatchResult(
            System.Net.HttpStatusCode.OK,
            response,
            [
                CanonicalEventJson.Serialize(control),
            ]);
    }

    private string ProcessActivityEvent(JsonElement value)
    {
        ValidateEnvelope(value, KnownActivityDataFields);
        string id = GetRequiredString(value, "id", 200);
        string eventType = GetRequiredString(value, "eventType", 200);
        string topic = GetRequiredString(value, "topic", 1024);
        string subject = CanonicalEventJson.NormalizeArmId(
            GetRequiredString(value, "subject", 1024));
        string topicSubscription = ParseTopicSubscription(topic);
        ArmResource resource = CanonicalEventJson.ParseArmResource(subject);
        if (topicSubscription != resource.SubscriptionId)
        {
            throw new EventGridInputException(
                "The Event Grid topic and resource subscription differ.");
        }

        string operation = eventType switch
        {
            "Microsoft.Resources.ResourceWriteSuccess" => "write",
            "Microsoft.Resources.ResourceActionSuccess" => "action",
            "Microsoft.Resources.ResourceDeleteSuccess" => "delete",
            _ => throw new EventGridInputException(
                "Only bounded successful resource write, action, and " +
                "delete Activity Log events are admitted."),
        };
        string canonicalType = operation == "delete"
            ? CanonicalEventJson.DeletedEventType
            : CanonicalEventJson.ChangedEventType;
        DateTimeOffset occurredAt = ParseEventGridTime(value);

        JsonElement data = GetRequiredObject(value, "data");
        JsonGuard.RequireValue(
            data,
            "status",
            "Succeeded",
            "$.data.status");
        string dataSubscription = CanonicalEventJson.ParseUuid(
            CanonicalEventJson.NormalizeUuid(
                RequireTrimmedPrintableString(
                    data,
                    "subscriptionId",
                    36)),
            "$.data.subscriptionId");
        if (dataSubscription != resource.SubscriptionId)
        {
            throw new EventGridInputException(
                "The Activity Log data subscription differs from the subject.");
        }

        string resourceUri = RequireTrimmedPrintableString(
            data,
            "resourceUri",
            1024);
        if (!resourceUri.Equals(subject, StringComparison.OrdinalIgnoreCase))
        {
            throw new EventGridInputException(
                "The Activity Log resourceUri differs from the subject.");
        }

        if (data.TryGetProperty(
            "resourceGroupName",
            out JsonElement group))
        {
            string providedGroup = JsonGuard.RequireString(
                group,
                "$.data.resourceGroupName",
                80);
            if (!providedGroup.Equals(
                resource.ResourceGroup,
                StringComparison.OrdinalIgnoreCase))
            {
                throw new EventGridInputException(
                    "The Activity Log resource group differs from the subject.");
            }
        }

        if (data.TryGetProperty("resourceType", out JsonElement typeValue))
        {
            string providedType = JsonGuard.RequireString(
                typeValue,
                "$.data.resourceType",
                160);
            if (!providedType.Equals(
                resource.ResourceType,
                StringComparison.OrdinalIgnoreCase))
            {
                throw new EventGridInputException(
                    "The Activity Log resource type differs from the subject.");
            }
        }

        string operationName = RequireTrimmedPrintableString(
            data,
            "operationName",
            256);
        ValidateOperationName(
            operation,
            operationName,
            resource.ResourceType);

        // The one check that time can undo comes last, so an event that is
        // invalid for any other reason is refused at once and never retried.
        DateTimeOffset observedAt =
            CanonicalEventJson.NormalizeUtcTime(timeProvider.GetUtcNow());
        if (occurredAt > observedAt)
        {
            throw new EventGridClockException(
                "The Activity Log event occurs after the observation time.");
        }

        CanonicalEvent canonical = CanonicalEventJson.CreateResourceEvent(
            id,
            resource.SubscriptionId,
            subject,
            canonicalType,
            operation,
            occurredAt,
            observedAt);
        return CanonicalEventJson.Serialize(canonical);
    }

    private static void ValidateEnvelope(
        JsonElement value,
        IReadOnlySet<string> knownDataFields)
    {
        if (
            value.ValueKind != JsonValueKind.Object ||
            Encoding.UTF8.GetByteCount(value.GetRawText()) > MaxEventBytes)
        {
            throw new EventGridInputException(
                "An Event Grid event is outside its object or byte bound.");
        }

        ValidateUnknownFields(
            value,
            KnownEnvelopeFields,
            "$.event");
        JsonElement data = GetRequiredObject(value, "data");
        ValidateUnknownFields(
            data,
            knownDataFields,
            "$.event.data");
    }

    private static void ValidateUnknownFields(
        JsonElement value,
        IReadOnlySet<string> knownFields,
        string where)
    {
        int count = 0;
        foreach (JsonProperty property in value.EnumerateObject())
        {
            if (knownFields.Contains(property.Name))
            {
                continue;
            }

            count++;
            if (
                property.Name.Length is < 1 or > 64 ||
                property.Name.Any(character =>
                    character < 0x20 ||
                    character > 0x7e))
            {
                throw new EventGridInputException(
                    $"{where} contains an unbounded extension field.");
            }

            ValidateBoundedUnknown(property.Value, where + "." + property.Name);
        }

        if (count > MaxUnknownFields)
        {
            throw new EventGridInputException(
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
            throw new EventGridInputException(
                $"{where} contains an unbounded extension value.");
        }

        if (value.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty property in value.EnumerateObject())
            {
                ValidateBoundedUnknown(
                    property.Value,
                    where + "." + property.Name,
                    depth + 1);
            }
        }
        else if (value.ValueKind == JsonValueKind.Array)
        {
            int index = 0;
            foreach (JsonElement child in value.EnumerateArray())
            {
                ValidateBoundedUnknown(
                    child,
                    $"{where}[{index}]",
                    depth + 1);
                index++;
            }
        }
        else if (
            value.ValueKind == JsonValueKind.String &&
            (value.GetString() ?? string.Empty).Any(character =>
                character < 0x20 ||
                character > 0x7e))
        {
            throw new EventGridInputException(
                $"{where} contains an unsupported extension string.");
        }
    }

    private static void ValidateOperationName(
        string operation,
        string operationName,
        string resourceType)
    {
        bool matches;
        if (operation is "write" or "delete")
        {
            matches = operationName.Equals(
                resourceType + "/" + operation,
                StringComparison.OrdinalIgnoreCase);
        }
        else
        {
            string prefix = resourceType + "/";
            matches =
                operationName.StartsWith(
                    prefix,
                    StringComparison.OrdinalIgnoreCase) &&
                operationName.EndsWith(
                    "/action",
                    StringComparison.OrdinalIgnoreCase);
        }

        if (!matches)
        {
            throw new EventGridInputException(
                "The operation name is not bound to the resource subject.");
        }
    }

    private static bool IsValidationEvent(JsonElement value)
    {
        return value.ValueKind == JsonValueKind.Object &&
            value.TryGetProperty("eventType", out JsonElement eventType) &&
            eventType.ValueKind == JsonValueKind.String &&
            eventType.GetString() == ValidationEventType;
    }

    private static DateTimeOffset ParseEventGridTime(JsonElement value)
    {
        string timestamp = GetRequiredString(
            value,
            "eventTime",
            64);
        if (
            !timestamp.EndsWith('Z') ||
            !DateTimeOffset.TryParse(
                timestamp,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal |
                    DateTimeStyles.AdjustToUniversal,
                out DateTimeOffset result))
        {
            throw new EventGridInputException(
                "The Event Grid time is not an explicit UTC time.");
        }

        return CanonicalEventJson.NormalizeUtcTime(result);
    }

    private static string ParseTopicSubscription(string topic)
    {
        topic = CanonicalEventJson.NormalizeArmId(topic);
        string[] parts = topic.TrimStart('/').Split('/');
        if (
            !topic.StartsWith("/", StringComparison.Ordinal) ||
            parts.Length < 2 ||
            parts[0] != "subscriptions")
        {
            throw new EventGridInputException(
                "The Event Grid topic is not subscription-scoped.");
        }

        try
        {
            return CanonicalEventJson.ParseUuid(
                parts[1],
                "$.topic.subscriptionId");
        }
        catch (CanonicalContractException error)
        {
            throw new EventGridInputException(error.Message);
        }
    }

    private static JsonDocument ParseInput(string json)
    {
        try
        {
            return JsonGuard.Parse(json);
        }
        catch (CanonicalContractException error)
        {
            throw new EventGridInputException(error.Message);
        }
    }

    private static JsonElement GetRequiredObject(
        JsonElement value,
        string name)
    {
        if (
            !value.TryGetProperty(name, out JsonElement result) ||
            result.ValueKind != JsonValueKind.Object)
        {
            throw new EventGridInputException(
                $"$.{name} must be an object.");
        }

        return result;
    }

    private static string GetRequiredString(
        JsonElement value,
        string name,
        int maximum = 256)
    {
        if (!value.TryGetProperty(name, out JsonElement property))
        {
            throw new EventGridInputException(
                $"$.{name} is required.");
        }

        try
        {
            return JsonGuard.RequireString(
                property,
                "$." + name,
                maximum);
        }
        catch (CanonicalContractException error)
        {
            throw new EventGridInputException(error.Message);
        }
    }

    private static string RequireTrimmedPrintableString(
        JsonElement value,
        string name,
        int maximum)
    {
        return GetRequiredString(value, name, maximum);
    }

    private static string SerializeValidationResponse(string code)
    {
        using MemoryStream stream = new();
        using (Utf8JsonWriter writer = new(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("validationResponse", code);
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }
}
