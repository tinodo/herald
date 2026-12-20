using System.Net;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;

namespace Herald.OperatorConsole;

public sealed record SnapshotEnvelope(
    DateTimeOffset GeneratedAt,
    string? SignedInAs,
    QueueSection Queues,
    FeedSection Feed,
    RegistrySection Registry,
    ConsoleLinks Links);

public sealed class ConsoleStaticFunction
{
    [Function("console-static")]
    public async Task<HttpResponseData> Run(
        [HttpTrigger(
            AuthorizationLevel.Anonymous,
            "get",
            Route = "{*path}")]
        HttpRequestData request,
        string? path,
        CancellationToken cancellationToken)
    {
        if (string.Equals(
            path,
            "favicon.ico",
            StringComparison.Ordinal))
        {
            return ConsoleResponses.Status(
                request,
                HttpStatusCode.NoContent);
        }

        if (!ConsoleAssets.TryGet(
            path,
            out string contentType,
            out byte[] content))
        {
            return ConsoleResponses.Status(
                request,
                HttpStatusCode.NotFound);
        }

        return await ConsoleResponses.BytesAsync(
            request,
            HttpStatusCode.OK,
            contentType,
            content,
            cancellationToken);
    }
}

public sealed class ConsoleApiFunctions(ConsoleService service)
{
    [Function("console-snapshot")]
    public async Task<HttpResponseData> Snapshot(
        [HttpTrigger(
            AuthorizationLevel.Anonymous,
            "get",
            Route = "api/snapshot")]
        HttpRequestData request,
        CancellationToken cancellationToken)
    {
        ConsoleSnapshot snapshot =
            await service.GetSnapshotAsync(cancellationToken);
        return await ConsoleResponses.JsonAsync(
            request,
            HttpStatusCode.OK,
            new SnapshotEnvelope(
                snapshot.GeneratedAt,
                SignedInName(request),
                snapshot.Queues,
                snapshot.Feed,
                snapshot.Registry,
                snapshot.Links),
            cancellationToken);
    }

    private static string? SignedInName(HttpRequestData request)
    {
        if (!request.Headers.TryGetValues(
                "x-ms-client-principal-name",
                out IEnumerable<string>? values))
        {
            return null;
        }

        string? name = values.FirstOrDefault();
        return string.IsNullOrWhiteSpace(name)
            ? null
            : name.Length > 200 ? name[..200] : name;
    }
}
