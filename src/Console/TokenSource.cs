using Herald.Archive.Storage;

namespace Herald.OperatorConsole;

// Adapts the managed-identity token code that is shared with the Archive
// worker, so the rest of the console depends only on its own interface.
internal sealed class ManagedIdentityTokenSource(
    IStorageTokenProvider provider) : IBearerTokenSource
{
    public async ValueTask<string> GetTokenAsync(
        CancellationToken cancellationToken)
    {
        return (await provider.GetTokenAsync(cancellationToken)).Token;
    }
}
