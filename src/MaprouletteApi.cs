using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Serilog;

[assembly: InternalsVisibleTo("prepareBikeParking.Tests")]

namespace prepareBikeParking;

public interface IMaprouletteHttpClientFactory
{
    HttpClient CreateClient();
}

public class DefaultMaprouletteHttpClientFactory : IMaprouletteHttpClientFactory
{
    // An upload is applied before it is answered, and the server allows itself two
    // minutes per statement, so the default 100 seconds is too short.
    public HttpClient CreateClient() => new() { Timeout = TimeSpan.FromMinutes(6) };
}

/// <summary>
/// The MapRoulette endpoints needed to keep a challenge alive across runs.
///
/// Two API versions, on purpose. MapRoulette removed API keys in autumn 2026; the
/// personal access tokens (mrt_...) that replaced them work only on v3, and v3 has
/// one way to write tasks: PUT the complete set. v3 cannot list tasks yet, so reads
/// still use v2, which is public and gets no credentials.
///
/// The sibling against-interpolation project does the same in interp/maproulette.py.
/// </summary>
public static class MaprouletteApi
{
    public const string ApiV2 = "https://maproulette.org/api/v2";
    public const string ApiV3 = "https://maproulette.org/api/v3";

    private const string TokenVariable = "MAPROULETTE_API_KEY";
    private const string TokenPrefix = "mrt_";
    private const int MaxBusyAttempts = 4;

    // MapRoulette's fixed task status enum.
    public const int StatusCreated = 0;
    public const int StatusFixed = 1;
    public const int StatusFalsePositive = 2;
    public const int StatusSkipped = 3;
    public const int StatusDeleted = 4;
    public const int StatusAlreadyFixed = 5;
    public const int StatusTooHard = 6;
    /// <summary>What a v3 upload gives an open task that it leaves out.</summary>
    public const int StatusClosed = 9;

    /// <summary>
    /// The open statuses, and the only ones a refresh may change. Everything else is a
    /// mapper's judgment - if someone marked a task Fixed, Not an Issue or Too Difficult,
    /// an automated run has no business reversing it.
    /// </summary>
    public static readonly HashSet<int> RefreshableStatuses = new() { StatusCreated, StatusSkipped };

    internal static IMaprouletteHttpClientFactory HttpFactory { get; set; } = new DefaultMaprouletteHttpClientFactory();

    /// <summary>Replaced in tests so that retries do not wait.</summary>
    internal static Func<TimeSpan, Task> Delay { get; set; } = Task.Delay;

    /// <param name="Feature">The task's stored GeoJSON Feature, needed to send the task back unchanged.</param>
    public sealed record TaskInfo(long Id, string Name, int Status, JsonObject? Feature = null);

    /// <param name="IsNew">False for a task the challenge already has, which must not be dropped.</param>
    public sealed record UploadTask(string Key, JsonObject Feature, bool IsNew);

    public sealed record RefusedTask(string Key, string Reason);

    public sealed record UploadResult(int Created, int Closed, int Reopened, IReadOnlyList<RefusedTask> Refused);

    /// <summary>
    /// The access token, or an exception saying how to get one.
    /// </summary>
    internal static string Token()
    {
        var token = Environment.GetEnvironmentVariable(TokenVariable)?.Trim();
        if (string.IsNullOrEmpty(token))
        {
            throw new InvalidOperationException($"{TokenVariable} environment variable is not set. {HowToGetAToken}");
        }

        if (!token.StartsWith(TokenPrefix, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"{TokenVariable} holds an old MapRoulette API key, and MapRoulette no longer accepts those. {HowToGetAToken}");
        }

        return token;
    }

    private const string HowToGetAToken =
        "Create an access token with the challenges:write scope in your maproulette.org settings " +
        "(it starts with mrt_) and put it in " + TokenVariable + ".";

    private static async Task<HttpResponseMessage> GetPublicAsync(string url)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        return await HttpFactory.CreateClient().SendAsync(request);
    }

    private static async Task<HttpResponseMessage> SendWithTokenAsync(HttpMethod method, string url, HttpContent? content = null)
    {
        using var request = new HttpRequestMessage(method, url) { Content = content };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token());
        return await HttpFactory.CreateClient().SendAsync(request);
    }

    private static async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response, string what)
    {
        var body = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"{what} failed ({(int)response.StatusCode}): {body}");
        }
        return JsonSerializer.Deserialize<JsonElement>(body);
    }

    /// <summary>
    /// Ask MapRoulette who the token belongs to. Reading a project proves nothing
    /// about the token, because projects are public: for weeks every run reported a
    /// "validated" project with a key that no longer worked.
    /// </summary>
    public static async Task CheckTokenAsync()
    {
        var response = await SendWithTokenAsync(HttpMethod.Get, $"{ApiV3}/me");
        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            throw new UnauthorizedAccessException(
                $"MapRoulette rejected the access token in {TokenVariable}: it is wrong, revoked, expired, " +
                $"or went unused for 90 days. {HowToGetAToken}");
        }
        await ReadJsonAsync(response, "Checking the MapRoulette access token");
    }

    /// <summary>Check that the project exists. Public, so it needs no token.</summary>
    public static async Task<bool> ValidateProjectAsync(int projectId)
    {
        var response = await GetPublicAsync($"{ApiV2}/project/{projectId}");
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            throw new ArgumentException($"MapRoulette project {projectId} not found. Please verify the project ID.");
        }

        var project = await ReadJsonAsync(response, $"Reading MapRoulette project {projectId}");
        if (!project.TryGetProperty("name", out var name)) return false;

        Log.Information("Found Maproulette project {Name} (ID: {Id})", name.GetString(), projectId);
        if (project.TryGetProperty("enabled", out var enabled) && !enabled.GetBoolean())
        {
            Log.Warning("Project {Id} is disabled; tasks may not be visible", projectId);
            ConsoleUI.PrintWarning($"Project {projectId} is disabled; tasks may not be visible.");
        }
        return true;
    }

    /// <summary>
    /// Find a challenge by exact name: first in the project, then among the other
    /// challenges of the project's owner. v3 creates challenges in the owner's default
    /// project and cannot move them yet, so a challenge made by hand may be there.
    /// </summary>
    public static async Task<int?> FindChallengeByNameAsync(int projectId, string name)
    {
        var listed = await ReadJsonAsync(
            await GetPublicAsync($"{ApiV2}/project/{projectId}/challenges?limit=1000"),
            $"Listing challenges of project {projectId}");
        if (listed.ValueKind == JsonValueKind.Array)
        {
            foreach (var challenge in listed.EnumerateArray())
            {
                if (HasName(challenge, name)) return challenge.GetProperty("id").GetInt32();
            }
        }

        var project = await ReadJsonAsync(
            await GetPublicAsync($"{ApiV2}/project/{projectId}"), $"Reading MapRoulette project {projectId}");
        if (!project.TryGetProperty("owner", out var owner)) return null;

        var found = await ReadJsonAsync(
            await GetPublicAsync($"{ApiV3}/challenges?archived=false&limit=100&q={Uri.EscapeDataString(name)}"),
            $"Searching for challenge '{name}'");
        if (!found.TryGetProperty("items", out var items)) return null;

        foreach (var challenge in items.EnumerateArray())
        {
            if (HasName(challenge, name) &&
                challenge.GetProperty("owner").GetProperty("osm_id").GetInt64() == owner.GetInt64())
            {
                return challenge.GetProperty("id").GetInt32();
            }
        }

        return null;
    }

    private static bool HasName(JsonElement challenge, string name) =>
        challenge.TryGetProperty("name", out var n) && string.Equals(n.GetString(), name, StringComparison.Ordinal);

    /// <summary>
    /// Every task in the challenge, in any status.
    ///
    /// The result decides which tasks an upload keeps, and an upload closes whatever it
    /// leaves out, so a short read must never pass for the whole challenge. The number
    /// of tasks is checked against v3's own count.
    /// </summary>
    public static async Task<List<TaskInfo>> GetTasksAsync(int challengeId)
    {
        var tasks = new Dictionary<long, TaskInfo>();
        const int limit = 1000;

        for (var page = 0; ; page++)
        {
            var batch = await ReadJsonAsync(
                await GetPublicAsync($"{ApiV2}/challenge/{challengeId}/tasks?limit={limit}&page={page}"),
                $"Listing tasks of challenge {challengeId}");
            if (batch.ValueKind != JsonValueKind.Array)
            {
                throw new InvalidOperationException($"Listing tasks of challenge {challengeId} did not return a list.");
            }

            foreach (var task in batch.EnumerateArray())
            {
                var id = task.GetProperty("id").GetInt64();
                var name = task.GetProperty("name").GetString() ?? "";
                tasks[id] = new TaskInfo(id, name, task.GetProperty("status").GetInt32(), StoredFeature(task, name));
            }

            if (batch.GetArrayLength() < limit) break;
        }

        var challenge = await ReadJsonAsync(
            await GetPublicAsync($"{ApiV3}/challenges/{challengeId}"), $"Reading challenge {challengeId}");
        var counts = challenge.GetProperty("counts");
        var expected = counts.GetProperty("open").GetInt64() +
                       counts.GetProperty("resolved").GetInt64() +
                       counts.GetProperty("closed").GetInt64();
        if (tasks.Count != expected)
        {
            throw new InvalidOperationException(
                $"Challenge {challengeId} has {expected} tasks but {tasks.Count} were listed. " +
                "Nothing was uploaded, because an upload closes every task it does not include.");
        }

        return tasks.Values.ToList();
    }

    private static JsonObject? StoredFeature(JsonElement task, string name)
    {
        if (!task.TryGetProperty("geometries", out var geometries) ||
            geometries.ValueKind != JsonValueKind.Object)
        {
            return null;
        }
        return ToFeature(geometries.GetRawText(), name);
    }

    /// <summary>
    /// Turn a FeatureCollection holding one feature into the Feature that v3 expects.
    /// v3 matches tasks by the feature's id, so that is the stable key. "@id" carries
    /// the key as well, as it does on every task uploaded before v3.
    /// </summary>
    /// <returns>null unless the collection holds exactly one feature with a geometry.</returns>
    internal static JsonObject? ToFeature(string featureCollectionJson, string key)
    {
        if (JsonNode.Parse(featureCollectionJson) is not JsonObject root ||
            root["features"] is not JsonArray { Count: 1 } features ||
            features[0]?["geometry"] is not JsonObject geometry)
        {
            return null;
        }

        var properties = features[0]!["properties"]?.DeepClone() as JsonObject ?? new JsonObject();
        properties["@id"] = key;
        return new JsonObject
        {
            ["type"] = "Feature",
            ["id"] = key,
            ["geometry"] = geometry.DeepClone(),
            ["properties"] = properties,
        };
    }

    /// <summary>
    /// Replace the challenge's open tasks with exactly these.
    ///
    /// The server applies an upload whole or not at all, and one bad feature rejects it.
    /// A refused new task is dropped and the rest sent again. A refused task that the
    /// challenge already has is a different matter: leaving it out would close it, so
    /// then nothing is uploaded and this throws.
    /// </summary>
    public static async Task<UploadResult> UploadTasksAsync(int challengeId, IReadOnlyList<UploadTask> tasks)
    {
        var remaining = tasks.ToList();
        var refused = new List<RefusedTask>();

        while (true)
        {
            var response = await PutTasksAsync(challengeId, remaining);
            var body = await response.Content.ReadAsStringAsync();

            if (response.IsSuccessStatusCode)
            {
                var summary = JsonSerializer.Deserialize<JsonElement>(body);
                return new UploadResult(
                    summary.GetProperty("created").GetInt32(),
                    summary.GetProperty("closed").GetInt32(),
                    summary.GetProperty("reopened").GetInt32(),
                    refused);
            }

            var rejected = response.StatusCode == HttpStatusCode.UnprocessableEntity
                ? RejectedTasks(body, remaining)
                : new Dictionary<UploadTask, string>();
            if (rejected.Count == 0)
            {
                throw new InvalidOperationException(
                    $"Uploading tasks to challenge {challengeId} failed ({(int)response.StatusCode}): {body}");
            }

            var existing = rejected.Where(r => !r.Key.IsNew).ToList();
            if (existing.Count > 0)
            {
                throw new InvalidOperationException(
                    $"Challenge {challengeId} was not updated: MapRoulette refuses {existing.Count} task(s) it already has, " +
                    "and leaving them out would close them: " +
                    string.Join("; ", existing.Select(r => $"{r.Key.Key} {r.Value}")));
            }

            foreach (var (task, reason) in rejected)
            {
                Log.Error("MapRoulette refused new task {Key} for challenge {ChallengeId}: {Reason}", task.Key, challengeId, reason);
                refused.Add(new RefusedTask(task.Key, reason));
                remaining.Remove(task);
            }
        }
    }

    private static async Task<HttpResponseMessage> PutTasksAsync(int challengeId, IReadOnlyList<UploadTask> tasks)
    {
        var ndjson = string.Join("\n", tasks.Select(t => t.Feature.ToJsonString()));

        for (var attempt = 1; ; attempt++)
        {
            var response = await SendWithTokenAsync(
                HttpMethod.Put,
                $"{ApiV3}/challenges/{challengeId}/tasks",
                new StringContent(ndjson, Encoding.UTF8, new MediaTypeHeaderValue("application/x-ndjson")));

            if (response.StatusCode != HttpStatusCode.ServiceUnavailable || attempt == MaxBusyAttempts)
            {
                return response;
            }

            var wait = response.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(10 * attempt);
            Log.Warning("MapRoulette is busy; retrying challenge {ChallengeId} in {Wait}", challengeId, wait);
            await Delay(wait);
        }
    }

    /// <summary>Match a 422's errors to the tasks they are about, by key or by line.</summary>
    private static Dictionary<UploadTask, string> RejectedTasks(string problemJson, IReadOnlyList<UploadTask> sent)
    {
        var rejected = new Dictionary<UploadTask, string>(ReferenceEqualityComparer.Instance);
        JsonElement problem;
        try
        {
            problem = JsonSerializer.Deserialize<JsonElement>(problemJson);
        }
        catch (JsonException)
        {
            return rejected;
        }

        if (problem.ValueKind != JsonValueKind.Object ||
            !problem.TryGetProperty("errors", out var errors) ||
            errors.ValueKind != JsonValueKind.Array)
        {
            return rejected;
        }

        foreach (var error in errors.EnumerateArray())
        {
            UploadTask? task = null;
            if (error.TryGetProperty("line", out var line) && line.TryGetInt32(out var number) &&
                number >= 1 && number <= sent.Count)
            {
                task = sent[number - 1];
            }
            else if (error.TryGetProperty("key", out var key))
            {
                task = sent.FirstOrDefault(t => t.Key == key.GetString());
            }

            // An error about no particular task cannot be solved by dropping one.
            if (task == null) return new Dictionary<UploadTask, string>();

            var pointer = error.TryGetProperty("pointer", out var p) ? p.GetString() + " " : "";
            var message = error.TryGetProperty("message", out var m) ? m.GetString() : "refused";
            rejected.TryAdd(task, pointer + message);
        }

        return rejected;
    }
}
