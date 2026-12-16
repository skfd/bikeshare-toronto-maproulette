using NUnit.Framework;
using Moq;
using prepareBikeParking.Services;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace prepareBikeParking.Tests;

/// <summary>
/// The sync against a pretend MapRoulette. What matters most is what goes into an
/// upload: MapRoulette closes every open task that an upload leaves out.
/// </summary>
[NonParallelizable]
public class MaprouletteSyncTests
{
    private const int Added = 101;
    private const int Duplicates = 103;

    /// <summary>Holds tasks per challenge and applies uploads by v3's rules.</summary>
    private sealed class FakeMaproulette : HttpMessageHandler, IMaprouletteHttpClientFactory
    {
        public readonly Dictionary<int, List<(string Key, int Status)>> Challenges = new();
        public readonly List<(int Challenge, List<JsonObject> Features)> Uploads = new();
        public readonly List<HttpRequestMessage> Requests = new();
        public readonly HashSet<string> RefusedKeys = new();
        public readonly Dictionary<int, HttpStatusCode> Broken = new();
        public int BusyReplies;
        public int HiddenTasks;
        public bool TokenWorks = true;

        public HttpClient CreateClient() => new(this, disposeHandler: false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request);
            var path = request.RequestUri!.AbsolutePath;
            var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries); // api, v2|v3, ...

            if (path == "/api/v3/me") return Reply(TokenWorks ? HttpStatusCode.OK : HttpStatusCode.Unauthorized, new { id = 1 });
            if (path == "/api/v3/challenges") return Reply(HttpStatusCode.OK, new { items = Array.Empty<object>() });
            if (path.EndsWith("/challenges")) return Reply(HttpStatusCode.OK, Array.Empty<object>());
            if (path.StartsWith("/api/v2/project/")) return Reply(HttpStatusCode.OK, new { id = 1, name = "p", enabled = true, owner = 7 });

            var id = int.Parse(parts[3]);
            if (request.Method == HttpMethod.Put) return await UploadAsync(id, request);

            var tasks = Challenges[id];
            if (path.StartsWith("/api/v2/"))
            {
                return Reply(HttpStatusCode.OK, tasks.Take(tasks.Count - HiddenTasks).Select((t, i) => new
                {
                    id = id * 1000 + i,
                    name = t.Key,
                    status = t.Status,
                    geometries = JsonNode.Parse(Line(t.Key, "stored")),
                }));
            }

            return Reply(HttpStatusCode.OK, new
            {
                counts = new
                {
                    open = tasks.Count(t => t.Status is 0 or 3),
                    closed = tasks.Count(t => t.Status is 4 or 9),
                    resolved = tasks.Count(t => t.Status is not (0 or 3 or 4 or 9)),
                },
            });
        }

        private async Task<HttpResponseMessage> UploadAsync(int id, HttpRequestMessage request)
        {
            if (BusyReplies-- > 0) return Reply(HttpStatusCode.ServiceUnavailable, new { title = "busy" });
            if (Broken.TryGetValue(id, out var status)) return Reply(status, new { title = "broken" });

            var features = (await request.Content!.ReadAsStringAsync())
                .Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(l => JsonNode.Parse(l)!.AsObject()).ToList();
            var keys = features.Select(f => (string)f["id"]!).ToList();

            var errors = keys.Select((k, i) => new { line = i + 1, key = k, pointer = "/geometry", message = "is invalid" })
                .Where(e => RefusedKeys.Contains(e.key)).ToList();
            if (errors.Count > 0) return Reply(HttpStatusCode.UnprocessableEntity, new { title = "invalid", errors });

            Uploads.Add((id, features));
            var tasks = Challenges[id];
            int created = 0, closed = 0, reopened = 0;
            for (var i = 0; i < tasks.Count; i++)
            {
                var sent = keys.Contains(tasks[i].Key);
                if (sent && tasks[i].Status is 4 or 9) { tasks[i] = (tasks[i].Key, 0); reopened++; }
                if (!sent && tasks[i].Status is 0 or 3) { tasks[i] = (tasks[i].Key, 9); closed++; }
            }
            foreach (var key in keys.Where(k => tasks.All(t => t.Key != k)).ToList())
            {
                tasks.Add((key, 0));
                created++;
            }
            return Reply(HttpStatusCode.OK, new { created, updated = 0, unchanged = 0, reopened, closed, open_tasks = 0 });
        }

        private static HttpResponseMessage Reply(HttpStatusCode code, object body) =>
            new(code) { Content = new StringContent(JsonSerializer.Serialize(body)) };
    }

    private FakeMaproulette _server = null!;
    private BikeShareSystem _system = null!;
    private string? _previousToken;

    private static string Line(string key, string name) =>
        "{\"type\":\"FeatureCollection\",\"features\":[{\"type\":\"Feature\"," +
        "\"geometry\":{\"type\":\"Point\",\"coordinates\":[-79.4,43.65]}," +
        $"\"properties\":{{\"address\":\"{key}\",\"name\":\"{name}\"}}}}]}}";

    [SetUp]
    public void SetUp()
    {
        _previousToken = Environment.GetEnvironmentVariable("MAPROULETTE_API_KEY");
        Environment.SetEnvironmentVariable("MAPROULETTE_API_KEY", "mrt_test");
        _server = new FakeMaproulette();
        MaprouletteApi.HttpFactory = _server;
        MaprouletteApi.Delay = _ => Task.CompletedTask;
        MaprouletteSync.DryRun = false;

        _system = new BikeShareSystem
        {
            Id = 1, Name = "SyncTest-" + Guid.NewGuid().ToString("N"), City = "C",
            GbfsApi = "https://example", GbfsSystemId = "s", MaprouletteProjectId = 1
        };
        var manifest = new MaprouletteManifest();
        manifest.Challenges["added"] = new() { ChallengeId = Added, Name = "added" };
        manifest.Challenges["duplicates"] = new() { ChallengeId = Duplicates, Name = "duplicates" };
        manifest.Save(_system.Name);
        _server.Challenges[Added] = new();
        _server.Challenges[Duplicates] = new();
    }

    [TearDown]
    public void TearDown()
    {
        Environment.SetEnvironmentVariable("MAPROULETTE_API_KEY", _previousToken);
        MaprouletteApi.HttpFactory = new DefaultMaprouletteHttpClientFactory();
        MaprouletteApi.Delay = Task.Delay;
        MaprouletteSync.DryRun = false;
        Directory.Delete(Path.GetDirectoryName(FileManager.GetSystemFullPath(_system.Name, "x"))!, recursive: true);
    }

    private void Missing(params string[] keys) =>
        File.WriteAllText(FileManager.GetSystemFullPath(_system.Name, "bikeshare_missing_in_osm.geojson"),
            string.Join("\n", keys.Select(k => "\u001e" + Line(k, "new"))));

    private Task<MaprouletteSync.SyncOutcome> Refresh(string[] osm, string[] gbfs) =>
        MaprouletteSync.RefreshAsync(_system, osm.ToHashSet(), gbfs.ToHashSet());

    private int StatusOf(int challenge, string key) => _server.Challenges[challenge].Single(t => t.Key == key).Status;

    [Test]
    public async Task UploadCarriesEveryTaskThatShouldStayOpen()
    {
        _server.Challenges[Added].AddRange(new[]
        {
            ("stays", 0), ("not-in-file", 0), ("skipped", 3), ("mapped", 0), ("gone", 0),
            ("fixed", 1), ("closed-earlier", 4),
        });
        Missing("stays", "brand-new", "closed-earlier", "fixed");

        var outcome = await Refresh(
            osm: new[] { "mapped" },
            gbfs: new[] { "stays", "not-in-file", "skipped", "mapped", "fixed", "closed-earlier", "brand-new" });

        Assert.That(outcome.Failures, Is.Empty);
        Assert.That((outcome.Created, outcome.Closed), Is.EqualTo((1, 2)));

        var upload = _server.Uploads.Single();
        Assert.That(upload.Features.Select(f => (string)f["id"]!),
            Is.EqualTo(new[] { "stays", "not-in-file", "skipped", "brand-new" }));
        Assert.That((string?)upload.Features[0]["properties"]!["name"], Is.EqualTo("stored"),
            "a kept task goes back as MapRoulette has it");
        Assert.That(StatusOf(Added, "mapped"), Is.EqualTo(MaprouletteApi.StatusClosed));
        Assert.That(StatusOf(Added, "fixed"), Is.EqualTo(MaprouletteApi.StatusFixed));
        Assert.That(StatusOf(Added, "closed-earlier"), Is.EqualTo(MaprouletteApi.StatusDeleted));
    }

    [Test]
    public async Task AWinterFeedNeitherRemovesStationsNorClosesTheirTasks()
    {
        const int removed = 102;
        var manifest = MaprouletteManifest.Load(_system.Name);
        manifest.Challenges["removed"] = new() { ChallengeId = removed, Name = "removed" };
        manifest.Save(_system.Name);
        _server.Challenges[removed] = new() { ("really-deleted", 0), ("back", 0), ("open", 0) };
        _server.Challenges[Added].Add(("hibernating", 0));
        File.WriteAllText(FileManager.GetSystemFullPath(_system.Name, "bikeshare_extra_in_osm.geojson"), Line("asleep", "x"));

        var outcome = await MaprouletteSync.RefreshAsync(_system,
            osmKeys: new HashSet<string> { "asleep", "back", "open" },
            gbfsKeys: new HashSet<string> { "back" }, isPartialFeed: true);

        Assert.That(outcome.Failures, Is.Empty);
        Assert.That(outcome.Created, Is.EqualTo(0));
        Assert.That(StatusOf(Added, "hibernating"), Is.EqualTo(0));
        Assert.That(StatusOf(removed, "open"), Is.EqualTo(0));
        // Presence is still evidence: in the feed again, or gone from OSM.
        Assert.That(StatusOf(removed, "back"), Is.EqualTo(MaprouletteApi.StatusClosed));
        Assert.That(StatusOf(removed, "really-deleted"), Is.EqualTo(MaprouletteApi.StatusClosed));
    }

    [TestCase(1134, 262, true)]   // Bixi, December 2026
    [TestCase(1134, 901, true)]   // Bixi, two weeks into the shutdown
    [TestCase(1134, 1108, false)] // Bixi, September
    [TestCase(270, 262, false)]   // Mobi
    [TestCase(1082, 1085, false)] // Toronto
    public void PartialFeedIsToldFromAFullOne(int osm, int gbfs, bool partial)
    {
        Assert.That(ChallengeSyncPlan.IsPartialFeed(osm, gbfs), Is.EqualTo(partial));
    }

    [Test]
    public async Task NothingToChangeMeansNoUpload()
    {
        _server.Challenges[Added].Add(("a", 0));
        Missing("a");

        var outcome = await Refresh(osm: Array.Empty<string>(), gbfs: new[] { "a" });

        Assert.That(_server.Uploads, Is.Empty);
        Assert.That(outcome.Failures, Is.Empty);
    }

    [Test]
    public async Task ClosingTheLastOpenTaskSendsAnEmptyUpload()
    {
        _server.Challenges[Duplicates].AddRange(new[] { ("node/1", 0), ("node/2", 5) });

        var outcome = await Refresh(osm: Array.Empty<string>(), gbfs: Array.Empty<string>());

        Assert.That(outcome.Failures, Is.Empty);
        Assert.That(_server.Uploads.Single().Features, Is.Empty);
        Assert.That(StatusOf(Duplicates, "node/1"), Is.EqualTo(MaprouletteApi.StatusClosed));
        Assert.That(StatusOf(Duplicates, "node/2"), Is.EqualTo(MaprouletteApi.StatusAlreadyFixed));
    }

    [Test]
    public async Task OneRefusedNewTaskDoesNotStopTheRestButFailsTheSync()
    {
        _server.Challenges[Added].Add(("old", 0));
        _server.RefusedKeys.Add("bad");
        Missing("old", "bad", "good");

        var outcome = await Refresh(osm: Array.Empty<string>(), gbfs: new[] { "old", "bad", "good" });

        Assert.That(outcome.Created, Is.EqualTo(1));
        Assert.That(StatusOf(Added, "good"), Is.EqualTo(0));
        Assert.That(StatusOf(Added, "old"), Is.EqualTo(0));
        Assert.That(outcome.Failures.Single(), Does.Contain("bad").And.Contain("is invalid"));
        Assert.That(MaprouletteManifest.Load(_system.Name).Challenges["added"].TaskKeys, Is.EqualTo(new[] { "good" }));
    }

    [Test]
    public async Task ARefusedExistingTaskIsNeverDroppedToMakeTheUploadPass()
    {
        _server.Challenges[Added].Add(("old", 0));
        _server.RefusedKeys.Add("old");
        Missing("old", "good");

        var outcome = await Refresh(osm: Array.Empty<string>(), gbfs: new[] { "old", "good" });

        Assert.That(_server.Uploads, Is.Empty);
        Assert.That(StatusOf(Added, "old"), Is.EqualTo(0));
        Assert.That(outcome.Failures.Single(), Does.Contain("old"));
    }

    [Test]
    public async Task AFailedChallengeDoesNotStopTheNextOne()
    {
        Missing("new");
        _server.Broken[Added] = HttpStatusCode.Forbidden;
        _server.Challenges[Duplicates].Add(("node/5", 0));

        var outcome = await Refresh(osm: Array.Empty<string>(), gbfs: new[] { "new" });

        Assert.That(outcome.Failures.Single(), Does.StartWith("added:").And.Contain("403"));
        Assert.That(outcome.Closed, Is.EqualTo(1));
        Assert.That(StatusOf(Duplicates, "node/5"), Is.EqualTo(MaprouletteApi.StatusClosed));
    }

    [Test]
    public async Task AShortTaskListUploadsNothing()
    {
        _server.Challenges[Added].AddRange(new[] { ("a", 0), ("b", 0) });
        _server.HiddenTasks = 1;
        Missing("a", "b", "c");

        // The duplicates challenge is empty; hide nothing there.
        _server.Challenges[Duplicates].Add(("node/1", 1));
        var outcome = await Refresh(osm: Array.Empty<string>(), gbfs: new[] { "a", "b", "c" });

        Assert.That(_server.Uploads, Is.Empty);
        Assert.That(outcome.Failures, Has.Some.Contains("has 2 tasks but 1 were listed"));
    }

    [Test]
    public async Task ABusyServerIsAskedAgain()
    {
        _server.BusyReplies = 2;
        Missing("new");

        var outcome = await Refresh(osm: Array.Empty<string>(), gbfs: new[] { "new" });

        Assert.That(outcome.Failures, Is.Empty);
        Assert.That(outcome.Created, Is.EqualTo(1));
    }

    [Test]
    public async Task DryRunReportsTheChangesWithoutATokenOrAWrite()
    {
        Environment.SetEnvironmentVariable("MAPROULETTE_API_KEY", null);
        MaprouletteSync.DryRun = true;
        _server.Challenges[Added].Add(("mapped", 0));
        Missing("new");

        var outcome = await Refresh(osm: new[] { "mapped" }, gbfs: new[] { "mapped", "new" });

        Assert.That((outcome.Created, outcome.Closed), Is.EqualTo((1, 1)));
        Assert.That(outcome.Notes, Has.Some.Contains("+ new").And.Some.Contains("- mapped (task 101000): the station is in OSM now"));
        Assert.That(_server.Requests, Has.All.Property("Method").EqualTo(HttpMethod.Get));
        Assert.That(MaprouletteManifest.Load(_system.Name).Challenges["added"].TaskKeys, Is.Empty);
    }

    [Test]
    public async Task TheTokenGoesOnlyToWrites()
    {
        Missing("new");
        await Refresh(osm: Array.Empty<string>(), gbfs: new[] { "new" });

        foreach (var request in _server.Requests)
        {
            Assert.That(request.Headers.Authorization?.ToString(),
                Is.EqualTo(request.Method == HttpMethod.Put ? "Bearer mrt_test" : null), request.RequestUri!.ToString());
        }
    }

    [Test]
    public async Task AMissingChallengeIsReportedNotCreated()
    {
        File.WriteAllText(FileManager.GetSystemFullPath(_system.Name, "bikeshare_extra_in_osm.geojson"), Line("9", "x"));

        var outcome = await Refresh(osm: new[] { "9" }, gbfs: Array.Empty<string>());

        Assert.That(outcome.Failures.Single(), Does.StartWith("removed:")
            .And.Contain($"{_system.Name} — OSM stations no longer in the feed"));
    }

    [Test]
    public async Task AnOldApiKeyIsNamedAsTheProblemAndNotPrinted()
    {
        Environment.SetEnvironmentVariable("MAPROULETTE_API_KEY", "2189|secret");
        var ex = (await Assert.ThrowsAsync<InvalidOperationException>(MaprouletteApi.CheckTokenAsync))!;
        Assert.That(ex.Message, Does.Contain("old MapRoulette API key").And.Not.Contain("secret"));
        Assert.That(_server.Requests, Is.Empty);
    }

    [Test]
    public async Task ARejectedTokenFailsTheCheckEvenThoughTheProjectIsReadable()
    {
        _server.TokenWorks = false;
        await Assert.ThrowsAsync<UnauthorizedAccessException>(
            () => new prepareBikeParking.ServicesImpl.MaprouletteService().ValidateProjectAsync(1));
    }

    [Test]
    public async Task ValidProjectAndTokenPass()
    {
        Assert.That(await new prepareBikeParking.ServicesImpl.MaprouletteService().ValidateProjectAsync(1), Is.True);
    }

    [Test]
    public async Task AnIncompleteSyncFailsTheRunAndItsReport()
    {
        _server.Broken[Added] = HttpStatusCode.Forbidden;
        var flows = Flows(osm: new List<GeoPoint> { new() { id = "1", name = "A", lat = "43.65", lon = "-79.4" } });
        Missing("new");

        var ex = (await Assert.CatchAsync(() => flows.RunSystemFlow(1)))!;

        Assert.That(ex.Message, Does.Contain("403"));
        Assert.That(Report(), Does.Contain("FAILED").And.Contain("403"));
    }

    [Test]
    public async Task AFailedOsmFetchFailsTheRunAndItsReport()
    {
        var flows = Flows(osm: null);
        await Assert.CatchAsync(() => flows.RunSystemFlow(1));
        Assert.That(Report(), Does.Contain("FAILED").And.Contain("overpass down"));
        Assert.That(_server.Uploads, Is.Empty);
    }

    private string Report() => File.ReadAllText(FileManager.GetSystemFullPath(_system.Name, "last_run.md"));

    private BikeShareFlows Flows(List<GeoPoint>? osm)
    {
        var stations = new List<GeoPoint> { new() { id = "1", name = "A", lat = "43.65", lon = "-79.4" } };
        var none = (new List<GeoPoint>(), new List<GeoPoint>(), new List<GeoPoint>(), new List<(GeoPoint current, GeoPoint old)>());

        var loader = new Mock<IBikeShareSystemLoader>();
        loader.Setup(l => l.LoadByIdAsync(1)).ReturnsAsync(_system);
        var gbfs = new Mock<IBikeShareDataFetcher>();
        gbfs.Setup(f => f.FetchStationsAsync(It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync(stations);
        var osmFetcher = new Mock<IOSMDataFetcher>();
        var fetch = osmFetcher.Setup(o => o.FetchOsmStationsAsync(It.IsAny<string>(), It.IsAny<string>()));
        if (osm == null) fetch.ThrowsAsync(new Exception("overpass down")); else fetch.ReturnsAsync(osm);
        var comparer = new Mock<IComparerService>();
        comparer.Setup(c => c.Compare(It.IsAny<List<GeoPoint>>(), It.IsAny<List<GeoPoint>>(), It.IsAny<double>())).Returns(none);
        var git = new Mock<IGitReader>();
        git.Setup(g => g.GetLastCommitDate(It.IsAny<string>())).Returns(DateTime.UtcNow);
        git.Setup(g => g.GetLastCommittedVersion(It.IsAny<string>())).Returns("");
        var setup = new Mock<ISystemSetupService>();
        setup.Setup(s => s.ValidateSystem(It.IsAny<string>(), false))
            .Returns(new SystemValidationResult { SystemName = _system.Name, IsValid = true });
        var paths = new Mock<IFilePathProvider>();
        paths.Setup(p => p.GetSystemFullPath(It.IsAny<string>(), It.IsAny<string>()))
            .Returns((string s, string f) => FileManager.GetSystemFullPath(s, f));
        var prompt = new Mock<IPromptService>();
        prompt.Setup(p => p.ReadConfirmation(It.IsAny<string>(), 'n')).Returns('y');

        return new BikeShareFlows(gbfs.Object, osmFetcher.Object, new Mock<IGeoJsonWriter>().Object, comparer.Object,
            git.Object, new prepareBikeParking.ServicesImpl.MaprouletteService(), setup.Object, paths.Object,
            prompt.Object, loader.Object, new Mock<IOsmChangeWriter>().Object);
    }
}
