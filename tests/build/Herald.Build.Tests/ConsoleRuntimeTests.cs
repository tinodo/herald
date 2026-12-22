using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Herald.OperatorConsole;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Herald.Build.Tests;

public sealed class ConsoleRuntimeTests
{
    private const string Owner =
        "aaaaaaaa" + "-aaaa-4aaa-8aaa-" + "aaaaaaaaaaaa";

    private const string Other =
        "bbbbbbbb" + "-bbbb-4bbb-8bbb-" + "bbbbbbbbbbbb";

    private const string Subscription =
        "cccccccc" + "-cccc-4ccc-8ccc-" + "cccccccccccc";

    private static readonly DateTimeOffset Now =
        DateTimeOffset.Parse("2026-12-20T10:00:00Z");

    [Fact]
    public void GuardAllowsOnlyAnAllowlistedEntraPrincipalForReads()
    {
        var guard = new ConsoleGuard(new ConsoleAccessOptions(true, [Owner]));

        Assert.True(guard.Evaluate(Request()).IsAllowed);
        Assert.True(guard.Evaluate(Request("HEAD")).IsAllowed);
        Assert.Equal(
            "principal-not-allowed",
            guard.Evaluate(Request(principal: Other)).Reason);
        Assert.Equal(
            "principal-not-allowed",
            guard.Evaluate(Request(principal: null)).Reason);
        Assert.Equal(
            "principal-not-allowed",
            guard.Evaluate(Request(principal: "not-an-object-id")).Reason);
        Assert.Equal(
            "identity-provider",
            guard.Evaluate(Request(idp: "github")).Reason);
        Assert.Equal(
            "identity-provider",
            guard.Evaluate(Request(idp: null)).Reason);
    }

    [Fact]
    public void GuardMatchesObjectIdsWithoutCaseSensitivity()
    {
        var guard = new ConsoleGuard(
            ConsoleAccessOptions.FromSettings(
                "True",
                $" {Owner.ToUpperInvariant()} , junk ,{Other}"));

        Assert.True(guard.Evaluate(Request()).IsAllowed);
        Assert.True(
            guard.Evaluate(Request(principal: Other.ToUpperInvariant()))
                .IsAllowed);
    }

    [Fact]
    public void GuardFailsClosedWithoutPlatformAuthenticationOrAllowlist()
    {
        GuardDecision noList = new ConsoleGuard(
            ConsoleAccessOptions.FromSettings("true", null))
            .Evaluate(Request());
        Assert.Equal(GuardOutcome.NotConfigured, noList.Outcome);

        GuardDecision junkList = new ConsoleGuard(
            ConsoleAccessOptions.FromSettings("true", "junk, ,"))
            .Evaluate(Request());
        Assert.Equal(GuardOutcome.NotConfigured, junkList.Outcome);

        foreach (string? setting in new string?[] { null, "", "false" })
        {
            GuardDecision decision = new ConsoleGuard(
                ConsoleAccessOptions.FromSettings(setting, Owner))
                .Evaluate(Request());
            Assert.Equal(GuardOutcome.Forbidden, decision.Outcome);
            Assert.Equal("authentication-disabled", decision.Reason);
        }
    }

    [Fact]
    public void GuardRefusesEveryMethodThatCouldChangeSomething()
    {
        var guard = new ConsoleGuard(new ConsoleAccessOptions(true, [Owner]));

        foreach (string method in new[]
        {
            "POST", "PUT", "PATCH", "DELETE", "OPTIONS", "TRACE",
        })
        {
            GuardDecision decision = guard.Evaluate(Request(method));
            Assert.Equal(GuardOutcome.Forbidden, decision.Outcome);
            Assert.Equal("read-only", decision.Reason);
        }
    }

    [Fact]
    public void EveryConsoleRouteIsAnAnonymousToThePlatformReadOnlyGet()
    {
        MethodInfo[] functions = typeof(ConsoleStaticFunction).Assembly
            .GetTypes()
            .SelectMany(type => type.GetMethods())
            .Where(method => method
                .GetCustomAttributes(false)
                .Any(attribute =>
                    attribute.GetType().Name == "FunctionAttribute"))
            .ToArray();

        Assert.Equal(2, functions.Length);
        foreach (MethodInfo function in functions)
        {
            object trigger = Assert.Single(
                function
                    .GetParameters()
                    .SelectMany(parameter =>
                        parameter.GetCustomAttributes(false)),
                attribute =>
                    attribute.GetType().Name == "HttpTriggerAttribute");
            var methods = (string[])trigger
                .GetType()
                .GetProperty("Methods")!
                .GetValue(trigger)!;
            Assert.Equal(["get"], methods);
        }
    }

    [Fact]
    public void FeedEventsAreReadFromCanonicalEnvelopes()
    {
        string subject = ResourceId("example");
        Assert.True(
            FeedEventParser.TryParse(
                Bytes(FeedJson("event-1", "write", subject)),
                out FeedEvent? changed));
        Assert.Equal("feed.resource.changed.v2", changed!.Type);
        Assert.Equal("write", changed.Operation);
        Assert.Equal("example", changed.ResourceName);
        Assert.False(changed.DeploymentRecord);
        Assert.Equal("Microsoft.Storage/storageAccounts", changed.ResourceType);

        Assert.True(
            FeedEventParser.TryParse(
                Bytes(FeedJson(
                    "event-2",
                    "delete",
                    subject,
                    "feed.resource.deleted.v2")),
                out FeedEvent? deleted));
        Assert.Equal("feed.resource.deleted.v2", deleted!.Type);

        Assert.False(
            FeedEventParser.TryParse(
                Bytes(FeedJson(
                    "event-3",
                    "write",
                    subject,
                    "feed.subscription.connected.v2")),
                out _));
        Assert.False(FeedEventParser.TryParse(Bytes("junk"), out _));
        Assert.False(FeedEventParser.TryParse(Bytes("[]"), out _));
    }

    [Fact]
    public void FeedEventsNeverCarryTheSubscriptionOrResourceGroup()
    {
        string deployment = $"/subscriptions/{Subscription}/resourceGroups/rg-first" +
            "/providers/Microsoft.Resources/deployments/rollout-7";
        Assert.True(
            FeedEventParser.TryParse(
                Bytes(FeedJson("event-1", "write", deployment)),
                out FeedEvent? record));
        Assert.True(record!.DeploymentRecord);
        Assert.Equal("rollout-7", record.ResourceName);

        foreach (string subject in new[]
        {
            ResourceId("example"),
            deployment,
            $"/subscriptions/{Subscription}/resourceGroups/rg-first",
            $"/subscriptions/{Subscription}",
            "no-slashes-at-all",
        })
        {
            Assert.True(
                FeedEventParser.TryParse(
                    Bytes(FeedJson("event-1", "write", subject)),
                    out FeedEvent? item));
            string shown = JsonSerializer.Serialize(item);
            Assert.DoesNotContain(Subscription, shown);
            Assert.DoesNotContain("subscriptions", shown);
            Assert.DoesNotContain("subject", shown, StringComparison.OrdinalIgnoreCase);
        }

        Assert.Equal(
            "rg-first",
            FeedEventParser.ResourceNameOf(
                $"/subscriptions/{Subscription}/resourceGroups/rg-first"));
        Assert.Equal(
            "(unnamed resource)",
            FeedEventParser.ResourceNameOf($"/subscriptions/{Subscription}"));
        Assert.Equal(
            "lock1",
            FeedEventParser.ResourceNameOf(
                ResourceId("example") +
                "/providers/Microsoft.Authorization/locks/lock1"));
        Assert.Equal(
            256,
            FeedEventParser.ResourceNameOf(
                ResourceId(new string('n', 400))).Length);
    }

    [Fact]
    public void RegistryEntriesAreSummarizedWithoutTheInventoryBehindThem()
    {
        Assert.True(
            RegistryEntryParser.TryParse(
                Bytes(RegistryJson("entry-1", "consumer-a")),
                out RegistryEntry? entry));

        Assert.Equal("consumer-a", entry!.ConsumerId);
        Assert.Equal("storage_queue", entry.DestinationType);
        Assert.Equal("events", entry.DestinationName);
        Assert.Equal(2, entry.ResourceGroups);
        Assert.Equal(1, entry.ResourceTypes);
        Assert.Equal(["write", "action"], entry.Operations);
        Assert.True(entry.Enabled);

        string shown = JsonSerializer.Serialize(entry);
        Assert.DoesNotContain(Subscription, shown, StringComparison.Ordinal);
        Assert.DoesNotContain("rg-first", shown, StringComparison.Ordinal);
        Assert.DoesNotContain("storageAccounts", shown, StringComparison.Ordinal);
    }

    [Fact]
    public void RegistryEntriesThatBreakTheContractAreRejected()
    {
        string valid = RegistryJson("entry-1", "consumer-a");
        Assert.True(RegistryEntryParser.TryParse(Bytes(valid), out _));

        foreach (string broken in new[]
        {
            valid.Replace("\"schemaVersion\":1", "\"schemaVersion\":2"),
            valid.Replace("storage_queue", "carrier_pigeon"),
            valid.Replace("2027-01-01T00:00:00Z", "tomorrow"),
            valid.Replace("\"enabled\":true", "\"enabled\":\"yes\""),
            valid.Replace("\"entryId\":\"entry-1\"", "\"entryId\":\"../x\""),
            valid.Replace("/queues/events", "/queues/ev ents"),
            "{}",
            "not json",
        })
        {
            Assert.False(RegistryEntryParser.TryParse(Bytes(broken), out _));
        }
    }

    [Fact]
    public void RegistryReviewExpiryIsDecidedAgainstTheClock()
    {
        Assert.False(
            RegistryEntryParser.IsExpired("2027-01-01T00:00:00Z", Now));
        Assert.True(
            RegistryEntryParser.IsExpired("2026-12-20T10:00:00Z", Now));
        Assert.True(RegistryEntryParser.IsExpired("garbage", Now));
    }

    [Fact]
    public void BlobListingsAreParsedBoundedAndNeverResolveEntities()
    {
        const string prefix = "canonical/2026/12/20/";
        string xml = """
            <?xml version="1.0" encoding="utf-8"?>
            <EnumerationResults>
              <Blobs>
                <Blob><Name>canonical/2026/12/20/a.ndjson</Name>
                  <Properties>
                    <Last-Modified>Sun, 20 Dec 2026 09:00:00 GMT</Last-Modified>
                    <Content-Length>512</Content-Length>
                  </Properties></Blob>
                <Blob><Name>elsewhere/b.ndjson</Name>
                  <Properties>
                    <Last-Modified>Sun, 20 Dec 2026 09:00:00 GMT</Last-Modified>
                    <Content-Length>1</Content-Length>
                  </Properties></Blob>
                <Blob><Name>canonical/2026/12/20/c.ndjson</Name>
                  <Properties>
                    <Last-Modified>not a date</Last-Modified>
                    <Content-Length>1</Content-Length>
                  </Properties></Blob>
              </Blobs>
              <NextMarker>page-2</NextMarker>
            </EnumerationResults>
            """;

        (IReadOnlyList<BlobEntry> entries, string? next) =
            HttpStorageReader.ParseListing(Bytes(xml), prefix);

        BlobEntry only = Assert.Single(entries);
        Assert.Equal("canonical/2026/12/20/a.ndjson", only.Name);
        Assert.Equal(512, only.Length);
        Assert.Equal(
            DateTimeOffset.Parse("2026-12-20T09:00:00Z"),
            only.LastModified);
        Assert.Equal("page-2", next);

        string entityBomb = """
            <?xml version="1.0"?>
            <!DOCTYPE lol [<!ENTITY a "aaaa">]>
            <EnumerationResults><Blobs>&a;</Blobs></EnumerationResults>
            """;
        Assert.Throws<InvalidOperationException>(() =>
            HttpStorageReader.ParseListing(Bytes(entityBomb), prefix));
        Assert.Throws<InvalidOperationException>(() =>
            HttpStorageReader.ParseListing(Bytes("<broken"), prefix));
    }

    [Fact]
    public async Task StorageCallsCarryTheBearerTokenAndAreBounded()
    {
        var seen = new List<(string Method, string Url, string? Auth, bool Version)>();
        string listPage = """
            <EnumerationResults><Blobs>
              <Blob><Name>registry/a.json</Name><Properties>
                <Last-Modified>Sun, 20 Dec 2026 09:00:00 GMT</Last-Modified>
                <Content-Length>10</Content-Length></Properties></Blob>
            </Blobs><NextMarker>page-2</NextMarker></EnumerationResults>
            """;
        string lastPage = """
            <EnumerationResults><Blobs>
              <Blob><Name>registry/b.json</Name><Properties>
                <Last-Modified>Sun, 20 Dec 2026 09:00:00 GMT</Last-Modified>
                <Content-Length>10</Content-Length></Properties></Blob>
            </Blobs><NextMarker /></EnumerationResults>
            """;
        using var client = new HttpClient(
            new StubHandler(request =>
            {
                string url = request.RequestUri!.ToString();
                seen.Add((
                    request.Method.Method,
                    url,
                    request.Headers.Authorization?.ToString(),
                    request.Headers.Contains("x-ms-version")));
                if (url.Contains("comp=list", StringComparison.Ordinal))
                {
                    return Respond(
                        url.Contains("marker=page-2", StringComparison.Ordinal)
                            ? lastPage
                            : listPage);
                }

                if (url.Contains("missing-queue", StringComparison.Ordinal)
                    || url.Contains("absent.json", StringComparison.Ordinal))
                {
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                }

                if (url.Contains("comp=metadata", StringComparison.Ordinal))
                {
                    var response = new HttpResponseMessage(HttpStatusCode.OK);
                    if (!url.Contains("no-count", StringComparison.Ordinal))
                    {
                        response.Headers.Add(
                            "x-ms-approximate-messages-count",
                            "7");
                    }

                    return response;
                }

                if (url.Contains("huge.json", StringComparison.Ordinal))
                {
                    return Respond(new string('x', 200));
                }

                return Respond("blob-content");
            }));
        var reader = new HttpStorageReader(
            client,
            new FixedToken("test-token"),
            new Uri(Host("blob")),
            new Uri(Host("queue")));

        var names = new List<string>();
        await foreach (BlobEntry entry in reader.ListBlobsAsync(
            "herald-registry",
            "registry/",
            CancellationToken.None))
        {
            names.Add(entry.Name);
        }

        Assert.Equal(["registry/a.json", "registry/b.json"], names);
        Assert.Equal(7, await reader.GetQueueDepthAsync("herald-ingest", CancellationToken.None));
        Assert.Null(await reader.GetQueueDepthAsync("missing-queue", CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            reader.GetQueueDepthAsync("no-count", CancellationToken.None));
        Assert.Equal(
            "blob-content",
            Encoding.UTF8.GetString(
                (await reader.ReadBlobAsync(
                    "herald-registry",
                    "registry/a.json",
                    64,
                    CancellationToken.None))!));
        Assert.Null(
            await reader.ReadBlobAsync(
                "herald-registry",
                "registry/absent.json",
                64,
                CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            reader.ReadBlobAsync(
                "herald-registry",
                "registry/huge.json",
                64,
                CancellationToken.None));

        Assert.All(seen, call =>
        {
            Assert.Equal("GET", call.Method);
            Assert.Equal("Bearer test-token", call.Auth);
            Assert.True(call.Version);
            Assert.StartsWith("https://", call.Url, StringComparison.Ordinal);
        });
        Assert.Contains(
            seen,
            call => call.Url.Contains(
                "prefix=registry%2F",
                StringComparison.Ordinal));
    }

    [Fact]
    public async Task StorageNamesAreValidatedBeforeAnyRequestIsMade()
    {
        int requests = 0;
        using var client = new HttpClient(
            new StubHandler(_ =>
            {
                requests++;
                return Respond("x");
            }));
        var reader = new HttpStorageReader(
            client,
            new FixedToken("t"),
            new Uri(Host("blob")),
            new Uri(Host("queue")));

        await Assert.ThrowsAsync<ArgumentException>(() =>
            reader.ReadBlobAsync("Bad_Container", "a.json", 8, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            reader.ReadBlobAsync("herald-archive", "../secret", 8, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            reader.ReadBlobAsync("herald-archive", "a//b", 8, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            reader.GetQueueDepthAsync("UPPER", CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(async () =>
        {
            await foreach (BlobEntry _ in reader.ListBlobsAsync(
                "herald-archive",
                "../",
                CancellationToken.None))
            {
            }
        });
        Assert.Equal(0, requests);
    }

    [Fact]
    public void StorageEndpointsMustBeCanonicalHttpsServiceAddresses()
    {
        Assert.Equal(
            new Uri(Host("blob")),
            StorageEndpoints.Parse(Host("blob"), "blob"));

        foreach (string? bad in new string?[]
        {
            null,
            "",
            "not a uri",
            "http://acct." + "blob.core.windows.net/",
            "https://acct." + "blob.core.windows.net/container",
            "https://user:pass@acct." + "blob.core.windows.net/",
            "https://acct." + "blob.core.windows.net:8443/",
            "https://acct." + "blob.core.windows.net/?x=1",
            "https://evil.example.test/",
            Host("queue"),
        })
        {
            Assert.Throws<InvalidOperationException>(() =>
                StorageEndpoints.Parse(bad, "blob"));
        }
    }

    [Fact]
    public async Task FeedShowsTheNewestEventsAndCountsTodayInFull()
    {
        var storage = new FakeStorage();
        for (int index = 0; index < 35; index++)
        {
            storage.Add(
                "herald-archive",
                $"canonical/2026/12/20/t{index:D2}.ndjson",
                Now.AddMinutes(-index),
                FeedJson($"today-{index}", "write", ResourceId($"r{index}")));
        }

        for (int index = 0; index < 10; index++)
        {
            storage.Add(
                "herald-archive",
                $"canonical/2026/12/19/y{index:D2}.ndjson",
                Now.AddDays(-1).AddMinutes(-index),
                FeedJson($"yesterday-{index}", "write", ResourceId($"y{index}")));
        }

        storage.Add(
            "herald-archive",
            "canonical/2026/12/20/huge.ndjson",
            Now.AddMinutes(1),
            new string('x', ArchiveFeedReader.MaxBlobBytes + 1));
        storage.Add(
            "herald-archive",
            "canonical/2026/12/20/junk.ndjson",
            Now.AddMinutes(2),
            "junk");

        FeedListing listing = await new ArchiveFeedReader(storage, "herald-archive")
            .ListAsync(5, Now, CancellationToken.None);

        Assert.Equal(47, listing.Examined);
        Assert.Equal(37, listing.ArchivedToday);
        Assert.False(listing.Truncated);
        Assert.Equal(
            ["today-0", "today-1", "today-2", "today-3"],
            listing.Items.Select(item => item.Id).OrderBy(id => id).Take(4));
        Assert.Equal(4, listing.Items.Count);
    }

    [Fact]
    public async Task FeedCountsWhatWasArchivedInEachOfTheLastTwentyFourHours()
    {
        var storage = new FakeStorage();
        // Path day, name and how long before Now the blob was archived. The
        // last entry of the result is the hour that ends now.
        foreach ((string day, string name, double hoursAgo) in new[]
        {
            ("20", "a", 0.0),
            ("20", "b", 0.9),
            ("20", "c", 1.1),
            ("20", "skewed", -0.5),
            ("20", "d", 10.0),
            ("19", "e", 12.5),
            ("19", "f", 23.5),
            ("19", "too-old", 24.5),
        })
        {
            storage.Add(
                "herald-archive",
                $"canonical/2026/12/{day}/{name}.ndjson",
                Now.AddHours(-hoursAgo),
                FeedJson(name, "write", ResourceId(name)));
        }

        FeedListing listing = await new ArchiveFeedReader(storage, "herald-archive")
            .ListAsync(5, Now, CancellationToken.None);

        int[] expected = new int[ArchiveFeedReader.ActivityHours];
        expected[23] = 3;
        expected[22] = 1;
        expected[13] = 1;
        expected[11] = 1;
        expected[0] = 1;
        Assert.Equal(expected, listing.HourlyCounts!.ToArray());
        Assert.Equal(5, listing.ArchivedToday);
    }

    [Fact]
    public async Task SnapshotDegradesPerSectionAndCachesBriefly()
    {
        var clock = new MutableTimeProvider(Now);
        var feed = new FakeFeed(throws: true);
        var registry = new FakeRegistry();
        var queues = new FakeQueues();
        var service = new ConsoleService(
            feed,
            registry,
            queues,
            new PortalLinks(null, null, null),
            clock,
            NullLogger<ConsoleService>.Instance);

        ConsoleSnapshot first = await service.GetSnapshotAsync(CancellationToken.None);
        Assert.False(first.Feed.Ok);
        Assert.True(first.Registry.Ok);
        Assert.True(first.Queues.Ok);
        RegistryView view = Assert.Single(first.Registry.Items);
        Assert.False(view.ReviewExpired);

        await service.GetSnapshotAsync(CancellationToken.None);
        Assert.Equal(1, feed.Calls);

        clock.Advance(TimeSpan.FromSeconds(11));
        await service.GetSnapshotAsync(CancellationToken.None);
        Assert.Equal(2, feed.Calls);

        clock.Advance(TimeSpan.FromDays(400));
        ConsoleSnapshot later = await service.GetSnapshotAsync(CancellationToken.None);
        Assert.True(Assert.Single(later.Registry.Items).ReviewExpired);
    }

    [Fact]
    public async Task RegistryListingKeepsReadableEntriesInStableOrder()
    {
        var storage = new FakeStorage();
        storage.Add("herald-registry", "registry/b.json", Now, RegistryJson("entry-b", "consumer-b"));
        storage.Add("herald-registry", "registry/a.json", Now, RegistryJson("entry-a", "consumer-a"));
        storage.Add("herald-registry", "registry/bad.json", Now, "{}");
        storage.Add("herald-registry", "registry/note.txt", Now, "ignored");

        RegistryListing listing = await new BlobRegistryReader(storage, "herald-registry")
            .ListAsync(CancellationToken.None);

        Assert.Equal(
            ["consumer-a", "consumer-b"],
            listing.Items.Select(entry => entry.ConsumerId));
        Assert.Equal(1, listing.Unreadable);
        Assert.False(listing.Truncated);
    }

    [Fact]
    public async Task QueueInspectionReportsCountsAndDistinguishesMissingQueues()
    {
        var storage = new FakeStorage();
        storage.Queues["herald-ingest"] = 3;
        storage.Queues["herald-canonical"] = 0;
        storage.Queues["herald-ingest-poison"] = 2;

        IReadOnlyList<QueueDepth> depths = await new QueueInspector(storage)
            .GetDepthsAsync(CancellationToken.None);

        Assert.Equal(6, depths.Count);
        Assert.Equal(3, depths.Single(depth => depth.Name == "herald-ingest").ApproximateMessages);
        QueueDepth poison = depths.Single(depth => depth.Name == "herald-ingest-poison");
        Assert.True(poison.Failed);
        Assert.Equal(2, poison.ApproximateMessages);
        QueueDepth missing = depths.Single(depth => depth.Name == "raw-events");
        Assert.False(missing.Exists);
        Assert.Equal(0, missing.ApproximateMessages);
        Assert.Equal(3, depths.Count(depth => depth.Failed));
    }

    [Fact]
    public void NewestBlobsKeepTheLatestEntriesWhateverTheListingOrder()
    {
        var selector = new NewestBlobs(3);
        foreach ((string name, int minutes) in new[]
        {
            ("a", 5), ("b", 1), ("c", 9), ("d", 7), ("e", 3), ("f", 9),
        })
        {
            selector.Add(name, Now.AddMinutes(minutes));
        }

        Assert.Equal(3, selector.Count);
        Assert.Equal(
            ["c", "f", "d"],
            selector.Newest().Select(value => value.Name));
    }

    [Fact]
    public void PortalLinksUseOnlyWellFormedPlatformSettings()
    {
        const string group = "rg-example";
        const string book = "dddddddd" + "-dddd-4ddd-8ddd-" + "dddddddddddd";
        string workbook =
            $"/subscriptions/{Subscription}/resourceGroups/{group}" +
            $"/providers/microsoft.insights/workbooks/{book}";

        ConsoleLinks links = new PortalLinks(Subscription, group, workbook).Build();
        Assert.EndsWith("/overview", links.ResourceGroup, StringComparison.Ordinal);
        Assert.EndsWith("/workbook", links.Workbook, StringComparison.Ordinal);
        Assert.Contains(book, links.Workbook, StringComparison.Ordinal);

        Assert.Null(new PortalLinks("not-a-guid", group, workbook).Build().ResourceGroup);
        Assert.Null(new PortalLinks(Subscription, "rg/../x", workbook).Build().ResourceGroup);
        Assert.Null(new PortalLinks(Subscription, group, workbook + "/../x").Build().Workbook);
        Assert.Null(
            new PortalLinks(Subscription, group, workbook.Replace(group, "other"))
                .Build()
                .Workbook);
        Assert.NotNull(new PortalLinks(Subscription, group, null).Build().ResourceGroup);
        Assert.Null(new PortalLinks(Subscription, group, null).Build().Workbook);
    }

    [Fact]
    public void AssetsAreEmbeddedAndFollowTheStrictContentPolicy()
    {
        Assert.True(ConsoleAssets.TryGet(null, out string pageType, out byte[] page));
        Assert.StartsWith("text/html", pageType, StringComparison.Ordinal);
        string html = Encoding.UTF8.GetString(page);
        Assert.Contains("<title>Herald operations</title>", html, StringComparison.Ordinal);
        Assert.DoesNotMatch(new Regex(@"<script(?![^>]*\bsrc=)"), html);
        Assert.DoesNotMatch(new Regex(@"\son[a-z]+\s*="), html);
        Assert.DoesNotContain("style=", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<form", html, StringComparison.OrdinalIgnoreCase);

        Assert.True(ConsoleAssets.TryGet("assets/console.js", out string scriptType, out byte[] script));
        Assert.StartsWith("text/javascript", scriptType, StringComparison.Ordinal);
        string code = Encoding.UTF8.GetString(script);
        foreach (string forbidden in new[]
        {
            "innerHTML", "outerHTML", "insertAdjacentHTML", "document.write", "eval(", "new Function",
        })
        {
            Assert.DoesNotContain(forbidden, code, StringComparison.Ordinal);
        }

        Assert.DoesNotMatch(new Regex(@"method\s*:\s*['""](?!GET)", RegexOptions.IgnoreCase), code);
        Assert.True(ConsoleAssets.TryGet("assets/console.css", out string styleType, out _));
        Assert.StartsWith("text/css", styleType, StringComparison.Ordinal);
        Assert.True(ConsoleAssets.TryGet("assets/favicon.svg", out string iconType, out byte[] icon));
        Assert.StartsWith("image/svg+xml", iconType, StringComparison.Ordinal);
        Assert.DoesNotContain("<script", Encoding.UTF8.GetString(icon), StringComparison.OrdinalIgnoreCase);
        Assert.False(ConsoleAssets.TryGet("assets/../index.html", out _, out _));
        Assert.False(ConsoleAssets.TryGet("appsettings.json", out _, out _));

        Assert.Contains("default-src 'none'", ConsoleResponses.ContentSecurityPolicy, StringComparison.Ordinal);
        Assert.Contains("frame-ancestors 'none'", ConsoleResponses.ContentSecurityPolicy, StringComparison.Ordinal);
        Assert.DoesNotContain("unsafe", ConsoleResponses.ContentSecurityPolicy, StringComparison.Ordinal);
        Assert.Equal("no-store", ConsoleResponses.SecurityHeaders["Cache-Control"]);
        Assert.Equal("nosniff", ConsoleResponses.SecurityHeaders["X-Content-Type-Options"]);
    }

    [Fact]
    public void EveryElementTheScriptReachesForIsInThePage()
    {
        Assert.True(ConsoleAssets.TryGet(null, out _, out byte[] html));
        Assert.True(ConsoleAssets.TryGet("assets/console.js", out _, out byte[] script));
        string page = Encoding.UTF8.GetString(html);
        string code = Encoding.UTF8.GetString(script);

        List<string> ids = Regex
            .Matches(page, @"\bid=""([^""]+)""")
            .Select(match => match.Groups[1].Value)
            .ToList();
        Assert.Equal(ids.Count, ids.Distinct().Count());
        string[] reached = Regex
            .Matches(code, @"\$\('([^']+)'\)")
            .Select(match => match.Groups[1].Value)
            .Distinct()
            .ToArray();
        Assert.All(reached, id => Assert.Contains(id, ids));
    }

    private static ConsoleRequestInfo Request(
        string method = "GET",
        string? principal = Owner,
        string? idp = "aad")
    {
        var headers = new Dictionary<string, string>(
            StringComparer.OrdinalIgnoreCase);
        if (idp is not null)
        {
            headers["x-ms-client-principal-idp"] = idp;
        }

        if (principal is not null)
        {
            headers["x-ms-client-principal-id"] = principal;
        }

        return new ConsoleRequestInfo(method, headers);
    }

    private static string Host(string service)
    {
        return "https://acct." + service + ".core.windows.net/";
    }

    private static byte[] Bytes(string text)
    {
        return Encoding.UTF8.GetBytes(text);
    }

    private static string ResourceId(string name)
    {
        return $"/subscriptions/{Subscription}/resourceGroups/rg-first" +
            $"/providers/Microsoft.Storage/storageAccounts/{name}";
    }

    private static string FeedJson(
        string id,
        string operation,
        string subject,
        string type = "feed.resource.changed.v2")
    {
        return JsonSerializer.Serialize(
            new
            {
                id,
                type,
                subject,
                data = new
                {
                    operation,
                    resourceType = "Microsoft.Storage/storageAccounts",
                    observedAt = "2026-12-20T09:59:00Z",
                },
            });
    }

    private static string RegistryJson(string entryId, string consumerId)
    {
        return "{" +
            "\"schemaVersion\":1," +
            $"\"entryId\":\"{entryId}\"," +
            $"\"consumerId\":\"{consumerId}\"," +
            "\"revision\":3," +
            "\"reviewedAt\":\"2026-12-01T00:00:00Z\"," +
            "\"reviewExpiresAt\":\"2027-01-01T00:00:00Z\"," +
            "\"scope\":{" +
            $"\"subscriptionId\":\"{Subscription}\"," +
            "\"resourceGroups\":[\"rg-first\",\"rg-second\"]," +
            "\"resourceTypes\":[\"Microsoft.Storage/storageAccounts\"]," +
            "\"operations\":[\"write\",\"action\"]," +
            "\"eventTypes\":[\"feed.resource.changed.v2\"]}," +
            "\"destination\":{\"type\":\"storage_queue\"," +
            $"\"resourceId\":\"/subscriptions/{Subscription}/resourceGroups/rg-first" +
            "/providers/Microsoft.Storage/storageAccounts/acct" +
            "/queueServices/default/queues/events\"}," +
            "\"deliveryIdentityRef\":\"delivery\"," +
            "\"retry\":{\"maxAttempts\":3,\"initialBackoffSeconds\":5}," +
            "\"enabled\":true}";
    }

    private static HttpResponseMessage Respond(string body)
    {
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(body),
        };
    }

    private sealed class FixedToken(string token) : IBearerTokenSource
    {
        public ValueTask<string> GetTokenAsync(
            CancellationToken cancellationToken)
        {
            return ValueTask.FromResult(token);
        }
    }

    private sealed class StubHandler(
        Func<HttpRequestMessage, HttpResponseMessage> respond)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            return Task.FromResult(respond(request));
        }
    }

    private sealed class MutableTimeProvider(DateTimeOffset start)
        : TimeProvider
    {
        private DateTimeOffset current = start;

        public void Advance(TimeSpan by)
        {
            current += by;
        }

        public override DateTimeOffset GetUtcNow()
        {
            return current;
        }
    }

    private sealed class FakeStorage : IStorageReader
    {
        private readonly Dictionary<string, (DateTimeOffset Modified, byte[] Content)>
            blobs = new(StringComparer.Ordinal);

        public Dictionary<string, int?> Queues { get; } =
            new(StringComparer.Ordinal);

        public void Add(
            string container,
            string name,
            DateTimeOffset modified,
            string content)
        {
            blobs[$"{container}|{name}"] = (modified, Bytes(content));
        }

        public async IAsyncEnumerable<BlobEntry> ListBlobsAsync(
            string container,
            string prefix,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.Yield();
            foreach ((string key, (DateTimeOffset modified, byte[] content)) in blobs)
            {
                string[] parts = key.Split('|', 2);
                if (parts[0] == container
                    && parts[1].StartsWith(prefix, StringComparison.Ordinal))
                {
                    yield return new BlobEntry(parts[1], modified, content.Length);
                }
            }
        }

        public Task<byte[]?> ReadBlobAsync(
            string container,
            string name,
            int maximumBytes,
            CancellationToken cancellationToken)
        {
            return Task.FromResult(
                blobs.TryGetValue($"{container}|{name}", out var blob)
                    ? blob.Content
                    : null);
        }

        public Task<int?> GetQueueDepthAsync(
            string queue,
            CancellationToken cancellationToken)
        {
            return Task.FromResult(
                Queues.TryGetValue(queue, out int? depth) ? depth : null);
        }
    }

    private sealed class FakeFeed(bool throws) : IFeedReader
    {
        public int Calls { get; private set; }

        public Task<FeedListing> ListAsync(
            int maximum,
            DateTimeOffset now,
            CancellationToken cancellationToken)
        {
            Calls++;
            return throws
                ? Task.FromException<FeedListing>(
                    new InvalidOperationException("The archive is unavailable."))
                : Task.FromResult(new FeedListing([], 0, false, 0));
        }
    }

    private sealed class FakeRegistry : IRegistryReader
    {
        public Task<RegistryListing> ListAsync(
            CancellationToken cancellationToken)
        {
            RegistryEntryParser.TryParse(
                Bytes(RegistryJson("entry-1", "consumer-a")),
                out RegistryEntry? entry);
            return Task.FromResult(
                new RegistryListing([entry!], 0, false));
        }
    }

    private sealed class FakeQueues : IQueueInspector
    {
        public Task<IReadOnlyList<QueueDepth>> GetDepthsAsync(
            CancellationToken cancellationToken)
        {
            return Task.FromResult<IReadOnlyList<QueueDepth>>(
                [new QueueDepth("herald-ingest", 0, true)]);
        }
    }
}
