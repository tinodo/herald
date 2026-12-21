using System.Globalization;
using System.Text.Json;
using Azure.Messaging.EventGrid;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Logging;

namespace Herald.FeedController;

public sealed class ResourceGroupEventGridFunction(
    EventGridBatchProcessor processor,
    ILogger<ResourceGroupEventGridFunction> logger)
{
    [Function("ResourceGroupEventGrid")]
    public ResourceGroupEventGridOutput Run(
        [EventGridTrigger] EventGridEvent eventGridEvent)
    {
        using JsonDocument data = JsonDocument.Parse(eventGridEvent.Data);
        byte[] body = JsonSerializer.SerializeToUtf8Bytes(
            new[]
            {
                new
                {
                    id = eventGridEvent.Id,
                    topic = eventGridEvent.Topic,
                    subject = eventGridEvent.Subject,
                    eventType = eventGridEvent.EventType,
                    eventTime = eventGridEvent.EventTime.UtcDateTime.ToString(
                        "O",
                        CultureInfo.InvariantCulture),
                    data = data.RootElement.Clone(),
                    dataVersion = eventGridEvent.DataVersion,
                },
            });
        try
        {
            EventGridBatchResult result = processor.Process(body);
            return new ResourceGroupEventGridOutput
            {
                QueueMessages = result.QueueMessages.ToArray(),
            };
        }
        catch (EventGridInputException error)
        {
            // A change that Herald refuses on purpose is an answer, not a
            // fault. Failing the run would make Azure send the same change
            // again, and again, and then forget it.
            logger.LogWarning(
                "Rejected Event Grid input: {Reason} (event {EventId}, " +
                "event type {EventType}, operation {Operation}, " +
                "shape {Shape})",
                RefusalDescription.Text(error.Message, 200),
                RefusalDescription.Text(eventGridEvent.Id, 64),
                RefusalDescription.Text(eventGridEvent.EventType, 64),
                RefusalDescription.Operation(data.RootElement),
                RefusalDescription.Shape(eventGridEvent.Subject));
            return new ResourceGroupEventGridOutput
            {
                QueueMessages = [],
            };
        }
    }
}

public sealed class ResourceGroupEventGridOutput
{
    [QueueOutput(
        EventGridBatchProcessor.QueueName,
        Connection = "AzureWebJobsStorage")]
    public required string[] QueueMessages { get; init; }
}
