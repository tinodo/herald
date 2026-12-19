using System.Text;
using System.Text.Json;
using Herald.Runtime.Contracts;
using Microsoft.Azure.Functions.Worker;

namespace Herald.FeedController;

public sealed class RawEventQueueFunction(
    EventGridBatchProcessor processor)
{
    public const string QueueName = "raw-events";

    [Function("IngestRawEventQueue")]
    [QueueOutput(
        EventGridBatchProcessor.QueueName,
        Connection = "AzureWebJobsStorage")]
    public string[] Run(
        [QueueTrigger(
            QueueName,
            Connection = "AzureWebJobsStorage")]
        string rawEvent)
    {
        string batch = WrapSingleEvent(rawEvent);
        EventGridBatchResult result = processor.Process(
            Encoding.UTF8.GetBytes(batch));
        return result.QueueMessages.ToArray();
    }

    public static string WrapSingleEvent(string rawEvent)
    {
        if (
            string.IsNullOrWhiteSpace(rawEvent) ||
            Encoding.UTF8.GetByteCount(rawEvent) >
                CanonicalEventJson.MaxEventBytes)
        {
            throw new EventGridInputException(
                "The raw Event Grid event is missing or exceeds 64 KiB.");
        }

        try
        {
            using JsonDocument document = JsonGuard.Parse(rawEvent);
            if (document.RootElement.ValueKind !=
                System.Text.Json.JsonValueKind.Object)
            {
                throw new EventGridInputException(
                    "A raw-event queue message must contain one Event " +
                    "Grid object.");
            }

            return "[" + document.RootElement.GetRawText() + "]";
        }
        catch (CanonicalContractException error)
        {
            throw new EventGridInputException(error.Message);
        }
    }
}
