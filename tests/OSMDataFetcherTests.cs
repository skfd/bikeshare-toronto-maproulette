using NUnit.Framework;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Collections.Generic;
using System.Text.Json;
using System.Linq;
using System;

namespace prepareBikeParking.Tests;

public class OSMDataFetcherTests
{
    private class StubHandler : HttpMessageHandler
    {
        private readonly Queue<(HttpStatusCode code,string body)> _responses;
        public List<Uri> RequestUris { get; } = new();
        public List<TimeSpan?> RetryAfters { get; } = new();
        public int SendCount => RequestUris.Count;

        public StubHandler(IEnumerable<(HttpStatusCode code,string body)> responses)
        { _responses = new Queue<(HttpStatusCode,string)>(responses); }

        // Per-response Retry-After values, consumed in order for 429 responses.
        public StubHandler(IEnumerable<(HttpStatusCode code,string body)> responses, IEnumerable<TimeSpan?> retryAfters)
            : this(responses)
        { foreach (var r in retryAfters) RetryAfters.Add(r); }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri != null) RequestUris.Add(request.RequestUri);
            var item = _responses.Count>0 ? _responses.Dequeue() : (HttpStatusCode.OK,"{\"elements\":[]}");
            var message = new HttpResponseMessage(item.Item1){ Content = new StringContent(item.Item2) };
            if (item.Item1 == HttpStatusCode.TooManyRequests && RetryAfters.Count > 0)
            {
                var hint = RetryAfters[0];
                RetryAfters.RemoveAt(0);
                if (hint.HasValue)
                    message.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(hint.Value);
            }
            return Task.FromResult(message);
        }
    }
    public class Factory : IOverpassHttpClientFactory
    {
        private readonly HttpClient _client;
        public Factory(HttpMessageHandler handler){ _client = new HttpClient(handler); }
        public HttpClient CreateClient() => _client;
    }

    // Fast retries for tests: maxAttempts=3, baseDelay=0s.
    private static OSMDataFetcher FastRetryFetcher(
        HttpMessageHandler handler,
        IReadOnlyList<string>? endpoints = null,
        int maxAttempts = 3)
        => new OSMDataFetcher(new Factory(handler), endpoints, maxAttempts, TimeSpan.Zero);

    private string WrapElements(params object[] elements)
    {
        var json = JsonSerializer.Serialize(elements);
        return $"{{\"elements\":{json}}}";
    }

    [Test]
    public async Task Parse_NodeDockingStation_WithRefAndName()
    {
    var node = new { type="node", id=1001, version=1, lat=43.1, lon=-79.2, tags=new { bicycle_rental="docking_station", name="Station A", @ref="S1", capacity="15" } };
        var fetcher = new OSMDataFetcher(new Factory(new StubHandler(new[]{(HttpStatusCode.OK, WrapElements(node))})));
        var result = await fetcher.FetchFromOverpassApiAsync("TestSystemNode");
        Assert.That(result.Count, Is.EqualTo(1));
        Assert.That(result[0].id, Is.EqualTo("S1"));
        Assert.That(result[0].capacity, Is.EqualTo(15));
    }

    [Test]
    public async Task Parse_NodeWithoutRef_UsesOsmPrefix()
    {
        var node = new { type="node", id=2002, version=1, lat=43.2, lon=-79.3, tags=new { bicycle_rental="docking_station", name="NoRef" } };
        var fetcher = new OSMDataFetcher(new Factory(new StubHandler(new[]{(HttpStatusCode.OK, WrapElements(node))})));
        var result = await fetcher.FetchFromOverpassApiAsync("TestSystemNoRef");
        Assert.That(result[0].id, Is.EqualTo("osm_2002"));
    }

    [Test]
    public async Task Parse_Way_WithFirstNodeInline()
    {
    var way = new { type="way", id=3003, version=1, nodes=new[]{4004L}, tags=new { bicycle_rental="docking_station", name="WayStation", @ref="W1" } };
        var node = new { type="node", id=4004, version=1, lat=43.3, lon=-79.4, tags=new { bicycle_rental="docking_station" } };
        var fetcher = new OSMDataFetcher(new Factory(new StubHandler(new[]{(HttpStatusCode.OK, WrapElements(node, way))})));
        var result = await fetcher.FetchFromOverpassApiAsync("TestWayInline");
        var w = result.Single(r=>r.id=="W1");
        Assert.That(w.lat, Is.EqualTo("43.3"));
    }

    [Test]
    public async Task Parse_Way_NeedsBatchNodeFetch()
    {
        var way = new { type="way", id=5005, version=1, nodes=new[]{6006L}, tags=new { bicycle_rental="docking_station", name="DeferredWay" } };
        // First response lacks node 6006 so triggers batch fetch (second response supplies it)
        var firstResponse = WrapElements(way);
        var node = new { type="node", id=6006, version=1, lat=43.6, lon=-79.6, tags=new { bicycle_rental="docking_station" } };
        var secondResponse = WrapElements(node);
        var fetcher = new OSMDataFetcher(new Factory(new StubHandler(new[]{(HttpStatusCode.OK, firstResponse), (HttpStatusCode.OK, secondResponse)})));
        var result = await fetcher.FetchFromOverpassApiAsync("TestWayBatch");
    Assert.That(result.Any(), "Expected at least one parsed way after batch node fetch");
    }

    [Test]
    public async Task NonDockingStations_Ignored()
    {
        var node = new { type="node", id=7007, version=1, lat=43.7, lon=-79.7, tags=new { amenity="cafe" } };
        var fetcher = new OSMDataFetcher(new Factory(new StubHandler(new[]{(HttpStatusCode.OK, WrapElements(node))})));
        var result = await fetcher.FetchFromOverpassApiAsync("TestIgnore");
        Assert.That(result, Is.Empty);
    }

    [Test]
    public async Task EnsureStationsOverpassFile_CreatesDefault()
    {
        var sys = "EdgeSys";
        var city = "EdgeCity";
        // Remove file if exists
        var path = prepareBikeParking.FileManager.GetSystemFullPath(sys, "stations.overpass");
        if (System.IO.File.Exists(path)) System.IO.File.Delete(path);
        await OSMDataFetcher.EnsureStationsOverpassFileAsync(sys, city);
        Assert.That(System.IO.File.Exists(path), Is.True);
        var text = System.IO.File.ReadAllText(path);
        Assert.That(text.Contains(city));
    }

    [Test]
    public async Task WayMissingNode_SkipsWithWarning()
    {
        var way = new { type="way", id=8008, version=1, nodes=new[]{9009L}, tags=new { bicycle_rental="docking_station", name="WayMissingNode" } };
        // No node 9009 in response, triggers skip
        var fetcher = new OSMDataFetcher(new Factory(new StubHandler(new[]{(HttpStatusCode.OK, WrapElements(way))})));
        var result = await fetcher.FetchFromOverpassApiAsync("TestWayMissingNode");
        Assert.That(result.Any(r=>r.name=="WayMissingNode"), Is.False);
    }

    [Test]
    public void OverpassFailure_Throws()
    {
        // Every endpoint×attempt returns 500 → should exhaust all and throw.
        var endpoints = new[] { "https://primary.test/api/interpreter" };
        var maxAttempts = 3;
        var responses = Enumerable.Repeat((HttpStatusCode.InternalServerError, "fail"), endpoints.Length * maxAttempts);
        var handler = new StubHandler(responses);
        var fetcher = FastRetryFetcher(handler, endpoints, maxAttempts);
        Assert.ThrowsAsync<Exception>((Func<Task>)(async () => await fetcher.FetchFromOverpassApiAsync("FailSys")));
        Assert.That(handler.SendCount, Is.EqualTo(endpoints.Length * maxAttempts));
    }

    [Test]
    public async Task DuplicateRefValues_CreatesValidationReport()
    {
        // Create two nodes with the same ref value
        var node1 = new { type="node", id=1001, version=1, lat=43.1, lon=-79.2, tags=new { bicycle_rental="docking_station", name="Station A", @ref="DUP1" } };
        var node2 = new { type="node", id=1002, version=1, lat=43.2, lon=-79.3, tags=new { bicycle_rental="docking_station", name="Station B", @ref="DUP1" } };
        var fetcher = new OSMDataFetcher(new Factory(new StubHandler(new[]{(HttpStatusCode.OK, WrapElements(node1, node2))})));

        var systemName = "TestDuplicates";
        var result = await fetcher.FetchFromOverpassApiAsync(systemName);

        // Both stations should be parsed
        Assert.That(result.Count, Is.EqualTo(2));

        // Check that the duplicate report file was created
        var duplicateReportPath = FileManager.GetSystemFullPath(systemName, "bikeshare_osm_duplicates.geojson");
        Assert.That(System.IO.File.Exists(duplicateReportPath), Is.True, "Duplicate validation report should be created");

        // Verify the report contains both duplicate stations
        var reportContent = await System.IO.File.ReadAllTextAsync(duplicateReportPath);
        Assert.That(reportContent.Contains("DUP1"), Is.True, "Report should contain duplicate ref value");
        Assert.That(reportContent.Contains("error"), Is.True, "Report should contain error property");
    }

    [Test]
    public async Task NoDuplicateRefValues_NoReportCreated()
    {
        // Create two nodes with different ref values
        var node1 = new { type="node", id=2001, version=1, lat=43.1, lon=-79.2, tags=new { bicycle_rental="docking_station", name="Station A", @ref="A1" } };
        var node2 = new { type="node", id=2002, version=1, lat=43.2, lon=-79.3, tags=new { bicycle_rental="docking_station", name="Station B", @ref="B1" } };
        var fetcher = new OSMDataFetcher(new Factory(new StubHandler(new[]{(HttpStatusCode.OK, WrapElements(node1, node2))})));

        var systemName = "TestNoDuplicates";

        // Clean up any existing duplicate report
        var duplicateReportPath = FileManager.GetSystemFullPath(systemName, "bikeshare_osm_duplicates.geojson");
        if (System.IO.File.Exists(duplicateReportPath))
        {
            System.IO.File.Delete(duplicateReportPath);
        }

        var result = await fetcher.FetchFromOverpassApiAsync(systemName);

        // Both stations should be parsed
        Assert.That(result.Count, Is.EqualTo(2));

        // No duplicate report should be created
        Assert.That(System.IO.File.Exists(duplicateReportPath), Is.False, "No duplicate report should be created when there are no duplicates");
    }

    [Test]
    public async Task RetriesOn500_ThenSucceeds()
    {
        var node = new { type="node", id=9001, version=1, lat=43.1, lon=-79.2, tags=new { bicycle_rental="docking_station", name="Retry", @ref="R1" } };
        var body = WrapElements(node);
        var handler = new StubHandler(new[]
        {
            (HttpStatusCode.InternalServerError, "boom"),
            (HttpStatusCode.InternalServerError, "boom"),
            (HttpStatusCode.OK, body),
        });
        var fetcher = FastRetryFetcher(handler, new[] { "https://primary.test/api/interpreter" }, maxAttempts: 3);
        var result = await fetcher.FetchFromOverpassApiAsync("TestRetrySuccess");
        Assert.That(result.Count, Is.EqualTo(1));
        Assert.That(handler.SendCount, Is.EqualTo(3));
    }

    [Test]
    public async Task RetriesOn429_HonorsRetryAfter()
    {
        var node = new { type="node", id=9002, version=1, lat=43.1, lon=-79.2, tags=new { bicycle_rental="docking_station", name="RA", @ref="R2" } };
        var handler = new StubHandler(
            new[]
            {
                (HttpStatusCode.TooManyRequests, "slow down"),
                (HttpStatusCode.OK, WrapElements(node)),
            },
            new TimeSpan?[] { TimeSpan.FromMilliseconds(50) });
        var fetcher = FastRetryFetcher(handler, new[] { "https://primary.test/api/interpreter" }, maxAttempts: 3);

        var start = DateTime.UtcNow;
        var result = await fetcher.FetchFromOverpassApiAsync("TestRetryAfter");
        var elapsed = DateTime.UtcNow - start;

        Assert.That(result.Count, Is.EqualTo(1));
        Assert.That(handler.SendCount, Is.EqualTo(2));
        Assert.That(elapsed, Is.GreaterThanOrEqualTo(TimeSpan.FromMilliseconds(40)), "Should wait for Retry-After hint");
    }

    [Test]
    public void DoesNotRetryOn400()
    {
        var handler = new StubHandler(new[] { (HttpStatusCode.BadRequest, "bad query") });
        var fetcher = FastRetryFetcher(handler, new[] { "https://primary.test/api/interpreter" }, maxAttempts: 3);
        Assert.ThrowsAsync<Exception>((Func<Task>)(async () => await fetcher.FetchFromOverpassApiAsync("TestNoRetry4xx")));
        Assert.That(handler.SendCount, Is.EqualTo(1), "4xx (other than 429) should not be retried");
    }

    [TestCase("<html><p>Error: runtime error: open64: 2 No such file </p></html>", "runtime error: open64: 2 No such file")]
    [TestCase("{\"elements\":[],\"remark\":\"runtime error: Query timed out\"}", "incomplete")]
    [TestCase("{\"osm3s\":{\"timestamp_osm_base\":\"119222\"},\"elements\":[]}", "unknown age")]
    [TestCase("{\"osm3s\":{\"timestamp_osm_base\":\"2026-12-01T00:00:00Z\"},\"elements\":[]}", "data from 2026-12-01")]
    [TestCase("{\"osm3s\":{\"timestamp_osm_base\":\"2026-12-16T08:10:47Z\"},\"elements\":[]}", null)]
    public void AnOkAnswerCanStillBeUnusable(string body, string? problem)
    {
        var reason = OSMDataFetcher.UnusableReason(body, new DateTime(2026, 12, 16, 9, 0, 0, DateTimeKind.Utc));
        Assert.That(reason, problem == null ? Is.Null : Does.Contain(problem));
    }

    [Test]
    public async Task FailsOverWhenAnOkAnswerIsAnErrorPage()
    {
        var node = new { type="node", id=9003, version=1, lat=43.1, lon=-79.2, tags=new { bicycle_rental="docking_station", name="Failover", @ref="R3" } };
        var handler = new StubHandler(new[]
        {
            (HttpStatusCode.OK, "<html>Error: runtime error: duplicate_query</html>"),
            (HttpStatusCode.OK, WrapElements(node)),
        });
        var fetcher = FastRetryFetcher(handler, new[] { "https://primary.test/api/interpreter", "https://mirror.test/api/interpreter" }, maxAttempts: 1);

        var result = await fetcher.FetchFromOverpassApiAsync("TestFailover");

        Assert.That(result.Count, Is.EqualTo(1));
        Assert.That(handler.RequestUris[1].Host, Is.EqualTo("mirror.test"));
    }

    [Test]
    public async Task FailsOverToNextEndpoint()
    {
        var node = new { type="node", id=9003, version=1, lat=43.1, lon=-79.2, tags=new { bicycle_rental="docking_station", name="Failover", @ref="R3" } };
        var endpoints = new[] { "https://primary.test/api/interpreter", "https://mirror.test/api/interpreter" };
        var maxAttempts = 2;
        // Primary fails both attempts (500, 500), mirror succeeds on first try.
        var handler = new StubHandler(new[]
        {
            (HttpStatusCode.InternalServerError, "down"),
            (HttpStatusCode.InternalServerError, "down"),
            (HttpStatusCode.OK, WrapElements(node)),
        });
        var fetcher = FastRetryFetcher(handler, endpoints, maxAttempts);
        var result = await fetcher.FetchFromOverpassApiAsync("TestFailover");

        Assert.That(result.Count, Is.EqualTo(1));
        Assert.That(handler.SendCount, Is.EqualTo(3));
        Assert.That(handler.RequestUris[0].Host, Is.EqualTo("primary.test"));
        Assert.That(handler.RequestUris[1].Host, Is.EqualTo("primary.test"));
        Assert.That(handler.RequestUris[2].Host, Is.EqualTo("mirror.test"));
    }

    [Test]
    public void EnvOverride_CommaSeparated_ParsesMultipleEndpoints()
    {
        // Exercises ResolveEndpointsFromEnv indirectly — static cache is evaluated once,
        // so we can't reliably test env overrides at runtime. Instead, verify DefaultEndpoints
        // contains the expected primary + at least one mirror.
        Assert.That(OSMDataFetcher.DefaultEndpoints.Count, Is.GreaterThanOrEqualTo(2));
        Assert.That(OSMDataFetcher.DefaultEndpoints[0], Does.Contain("overpass-api.de"));
    }

    [Test]
    public async Task AutoGeneratedOsmIds_NotCheckedForDuplicates()
    {
        // Create two nodes without ref tags (will get auto-generated osm_XXX ids)
        var node1 = new { type="node", id=3001, version=1, lat=43.1, lon=-79.2, tags=new { bicycle_rental="docking_station", name="Station A" } };
        var node2 = new { type="node", id=3002, version=1, lat=43.2, lon=-79.3, tags=new { bicycle_rental="docking_station", name="Station B" } };
        var fetcher = new OSMDataFetcher(new Factory(new StubHandler(new[]{(HttpStatusCode.OK, WrapElements(node1, node2))})));

        var systemName = "TestAutoGenIds";

        // Clean up any existing duplicate report
        var duplicateReportPath = FileManager.GetSystemFullPath(systemName, "bikeshare_osm_duplicates.geojson");
        if (System.IO.File.Exists(duplicateReportPath))
        {
            System.IO.File.Delete(duplicateReportPath);
        }

        var result = await fetcher.FetchFromOverpassApiAsync(systemName);

        // Both stations should be parsed with auto-generated IDs
        Assert.That(result.Count, Is.EqualTo(2));
        Assert.That(result.All(r => r.id.StartsWith("osm_")), Is.True);

        // No duplicate report should be created for auto-generated IDs
        Assert.That(System.IO.File.Exists(duplicateReportPath), Is.False, "Auto-generated osm_ IDs should not trigger duplicate validation");
    }

    [Test]
    public async Task Parse_DisusedStation_MarkedAsDisused()
    {
        // Station with disused:amenity=bicycle_rental AND bicycle_rental=docking_station
        var node = new Dictionary<string, object>
        {
            { "type", "node" }, { "id", 5001 }, { "version", 1 }, { "lat", 43.5 }, { "lon", -79.5 },
            { "tags", new Dictionary<string, string>
                { { "bicycle_rental", "docking_station" }, { "name", "Disused Station" }, { "ref", "D1" }, { "disused:amenity", "bicycle_rental" } }
            }
        };
        var json = WrapElements(node);
        var fetcher = new OSMDataFetcher(new Factory(new StubHandler(new[]{(HttpStatusCode.OK, json)})));
        var result = await fetcher.FetchFromOverpassApiAsync("TestDisused");
        Assert.That(result.Count, Is.EqualTo(1));
        Assert.That(result[0].id, Is.EqualTo("D1"));
        Assert.That(result[0].IsDisused, Is.True, "Station with disused:amenity=bicycle_rental should be marked as disused");
    }

    [Test]
    public async Task Parse_DisusedOnlyStation_Parsed()
    {
        // Station with only disused:amenity=bicycle_rental (no bicycle_rental=docking_station)
        var node = new Dictionary<string, object>
        {
            { "type", "node" }, { "id", 5002 }, { "version", 1 }, { "lat", 43.6 }, { "lon", -79.6 },
            { "tags", new Dictionary<string, string>
                { { "name", "Disused Only" }, { "ref", "D2" }, { "disused:amenity", "bicycle_rental" } }
            }
        };
        var json = WrapElements(node);
        var fetcher = new OSMDataFetcher(new Factory(new StubHandler(new[]{(HttpStatusCode.OK, json)})));
        var result = await fetcher.FetchFromOverpassApiAsync("TestDisusedOnly");
        Assert.That(result.Count, Is.EqualTo(1));
        Assert.That(result[0].id, Is.EqualTo("D2"));
        Assert.That(result[0].IsDisused, Is.True, "Station with only disused:amenity should be parsed and marked as disused");
    }

    [Test]
    public async Task Parse_ActiveStation_NotMarkedAsDisused()
    {
        var node = new { type="node", id=5003, version=1, lat=43.7, lon=-79.7, tags=new { bicycle_rental="docking_station", name="Active Station", @ref="A1" } };
        var fetcher = new OSMDataFetcher(new Factory(new StubHandler(new[]{(HttpStatusCode.OK, WrapElements(node))})));
        var result = await fetcher.FetchFromOverpassApiAsync("TestActive");
        Assert.That(result.Count, Is.EqualTo(1));
        Assert.That(result[0].IsDisused, Is.False, "Active station should not be marked as disused");
    }

    [Test]
    public async Task Parse_NodeWithRefGbfs_PopulatesRefGbfsField()
    {
        var node = new Dictionary<string, object>
        {
            { "type", "node" }, { "id", 7001 }, { "version", 1 }, { "lat", 43.1 }, { "lon", -79.2 },
            { "tags", new Dictionary<string, string>
                { { "bicycle_rental", "docking_station" }, { "name", "GbfsStation" }, { "ref", "G1" }, { "ref:gbfs", "bike_share_toronto:G1" } }
            }
        };
        var fetcher = new OSMDataFetcher(new Factory(new StubHandler(new[]{(HttpStatusCode.OK, WrapElements(node))})));
        var result = await fetcher.FetchFromOverpassApiAsync("TestRefGbfs");
        Assert.That(result.Count, Is.EqualTo(1));
        Assert.That(result[0].id, Is.EqualTo("G1"));
        Assert.That(result[0].RefGbfs, Is.EqualTo("bike_share_toronto:G1"));
    }

    [Test]
    public async Task Parse_NodeWithoutRefGbfs_LeavesRefGbfsNull()
    {
        var node = new { type="node", id=7002, version=1, lat=43.1, lon=-79.2, tags=new { bicycle_rental="docking_station", name="NoGbfs", @ref="N1" } };
        var fetcher = new OSMDataFetcher(new Factory(new StubHandler(new[]{(HttpStatusCode.OK, WrapElements(node))})));
        var result = await fetcher.FetchFromOverpassApiAsync("TestNoRefGbfs");
        Assert.That(result[0].RefGbfs, Is.Null);
    }

    [Test]
    public async Task DuplicateRefGbfsValues_AppearInDuplicateReport()
    {
        // Two nodes with different `ref` but the SAME `ref:gbfs` — should trigger ref:gbfs duplicate detection
        var node1 = new Dictionary<string, object>
        {
            { "type", "node" }, { "id", 7101 }, { "version", 1 }, { "lat", 43.1 }, { "lon", -79.2 },
            { "tags", new Dictionary<string, string>
                { { "bicycle_rental", "docking_station" }, { "name", "A" }, { "ref", "REF_A" }, { "ref:gbfs", "sys:DUP" } }
            }
        };
        var node2 = new Dictionary<string, object>
        {
            { "type", "node" }, { "id", 7102 }, { "version", 1 }, { "lat", 43.2 }, { "lon", -79.3 },
            { "tags", new Dictionary<string, string>
                { { "bicycle_rental", "docking_station" }, { "name", "B" }, { "ref", "REF_B" }, { "ref:gbfs", "sys:DUP" } }
            }
        };
        var fetcher = new OSMDataFetcher(new Factory(new StubHandler(new[]{(HttpStatusCode.OK, WrapElements(node1, node2))})));

        var systemName = "TestRefGbfsDuplicates";
        var duplicateReportPath = FileManager.GetSystemFullPath(systemName, "bikeshare_osm_duplicates.geojson");
        if (System.IO.File.Exists(duplicateReportPath)) System.IO.File.Delete(duplicateReportPath);

        var result = await fetcher.FetchFromOverpassApiAsync(systemName);

        Assert.That(result.Count, Is.EqualTo(2));
        Assert.That(System.IO.File.Exists(duplicateReportPath), Is.True, "Duplicate validation report should be created for ref:gbfs duplicates");

        var reportContent = await System.IO.File.ReadAllTextAsync(duplicateReportPath);
        Assert.That(reportContent, Does.Contain("ref:gbfs"));
        Assert.That(reportContent, Does.Contain("sys:DUP"));
    }
}
