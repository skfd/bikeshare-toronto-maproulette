using System.Text.Json;
using Serilog;

namespace prepareBikeParking;

/// <summary>
/// Keeps one long-lived MapRoulette challenge per system per change type in step
/// with the current comparison, instead of creating a new dated challenge on every
/// run.
///
/// The old behaviour was survivable by hand - you only ran the tool when you meant
/// to work the tasks. On a weekly schedule it produced a fresh duplicate challenge
/// every week for every station nobody had got to yet, and a mapper working the
/// older one did redundant work.
/// </summary>
public static class MaprouletteSync
{
    /// <summary>
    /// Set by --dry-run: work out what a sync would change, and change nothing. Needs
    /// no access token, because everything it reads is public.
    /// </summary>
    public static bool DryRun { get; set; }

    /// <summary>One challenge type: where its tasks come from and how it is described.</summary>
    private sealed record ChallengeKind(
        string Key,
        string TitleSuffix,
        string SourceFile,
        string InstructionFile);

    private static readonly ChallengeKind[] Kinds =
    {
        new("added", "Stations missing in OSM", "bikeshare_missing_in_osm.geojson",
            Path.Combine("instructions", "added.md")),
        new("removed", "OSM stations no longer in the feed", "bikeshare_extra_in_osm.geojson",
            Path.Combine("instructions", "removed.md")),
        new("duplicates", "Duplicate ref values", "bikeshare_osm_duplicates.geojson",
            Path.Combine("instructions", "duplicates.md")),
    };

    /// <param name="Failures">What did not get synced. Any entry means the run failed.</param>
    public sealed record SyncOutcome(
        int Created,
        int Closed,
        IReadOnlyList<string> Notes,
        IReadOnlyList<string> Failures);

    /// <summary>
    /// Bring every challenge for a system up to date.
    /// </summary>
    /// <param name="osmKeys">Every station key present in this run's OSM fetch.</param>
    /// <param name="gbfsKeys">Every station key present in this run's GBFS fetch.</param>
    /// <param name="isNewSystem">First run for this system: no removal tasks.</param>
    /// <param name="isPartialFeed">
    /// The feed leaves out many stations that exist (see
    /// <see cref="ChallengeSyncPlan.IsPartialFeed"/>), so a station's absence from it
    /// creates no removal task and closes no task.
    /// </param>
    public static async Task<SyncOutcome> RefreshAsync(
        BikeShareSystem system,
        IReadOnlySet<string> osmKeys,
        IReadOnlySet<string> gbfsKeys,
        bool isNewSystem = false,
        bool isPartialFeed = false)
    {
        var manifest = MaprouletteManifest.Load(system.Name);
        manifest.ProjectId = system.MaprouletteProjectId;

        var created = 0;
        var closed = 0;
        var notes = new List<string>();
        var failures = new List<string>();

        foreach (var kind in Kinds)
        {
            // On a system's first run there is no baseline, so everything already
            // in OSM looks like it should be deleted. Proposing that unattended
            // would be catastrophic; added/duplicates are still safe.
            if (isNewSystem && kind.Key == "removed")
            {
                Log.Information("New system {System}: skipping the removal challenge to preserve existing OSM data.", system.Name);
                notes.Add("removed: skipped (new system)");
                continue;
            }

            try
            {
                var (added, shut) = await RefreshKindAsync(system, kind, manifest, osmKeys, gbfsKeys, isPartialFeed, notes, failures);
                created += added;
                closed += shut;
            }
            catch (Exception ex)
            {
                // One challenge type failing must not abandon the others, nor lose
                // the manifest updates already made for them.
                Log.Error(ex, "Refresh failed for {System} / {Kind}", system.Name, kind.Key);
                failures.Add($"{kind.Key}: {ex.Message}");
            }
        }

        if (!DryRun) manifest.Save(system.Name);
        return new SyncOutcome(created, closed, notes, failures);
    }

    private static async Task<(int Created, int Closed)> RefreshKindAsync(
        BikeShareSystem system,
        ChallengeKind kind,
        MaprouletteManifest manifest,
        IReadOnlySet<string> osmKeys,
        IReadOnlySet<string> gbfsKeys,
        bool isPartialFeed,
        List<string> notes,
        List<string> failures)
    {
        var sourcePath = FileManager.GetSystemFullPath(system.Name, kind.SourceFile);
        var hasSource = File.Exists(sourcePath);
        var entries = hasSource ? ReadEntries(sourcePath) : new List<(string Key, string Line)>();

        if (isPartialFeed && kind.Key == "removed") entries.Clear();

        manifest.Challenges.TryGetValue(kind.Key, out var record);

        // Nothing to do and nothing to maintain: don't create an empty challenge.
        if (entries.Count == 0 && record == null)
        {
            return (0, 0);
        }

        var challengeName = $"{system.Name} — {kind.TitleSuffix}";

        if (record == null)
        {
            // The manifest may simply have been lost, or the challenge made by hand.
            //
            // Not created here: v3 is the only API that accepts our token, and it puts
            // every new challenge into the owner's default project.
            var challengeId = await MaprouletteApi.FindChallengeByNameAsync(system.MaprouletteProjectId, challengeName)
                ?? throw new InvalidOperationException(
                    $"{entries.Count} task(s) have no challenge to go to, and MapRoulette's API cannot create one in " +
                    $"project {system.MaprouletteProjectId}. Create a challenge named exactly \"{challengeName}\" on " +
                    $"maproulette.org, with the text of {kind.InstructionFile} as its instructions; the next run finds it by name.");

            record = new MaprouletteManifest.ChallengeRecord
            {
                ChallengeId = challengeId,
                Name = challengeName,
                CreatedAtUtc = DateTime.UtcNow,
            };
            manifest.Challenges[kind.Key] = record;
            Log.Information("Adopted existing challenge {Id} for {Name}", challengeId, challengeName);
        }

        var liveTasks = await MaprouletteApi.GetTasksAsync(record.ChallengeId);

        var (resolved, retired) = Evidence(kind.Key, liveTasks, osmKeys, gbfsKeys, isPartialFeed);
        var plan = ChallengeSyncPlan.Build(entries.Select(e => e.Key), liveTasks, resolved, retired);
        if (plan.IsEmpty)
        {
            if (!DryRun) record.RefreshedAtUtc = DateTime.UtcNow;
            return (0, 0);
        }

        if (DryRun)
        {
            notes.Add($"{challengeName} (challenge {record.ChallengeId}): " +
                      $"would create {plan.NewKeys.Count}, close {plan.Closures.Count}, keep {plan.Keep.Count} open");
            notes.AddRange(plan.NewKeys.Select(k => $"  + {k}"));
            notes.AddRange(plan.Closures.Select(c => $"  - {c.Key} (task {c.TaskId}): {Explain(kind.Key, c.Reason)}"));
            return (plan.NewKeys.Count, plan.Closures.Count);
        }

        var upload = BuildUpload(plan, entries);
        var result = await MaprouletteApi.UploadTasksAsync(record.ChallengeId, upload);

        foreach (var closure in plan.Closures)
        {
            Log.Information("Closed task {TaskId} ({Key}) in {Challenge}: {Reason}",
                closure.TaskId, closure.Key, record.Name, Explain(kind.Key, closure.Reason));
        }

        var refusedKeys = result.Refused.Select(r => r.Key).ToHashSet(StringComparer.Ordinal);
        foreach (var key in plan.NewKeys.Where(k => !refusedKeys.Contains(k)))
        {
            if (!record.TaskKeys.Contains(key)) record.TaskKeys.Add(key);
        }
        record.RefreshedAtUtc = DateTime.UtcNow;

        notes.Add($"{challengeName}: +{result.Created} new, {result.Closed} closed");
        failures.AddRange(result.Refused.Select(r => $"{kind.Key}: MapRoulette refused task {r.Key}: {r.Reason}"));
        if (result.Closed > plan.Closures.Count || result.Reopened > 0)
        {
            failures.Add($"{kind.Key}: challenge {record.ChallengeId} changed more than planned - " +
                         $"{result.Closed} closed instead of {plan.Closures.Count}, {result.Reopened} reopened");
        }

        return (result.Created, result.Closed);
    }

    /// <summary>
    /// The complete set of tasks that should be open afterwards: the kept ones exactly
    /// as MapRoulette stores them, then the new ones.
    /// </summary>
    internal static List<MaprouletteApi.UploadTask> BuildUpload(
        ChallengeSyncPlan.Plan plan,
        IEnumerable<(string Key, string Line)> entries)
    {
        var upload = new List<MaprouletteApi.UploadTask>();
        foreach (var task in plan.Keep)
        {
            var feature = task.Feature ?? throw new InvalidOperationException(
                $"Task {task.Id} ({task.Name}) cannot be sent back as it is stored, and leaving it out would close it.");
            upload.Add(new MaprouletteApi.UploadTask(task.Name, feature, IsNew: false));
        }

        var lines = entries.ToDictionary(e => e.Key, e => e.Line, StringComparer.Ordinal);
        foreach (var key in plan.NewKeys)
        {
            var feature = MaprouletteApi.ToFeature(lines[key], key) ?? throw new InvalidOperationException(
                $"The comparison file's entry for {key} is not one feature with a geometry.");
            upload.Add(new MaprouletteApi.UploadTask(key, feature, IsNew: true));
        }

        return upload;
    }

    /// <summary>What a closure's reason means for this kind of task; see <see cref="Evidence"/>.</summary>
    private static string Explain(string kindKey, string reason) => (kindKey, reason) switch
    {
        ("added", ChallengeSyncPlan.ReasonResolved) => "the station is in OSM now",
        ("added", _) => "the station left the feed",
        ("removed", ChallengeSyncPlan.ReasonResolved) => "the station is gone from OSM",
        ("removed", _) => "the station is back in the feed",
        _ => "the object is gone from OSM",
    };

    /// <summary>
    /// Which live tasks have primary evidence that they are finished or moot.
    /// Deliberately derived from this run's fetches, never from whether the key is
    /// still in the comparison file.
    /// </summary>
    private static (IReadOnlySet<string> Resolved, IReadOnlySet<string> Retired) Evidence(
        string kindKey,
        IReadOnlyList<MaprouletteApi.TaskInfo> liveTasks,
        IReadOnlySet<string> osmKeys,
        IReadOnlySet<string> gbfsKeys,
        bool isPartialFeed)
    {
        var resolved = new HashSet<string>(StringComparer.Ordinal);
        var retired = new HashSet<string>(StringComparer.Ordinal);

        foreach (var task in liveTasks)
        {
            var key = task.Name;
            if (string.IsNullOrEmpty(key)) continue;

            switch (kindKey)
            {
                case "added":
                    // "This station is missing from OSM."
                    if (osmKeys.Contains(key)) resolved.Add(key);       // somebody mapped it
                    else if (!isPartialFeed && !gbfsKeys.Contains(key)) retired.Add(key); // the station is gone
                    break;

                case "removed":
                    // "This OSM station is not in the feed any more."
                    if (!osmKeys.Contains(key)) resolved.Add(key);      // it was removed from OSM
                    else if (gbfsKeys.Contains(key)) retired.Add(key);  // the station came back
                    break;

                case "duplicates":
                    // Only closable on the node disappearing from OSM; whether a ref is
                    // still duplicated is judged by the detector, not here.
                    if (!osmKeys.Contains(key)) resolved.Add(key);
                    break;
            }
        }

        return (resolved, retired);
    }

    internal static List<(string Key, string Line)> ReadEntries(string path) =>
        ReadEntryLines(File.ReadAllLines(path));

    /// <summary>
    /// One entry per task key. The duplicates file legitimately repeats a node -
    /// once under its duplicated ref and once under its duplicated ref:gbfs - and
    /// repeated keys must collapse to one task, not crash the refresh.
    /// </summary>
    internal static List<(string Key, string Line)> ReadEntryLines(IEnumerable<string> rawLines)
    {
        var entries = new List<(string, string)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var raw in rawLines)
        {
            var line = raw.TrimStart('').Trim();
            if (line.Length == 0) continue;

            var key = TaskKey(line);
            if (key != null && seen.Add(key)) entries.Add((key, line));
        }
        return entries;
    }

    /// <summary>
    /// The stable identity of a task's subject.
    ///
    /// An OSM object identifies itself; otherwise the GBFS station id (carried, for
    /// historical reasons, in the "address" property) is the key. The duplicates
    /// file needs the OSM form specifically - refs repeat there by definition, so a
    /// ref alone would not be unique within that challenge.
    /// </summary>
    internal static string? TaskKey(string featureCollectionJson)
    {
        try
        {
            var props = JsonDocument.Parse(featureCollectionJson)
                .RootElement.GetProperty("features")[0]
                .GetProperty("properties");

            if (props.TryGetProperty("osmType", out var type) &&
                props.TryGetProperty("osmId", out var id))
            {
                var t = type.GetString();
                var i = id.GetString();
                if (!string.IsNullOrEmpty(t) && !string.IsNullOrEmpty(i)) return $"{t}/{i}";
            }

            if (props.TryGetProperty("address", out var address))
            {
                var value = address.GetString();
                if (!string.IsNullOrEmpty(value)) return value;
            }

            // An OSM station with no ref at all still deserves a task, so fall back
            // to its position rather than dropping it silently.
            if (props.TryGetProperty("latitude", out var lat) && props.TryGetProperty("longitude", out var lon))
            {
                return $"@{lat.GetString()},{lon.GetString()}";
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Could not derive a task key from a GeoJSON line");
        }

        return null;
    }
}
