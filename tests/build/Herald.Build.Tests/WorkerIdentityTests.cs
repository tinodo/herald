using Xunit;

namespace Herald.Build.Tests;

public sealed class WorkerIdentityTests
{
    [Fact]
    public void WorkerIdentitiesAreDistinctAndOwned()
    {
        string[] identities =
        [
            Herald.Archive.WorkerIdentity.Name,
            Herald.FeedController.WorkerIdentity.Name,
            Herald.Sanitizer.WorkerIdentity.Name,
        ];

        Assert.Equal(3, identities.Distinct(StringComparer.Ordinal).Count());
        Assert.All(identities, identity => Assert.StartsWith(
            identity[..1].ToUpperInvariant(),
            identity,
            StringComparison.Ordinal));
    }
}
