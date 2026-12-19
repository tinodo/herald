using Herald.Runtime.Contracts;

namespace Herald.Sanitizer;

public sealed class CanonicalEventSanitizer
{
    public string Sanitize(string untrustedEvent)
    {
        if (
            string.IsNullOrWhiteSpace(untrustedEvent) ||
            System.Text.Encoding.UTF8.GetByteCount(untrustedEvent) >
                CanonicalEventJson.MaxEventBytes)
        {
            throw new CanonicalContractException(
                "The queued event is missing or exceeds 64 KiB.");
        }

        CanonicalEvent canonical = CanonicalEventJson.Parse(
            untrustedEvent,
            allowUnknownExtensions: true);
        return CanonicalEventJson.Serialize(canonical);
    }
}
