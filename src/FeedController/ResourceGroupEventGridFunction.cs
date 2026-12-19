using System.Globalization;
using System.Text.Json;
using Azure.Messaging.EventGrid;
using Microsoft.Azure.Functions.Worker;

namespace Herald.FeedController;

public sealed class ResourceGroupEventGridFunction(
    EventGridBatchProcessor processor)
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
        EventGridBatchResult result = processor.Process(body);
        return new ResourceGroupEventGridOutput
        {
            QueueMessages = result.QueueMessages.ToArray(),
        };
    }
}

public sealed class ResourceGroupEventGridOutput
{
    [QueueOutput(
        EventGridBatchProcessor.QueueName,
        Connection = "AzureWebJobsStorage")]
    public required string[] QueueMessages { get; init; }
}
