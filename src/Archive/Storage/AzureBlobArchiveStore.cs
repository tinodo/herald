using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Herald.Runtime.Contracts;
using Microsoft.Extensions.Configuration;

namespace Herald.Archive.Storage;

public sealed class RegistryEntryNotFoundException
    : ReplayAuthorizationException
{
    public RegistryEntryNotFoundException()
        : base("The reviewed registry entry was not found.")
    {
    }
}

public sealed class AzureBlobArchiveStore
    : ICanonicalArchiveStore, IRegistryStore
{
    private const string StorageApiVersion = "2023-11-03";
    private const string ArchivePrefix = "canonical/";
    private const string RegistryPrefix = "registry/";
    private const int MaximumListPages = 256;

    private static readonly Regex ContainerNamePattern = new(
        "^(?=.{3,63}$)[a-z0-9](?!.*--)[a-z0-9-]*[a-z0-9]$",
        RegexOptions.CultureInvariant);

    private readonly HttpClient httpClient;
    private readonly IStorageTokenProvider tokenProvider;
    private readonly Uri blobServiceUri;
    private readonly string archiveContainer;
    private readonly string registryContainer;
    private readonly SemaphoreSlim ensureGate = new(1, 1);
    private bool containersEnsured;

    public AzureBlobArchiveStore(
        HttpClient httpClient,
        IStorageTokenProvider tokenProvider,
        IConfiguration configuration)
    {
        this.httpClient = httpClient;
        this.tokenProvider = tokenProvider;
        string blobEndpoint =
            configuration["Herald:BlobServiceUri"] ??
            configuration["AzureWebJobsStorage:blobServiceUri"] ??
            throw new InvalidOperationException(
                "A managed-identity Blob service URI is required.");
        if (
            !Uri.TryCreate(
                blobEndpoint,
                UriKind.Absolute,
                out Uri? parsedEndpoint) ||
            parsedEndpoint.Scheme != Uri.UriSchemeHttps)
        {
            throw new InvalidOperationException(
                "The Blob service URI must be absolute HTTPS.");
        }

        blobServiceUri = parsedEndpoint;
        archiveContainer = ValidateContainerName(
            configuration["Herald:ArchiveContainer"] ??
                "herald-archive");
        registryContainer = ValidateContainerName(
            configuration["Herald:RegistryContainer"] ??
                archiveContainer);
    }

    public async Task StoreAsync(
        string canonicalEvent,
        CancellationToken cancellationToken)
    {
        CanonicalEvent parsed = CanonicalEventJson.Parse(canonicalEvent);
        await EnsureContainersAsync(cancellationToken);
        string blobName =
            ArchivePrefix +
            parsed.Time.ToString(
                "yyyy/MM/dd",
                System.Globalization.CultureInfo.InvariantCulture) +
            "/" +
            CanonicalEventJson.HashDeduplicationKey(parsed) +
            ".ndjson";
        byte[] content = Encoding.UTF8.GetBytes(canonicalEvent + "\n");
        HttpStatusCode status = await PutBlobAsync(
            archiveContainer,
            blobName,
            content,
            ifAbsent: true,
            cancellationToken);
        if (status == HttpStatusCode.PreconditionFailed)
        {
            byte[] existing = await ReadBlobAsync(
                archiveContainer,
                blobName,
                CanonicalEventJson.MaxEventBytes + 2,
                missingAllowed: false,
                cancellationToken);
            if (!existing.AsSpan().SequenceEqual(content))
            {
                throw new InvalidOperationException(
                    "An archived deduplication key has conflicting content.");
            }
        }
    }

    public async Task<string> ReadAsync(
        string registryEntryId,
        CancellationToken cancellationToken)
    {
        if (
            registryEntryId.Length is < 1 or > 128 ||
            !Regex.IsMatch(
                registryEntryId,
                "^[A-Za-z0-9][A-Za-z0-9._-]{0,127}$",
                RegexOptions.CultureInvariant))
        {
            throw new ReplayAuthorizationException(
                "The registry entry ID is invalid.");
        }

        byte[] body = await ReadBlobAsync(
            registryContainer,
            RegistryPrefix + registryEntryId + ".json",
            64 * 1024,
            missingAllowed: true,
            cancellationToken);
        if (body.Length == 0)
        {
            throw new RegistryEntryNotFoundException();
        }

        return Encoding.UTF8.GetString(body);
    }

    public async Task<IReadOnlyList<string>> ReadWindowAsync(
        DateTimeOffset fromInclusive,
        DateTimeOffset toExclusive,
        int maximumEvents,
        CancellationToken cancellationToken)
    {
        if (
            fromInclusive >= toExclusive ||
            maximumEvents < 1)
        {
            throw new ArgumentException(
                "The archive read window is invalid.");
        }

        List<string> blobs = [];
        DateTimeOffset day = DateTimeOffset.ParseExact(
            fromInclusive.UtcDateTime.ToString(
                "yyyy-MM-dd",
                System.Globalization.CultureInfo.InvariantCulture),
            "yyyy-MM-dd",
            System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal |
                System.Globalization.DateTimeStyles.AdjustToUniversal);
        DateTimeOffset endDay = DateTimeOffset.ParseExact(
            toExclusive.UtcDateTime.ToString(
                "yyyy-MM-dd",
                System.Globalization.CultureInfo.InvariantCulture),
            "yyyy-MM-dd",
            System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal |
                System.Globalization.DateTimeStyles.AdjustToUniversal);
        for (
            DateTimeOffset cursor = day;
            cursor <= endDay;
            cursor = cursor.AddDays(1))
        {
            cancellationToken.ThrowIfCancellationRequested();
            string prefix =
                ArchivePrefix +
                cursor.ToString(
                    "yyyy/MM/dd/",
                    System.Globalization.CultureInfo.InvariantCulture);
            IReadOnlyList<string> dayBlobs = await ListBlobsAsync(
                archiveContainer,
                prefix,
                maximumEvents - blobs.Count + 1,
                cancellationToken);
            blobs.AddRange(dayBlobs);
            if (blobs.Count > maximumEvents)
            {
                throw new ReplayAuthorizationException(
                    "The replay window contains too many archived events.");
            }
        }

        List<string> events = new(blobs.Count);
        foreach (string blobName in blobs)
        {
            byte[] content = await ReadBlobAsync(
                archiveContainer,
                blobName,
                CanonicalEventJson.MaxEventBytes + 2,
                missingAllowed: false,
                cancellationToken);
            string text = Encoding.UTF8.GetString(content);
            if (text.EndsWith('\n'))
            {
                text = text[..^1];
            }

            CanonicalEvent parsed = CanonicalEventJson.Parse(text);
            events.Add(CanonicalEventJson.Serialize(parsed));
        }

        return events;
    }

    private async Task<IReadOnlyList<string>> ListBlobsAsync(
        string container,
        string prefix,
        int maximumNames,
        CancellationToken cancellationToken)
    {
        if (maximumNames < 1)
        {
            return [];
        }

        List<string> result = [];
        string? marker = null;
        for (int page = 0; page < MaximumListPages; page++)
        {
            string query =
                $"?restype=container&comp=list&prefix=" +
                Uri.EscapeDataString(prefix) +
                (marker is null
                    ? string.Empty
                    : "&marker=" + Uri.EscapeDataString(marker));
            using HttpRequestMessage request = await CreateRequestAsync(
                HttpMethod.Get,
                BuildUri(container, string.Empty, query),
                cancellationToken);
            using HttpResponseMessage response =
                await httpClient.SendAsync(
                    request,
                    HttpCompletionOption.ResponseHeadersRead,
                    cancellationToken);
            EnsureSuccess(response, "Blob listing");
            string xml = Encoding.UTF8.GetString(
                await ReadResponseAsync(
                    response,
                    4 * 1024 * 1024,
                    cancellationToken));
            XDocument document;
            try
            {
                using XmlReader reader = XmlReader.Create(
                    new StringReader(xml),
                    new XmlReaderSettings
                    {
                        DtdProcessing = DtdProcessing.Prohibit,
                        XmlResolver = null,
                    });
                document = XDocument.Load(reader);
            }
            catch (XmlException error)
            {
                throw new InvalidOperationException(
                    "Blob listing returned malformed XML.",
                    error);
            }

            result.AddRange(
                document
                    .Descendants()
                    .Where(element =>
                        element.Name.LocalName == "Blob")
                    .Select(element =>
                        element.Elements()
                            .FirstOrDefault(child =>
                                child.Name.LocalName == "Name")?
                            .Value)
                    .Where(name =>
                        !string.IsNullOrWhiteSpace(name) &&
                        name.StartsWith(
                            prefix,
                            StringComparison.Ordinal))
                    .Select(name => name!));
            if (result.Count > maximumNames)
            {
                return result;
            }

            marker = document
                .Descendants()
                .FirstOrDefault(element =>
                    element.Name.LocalName == "NextMarker")?
                .Value;
            if (string.IsNullOrEmpty(marker))
            {
                return result;
            }
        }

        throw new InvalidOperationException(
            "Blob listing exceeded its bounded page count.");
    }

    private async Task EnsureContainersAsync(
        CancellationToken cancellationToken)
    {
        if (containersEnsured)
        {
            return;
        }

        await ensureGate.WaitAsync(cancellationToken);
        try
        {
            if (containersEnsured)
            {
                return;
            }

            await EnsureContainerAsync(
                archiveContainer,
                cancellationToken);
            if (registryContainer != archiveContainer)
            {
                await EnsureContainerAsync(
                    registryContainer,
                    cancellationToken);
            }

            containersEnsured = true;
        }
        finally
        {
            ensureGate.Release();
        }
    }

    private async Task EnsureContainerAsync(
        string container,
        CancellationToken cancellationToken)
    {
        using HttpRequestMessage request = await CreateRequestAsync(
            HttpMethod.Put,
            BuildUri(
                container,
                string.Empty,
                "?restype=container"),
            cancellationToken);
        using HttpResponseMessage response =
            await httpClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken);
        if (
            response.StatusCode is HttpStatusCode.Created or
                HttpStatusCode.NoContent)
        {
            return;
        }

        if (
            response.StatusCode == HttpStatusCode.Conflict &&
            response.Headers.TryGetValues(
                "x-ms-error-code",
                out IEnumerable<string>? errors) &&
            errors.Any(error =>
                error.Equals(
                    "ContainerAlreadyExists",
                    StringComparison.Ordinal)))
        {
            return;
        }

        EnsureSuccess(response, "Container creation");
    }

    private async Task<HttpStatusCode> PutBlobAsync(
        string container,
        string blobName,
        byte[] content,
        bool ifAbsent,
        CancellationToken cancellationToken)
    {
        using HttpRequestMessage request = await CreateRequestAsync(
            HttpMethod.Put,
            BuildUri(container, blobName),
            cancellationToken);
        request.Headers.TryAddWithoutValidation(
            "x-ms-blob-type",
            "BlockBlob");
        if (ifAbsent)
        {
            request.Headers.TryAddWithoutValidation(
                "If-None-Match",
                "*");
        }

        request.Content = new ByteArrayContent(content);
        request.Content.Headers.ContentType =
            new MediaTypeHeaderValue("application/x-ndjson");
        using HttpResponseMessage response =
            await httpClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken);
        if (
            response.StatusCode == HttpStatusCode.PreconditionFailed)
        {
            return response.StatusCode;
        }

        EnsureSuccess(response, "Blob write");
        return response.StatusCode;
    }

    private async Task<byte[]> ReadBlobAsync(
        string container,
        string blobName,
        int maximumBytes,
        bool missingAllowed,
        CancellationToken cancellationToken)
    {
        using HttpRequestMessage request = await CreateRequestAsync(
            HttpMethod.Get,
            BuildUri(container, blobName),
            cancellationToken);
        using HttpResponseMessage response =
            await httpClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken);
        if (
            missingAllowed &&
            response.StatusCode == HttpStatusCode.NotFound)
        {
            return [];
        }

        EnsureSuccess(response, "Blob read");
        return await ReadResponseAsync(
            response,
            maximumBytes,
            cancellationToken);
    }

    private async Task<HttpRequestMessage> CreateRequestAsync(
        HttpMethod method,
        Uri uri,
        CancellationToken cancellationToken)
    {
        Azure.Core.AccessToken token =
            await tokenProvider.GetTokenAsync(cancellationToken);
        HttpRequestMessage request = new(method, uri);
        request.Headers.Authorization =
            new AuthenticationHeaderValue("Bearer", token.Token);
        request.Headers.TryAddWithoutValidation(
            "x-ms-version",
            StorageApiVersion);
        request.Headers.TryAddWithoutValidation(
            "x-ms-date",
            DateTimeOffset.UtcNow.ToString(
                "R",
                System.Globalization.CultureInfo.InvariantCulture));
        request.Headers.Accept.Add(
            new MediaTypeWithQualityHeaderValue(
                "application/octet-stream"));
        return request;
    }

    private Uri BuildUri(
        string container,
        string blobName,
        string? query = null)
    {
        string path =
            blobServiceUri.AbsolutePath.TrimEnd('/') +
            "/" +
            Uri.EscapeDataString(container);
        if (!string.IsNullOrEmpty(blobName))
        {
            path += "/" + string.Join(
                '/',
                blobName.Split('/').Select(Uri.EscapeDataString));
        }

        UriBuilder builder = new(blobServiceUri)
        {
            Path = path,
            Query = query?.TrimStart('?') ?? string.Empty,
        };
        return builder.Uri;
    }

    private static async Task<byte[]> ReadResponseAsync(
        HttpResponseMessage response,
        int maximumBytes,
        CancellationToken cancellationToken)
    {
        if (
            response.Content.Headers.ContentLength is > int.MaxValue)
        {
            throw new InvalidOperationException(
                "Storage returned an oversized response.");
        }

        if (
            response.Content.Headers.ContentLength is long length &&
            length > maximumBytes)
        {
            throw new InvalidOperationException(
                "Storage returned an oversized response.");
        }

        await using Stream stream = await response.Content
            .ReadAsStreamAsync(cancellationToken);
        using MemoryStream buffer = new();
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

    private static string ValidateContainerName(string value)
    {
        if (!ContainerNamePattern.IsMatch(value))
        {
            throw new InvalidOperationException(
                "The Blob container name is invalid.");
        }

        return value;
    }
}
