using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using Azure.Core;
using Microsoft.Extensions.Configuration;

namespace Herald.Archive.Storage;

public interface IStorageTokenProvider
{
    ValueTask<AccessToken> GetTokenAsync(
        CancellationToken cancellationToken);
}

public sealed class ManagedIdentityTokenProvider(
    HttpClient httpClient,
    IConfiguration configuration,
    TimeProvider timeProvider)
    : IStorageTokenProvider
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private AccessToken cachedToken;

    public async ValueTask<AccessToken> GetTokenAsync(
        CancellationToken cancellationToken)
    {
        if (
            !string.IsNullOrEmpty(cachedToken.Token) &&
            cachedToken.ExpiresOn > timeProvider
                .GetUtcNow()
                .AddMinutes(2))
        {
            return cachedToken;
        }

        await gate.WaitAsync(cancellationToken);
        try
        {
            if (
                !string.IsNullOrEmpty(cachedToken.Token) &&
                cachedToken.ExpiresOn > timeProvider
                    .GetUtcNow()
                    .AddMinutes(2))
            {
                return cachedToken;
            }

            using HttpRequestMessage request = BuildRequest();
            using HttpResponseMessage response =
                await httpClient.SendAsync(
                    request,
                    HttpCompletionOption.ResponseHeadersRead,
                    cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                throw new InvalidOperationException(
                    $"Managed identity token acquisition failed with " +
                    $"{(int)response.StatusCode}.");
            }

            await using Stream content = await response.Content
                .ReadAsStreamAsync(cancellationToken);
            byte[] body = await ReadBoundedAsync(
                content,
                64 * 1024,
                cancellationToken);
            cachedToken = ParseToken(body, timeProvider.GetUtcNow());
            return cachedToken;
        }
        finally
        {
            gate.Release();
        }
    }

    private HttpRequestMessage BuildRequest()
    {
        string endpoint =
            configuration["IDENTITY_ENDPOINT"] ??
            throw new InvalidOperationException(
                "Managed identity endpoint configuration is unavailable.");
        string identityHeader =
            configuration["IDENTITY_HEADER"] ??
            throw new InvalidOperationException(
                "Managed identity endpoint header is unavailable.");
        UriBuilder builder = new(endpoint);
        string query =
            (string.IsNullOrEmpty(builder.Query)
                ? string.Empty
                : builder.Query.TrimStart('?') + "&") +
            "api-version=2019-08-01&resource=" +
            Uri.EscapeDataString("https://storage.azure.com/");
        string? clientId =
            configuration["Herald:ManagedIdentityClientId"] ??
            configuration["AzureWebJobsStorage:clientId"] ??
            configuration["AZURE_CLIENT_ID"];
        if (!string.IsNullOrWhiteSpace(clientId))
        {
            query += "&client_id=" + Uri.EscapeDataString(clientId);
        }

        builder.Query = query;
        HttpRequestMessage request = new(
            HttpMethod.Get,
            builder.Uri);
        request.Headers.TryAddWithoutValidation(
            "X-IDENTITY-HEADER",
            identityHeader);
        request.Headers.Accept.Add(
            new MediaTypeWithQualityHeaderValue("application/json"));
        return request;
    }

    private static AccessToken ParseToken(
        byte[] body,
        DateTimeOffset now)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(
                body,
                new JsonDocumentOptions
                {
                    AllowTrailingCommas = false,
                    MaxDepth = 8,
                });
            JsonElement root = document.RootElement;
            string token =
                root.TryGetProperty("access_token", out JsonElement tokenValue) &&
                tokenValue.ValueKind == JsonValueKind.String
                    ? tokenValue.GetString() ?? string.Empty
                    : string.Empty;
            if (string.IsNullOrWhiteSpace(token))
            {
                throw new InvalidOperationException(
                    "Managed identity returned no access token.");
            }

            DateTimeOffset expiry;
            if (
                root.TryGetProperty(
                    "expires_on",
                    out JsonElement expiryValue) &&
                TryParseUnixTime(expiryValue, out expiry))
            {
                return new AccessToken(token, expiry);
            }

            if (
                root.TryGetProperty(
                    "expires_in",
                    out JsonElement durationValue) &&
                durationValue.TryGetInt64(out long durationSeconds) &&
                durationSeconds > 0)
            {
                return new AccessToken(
                    token,
                    now.AddSeconds(durationSeconds));
            }

            throw new InvalidOperationException(
                "Managed identity returned no usable token expiry.");
        }
        catch (JsonException)
        {
            throw new InvalidOperationException(
                "Managed identity returned malformed token JSON.");
        }
    }

    private static bool TryParseUnixTime(
        JsonElement value,
        out DateTimeOffset expiry)
    {
        string? text = value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            _ => null,
        };
        if (
            long.TryParse(
                text,
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out long seconds) &&
            seconds > 0)
        {
            try
            {
                expiry = DateTimeOffset.FromUnixTimeSeconds(seconds);
                return true;
            }
            catch (ArgumentOutOfRangeException)
            {
                expiry = default;
                return false;
            }
        }

        expiry = default;
        return false;
    }

    private static async Task<byte[]> ReadBoundedAsync(
        Stream content,
        int maximumBytes,
        CancellationToken cancellationToken)
    {
        using MemoryStream buffer = new();
        byte[] chunk = new byte[8192];
        while (true)
        {
            int read = await content.ReadAsync(
                chunk.AsMemory(),
                cancellationToken);
            if (read == 0)
            {
                return buffer.ToArray();
            }

            if (buffer.Length + read > maximumBytes)
            {
                throw new InvalidOperationException(
                    "Managed identity returned an oversized response.");
            }

            await buffer.WriteAsync(
                chunk.AsMemory(0, read),
                cancellationToken);
        }
    }
}

internal sealed class StorageTokenCredential(
    IStorageTokenProvider provider)
    : TokenCredential
{
    public override AccessToken GetToken(
        TokenRequestContext requestContext,
        CancellationToken cancellationToken)
    {
        return provider
            .GetTokenAsync(cancellationToken)
            .AsTask()
            .GetAwaiter()
            .GetResult();
    }

    public override ValueTask<AccessToken> GetTokenAsync(
        TokenRequestContext requestContext,
        CancellationToken cancellationToken)
    {
        if (
            !requestContext.Scopes.Any(scope =>
                scope.Contains(
                    "storage.azure.com",
                    StringComparison.OrdinalIgnoreCase)))
        {
            throw new ArgumentException(
                "The credential only admits Azure Storage scopes.",
                nameof(requestContext));
        }

        return provider.GetTokenAsync(cancellationToken);
    }
}
