namespace prepareBikeParking;

/// <summary>
/// Decides what a refresh should do to one challenge. Pure logic, no network, so
/// the rules that matter can be tested without touching MapRoulette.
///
/// The rules, inherited from the sibling against-interpolation project:
///
///   * A task is only ever closed on <b>primary evidence</b> from this run's
///     fetches - the station now exists in the OSM data, or it has left the GBFS
///     feed. Never because it merely fell out of this run's comparison file. A
///     threshold tweak or a half-empty Overpass response can drop a station from
///     the comparison while it is still perfectly missing from OSM, and closing on
///     that would quietly discard real work.
///   * Only tasks still in created/skipped are touched. Fixed, false positive and
///     too hard are a mapper's judgment and always win.
///   * A task we already have is never uploaded as new. That includes closed ones:
///     MapRoulette reopens a closed task whose key is uploaded again.
/// </summary>
public static class ChallengeSyncPlan
{
    public sealed record TaskChange(long TaskId, string Key, string Reason);

    public const string ReasonResolved = "already done in the current OSM data";
    public const string ReasonRetired = "no longer matches the GBFS feed";

    /// <param name="Keep">
    /// Open tasks that stay open. An upload closes every open task it leaves out, so
    /// these have to be sent again, including those missing from this run's comparison.
    /// </param>
    public sealed record Plan(
        IReadOnlyList<string> NewKeys,
        IReadOnlyList<TaskChange> Closures,
        IReadOnlyList<MaprouletteApi.TaskInfo> Keep)
    {
        public bool IsEmpty => NewKeys.Count == 0 && Closures.Count == 0;
    }

    /// <summary>
    /// Build the plan for one challenge.
    /// </summary>
    /// <param name="desiredKeys">Keys the current comparison says need a task.</param>
    /// <param name="liveTasks">Tasks MapRoulette currently holds for the challenge.</param>
    /// <param name="resolvedKeys">
    /// Keys with primary evidence that the work is done (e.g. the station now appears
    /// in the OSM fetch).
    /// </param>
    /// <param name="retiredKeys">
    /// Keys whose subject has left the source data entirely (e.g. the station is gone
    /// from GBFS), so the task no longer describes anything real.
    /// </param>
    public static Plan Build(
        IEnumerable<string> desiredKeys,
        IEnumerable<MaprouletteApi.TaskInfo> liveTasks,
        IReadOnlySet<string> resolvedKeys,
        IReadOnlySet<string> retiredKeys)
    {
        var live = liveTasks.ToList();
        // MapRoulette compares keys ignoring case.
        var liveKeys = new HashSet<string>(live.Select(t => t.Name), StringComparer.OrdinalIgnoreCase);

        // Anything MapRoulette already has a task for is not new, whatever its status:
        // re-uploading a station someone already marked Fixed would resurrect the work.
        var newKeys = desiredKeys
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(k => !liveKeys.Contains(k))
            .ToList();

        var closures = new List<TaskChange>();
        var keep = new List<MaprouletteApi.TaskInfo>();
        foreach (var task in live)
        {
            if (!MaprouletteApi.RefreshableStatuses.Contains(task.Status)) continue;

            if (!IsPositionKey(task.Name) && resolvedKeys.Contains(task.Name))
            {
                closures.Add(new TaskChange(task.Id, task.Name, ReasonResolved));
            }
            else if (!IsPositionKey(task.Name) && retiredKeys.Contains(task.Name))
            {
                closures.Add(new TaskChange(task.Id, task.Name, ReasonRetired));
            }
            else
            {
                keep.Add(task);
            }
        }

        return new Plan(newKeys, closures, keep);
    }

    /// <summary>
    /// A station with no ref at all is keyed by its position so it still gets a
    /// task. Such a key is strong enough to avoid uploading the station twice but
    /// far too weak to close on: the evidence sets are built from refs and OSM
    /// object ids, so a position key is missing from them by construction. Closing
    /// on that absence would retire every ref-less station's task on its first
    /// refresh - and it could never come back, because the task already exists.
    /// </summary>
    private static bool IsPositionKey(string key) => key.StartsWith('@');

    /// <summary>
    /// Whether the feed is too small for "not in the feed" to mean "gone".
    ///
    /// Bixi lists only its winter network from November to April: 262 stations of
    /// some 1100 in December 2026. The rest come back in spring, and the sync would
    /// have asked mappers to delete 794 of them. Compared with OSM rather than with
    /// last week's feed, because the feed shrinks over several weeks. Year-round
    /// systems are at 97% or more.
    /// </summary>
    public static bool IsPartialFeed(int osmCount, int gbfsCount, double minShareOfOsm = 0.9) =>
        gbfsCount < osmCount * minShareOfOsm;

    /// <summary>
    /// Refuse to act on a fetch that looks truncated.
    ///
    /// A scheduled run has nobody watching it, and Overpass rate-limits cloud
    /// runners - a half-empty response looks exactly like "somebody fixed
    /// everything overnight". Closing hundreds of tasks on that is unrecoverable
    /// by hand, so a suspicious fetch fails the run instead. A red workflow is
    /// cheap; silently shredding a challenge is not.
    /// </summary>
    /// <returns>null when the fetch looks sane, otherwise the reason to abort.</returns>
    public static string? CheckFetchSanity(int osmCount, int gbfsCount, int previousOsmCount, double minRetainedFraction = 0.5)
    {
        if (gbfsCount == 0)
        {
            return "the GBFS feed returned no stations";
        }

        if (osmCount == 0 && previousOsmCount > 0)
        {
            return $"the OSM query returned no stations but {previousOsmCount} were seen last run";
        }

        if (previousOsmCount > 0 && osmCount < previousOsmCount * minRetainedFraction)
        {
            return $"the OSM query returned {osmCount} stations, down from {previousOsmCount} last run " +
                   $"(under {minRetainedFraction:P0} of the previous count)";
        }

        return null;
    }
}
