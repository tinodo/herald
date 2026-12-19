using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Herald.Runtime.Contracts;

namespace Herald.Archive;

public sealed record ReplayScope(
    string SubscriptionId,
    IReadOnlyList<string> ResourceGroups,
    IReadOnlyList<string> ResourceTypes,
    IReadOnlyList<string> EventTypes);

public sealed record ReplayDestination(
    string Type,
    string ResourceId);

public sealed record ReplayRetryPolicy(
    int MaxAttempts,
    int InitialBackoffSeconds);

public sealed record AuthorizedReplay(
    string ReplayId,
    string ConsumerId,
    DateTimeOffset FromInclusive,
    DateTimeOffset ToExclusive,
    ReplayScope Scope,
    IReadOnlyList<string> Operations,
    ReplayDestination Destination,
    ReplayRetryPolicy Retry);

public class ReplayAuthorizationException(string message)
    : Exception(message);

public static class ReplayAuthorization
{
    private const int MaxDocumentBytes = 64 * 1024;
    private static readonly TimeSpan MaxReplayWindow =
        TimeSpan.FromDays(14);

    private static readonly Regex SymbolPattern = new(
        "^[A-Za-z0-9][A-Za-z0-9._-]{0,127}$",
        RegexOptions.CultureInvariant);

    private static readonly Regex RequestedByPattern = new(
        "^command:[A-Za-z0-9][A-Za-z0-9._-]{0,127}$",
        RegexOptions.CultureInvariant);

    private static readonly Regex ResourceGroupPattern = new(
        "^[A-Za-z0-9][A-Za-z0-9._()-]{0,79}$",
        RegexOptions.CultureInvariant);

    private static readonly Regex ResourceTypePattern = new(
        "^[A-Za-z][A-Za-z0-9]*(?:-[A-Za-z0-9]+)*" +
        "(?:\\.[A-Za-z][A-Za-z0-9]*(?:-[A-Za-z0-9]+)*)+/" +
        "(?:(?![Pp][Rr][Oo][Vv][Ii][Dd][Ee][Rr][Ss](?:/|$))" +
        "[A-Za-z][A-Za-z0-9]*(?:-[A-Za-z0-9]+)*)" +
        "(?:/(?:(?![Pp][Rr][Oo][Vv][Ii][Dd][Ee][Rr][Ss](?:/|$))" +
        "[A-Za-z][A-Za-z0-9]*(?:-[A-Za-z0-9]+)*))*$",
        RegexOptions.CultureInvariant);

    private static readonly HashSet<string> EventTypes =
        new(StringComparer.Ordinal)
        {
            CanonicalEventJson.ChangedEventType,
            CanonicalEventJson.DeletedEventType,
            CanonicalEventJson.ConnectedEventType,
        };

    private static readonly HashSet<string> DestinationTypes =
        new(StringComparer.Ordinal)
        {
            "storage_queue",
            "service_bus_queue",
            "service_bus_topic",
            "event_hub",
        };

    private static readonly HashSet<string> Operations =
        new(StringComparer.Ordinal)
        {
            "write",
            "action",
            "delete",
        };

    public static string ReadRegistryEntryId(string commandJson)
    {
        EnsureBounded(commandJson, "replay command");
        using JsonDocument document = Parse(commandJson);
        JsonElement root = document.RootElement;
        JsonGuard.RequireObject(root, "$");
        JsonGuard.RequireExactKeys(
            root,
            new HashSet<string>(StringComparer.Ordinal)
            {
                "schemaVersion",
                "command",
                "replayId",
                "consumerId",
                "registryEntryId",
                "registryRevision",
                "requestedBy",
                "requestedAt",
                "fromInclusive",
                "toExclusive",
                "scope",
            },
            "$");
        return RequireSymbol(
            root,
            "registryEntryId",
            "$.registryEntryId");
    }

    public static AuthorizedReplay Authorize(
        string commandJson,
        string registryJson,
        DateTimeOffset now)
    {
        EnsureBounded(commandJson, "replay command");
        EnsureBounded(registryJson, "registry entry");
        using JsonDocument commandDocument = Parse(commandJson);
        using JsonDocument registryDocument = Parse(registryJson);
        JsonElement command = commandDocument.RootElement;
        JsonElement registry = registryDocument.RootElement;
        JsonGuard.RequireObject(command, "$");
        JsonGuard.RequireObject(registry, "$");
        JsonGuard.RequireExactKeys(
            command,
            new HashSet<string>(StringComparer.Ordinal)
            {
                "schemaVersion",
                "command",
                "replayId",
                "consumerId",
                "registryEntryId",
                "registryRevision",
                "requestedBy",
                "requestedAt",
                "fromInclusive",
                "toExclusive",
                "scope",
            },
            "$");

        RequireSchemaVersion(command, "$.schemaVersion");
        if (
            !command.TryGetProperty("command", out JsonElement kind) ||
            kind.ValueKind != JsonValueKind.String ||
            kind.GetString() != "replay")
        {
            throw new ReplayAuthorizationException(
                "Only replay commands are admitted.");
        }

        string replayId = RequireSymbol(
            command,
            "replayId",
            "$.replayId");
        string consumerId = RequireSymbol(
            command,
            "consumerId",
            "$.consumerId");
        string registryEntryId = RequireSymbol(
            command,
            "registryEntryId",
            "$.registryEntryId");
        JsonGuard.RequireValue(
            command,
            "requestedBy",
            RequirePattern(
                command,
                "requestedBy",
                RequestedByPattern,
                "$.requestedBy"),
            "$.requestedBy");
        DateTimeOffset requestedAt = JsonGuard.GetRequiredUtcTime(
            command,
            "requestedAt",
            "$.requestedAt");
        DateTimeOffset fromInclusive = JsonGuard.GetRequiredUtcTime(
            command,
            "fromInclusive",
            "$.fromInclusive");
        DateTimeOffset toExclusive = JsonGuard.GetRequiredUtcTime(
            command,
            "toExclusive",
            "$.toExclusive");
        DateTimeOffset utcNow =
            CanonicalEventJson.NormalizeUtcTime(now);
        if (requestedAt > utcNow.AddMinutes(5))
        {
            throw new ReplayAuthorizationException(
                "The replay command is from the future.");
        }

        if (utcNow - requestedAt > MaxReplayWindow)
        {
            throw new ReplayAuthorizationException(
                "The replay command is stale.");
        }

        if (
            fromInclusive >= toExclusive ||
            toExclusive > requestedAt ||
            toExclusive - fromInclusive >= MaxReplayWindow ||
            requestedAt - fromInclusive > MaxReplayWindow)
        {
            throw new ReplayAuthorizationException(
                "The replay window is outside the bounded contract.");
        }

        RegistryAuthorization registryAuthorization = ValidateRegistry(
            registry,
            requestedAt,
            utcNow);
        if (
            consumerId != registryAuthorization.ConsumerId ||
            registryEntryId != registryAuthorization.EntryId ||
            !registryAuthorization.Enabled)
        {
            throw new ReplayAuthorizationException(
                "The replay command is not bound to an enabled registry entry.");
        }

        int revision = JsonGuard.GetRequiredPositiveInt32(
            command,
            "registryRevision",
            "$.registryRevision");
        if (revision != registryAuthorization.Revision)
        {
            throw new ReplayAuthorizationException(
                "The replay command uses a superseded registry revision.");
        }

        JsonElement scopeValue = JsonGuard.GetRequired(
            command,
            "scope",
            "$");
        ReplayScope requestedScope = ParseReplayScope(scopeValue);
        RequireScopeSubset(
            requestedScope,
            registryAuthorization.Scope);
        return new AuthorizedReplay(
            replayId,
            consumerId,
            fromInclusive,
            toExclusive,
            requestedScope,
            registryAuthorization.Scope.Operations,
            registryAuthorization.Destination,
            registryAuthorization.Retry);
    }

    private static RegistryAuthorization ValidateRegistry(
        JsonElement registry,
        DateTimeOffset requestedAt,
        DateTimeOffset now)
    {
        JsonGuard.RequireExactKeys(
            registry,
            new HashSet<string>(StringComparer.Ordinal)
            {
                "schemaVersion",
                "entryId",
                "consumerId",
                "revision",
                "reviewedAt",
                "reviewExpiresAt",
                "scope",
                "destination",
                "deliveryIdentityRef",
                "retry",
                "enabled",
            },
            "$");
        RequireSchemaVersion(registry, "$.schemaVersion");
        string entryId = RequireSymbol(
            registry,
            "entryId",
            "$.entryId");
        string consumerId = RequireSymbol(
            registry,
            "consumerId",
            "$.consumerId");
        int revision = JsonGuard.GetRequiredPositiveInt32(
            registry,
            "revision",
            "$.revision");
        DateTimeOffset reviewedAt = JsonGuard.GetRequiredUtcTime(
            registry,
            "reviewedAt",
            "$.reviewedAt");
        DateTimeOffset expiresAt = JsonGuard.GetRequiredUtcTime(
            registry,
            "reviewExpiresAt",
            "$.reviewExpiresAt");
        if (
            expiresAt <= reviewedAt ||
            expiresAt - reviewedAt > TimeSpan.FromDays(366) ||
            requestedAt < reviewedAt ||
            requestedAt >= expiresAt ||
            now < reviewedAt ||
            now >= expiresAt)
        {
            throw new ReplayAuthorizationException(
                "The registry review does not authorize this command.");
        }

        RegistryScope scope = ParseRegistryScope(
            JsonGuard.GetRequired(registry, "scope", "$"));
        ReplayDestination destination = ParseDestination(
            JsonGuard.GetRequired(registry, "destination", "$"));
        string identityRef = RequireSymbol(
            registry,
            "deliveryIdentityRef",
            "$.deliveryIdentityRef");
        string identityMarker = new(
            identityRef
                .Where(char.IsLetterOrDigit)
                .Select(char.ToLowerInvariant)
                .ToArray());
        string[] forbiddenIdentityMarkers =
        [
            "secret",
            "token",
            "account" + "key",
            "sharedkey",
            "shared" + "accesskey",
            "shared" + "accesssignature",
            "sas",
        ];
        if (forbiddenIdentityMarkers.Any(identityMarker.Contains))
        {
            throw new ReplayAuthorizationException(
                "The registry references a credential-like identity marker.");
        }

        ReplayRetryPolicy retry = ParseRetry(
            JsonGuard.GetRequired(registry, "retry", "$"));
        JsonElement enabledValue = JsonGuard.GetRequired(
            registry,
            "enabled",
            "$");
        if (
            enabledValue.ValueKind is not JsonValueKind.True and
                not JsonValueKind.False)
        {
            throw new ReplayAuthorizationException(
                "The registry enabled flag is not a boolean.");
        }

        return new RegistryAuthorization(
            entryId,
            consumerId,
            revision,
            scope,
            destination,
            retry,
            enabledValue.GetBoolean());
    }

    private static RegistryScope ParseRegistryScope(JsonElement value)
    {
        JsonGuard.RequireObject(value, "$.scope");
        JsonGuard.RequireExactKeys(
            value,
            new HashSet<string>(StringComparer.Ordinal)
            {
                "subscriptionId",
                "resourceGroups",
                "resourceTypes",
                "operations",
                "eventTypes",
            },
            "$.scope");
        string subscriptionId = CanonicalEventJson.ParseUuid(
            JsonGuard.GetRequiredString(
                value,
                "subscriptionId",
                "$.scope"),
            "$.scope.subscriptionId");
        string[] resourceGroups = ParseStringArray(
            value,
            "resourceGroups",
            "$.scope.resourceGroups",
            80,
            ResourceGroupPattern);
        string[] resourceTypes = ParseStringArray(
            value,
            "resourceTypes",
            "$.scope.resourceTypes",
            160,
            ResourceTypePattern);
        string[] operations = ParseStringArray(
            value,
            "operations",
            "$.scope.operations",
            32,
            null);
        string[] eventTypes = ParseStringArray(
            value,
            "eventTypes",
            "$.scope.eventTypes",
            128,
            null);
        if (
            operations.Any(operation => !Operations.Contains(operation)) ||
            eventTypes.Any(eventType => !EventTypes.Contains(eventType)))
        {
            throw new ReplayAuthorizationException(
                "The registry scope selects an unsupported operation or type.");
        }

        HashSet<string> selectedEvents =
            new(eventTypes, StringComparer.Ordinal);
        HashSet<string> selectedOperations =
            new(operations, StringComparer.Ordinal);
        if (
            !selectedEvents.SetEquals(
                [CanonicalEventJson.ConnectedEventType]) &&
            (selectedEvents.Contains(CanonicalEventJson.ChangedEventType) !=
                (selectedOperations.Contains("write") ||
                    selectedOperations.Contains("action")) ||
            selectedEvents.Contains(CanonicalEventJson.DeletedEventType) !=
                selectedOperations.Contains("delete")))
        {
            throw new ReplayAuthorizationException(
                "The registry operations do not match its event types.");
        }

        return new RegistryScope(
            subscriptionId,
            resourceGroups,
            resourceTypes,
            operations,
            eventTypes);
    }

    private static ReplayScope ParseReplayScope(JsonElement value)
    {
        JsonGuard.RequireObject(value, "$.scope");
        JsonGuard.RequireExactKeys(
            value,
            new HashSet<string>(StringComparer.Ordinal)
            {
                "subscriptionId",
                "resourceGroups",
                "resourceTypes",
                "eventTypes",
            },
            "$.scope");
        string subscriptionId = CanonicalEventJson.ParseUuid(
            JsonGuard.GetRequiredString(
                value,
                "subscriptionId",
                "$.scope"),
            "$.scope.subscriptionId");
        string[] resourceGroups = ParseStringArray(
            value,
            "resourceGroups",
            "$.scope.resourceGroups",
            80,
            ResourceGroupPattern);
        string[] resourceTypes = ParseStringArray(
            value,
            "resourceTypes",
            "$.scope.resourceTypes",
            160,
            ResourceTypePattern);
        string[] eventTypes = ParseStringArray(
            value,
            "eventTypes",
            "$.scope.eventTypes",
            128,
            null);
        if (eventTypes.Any(eventType => !EventTypes.Contains(eventType)))
        {
            throw new ReplayAuthorizationException(
                "The replay scope selects an unsupported event type.");
        }

        return new ReplayScope(
            subscriptionId,
            resourceGroups,
            resourceTypes,
            eventTypes);
    }

    private static ReplayDestination ParseDestination(JsonElement value)
    {
        JsonGuard.RequireObject(value, "$.destination");
        JsonGuard.RequireExactKeys(
            value,
            new HashSet<string>(StringComparer.Ordinal)
            {
                "type",
                "resourceId",
            },
            "$.destination");
        string type = JsonGuard.GetRequiredString(
            value,
            "type",
            "$.destination");
        if (!DestinationTypes.Contains(type))
        {
            throw new ReplayAuthorizationException(
                "The registry destination type is unsupported.");
        }

        string resourceId = JsonGuard.RequireString(
            JsonGuard.GetRequired(
                value,
                "resourceId",
                "$.destination"),
            "$.destination.resourceId",
            1024);
        ArmResource destination =
            CanonicalEventJson.ParseArmResource(resourceId);
        string expectedType = type switch
        {
            "storage_queue" =>
                "Microsoft.Storage/storageAccounts/queueServices/queues",
            "service_bus_queue" =>
                "Microsoft.ServiceBus/namespaces/queues",
            "service_bus_topic" =>
                "Microsoft.ServiceBus/namespaces/topics",
            "event_hub" =>
                "Microsoft.EventHub/namespaces/eventhubs",
            _ => throw new ReplayAuthorizationException(
                "The destination type is unsupported."),
        };
        if (destination.ResourceType != expectedType)
        {
            throw new ReplayAuthorizationException(
                "The destination resource ID does not match its type.");
        }

        if (type == "storage_queue")
        {
            string[] parts = resourceId.Trim('/').Split('/');
            if (
                parts.Length < 4 ||
                parts[^4] != "queueServices" ||
                parts[^3] != "default" ||
                parts[^2] != "queues")
            {
                throw new ReplayAuthorizationException(
                    "The Storage Queue service segment is unsupported.");
            }
        }

        return new ReplayDestination(type, resourceId);
    }

    private static ReplayRetryPolicy ParseRetry(JsonElement value)
    {
        JsonGuard.RequireObject(value, "$.retry");
        JsonGuard.RequireExactKeys(
            value,
            new HashSet<string>(StringComparer.Ordinal)
            {
                "maxAttempts",
                "initialBackoffSeconds",
            },
            "$.retry");
        int maxAttempts = JsonGuard.GetRequiredPositiveInt32(
            value,
            "maxAttempts",
            "$.retry.maxAttempts");
        int backoff = JsonGuard.GetRequiredPositiveInt32(
            value,
            "initialBackoffSeconds",
            "$.retry.initialBackoffSeconds");
        if (maxAttempts > 10 || backoff > 3600)
        {
            throw new ReplayAuthorizationException(
                "The retry policy exceeds its bounds.");
        }

        return new ReplayRetryPolicy(maxAttempts, backoff);
    }

    private static void RequireScopeSubset(
        ReplayScope requested,
        RegistryScope approved)
    {
        if (
            !requested.SubscriptionId.Equals(
                approved.SubscriptionId,
                StringComparison.OrdinalIgnoreCase))
        {
            throw new ReplayAuthorizationException(
                "The replay subscription is outside the registry grant.");
        }

        RequireValuesWithin(
            requested.ResourceGroups,
            approved.ResourceGroups,
            "resource groups");
        RequireValuesWithin(
            requested.ResourceTypes,
            approved.ResourceTypes,
            "resource types");
        RequireValuesWithin(
            requested.EventTypes,
            approved.EventTypes,
            "event types");
    }

    private static void RequireValuesWithin(
        IEnumerable<string> requested,
        IEnumerable<string> approved,
        string label)
    {
        HashSet<string> values =
            new(approved, StringComparer.OrdinalIgnoreCase);
        if (requested.Any(value => !values.Contains(value)))
        {
            throw new ReplayAuthorizationException(
                $"The replay {label} are outside the registry grant.");
        }
    }

    private static string[] ParseStringArray(
        JsonElement parent,
        string name,
        string where,
        int maximumLength,
        Regex? pattern)
    {
        JsonElement value = JsonGuard.GetRequired(parent, name, where);
        if (
            value.ValueKind != JsonValueKind.Array ||
            value.GetArrayLength() is < 1 or > 25)
        {
            throw new ReplayAuthorizationException(
                $"{where} must contain 1..25 values.");
        }

        List<string> values = new(value.GetArrayLength());
        HashSet<string> unique = new(StringComparer.OrdinalIgnoreCase);
        foreach (JsonElement item in value.EnumerateArray())
        {
            string parsed = JsonGuard.RequireString(
                item,
                where,
                maximumLength,
                pattern);
            if (!unique.Add(parsed))
            {
                throw new ReplayAuthorizationException(
                    $"{where} must contain unique values.");
            }

            values.Add(parsed);
        }

        return values.ToArray();
    }

    private static string RequireSymbol(
        JsonElement value,
        string name,
        string where)
    {
        return RequirePattern(
            value,
            name,
            SymbolPattern,
            where);
    }

    private static string RequirePattern(
        JsonElement value,
        string name,
        Regex pattern,
        string where)
    {
        return JsonGuard.RequireString(
            JsonGuard.GetRequired(value, name, where),
            where,
            128,
            pattern);
    }

    private static void RequireSchemaVersion(
        JsonElement value,
        string where)
    {
        JsonElement element = JsonGuard.GetRequired(
            value,
            "schemaVersion",
            "$");
        if (
            element.ValueKind != JsonValueKind.Number ||
            !element.TryGetInt32(out int version) ||
            version != 1)
        {
            throw new ReplayAuthorizationException(
                $"{where} must be version 1.");
        }
    }

    private static JsonDocument Parse(string value)
    {
        try
        {
            return JsonGuard.Parse(value);
        }
        catch (CanonicalContractException error)
        {
            throw new ReplayAuthorizationException(error.Message);
        }
    }

    private static void EnsureBounded(string value, string label)
    {
        if (
            string.IsNullOrWhiteSpace(value) ||
            Encoding.UTF8.GetByteCount(value) > MaxDocumentBytes)
        {
            throw new ReplayAuthorizationException(
                $"The {label} is outside its byte bound.");
        }
    }

    private sealed record RegistryAuthorization(
        string EntryId,
        string ConsumerId,
        int Revision,
        RegistryScope Scope,
        ReplayDestination Destination,
        ReplayRetryPolicy Retry,
        bool Enabled);

    private sealed record RegistryScope(
        string SubscriptionId,
        string[] ResourceGroups,
        string[] ResourceTypes,
        string[] Operations,
        string[] EventTypes);
}
