using System.Net;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Logging;

namespace Herald.FeedController;

public sealed class EventGridIntakeFunction(
    EventGridBatchProcessor processor,
    ILogger<EventGridIntakeFunction> logger)
{
    [Function("EventGridIntake")]
    public async Task<EventGridIntakeOutput> RunAsync(
        [HttpTrigger(
            AuthorizationLevel.Function,
            "post",
            Route = "event-grid/intake")]
        HttpRequestData request,
        CancellationToken cancellationToken)
    {
        try
        {
            byte[] body = await ReadBoundedAsync(
                request.Body,
                cancellationToken);
            EventGridBatchResult result = processor.Process(body);
            HttpResponseData response = request.CreateResponse(
                result.StatusCode);
            response.Headers.Add("Content-Type", "application/json");
            response.Headers.Add("Cache-Control", "no-store");
            await response.WriteStringAsync(
                result.ResponseJson,
                cancellationToken);
            return new EventGridIntakeOutput
            {
                HttpResponse = response,
                QueueMessages = result.QueueMessages.ToArray(),
            };
        }
        catch (EventGridPayloadTooLargeException)
        {
            return ErrorOutput(
                request,
                HttpStatusCode.RequestEntityTooLarge,
                "The request body is too large.");
        }
        catch (EventGridInputException error)
        {
            logger.LogWarning(
                "Rejected Event Grid input: {Reason}",
                error.Message);
            return ErrorOutput(
                request,
                HttpStatusCode.BadRequest,
                "The Event Grid request is invalid.");
        }
    }

    private static async Task<byte[]> ReadBoundedAsync(
        Stream body,
        CancellationToken cancellationToken)
    {
        using MemoryStream buffer = new();
        byte[] chunk = new byte[8192];
        int total = 0;
        while (true)
        {
            int read = await body.ReadAsync(
                chunk.AsMemory(),
                cancellationToken);
            if (read == 0)
            {
                return buffer.ToArray();
            }

            total += read;
            if (total > EventGridBatchProcessor.MaxBodyBytes)
            {
                throw new EventGridPayloadTooLargeException();
            }

            await buffer.WriteAsync(
                chunk.AsMemory(0, read),
                cancellationToken);
        }
    }

    private static EventGridIntakeOutput ErrorOutput(
        HttpRequestData request,
        HttpStatusCode status,
        string message)
    {
        HttpResponseData response = request.CreateResponse(status);
        response.Headers.Add("Content-Type", "application/json");
        response.Headers.Add("Cache-Control", "no-store");
        response.WriteString(
            System.Text.Json.JsonSerializer.Serialize(
                new
                {
                    error = message,
                }));
        return new EventGridIntakeOutput
        {
            HttpResponse = response,
            QueueMessages = [],
        };
    }
}

public sealed class EventGridIntakeOutput
{
    [HttpResult]
    public required HttpResponseData HttpResponse { get; init; }

    [QueueOutput(
        EventGridBatchProcessor.QueueName,
        Connection = "AzureWebJobsStorage")]
    public required string[] QueueMessages { get; init; }
}

internal sealed class EventGridPayloadTooLargeException : Exception;
