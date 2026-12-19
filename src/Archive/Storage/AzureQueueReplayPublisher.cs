using System.Text.RegularExpressions;
using Azure.Storage.Queues;
using Herald.Runtime.Contracts;
using Microsoft.Extensions.Configuration;

namespace Herald.Archive.Storage;

public sealed class AzureQueueReplayPublisher(
    IStorageTokenProvider tokenProvider,
    IConfiguration configuration)
    : IReplayPublisher
{
    private static readonly Regex StorageAccountPattern = new(
        "^[a-z0-9]{3,24}$",
        RegexOptions.CultureInvariant);

    private static readonly Regex QueueNamePattern = new(
        "^(?=.{3,63}$)[a-z0-9](?!.*--)[a-z0-9-]*[a-z0-9]$",
        RegexOptions.CultureInvariant);

    private static readonly Regex StorageDnsSuffixPattern = new(
        "^(?:[a-z0-9](?:[a-z0-9-]{0,62}[a-z0-9])?\\.)+" +
        "[a-z]{2,63}$",
        RegexOptions.CultureInvariant);

    public async Task PublishAsync(
        ReplayDestination destination,
        ReplayRetryPolicy retry,
        string canonicalEvent,
        CancellationToken cancellationToken)
    {
        if (destination.Type != "storage_queue")
        {
            throw new ReplayAuthorizationException(
                "This publisher only admits Storage Queue destinations.");
        }

        string suffix =
            configuration["Herald:StorageDnsSuffix"] ??
            "core.windows.net";
        if (!StorageDnsSuffixPattern.IsMatch(suffix))
        {
            throw new InvalidOperationException(
                "The Azure Storage DNS suffix is invalid.");
        }

        string[] parts = destination.ResourceId.Trim('/').Split('/');
        if (
            parts.Length < 12 ||
            parts[^4] != "queueServices" ||
            parts[^3] != "default" ||
            parts[^2] != "queues")
        {
            throw new ReplayAuthorizationException(
                "The replay destination is not a default Storage Queue.");
        }

        string account = parts[7].ToLowerInvariant();
        string queue = parts[^1];
        if (
            !StorageAccountPattern.IsMatch(account) ||
            !QueueNamePattern.IsMatch(queue))
        {
            throw new ReplayAuthorizationException(
                "The replay queue data-plane name is invalid.");
        }

        CanonicalEventJson.Parse(canonicalEvent);
        Uri uri = new(
            $"https://{account}.queue.{suffix}/{queue}");
        QueueClientOptions options = new()
        {
            MessageEncoding = QueueMessageEncoding.None,
        };
        options.Retry.MaxRetries = retry.MaxAttempts - 1;
        options.Retry.Delay =
            TimeSpan.FromSeconds(retry.InitialBackoffSeconds);
        QueueClient client = new(
            uri,
            new StorageTokenCredential(tokenProvider),
            options);
        await client.SendMessageAsync(
            canonicalEvent,
            cancellationToken);
    }
}
