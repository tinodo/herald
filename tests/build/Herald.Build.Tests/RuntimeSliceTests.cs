using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Azure.Messaging.EventGrid;
using Herald.Archive;
using Herald.FeedController;
using Herald.Sanitizer;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Herald.Build.Tests;

public sealed class RuntimeSliceTests
{
    private static readonly string SubscriptionId =
        string.Join(
            '-',
            "11111111",
            "1111",
            "4111",
            "8111",
            "111111111111");

    private static readonly string LetterSubscription =
        string.Join(
            '-',
            "aaaaaaaa",
            "bbbb",
            "4ccc",
            "8ddd",
            "eeeeeeeeeeee");

    private static readonly string ResourceId =
        $"/subscriptions/{SubscriptionId}/resourceGroups/rg-one/providers/" +
        "Microsoft.Compute/virtualMachines/vm-one";

    private static readonly DateTimeOffset Now =
        new(2026, 1, 2, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void FeedAdaptsAndSanitizesSuccessfulResourceWrite()
    {
        EventGridBatchProcessor processor = new(
            new FixedTimeProvider(Now));
        string body = ActivityBatch(
            "evt:one",
            "Microsoft.Resources.ResourceWriteSuccess",
            "Microsoft.Compute/virtualMachines/write",
            "Succeeded");

        EventGridBatchResult result = processor.Process(
            Encoding.UTF8.GetBytes(body));

        Assert.Equal(System.Net.HttpStatusCode.Accepted, result.StatusCode);
        string canonical = Assert.Single(result.QueueMessages);
        using JsonDocument document = JsonDocument.Parse(canonical);
        JsonElement root = document.RootElement;
        Assert.Equal(
            "feed.resource.changed.v2",
            root.GetProperty("type").GetString());
        Assert.Equal(
            "urn:herald:subscription:" + SubscriptionId,
            root.GetProperty("source").GetString());
        Assert.Equal(
            ResourceId,
            root.GetProperty("subject").GetString());
        JsonElement data = root.GetProperty("data");
        Assert.Equal("write", data.GetProperty("operation").GetString());
        Assert.Equal(
            "Microsoft.Compute/virtualMachines",
            data.GetProperty("resourceType").GetString());
        Assert.Equal(
            "2026-01-02T12:00:00Z",
            data.GetProperty("observedAt").GetString());
        Assert.DoesNotContain("untrusted", canonical, StringComparison.Ordinal);
        Assert.DoesNotContain("caller", canonical, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(
        "Microsoft.Resources.ResourceActionSuccess",
        "Microsoft.Compute/virtualMachines/restart/action",
        "feed.resource.changed.v2",
        "action")]
    [InlineData(
        "Microsoft.Resources.ResourceDeleteSuccess",
        "Microsoft.Compute/virtualMachines/delete",
        "feed.resource.deleted.v2",
        "delete")]
    public void FeedAdaptsOnlyBoundSuccessfulActivityOperations(
        string eventType,
        string operationName,
        string canonicalType,
        string operation)
    {
        EventGridBatchProcessor processor = new(
            new FixedTimeProvider(Now));

        EventGridBatchResult result = processor.Process(
            Encoding.UTF8.GetBytes(
                ActivityBatch(
                    "evt:bounded",
                    eventType,
                    operationName,
                    "Succeeded")));

        using JsonDocument document = JsonDocument.Parse(
            Assert.Single(result.QueueMessages));
        Assert.Equal(
            canonicalType,
            document.RootElement.GetProperty("type").GetString());
        Assert.Equal(
            operation,
            document.RootElement
                .GetProperty("data")
                .GetProperty("operation")
                .GetString());
    }

    [Fact]
    public void FeedRejectsMismatchedOrUnsuccessfulActivityData()
    {
        EventGridBatchProcessor processor = new(
            new FixedTimeProvider(Now));
        string mismatched = ActivityBatch(
            "evt:bad",
            "Microsoft.Resources.ResourceWriteSuccess",
            "Microsoft.Compute/virtualMachines/delete",
            "Succeeded");
        string failed = ActivityBatch(
            "evt:failed",
            "Microsoft.Resources.ResourceWriteSuccess",
            "Microsoft.Compute/virtualMachines/write",
            "Failed");

        Assert.Throws<EventGridInputException>(
            () => processor.Process(
                Encoding.UTF8.GetBytes(mismatched)));
        Assert.Throws<EventGridInputException>(
            () => processor.Process(
                Encoding.UTF8.GetBytes(failed)));
    }

    [Theory]
    [InlineData("/subscriptions/{sub}/resourcegroups/rg-one/providers/Microsoft.Compute/virtualMachines/vm-one", false)]
    [InlineData("/subscriptions/{sub}/resourceGroups/rg-one/providers/Microsoft.Compute/virtualMachines/vm-one", false)]
    [InlineData("/Subscriptions/{SUB}/ResourceGroups/rg-one/Providers/Microsoft.Compute/virtualMachines/vm-one", true)]
    public void FeedAdmitsAnyCasingOfTheFixedPartsOfAnAzureId(
        string template,
        bool upperCaseUuid)
    {
        string lower = LetterSubscription;
        string upper = LetterSubscription.ToUpperInvariant();
        string subject = template
            .Replace("{sub}", lower, StringComparison.Ordinal)
            .Replace("{SUB}", upper, StringComparison.Ordinal);
        EventGridBatchProcessor processor = new(
            new FixedTimeProvider(Now));

        EventGridBatchResult result = processor.Process(
            Encoding.UTF8.GetBytes(
                ActivityBatch(
                    "evt:casing",
                    "Microsoft.Resources.ResourceWriteSuccess",
                    "Microsoft.Compute/virtualMachines/write",
                    "Succeeded",
                    subjectOverride: subject,
                    dataSubscriptionOverride:
                        upperCaseUuid ? upper : lower,
                    topicOverride:
                        "/Subscriptions/" + (upperCaseUuid ? upper : lower))));

        using JsonDocument document = JsonDocument.Parse(
            Assert.Single(result.QueueMessages));
        JsonElement root = document.RootElement;
        Assert.Equal(
            $"/subscriptions/{lower}/resourceGroups/rg-one/providers/" +
                "Microsoft.Compute/virtualMachines/vm-one",
            root.GetProperty("subject").GetString());
        Assert.Equal(
            "urn:herald:subscription:" + lower,
            root.GetProperty("source").GetString());
        Assert.Equal(
            "Microsoft.Compute/virtualMachines",
            root.GetProperty("data")
                .GetProperty("resourceType")
                .GetString());
    }

    [Fact]
    public void FeedKeepsTheCasingOfNamesAndTypesThatAzureSends()
    {
        EventGridBatchProcessor processor = new(
            new FixedTimeProvider(Now));
        string subject =
            $"/subscriptions/{SubscriptionId}/resourcegroups/RG-One/" +
            "providers/Microsoft.Web/serverfarms/ASP-One";

        EventGridBatchResult result = processor.Process(
            Encoding.UTF8.GetBytes(
                ActivityBatch(
                    "evt:names",
                    "Microsoft.Resources.ResourceWriteSuccess",
                    "Microsoft.Web/serverFarms/write",
                    "Succeeded",
                    subjectOverride: subject,
                    resourceGroupOverride: "rg-one",
                    resourceTypeOverride: "Microsoft.Web/serverFarms")));

        using JsonDocument document = JsonDocument.Parse(
            Assert.Single(result.QueueMessages));
        Assert.Equal(
            $"/subscriptions/{SubscriptionId}/resourceGroups/RG-One/" +
                "providers/Microsoft.Web/serverfarms/ASP-One",
            document.RootElement.GetProperty("subject").GetString());
        Assert.Equal(
            "Microsoft.Web/serverfarms",
            document.RootElement
                .GetProperty("data")
                .GetProperty("resourceType")
                .GetString());
    }

    [Theory]
    [InlineData("/subscriptions/{sub}/resourceGroups/rg-one", "not a canonical resource-group ARM ID")]
    [InlineData("/subscriptions/{sub}/resourcegroups/rg-one/providers/Microsoft.Compute", "not a canonical resource-group ARM ID")]
    [InlineData("/subscriptions/{sub}/resourcegroups/rg-one/providers/Microsoft.Storage/storageAccounts/st1/providers/Microsoft.Insights/diagnosticSettings/ds1", "unsupported provider path")]
    [InlineData("/subscriptions/{other}/resourcegroups/rg-one/providers/Microsoft.Compute/virtualMachines/vm-one", "topic and resource subscription differ")]
    [InlineData("/subscriptions/not-a-uuid/resourcegroups/rg-one/providers/Microsoft.Compute/virtualMachines/vm-one", "UUID")]
    [InlineData("subscriptions/{sub}/resourcegroups/rg-one/providers/Microsoft.Compute/virtualMachines/vm-one", "not a canonical resource-group ARM ID")]
    [InlineData("//subscriptions/{sub}/resourcegroups/rg-one/providers/Microsoft.Compute/virtualMachines/vm-one", "not a canonical resource-group ARM ID")]
    [InlineData("/subscriptions/{sub}/resourcegroups/rg-one/providers/Microsoft.Compute/virtualMachines/vm-one/", "not a canonical resource-group ARM ID")]
    public void FeedStillRefusesWhatIsNotOneResourceOfTheTopicSubscription(
        string template,
        string reason)
    {
        EventGridBatchProcessor processor = new(
            new FixedTimeProvider(Now));
        string subject = template
            .Replace("{sub}", SubscriptionId, StringComparison.Ordinal)
            .Replace("{other}", LetterSubscription, StringComparison.Ordinal);

        EventGridInputException error =
            Assert.Throws<EventGridInputException>(
                () => processor.Process(
                    Encoding.UTF8.GetBytes(
                        ActivityBatch(
                            "evt:refused",
                            "Microsoft.Resources.ResourceWriteSuccess",
                            "Microsoft.Compute/virtualMachines/write",
                            "Succeeded",
                            subjectOverride: subject))));

        Assert.Contains(reason, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ARefusedChangeIsAnsweredAsReceivedAndLoggedWithoutNames()
    {
        ListLogger<ResourceGroupEventGridFunction> logger = new();
        ResourceGroupEventGridFunction function = new(
            new EventGridBatchProcessor(new FixedTimeProvider(Now)),
            logger);
        string nested =
            $"/subscriptions/{SubscriptionId}/resourcegroups/rg-one/" +
            "providers/Microsoft.Storage/storageAccounts/private-name/" +
            "providers/Microsoft.Insights/diagnosticSettings/ds1";

        ResourceGroupEventGridOutput output = function.Run(
            EventOf(
                ActivityBatch(
                    "evt:refused",
                    "Microsoft.Resources.ResourceWriteSuccess",
                    "Microsoft.Insights/diagnosticSettings/write",
                    "Succeeded",
                    subjectOverride: nested)));

        Assert.Empty(output.QueueMessages);
        (LogLevel level, string message) = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Warning, level);
        Assert.Equal(
            "Rejected Event Grid input: The subject has an unsupported " +
                "provider path. (event evt:refused, event type " +
                "Microsoft.Resources.ResourceWriteSuccess, operation " +
                "Microsoft.Insights/diagnosticSettings/write, shape " +
                "/subscriptions/{subscription}/resourcegroups/{group}/" +
                "providers/Microsoft.Storage/storageAccounts/{name}/" +
                "providers/{name}/diagnosticSettings/{name})",
            message);
        Assert.DoesNotContain("private-name", message, StringComparison.Ordinal);
        Assert.DoesNotContain("rg-one", message, StringComparison.Ordinal);
        Assert.DoesNotContain(SubscriptionId, message, StringComparison.Ordinal);
    }

    [Fact]
    public void AnAcceptedChangeIsQueuedAndNothingIsLogged()
    {
        ListLogger<ResourceGroupEventGridFunction> logger = new();
        ResourceGroupEventGridFunction function = new(
            new EventGridBatchProcessor(new FixedTimeProvider(Now)),
            logger);

        ResourceGroupEventGridOutput output = function.Run(
            EventOf(
                ActivityBatch(
                    "evt:accepted",
                    "Microsoft.Resources.ResourceWriteSuccess",
                    "Microsoft.Compute/virtualMachines/write",
                    "Succeeded",
                    subjectOverride:
                        $"/subscriptions/{SubscriptionId}/resourcegroups/" +
                        "rg-one/providers/Microsoft.Compute/" +
                        "virtualMachines/vm-one")));

        Assert.Single(output.QueueMessages);
        Assert.Empty(logger.Entries);
    }

    [Fact]
    public void NoTextASenderChoseCanBendALogLine()
    {
        ListLogger<ResourceGroupEventGridFunction> logger = new();
        ResourceGroupEventGridFunction function = new(
            new EventGridBatchProcessor(new FixedTimeProvider(Now)),
            logger);
        string forged = "Failure (event x), operation y\r\nz" +
            new string('x', 100);

        ResourceGroupEventGridOutput output = function.Run(
            EventOf(
                ActivityBatch(
                    "evt:forged",
                    forged,
                    "Microsoft.Compute/virtualMachines/write\r\nsecond",
                    "Succeeded")));

        Assert.Empty(output.QueueMessages);
        string message = Assert.Single(logger.Entries).Message;
        Assert.DoesNotContain('\r', message);
        Assert.DoesNotContain('\n', message);
        Assert.Contains(
            "event type Failure _event x__ operation y??zxxx",
            message,
            StringComparison.Ordinal);
        Assert.DoesNotContain(new string('x', 40), message, StringComparison.Ordinal);
        Assert.Contains("virtualMachines/write??second", message, StringComparison.Ordinal);
        Assert.Equal(2, message.Split(" (event ").Length);
        Assert.Equal(1, message.Split(", operation ").Length - 1);
        Assert.True(message.Length < 900, message.Length.ToString());
    }

    [Theory]
    [InlineData("/subscriptions/{sub}resourcegroups/rg-one/providers/Microsoft.Compute/virtualMachines/vm-one")]
    [InlineData("/subscriptions/{sub}/resourcegroups/rg-one/Providers2/Microsoft.Compute/virtualMachines/vm-one")]
    [InlineData("subscriptions/{sub}/resourcegroups/rg-one/providers/Microsoft.Compute/virtualMachines/vm-one")]
    public void AnIdThatIsNotShapedLikeOneIsNotShownAtAll(string template)
    {
        ListLogger<ResourceGroupEventGridFunction> logger = new();
        ResourceGroupEventGridFunction function = new(
            new EventGridBatchProcessor(new FixedTimeProvider(Now)),
            logger);

        ResourceGroupEventGridOutput output = function.Run(
            EventOf(
                ActivityBatch(
                    "evt:malformed",
                    "Microsoft.Resources.ResourceWriteSuccess",
                    "Microsoft.Compute/virtualMachines/write",
                    "Succeeded",
                    subjectOverride: template.Replace(
                        "{sub}",
                        SubscriptionId,
                        StringComparison.Ordinal))));

        Assert.Empty(output.QueueMessages);
        string message = Assert.Single(logger.Entries).Message;
        Assert.EndsWith("shape unrecognized)", message, StringComparison.Ordinal);
        Assert.DoesNotContain("rg-one", message, StringComparison.Ordinal);
        Assert.DoesNotContain("vm-one", message, StringComparison.Ordinal);
        Assert.DoesNotContain(SubscriptionId, message, StringComparison.Ordinal);
    }

    [Fact]
    public void AnInvalidEventFromTheFutureIsRefusedAtOnceAndNeverRetried()
    {
        ListLogger<ResourceGroupEventGridFunction> logger = new();
        ResourceGroupEventGridFunction function = new(
            new EventGridBatchProcessor(
                new FixedTimeProvider(Now.AddHours(-2))),
            logger);

        ResourceGroupEventGridOutput output = function.Run(
            EventOf(
                ActivityBatch(
                    "evt:future-and-invalid",
                    "Microsoft.Resources.ResourceWriteSuccess",
                    "Microsoft.Compute/virtualMachines/write",
                    "Failed")));

        Assert.Empty(output.QueueMessages);
        Assert.Single(logger.Entries);
    }

    [Fact]
    public void AFaultIsStillAFailureSoAzureSendsTheChangeAgain()
    {
        ListLogger<ResourceGroupEventGridFunction> logger = new();
        string batch = ActivityBatch(
            "evt:fault",
            "Microsoft.Resources.ResourceWriteSuccess",
            "Microsoft.Compute/virtualMachines/write",
            "Succeeded");
        ResourceGroupEventGridFunction broken = new(
            new EventGridBatchProcessor(new ThrowingTimeProvider()),
            logger);
        ResourceGroupEventGridFunction behind = new(
            new EventGridBatchProcessor(
                new FixedTimeProvider(Now.AddHours(-2))),
            logger);

        Assert.Throws<InvalidOperationException>(
            () => broken.Run(EventOf(batch)));
        Assert.Throws<EventGridClockException>(
            () => behind.Run(EventOf(batch)));
        Assert.Empty(logger.Entries);
    }

    [Fact]
    public void RawQueueWrapsOneEventAndUsesExistingProcessor()
    {
        RawEventQueueFunction function = new(
            new EventGridBatchProcessor(
                new FixedTimeProvider(Now)));
        string rawEvent = JsonNode.Parse(
            ActivityBatch(
                "evt:queue",
                "Microsoft.Resources.ResourceWriteSuccess",
                "Microsoft.Compute/virtualMachines/write",
                "Succeeded"))!
            .AsArray()[0]!
            .ToJsonString();

        string canonical = Assert.Single(function.Run(rawEvent));

        using JsonDocument document = JsonDocument.Parse(canonical);
        Assert.Equal(
            "feed.resource.changed.v2",
            document.RootElement.GetProperty("type").GetString());
        Assert.Equal(
            "evt:queue",
            document.RootElement.GetProperty("id").GetString());
    }

    [Fact]
    public void RawQueueRejectsAJsonArrayMessage()
    {
        RawEventQueueFunction function = new(
            new EventGridBatchProcessor(
                new FixedTimeProvider(Now)));

        Assert.Throws<EventGridInputException>(
            () => function.Run(
                ActivityBatch(
                    "evt:array",
                    "Microsoft.Resources.ResourceWriteSuccess",
                    "Microsoft.Compute/virtualMachines/write",
                    "Succeeded")));
    }

    [Fact]
    public void FeedEmitsSubscriptionConnectedControlEvent()
    {
        EventGridBatchProcessor processor = new(
            new FixedTimeProvider(Now),
            connectionGeneration: 7);
        string json = JsonSerializer.Serialize(
            new[]
            {
                new
                {
                    id = "validation-one",
                    topic = "/subscriptions/" + SubscriptionId,
                    subject = string.Empty,
                    eventType =
                        "Microsoft.EventGrid." +
                        "SubscriptionValidationEvent",
                    eventTime = "2026-01-02T11:59:00Z",
                    data = new
                    {
                        validationCode = "validation-code",
                        validationUrl = "https://example.invalid/validate",
                    },
                    dataVersion = string.Empty,
                    metadataVersion = "1",
                },
            });

        EventGridBatchResult result = processor.Process(
            Encoding.UTF8.GetBytes(json));

        Assert.Equal(System.Net.HttpStatusCode.OK, result.StatusCode);
        Assert.Contains(
            "\"validationResponse\":\"validation-code\"",
            result.ResponseJson,
            StringComparison.Ordinal);
        string canonical = Assert.Single(result.QueueMessages);
        using JsonDocument document = JsonDocument.Parse(canonical);
        Assert.Equal(
            "feed.subscription.connected.v2",
            document.RootElement.GetProperty("type").GetString());
        Assert.Equal(
            7,
            document.RootElement
                .GetProperty("data")
                .GetProperty("connectionGeneration")
                .GetInt32());
        Assert.False(
            document.RootElement.TryGetProperty(
                "subject",
                out _));
    }

    [Fact]
    public void SanitizerDropsBoundedUnknownFieldsAndFailsClosed()
    {
        CanonicalEventSanitizer sanitizer = new();
        EventGridBatchProcessor processor = new(
            new FixedTimeProvider(Now));
        string canonical = Assert.Single(
            processor.Process(
                Encoding.UTF8.GetBytes(
                    ActivityBatch(
                        "evt:sanitize",
                        "Microsoft.Resources.ResourceWriteSuccess",
                        "Microsoft.Compute/virtualMachines/write",
                        "Succeeded")))
                .QueueMessages);
        JsonObject withExtensions =
            JsonNode.Parse(canonical)!.AsObject();
        for (int index = 0; index < 8; index++)
        {
            withExtensions["extension" + index] = new JsonObject
            {
                ["bounded"] = true,
            };
            withExtensions["data"]!.AsObject()["unknown" + index] =
                new JsonArray(index, "value");
        }

        string sanitized = sanitizer.Sanitize(
            withExtensions.ToJsonString());

        Assert.Equal(canonical, sanitized);
        withExtensions["data"]!.AsObject()["unknown9"] = "too-many";
        Exception error = Assert.ThrowsAny<Exception>(
            () => sanitizer.Sanitize(
                withExtensions.ToJsonString()));
        Assert.Contains(
            "too many extension fields",
            error.Message,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task ArchiveStoresCanonicalInputAndReturnsItForFanout()
    {
        InMemoryArchiveStore archive = new();
        ArchiveEventProcessor processor = new(archive);
        string canonical = CreateCanonicalWrite(
            "evt:archive",
            ResourceId,
            Now);

        string fanout = await processor.ArchiveAsync(
            canonical,
            CancellationToken.None);

        Assert.Equal(
            canonical,
            Assert.Single(archive.Stored));
        Assert.Equal(canonical, fanout);
    }

    [Fact]
    public async Task ArchiveDoesNotReturnFanoutWhenPersistenceFails()
    {
        ArchiveEventProcessor processor = new(
            new FailingArchiveStore());
        string canonical = CreateCanonicalWrite(
            "evt:failure",
            ResourceId,
            Now);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => processor.ArchiveAsync(
                canonical,
                CancellationToken.None));
    }

    [Fact]
    public async Task ReplayPublishesOnlyRegistryScopedWindow()
    {
        FixedTimeProvider clock = new(Now);
        InMemoryRegistryStore registry = new(
            CreateRegistryJson());
        InMemoryArchiveStore archive = new();
        archive.Window.Add(
            CreateCanonicalWrite("evt:allowed", ResourceId, Now.AddHours(-1)));
        archive.Window.Add(
            CreateCanonicalWrite(
                "evt:other-group",
                ResourceId.Replace(
                    "/rg-one/",
                    "/rg-other/",
                    StringComparison.Ordinal),
                Now.AddHours(-1)));
        InMemoryReplayPublisher publisher = new();
        ReplayProcessor processor = new(
            registry,
            archive,
            publisher,
            clock);

        ReplayExecutionResult result = await processor.ReplayAsync(
            CreateReplayJson(
                eventTypes: ["feed.resource.changed.v2"]),
            CancellationToken.None);

        Assert.Equal(1, result.EventCount);
        PublishedReplay published = Assert.Single(publisher.Published);
        Assert.Equal("storage_queue", published.Destination.Type);
        using JsonDocument document = JsonDocument.Parse(
            published.CanonicalEvent);
        Assert.Equal(
            "evt:allowed",
            document.RootElement.GetProperty("id").GetString());
    }

    [Fact]
    public async Task ReplayRejectsScopeOrLimitEscalationBeforePublish()
    {
        InMemoryRegistryStore registry = new(
            CreateRegistryJson());
        InMemoryArchiveStore archive = new();
        InMemoryReplayPublisher publisher = new();
        ReplayProcessor processor = new(
            registry,
            archive,
            publisher,
            new FixedTimeProvider(Now));
        string outsideGrant = CreateReplayJson(
            resourceGroups: ["rg-outside"],
            eventTypes: ["feed.resource.changed.v2"]);

        await Assert.ThrowsAsync<ReplayAuthorizationException>(
            () => processor.ReplayAsync(
                outsideGrant,
                CancellationToken.None));
        Assert.Empty(publisher.Published);
    }

    [Fact]
    public void GeneratedMetadataDeclaresRawQueueAndAugurFanout()
    {
        JsonElement feed = LoadFunctionMetadata("FeedController");
        JsonElement eventGrid = FindFunction(
            feed,
            "ResourceGroupEventGrid");
        Assert.Contains(
            eventGrid.GetProperty("bindings").EnumerateArray(),
            binding =>
                binding.GetProperty("type").GetString() ==
                    "eventGridTrigger" &&
                binding.GetProperty("direction").GetString() == "In");
        AssertBinding(
            eventGrid,
            "queue",
            "Out",
            EventGridBatchProcessor.QueueName,
            "AzureWebJobsStorage");

        JsonElement raw = FindFunction(feed, "IngestRawEventQueue");
        AssertBinding(
            raw,
            "queueTrigger",
            "In",
            RawEventQueueFunction.QueueName,
            "AzureWebJobsStorage");
        AssertBinding(
            raw,
            "queue",
            "Out",
            EventGridBatchProcessor.QueueName,
            "AzureWebJobsStorage");

        JsonElement archive = LoadFunctionMetadata("Archive");
        JsonElement archived = FindFunction(
            archive,
            "ArchiveCanonicalEvent");
        AssertBinding(
            archived,
            "queue",
            "Out",
            ArchiveQueueFunction.AugurQueueName,
            "AugurStorage");
        Assert.Equal(
            1,
            archived
                .GetProperty("bindings")
                .EnumerateArray()
                .Count(binding =>
                    binding.GetProperty("direction").GetString() ==
                        "Out" &&
                    binding.GetProperty("type").GetString() == "queue"));
    }

    private static string ActivityBatch(
        string id,
        string eventType,
        string operationName,
        string status,
        string? subjectOverride = null,
        string? resourceGroupOverride = null,
        string? resourceTypeOverride = null,
        string? dataSubscriptionOverride = null,
        string? topicOverride = null)
    {
        string subject = subjectOverride ?? ResourceId;
        return JsonSerializer.Serialize(
            new[]
            {
                new
                {
                    id,
                    topic = topicOverride ?? "/subscriptions/" + SubscriptionId,
                    subject,
                    eventType,
                    eventTime = "2026-01-02T11:00:00Z",
                    data = new
                    {
                        authorization = new
                        {
                            action =
                                "Microsoft.Compute/virtualMachines/write",
                            scope = subject,
                        },
                        claims = new
                        {
                            tenant = "discard-me",
                        },
                        caller = "discard-me",
                        correlationId = "correlation-one",
                        resourceProvider = "Microsoft.Compute",
                        resourceUri = subject,
                        operationName,
                        status,
                        subscriptionId =
                            dataSubscriptionOverride ?? SubscriptionId,
                        tenantId =
                            string.Join(
                                '-',
                                "22222222",
                                "2222",
                                "4222",
                                "8222",
                                "222222222222"),
                        resourceGroupName =
                            resourceGroupOverride ?? "rg-one",
                        resourceType =
                            resourceTypeOverride ??
                                "Microsoft.Compute/virtualMachines",
                        untrusted = new
                        {
                            mustNotSurvive = true,
                        },
                    },
                    dataVersion = "1",
                    metadataVersion = "1",
                },
            });
    }

    private static string CreateCanonicalWrite(
        string id,
        string subject,
        DateTimeOffset observedAt)
    {
        EventGridBatchProcessor processor = new(
            new FixedTimeProvider(observedAt));
        JsonObject envelope = JsonNode.Parse(
            ActivityBatch(
                id,
                "Microsoft.Resources.ResourceWriteSuccess",
                "Microsoft.Compute/virtualMachines/write",
                "Succeeded"))!
            .AsArray()[0]!
            .AsObject();
        envelope["subject"] = subject;
        envelope["data"]!.AsObject()["resourceUri"] = subject;
        if (subject.Contains("/rg-other/", StringComparison.Ordinal))
        {
            envelope["data"]!.AsObject()["resourceGroupName"] =
                "rg-other";
        }

        envelope["eventTime"] =
            observedAt.AddHours(-1).ToString(
                "yyyy-MM-dd'T'HH:mm:ss'Z'",
                System.Globalization.CultureInfo.InvariantCulture);
        return Assert.Single(
            processor.Process(
                Encoding.UTF8.GetBytes(
                    JsonSerializer.Serialize(
                        new[]
                        {
                            envelope,
                        })))
                .QueueMessages);
    }

    private static string CreateRegistryJson()
    {
        return JsonSerializer.Serialize(
            new
            {
                schemaVersion = 1,
                entryId = "entry-one",
                consumerId = "consumer-one",
                revision = 1,
                reviewedAt = Now.AddDays(-1).ToString(
                    "yyyy-MM-dd'T'HH:mm:ss'Z'",
                    System.Globalization.CultureInfo.InvariantCulture),
                reviewExpiresAt = Now.AddDays(30).ToString(
                    "yyyy-MM-dd'T'HH:mm:ss'Z'",
                    System.Globalization.CultureInfo.InvariantCulture),
                scope = new
                {
                    subscriptionId = SubscriptionId,
                    resourceGroups = new[] { "rg-one" },
                    resourceTypes =
                        new[] { "Microsoft.Compute/virtualMachines" },
                    operations = new[] { "write", "delete" },
                    eventTypes = new[]
                    {
                        "feed.resource.changed.v2",
                        "feed.resource.deleted.v2",
                    },
                },
                destination = new
                {
                    type = "storage_queue",
                    resourceId =
                        $"/subscriptions/{SubscriptionId}/resourceGroups/" +
                        "rg-one/providers/Microsoft.Storage/storageAccounts/" +
                        "storage123/queueServices/default/queues/replay",
                },
                deliveryIdentityRef = "runtime-identity",
                retry = new
                {
                    maxAttempts = 2,
                    initialBackoffSeconds = 1,
                },
                enabled = true,
            });
    }

    private static string CreateReplayJson(
        string[]? resourceGroups = null,
        string[]? eventTypes = null)
    {
        return JsonSerializer.Serialize(
            new
            {
                schemaVersion = 1,
                command = "replay",
                replayId = "replay-one",
                consumerId = "consumer-one",
                registryEntryId = "entry-one",
                registryRevision = 1,
                requestedBy = "command:test-one",
                requestedAt = Now.ToString(
                    "yyyy-MM-dd'T'HH:mm:ss'Z'",
                    System.Globalization.CultureInfo.InvariantCulture),
                fromInclusive = Now.AddHours(-2).ToString(
                    "yyyy-MM-dd'T'HH:mm:ss'Z'",
                    System.Globalization.CultureInfo.InvariantCulture),
                toExclusive = Now.ToString(
                    "yyyy-MM-dd'T'HH:mm:ss'Z'",
                    System.Globalization.CultureInfo.InvariantCulture),
                scope = new
                {
                    subscriptionId = SubscriptionId,
                    resourceGroups =
                        resourceGroups ?? ["rg-one"],
                    resourceTypes =
                        new[] { "Microsoft.Compute/virtualMachines" },
                    eventTypes =
                        eventTypes ?? ["feed.resource.changed.v2"],
                },
            });
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow)
        : TimeProvider
    {
        public override DateTimeOffset GetUtcNow()
        {
            return utcNow;
        }
    }

    private sealed class ThrowingTimeProvider : TimeProvider
    {
        public override DateTimeOffset GetUtcNow()
        {
            throw new InvalidOperationException("The clock failed.");
        }
    }

    private sealed class ListLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull
        {
            return null;
        }

        public bool IsEnabled(LogLevel logLevel)
        {
            return true;
        }

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Entries.Add((logLevel, formatter(state, exception)));
        }
    }

    private static EventGridEvent EventOf(string batch)
    {
        using JsonDocument document = JsonDocument.Parse(batch);
        JsonElement item = document.RootElement[0];
        return new EventGridEvent(
            item.GetProperty("subject").GetString()!,
            item.GetProperty("eventType").GetString()!,
            item.GetProperty("dataVersion").GetString()!,
            BinaryData.FromString(item.GetProperty("data").GetRawText()))
        {
            Id = item.GetProperty("id").GetString()!,
            Topic = item.GetProperty("topic").GetString()!,
            EventTime = DateTimeOffset.Parse(
                item.GetProperty("eventTime").GetString()!,
                System.Globalization.CultureInfo.InvariantCulture),
        };
    }

    private sealed class InMemoryArchiveStore : ICanonicalArchiveStore
    {
        public List<string> Stored { get; } = [];

        public List<string> Window { get; } = [];

        public Task StoreAsync(
            string canonicalEvent,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Stored.Add(canonicalEvent);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<string>> ReadWindowAsync(
            DateTimeOffset fromInclusive,
            DateTimeOffset toExclusive,
            int maximumEvents,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult<IReadOnlyList<string>>(
                Window.ToArray());
        }
    }

    private sealed class FailingArchiveStore : ICanonicalArchiveStore
    {
        public Task StoreAsync(
            string canonicalEvent,
            CancellationToken cancellationToken)
        {
            throw new InvalidOperationException("storage failed");
        }

        public Task<IReadOnlyList<string>> ReadWindowAsync(
            DateTimeOffset fromInclusive,
            DateTimeOffset toExclusive,
            int maximumEvents,
            CancellationToken cancellationToken)
        {
            throw new NotSupportedException();
        }
    }

    private sealed class InMemoryRegistryStore(string json)
        : IRegistryStore
    {
        public Task<string> ReadAsync(
            string registryEntryId,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Assert.Equal("entry-one", registryEntryId);
            return Task.FromResult(json);
        }
    }

    private sealed class InMemoryReplayPublisher : IReplayPublisher
    {
        public List<PublishedReplay> Published { get; } = [];

        public Task PublishAsync(
            ReplayDestination destination,
            ReplayRetryPolicy retry,
            string canonicalEvent,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Published.Add(
                new PublishedReplay(
                    destination,
                    retry,
                    canonicalEvent));
            return Task.CompletedTask;
        }
    }

    private sealed record PublishedReplay(
        ReplayDestination Destination,
        ReplayRetryPolicy Retry,
        string CanonicalEvent);

    private static JsonElement LoadFunctionMetadata(string project)
    {
        DirectoryInfo directory = new(
            AppContext.BaseDirectory.TrimEnd(
                Path.DirectorySeparatorChar,
                Path.AltDirectorySeparatorChar));
        DirectoryInfo? root = directory;
        while (
            root is not null &&
            !File.Exists(Path.Combine(root.FullName, "Herald.slnx")))
        {
            root = root.Parent;
        }

        DirectoryInfo repositoryRoot = root ??
            throw new InvalidOperationException(
                "The repository root could not be located.");
        string configuration = directory.Parent?.Name ?? "Release";
        string path = Path.Combine(
            repositoryRoot.FullName,
            "src",
            project,
            "bin",
            configuration,
            "net10.0",
            "functions.metadata");
        Assert.True(
            File.Exists(path),
            $"Functions metadata was not generated at {path}.");
        using JsonDocument document = JsonDocument.Parse(
            File.ReadAllBytes(path));
        return document.RootElement.Clone();
    }

    private static JsonElement FindFunction(
        JsonElement metadata,
        string name)
    {
        return metadata
            .EnumerateArray()
            .Single(function =>
                function.GetProperty("name").GetString() == name);
    }

    private static void AssertBinding(
        JsonElement function,
        string type,
        string direction,
        string queueName,
        string connection)
    {
        JsonElement binding = function
            .GetProperty("bindings")
            .EnumerateArray()
            .Single(candidate =>
                candidate.GetProperty("type").GetString() == type &&
                candidate.GetProperty("direction").GetString() ==
                    direction);
        Assert.Equal(queueName, binding.GetProperty("queueName").GetString());
        Assert.Equal(connection, binding.GetProperty("connection").GetString());
    }
}
