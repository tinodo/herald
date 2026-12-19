using System.Net;
using System.Text;
using System.Text.Json;
using Herald.Runtime.Contracts;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Logging;

namespace Herald.Archive;

public sealed class ArchiveQueueFunction(
    ArchiveEventProcessor processor,
    ILogger<ArchiveQueueFunction> logger)
{
    public const string QueueName = "herald-canonical";
    public const string AugurQueueName = "herald-events";

    [Function("ArchiveCanonicalEvent")]
    [QueueOutput(
        AugurQueueName,
        Connection = "AugurStorage")]
    public async Task<string> RunAsync(
        [QueueTrigger(
            QueueName,
            Connection = "AzureWebJobsStorage")]
        string canonicalEvent,
        CancellationToken cancellationToken)
    {
        try
        {
            return await processor.ArchiveAsync(
                canonicalEvent,
                cancellationToken);
        }
        catch (CanonicalContractException error)
        {
            logger.LogWarning(
                "Rejected archive event: {Reason}",
                error.Message);
            throw;
        }
    }
}

public sealed class ReplayHttpFunction(
    ReplayProcessor processor,
    ILogger<ReplayHttpFunction> logger)
{
    private const int MaxBodyBytes = 64 * 1024;

    [Function("Replay")]
    public async Task<HttpResponseData> RunAsync(
        [HttpTrigger(
            AuthorizationLevel.Function,
            "post",
            Route = "replay")]
        HttpRequestData request,
        CancellationToken cancellationToken)
    {
        try
        {
            string command = await ReadBoundedAsync(
                request.Body,
                cancellationToken);
            ReplayExecutionResult result = await processor.ReplayAsync(
                command,
                cancellationToken);
            HttpResponseData response = request.CreateResponse(
                HttpStatusCode.OK);
            response.Headers.Add("Content-Type", "application/json");
            response.Headers.Add("Cache-Control", "no-store");
            await response.WriteStringAsync(
                JsonSerializer.Serialize(
                    new
                    {
                        replayId = result.ReplayId,
                        consumerId = result.ConsumerId,
                        eventCount = result.EventCount,
                    }),
                cancellationToken);
            return response;
        }
        catch (ReplayAuthorizationException error)
        {
            logger.LogWarning(
                "Rejected replay command: {Reason}",
                error.Message);
            return await ErrorAsync(
                request,
                HttpStatusCode.Forbidden,
                "The replay command is not authorized.",
                cancellationToken);
        }
        catch (CanonicalContractException error)
        {
            logger.LogWarning(
                "Rejected malformed replay command: {Reason}",
                error.Message);
            return await ErrorAsync(
                request,
                HttpStatusCode.BadRequest,
                "The replay command is malformed.",
                cancellationToken);
        }
    }

    private static async Task<string> ReadBoundedAsync(
        Stream body,
        CancellationToken cancellationToken)
    {
        using MemoryStream buffer = new();
        byte[] chunk = new byte[8192];
        int count = 0;
        while (true)
        {
            int read = await body.ReadAsync(
                chunk.AsMemory(),
                cancellationToken);
            if (read == 0)
            {
                break;
            }

            count += read;
            if (count > MaxBodyBytes)
            {
                throw new ReplayAuthorizationException(
                    "The replay body exceeds 64 KiB.");
            }

            await buffer.WriteAsync(
                chunk.AsMemory(0, read),
                cancellationToken);
        }

        try
        {
            return new UTF8Encoding(
                encoderShouldEmitUTF8Identifier: false,
                throwOnInvalidBytes: true).GetString(buffer.ToArray());
        }
        catch (DecoderFallbackException)
        {
            throw new ReplayAuthorizationException(
                "The replay body is not UTF-8.");
        }
    }

    private static async Task<HttpResponseData> ErrorAsync(
        HttpRequestData request,
        HttpStatusCode status,
        string message,
        CancellationToken cancellationToken)
    {
        HttpResponseData response = request.CreateResponse(status);
        response.Headers.Add("Content-Type", "application/json");
        response.Headers.Add("Cache-Control", "no-store");
        await response.WriteStringAsync(
            JsonSerializer.Serialize(
                new
                {
                    error = message,
                }),
            cancellationToken);
        return response;
    }
}
