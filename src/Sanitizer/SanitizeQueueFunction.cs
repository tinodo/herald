using Herald.Runtime.Contracts;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Logging;

namespace Herald.Sanitizer;

public sealed class SanitizeQueueFunction(
    CanonicalEventSanitizer sanitizer,
    ILogger<SanitizeQueueFunction> logger)
{
    public const string InputQueueName = "herald-ingest";
    public const string OutputQueueName = "herald-canonical";

    [Function("SanitizeCanonicalEvent")]
    [QueueOutput(
        OutputQueueName,
        Connection = "AzureWebJobsStorage")]
    public string Run(
        [QueueTrigger(
            InputQueueName,
            Connection = "AzureWebJobsStorage")]
        string untrustedEvent)
    {
        try
        {
            return sanitizer.Sanitize(untrustedEvent);
        }
        catch (CanonicalContractException error)
        {
            logger.LogWarning(
                "Rejected queued event: {Reason}",
                error.Message);
            throw;
        }
    }
}
