using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace Herald.OperatorConsole;

public sealed record BlobEntry(
    string Name,
    DateTimeOffset LastModified,
    long Length);

public interface IBearerTokenSource
{
    ValueTask<string> GetTokenAsync(CancellationToken cancellationToken);
}

public interface IStorageReader
{
    IAsyncEnumerable<BlobEntry> ListBlobsAsync(
        string container,
        string prefix,
        CancellationToken cancellationToken);

    Task<byte[]?> ReadBlobAsync(
        string container,
        string name,
        int maximumBytes,
        CancellationToken cancellationToken);

    Task<int?> GetQueueDepthAsync(
        string queue,
        CancellationToken cancellationToken);
}

public static class StorageEndpoints
{
    public static Uri Parse(string? value, string service)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out Uri? uri)
            || uri.Scheme != Uri.UriSchemeHttps
            || !string.IsNullOrEmpty(uri.UserInfo)
            || !uri.IsDefaultPort
            || !IsPermittedHost(uri.Host, service)
            || uri.AbsolutePath != "/"
            || !string.IsNullOrEmpty(uri.Query)
            || !string.IsNullOrEmpty(uri.Fragment))
        {
            throw new InvalidOperationException(
                $"A canonical HTTPS {service} service endpoint is required.");
        }

        return uri;
    }

    private static bool IsPermittedHost(string host, string service)
    {
        return host.EndsWith(
                $".{service}.core.windows.net",
                StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(
                $".{service}.core.usgovcloudapi.net",
                StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(
                $".{service}.core.chinacloudapi.cn",
                StringComparison.OrdinalIgnoreCase);
    }
}

// Reads Azure Storage over its REST interface with the console's managed
// identity, the same way the Archive worker does, so the console needs no
// Azure SDK package. Every response is size-bounded and redirects are never
// followed, so the bearer token cannot be sent anywhere else.
public sealed class HttpStorageReader(
    HttpClient httpClient,
    IBearerTokenSource tokens,
    Uri blobService,
    Uri queueService) : IStorageReader
{
    private const string ApiVersion = "2023-11-03";
    private const int MaximumListBytes = 8 * 1024 * 1024;
    private const int MaximumPages = 512;

    private static readonly Regex ResourceName = new(
        "^(?=.{3,63}$)[a-z0-9](?!.*--)[a-z0-9-]*[a-z0-9]$",
        RegexOptions.CultureInvariant);

    private static readonly Regex BlobPath = new(
        "^[A-Za-z0-9][A-Za-z0-9._/-]{0,511}$",
        RegexOptions.CultureInvariant);

    private static readonly Regex PrefixPath = new(
        "^[A-Za-z0-9._/-]{1,512}$",
        RegexOptions.CultureInvariant);

    public async IAsyncEnumerable<BlobEntry> ListBlobsAsync(
        string container,
        string prefix,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        RequireName(container);
        if (!PrefixPath.IsMatch(prefix) || prefix.Contains("..", StringComparison.Ordinal))
        {
            throw new ArgumentException("The blob prefix is invalid.", nameof(prefix));
        }

        string? marker = null;
        for (int page = 0; page < MaximumPages; page++)
        {
            string query =
                "restype=container&comp=list&maxresults=5000&prefix=" +
                Uri.EscapeDataString(prefix) +
                (marker is null
                    ? string.Empty
                    : "&marker=" + Uri.EscapeDataString(marker));
            using HttpRequestMessage request = await CreateRequestAsync(
                BuildUri(blobService, container, null, query),
                cancellationToken);
            using HttpResponseMessage response =
                await httpClient.SendAsync(
                    request,
                    HttpCompletionOption.ResponseHeadersRead,
                    cancellationToken);
            EnsureSuccess(response, "Blob listing");
            byte[] body = await ReadBoundedAsync(
                response,
                MaximumListBytes,
                cancellationToken);
            (IReadOnlyList<BlobEntry> entries, string? next) =
                ParseListing(body, prefix);
            foreach (BlobEntry entry in entries)
            {
                yield return entry;
            }

            if (next is null)
            {
                yield break;
            }

            marker = next;
        }

        throw new InvalidOperationException(
            "Blob listing exceeded its bounded page count.");
    }

    public async Task<byte[]?> ReadBlobAsync(
        string container,
        string name,
        int maximumBytes,
        CancellationToken cancellationToken)
    {
        RequireName(container);
        if (!BlobPath.IsMatch(name)
            || name.Contains("..", StringComparison.Ordinal)
            || name.Contains("//", StringComparison.Ordinal))
        {
            throw new ArgumentException("The blob name is invalid.", nameof(name));
        }

        using HttpRequestMessage request = await CreateRequestAsync(
            BuildUri(blobService, container, name, null),
            cancellationToken);
        using HttpResponseMessage response = await httpClient.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        EnsureSuccess(response, "Blob read");
        return await ReadBoundedAsync(
            response,
            maximumBytes,
            cancellationToken);
    }

    public async Task<int?> GetQueueDepthAsync(
        string queue,
        CancellationToken cancellationToken)
    {
        RequireName(queue);
        using HttpRequestMessage request = await CreateRequestAsync(
            BuildUri(queueService, queue, null, "comp=metadata"),
            cancellationToken);
        using HttpResponseMessage response = await httpClient.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        EnsureSuccess(response, "Queue metadata");
        if (response.Headers.TryGetValues(
                "x-ms-approximate-messages-count",
                out IEnumerable<string>? values)
            && int.TryParse(
                values.FirstOrDefault(),
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out int count))
        {
            return count;
        }

        throw new InvalidOperationException(
            "Storage returned no queue message count.");
    }

    public static (IReadOnlyList<BlobEntry> Entries, string? NextMarker)
        ParseListing(byte[] body, string prefix)
    {
        XDocument document;
        try
        {
            using var stream = new MemoryStream(body);
            using XmlReader reader = XmlReader.Create(
                stream,
                new XmlReaderSettings
                {
                    DtdProcessing = DtdProcessing.Prohibit,
                    XmlResolver = null,
                    MaxCharactersInDocument = 16 * 1024 * 1024,
                });
            document = XDocument.Load(reader);
        }
        catch (XmlException error)
        {
            throw new InvalidOperationException(
                "Blob listing returned malformed XML.",
                error);
        }

        var entries = new List<BlobEntry>();
        foreach (XElement blob in document
            .Descendants()
            .Where(element => element.Name.LocalName == "Blob"))
        {
            string? name = Child(blob, "Name")?.Value;
            XElement? properties = Child(blob, "Properties");
            string? modified = properties is null
                ? null
                : Child(properties, "Last-Modified")?.Value;
            string? length = properties is null
                ? null
                : Child(properties, "Content-Length")?.Value;
            if (string.IsNullOrEmpty(name)
                || !name.StartsWith(prefix, StringComparison.Ordinal)
                || !DateTimeOffset.TryParseExact(
                    modified,
                    "R",
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal
                        | DateTimeStyles.AdjustToUniversal,
                    out DateTimeOffset when)
                || !long.TryParse(
                    length,
                    NumberStyles.None,
                    CultureInfo.InvariantCulture,
                    out long size))
            {
                continue;
            }

            entries.Add(new BlobEntry(name, when, size));
        }

        string? next = document
            .Descendants()
            .FirstOrDefault(element => element.Name.LocalName == "NextMarker")
            ?.Value;
        return (entries, string.IsNullOrEmpty(next) ? null : next);
    }

    private static XElement? Child(XElement parent, string name)
    {
        return parent
            .Elements()
            .FirstOrDefault(element => element.Name.LocalName == name);
    }

    private static void RequireName(string value)
    {
        if (!ResourceName.IsMatch(value))
        {
            throw new ArgumentException(
                "The storage resource name is invalid.",
                nameof(value));
        }
    }

    private async Task<HttpRequestMessage> CreateRequestAsync(
        Uri uri,
        CancellationToken cancellationToken)
    {
        string token = await tokens.GetTokenAsync(cancellationToken);
        var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Authorization =
            new AuthenticationHeaderValue("Bearer", token);
        request.Headers.TryAddWithoutValidation("x-ms-version", ApiVersion);
        request.Headers.TryAddWithoutValidation(
            "x-ms-date",
            DateTimeOffset.UtcNow.ToString(
                "R",
                CultureInfo.InvariantCulture));
        return request;
    }

    private static Uri BuildUri(
        Uri service,
        string resource,
        string? blob,
        string? query)
    {
        string path =
            service.AbsolutePath.TrimEnd('/') +
            "/" +
            Uri.EscapeDataString(resource);
        if (!string.IsNullOrEmpty(blob))
        {
            path += "/" + string.Join(
                '/',
                blob.Split('/').Select(Uri.EscapeDataString));
        }

        return new UriBuilder(service)
        {
            Path = path,
            Query = query ?? string.Empty,
        }.Uri;
    }

    private static void EnsureSuccess(
        HttpResponseMessage response,
        string operation)
    {
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(
                $"{operation} failed with {(int)response.StatusCode}.");
        }
    }

    private static async Task<byte[]> ReadBoundedAsync(
        HttpResponseMessage response,
        int maximumBytes,
        CancellationToken cancellationToken)
    {
        if (response.Content.Headers.ContentLength is long length
            && length > maximumBytes)
        {
            throw new InvalidOperationException(
                "Storage returned an oversized response.");
        }

        await using Stream stream = await response.Content
            .ReadAsStreamAsync(cancellationToken);
        using var buffer = new MemoryStream();
        byte[] chunk = new byte[8192];
        while (true)
        {
            int read = await stream.ReadAsync(
                chunk.AsMemory(),
                cancellationToken);
            if (read == 0)
            {
                return buffer.ToArray();
            }

            if (buffer.Length + read > maximumBytes)
            {
                throw new InvalidOperationException(
                    "Storage returned an oversized response.");
            }

            await buffer.WriteAsync(
                chunk.AsMemory(0, read),
                cancellationToken);
        }
    }
}
