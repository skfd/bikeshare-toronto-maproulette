using Serilog;
using prepareBikeParking.Services;
using prepareBikeParking.ServicesImpl;
using prepareBikeParking;
using prepareBikeParking.Logging;
using System.Diagnostics;

public class BikeShareFlows
{
    private readonly IBikeShareDataFetcher _bikeShareFetcher;
    private readonly IOSMDataFetcher _osmFetcher;
    private readonly IGeoJsonWriter _geoWriter;
    private readonly IComparerService _comparer;
    private readonly IGitReader _git;
    private readonly IMaprouletteService _maproulette;
    private readonly ISystemSetupService _systemSetup;
    private readonly IFilePathProvider _paths;
    private readonly IPromptService _prompt;
    private readonly IBikeShareSystemLoader _systemLoader;
    private readonly IOsmChangeWriter _osmChangeWriter;

    public BikeShareFlows(
        IBikeShareDataFetcher bikeShareFetcher,
        IOSMDataFetcher osmFetcher,
        IGeoJsonWriter geoWriter,
        IComparerService comparer,
        IGitReader git,
        IMaprouletteService maproulette,
        ISystemSetupService systemSetup,
        IFilePathProvider paths,
        IPromptService prompt,
        IBikeShareSystemLoader systemLoader,
        IOsmChangeWriter osmChangeWriter)
    {
        _bikeShareFetcher = bikeShareFetcher;
        _osmFetcher = osmFetcher;
        _geoWriter = geoWriter;
        _comparer = comparer;
        _git = git;
        _maproulette = maproulette;
        _systemSetup = systemSetup;
        _paths = paths;
        _prompt = prompt;
        _systemLoader = systemLoader;
        _osmChangeWriter = osmChangeWriter;
    }

    /// <summary>
    /// Sync one system. Throws if anything that should have happened did not: the caller
    /// turns that into the exit code, and a scheduled run has no other way to say so.
    /// </summary>
    public async Task RunSystemFlow(int systemId)
    {
        using var operationTimer = Log.Logger.TimedOperation($"RunSystemFlow-{systemId}");

        BikeShareSystem system;
        try
        {
            system = await _systemLoader.LoadByIdAsync(systemId);
        }
        catch (FileNotFoundException ex)
        {
            Log.Error(ex, "Configuration file missing or invalid. SystemId: {SystemId}", systemId);
            ConsoleUI.PrintError($"Configuration file missing or invalid (system id {systemId}): {ex.Message}");
            throw;
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed loading system configuration. SystemId: {SystemId}", systemId);
            ConsoleUI.PrintError($"Failed loading system configuration for id {systemId}: {ex.Message}");
            throw;
        }

        ConsoleUI.PrintHeader($"Sync: {system.Name} ({system.City})");

        try
        {
            await RunLoadedSystemAsync(system);
        }
        catch (SyncFailedException ex)
        {
            // The checklist report is already on disk, with this failure in it.
            Log.Error(ex, "Sync failed for {Name}", system.Name);
            ConsoleUI.PrintError($"Sync failed for {system.Name}: {ex.Message}");
            throw;
        }
        catch (Exception ex)
        {
            Log.Fatal(ex, "Fatal error during run for {Name}", system.Name);
            ConsoleUI.PrintError($"Fatal error during run for {system.Name}: {ex.Message}");
            RunReport.Write(new RunReport.Result(
                system.Name, system.City, DateTime.UtcNow, Succeeded: false, ex.Message,
                new Dictionary<string, int>(), Array.Empty<string>()));
            throw;
        }
    }

    private async Task RunLoadedSystemAsync(BikeShareSystem system)
    {

        var systemLogger = Log.Logger.ForBikeShareSystem(system.Name, system.Id);
        systemLogger.Information("Starting comparison run. City: {City}, MaprouletteProject: {ProjectId}",
            system.City, system.MaprouletteProjectId);
        systemLogger.Debug("System endpoints configured. GbfsApi: {Api}, StationInfoUrl: {StationUrl}",
            system.GbfsApi, system.GetStationInformationUrl());

        var projectValidForTasks = false;
        if (system.MaprouletteProjectId > 0)
        {
            ConsoleUI.PrintStep($"Validating MapRoulette project {system.MaprouletteProjectId}");
            systemLogger.Information("Validating Maproulette project. ProjectId: {ProjectId}", system.MaprouletteProjectId);
            if (!await _maproulette.ValidateProjectAsync(system.MaprouletteProjectId))
            {
                throw new InvalidOperationException(
                    $"MapRoulette project {system.MaprouletteProjectId} validation failed.");
            }
            systemLogger.Information("Maproulette project validated successfully. ProjectId: {ProjectId}",
                system.MaprouletteProjectId);
            ConsoleUI.PrintSuccess($"MapRoulette project {system.MaprouletteProjectId} validated.");
            projectValidForTasks = true;
        }
        else
        {
            systemLogger.Warning("No Maproulette project configured. Action: SkippingTaskCreation");
            ConsoleUI.PrintWarning("No MapRoulette project configured - task creation will be skipped.");
        }

        var validationResult = _systemSetup.ValidateSystem(system.Name, throwOnMissing: false);
        if (!validationResult.IsValid)
        {
            systemLogger.Warning("System setup validation failed. Issue: {Issue}, Action: AttemptingAutoCreate",
                validationResult.ErrorMessage);
            ConsoleUI.PrintWarning($"System setup incomplete ({validationResult.ErrorMessage}); will auto-create missing files.");
        }

        await RunBikeShareLocationComparison(system, projectValidForTasks);
    }

    public async Task ValidateSystemAsync(int systemId)
    {
        ConsoleUI.PrintStep($"Validating system setup {systemId}");
        Log.Information("Validating system setup {SystemId}", systemId);
        try
        {
            var system = await _systemLoader.LoadByIdAsync(systemId);
            Log.Information("System configuration loaded: {Name} ({City})", system.Name, system.City);
            ConsoleUI.PrintSuccess($"System loaded: {system.Name} ({system.City})");

            SystemSetupHelper.ValidateSystemSetup(system.Name, throwOnMissing: true);
            Log.Information("System directory and files validated for {Name}", system.Name);
            ConsoleUI.PrintSuccess("Directory and files validated.");

            _systemSetup.ValidateInstructionFiles(system.Name);
            Log.Information("Instruction files validated for {Name}", system.Name);
            ConsoleUI.PrintSuccess("Instruction files validated.");

            if (system.MaprouletteProjectId > 0)
            {
                var projectValid = await _maproulette.ValidateProjectAsync(system.MaprouletteProjectId);
                if (projectValid)
                {
                    Log.Information("Maproulette project {ProjectId} validated", system.MaprouletteProjectId);
                    ConsoleUI.PrintSuccess($"MapRoulette project {system.MaprouletteProjectId} validated.");
                }
            }
            else
            {
                Log.Warning("No Maproulette project configured for {Name} - task creation skipped", system.Name);
                ConsoleUI.PrintWarning($"No MapRoulette project configured for {system.Name} - task creation skipped.");
            }
            Log.Information("All validations passed for {Name}. System ready.", system.Name);
            ConsoleUI.PrintSuccess($"All validations passed for {system.Name}. System ready.");
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Validation failed for system {SystemId}", systemId);
            ConsoleUI.PrintError($"Validation failed for system {systemId}: {ex.Message}");
        }
    }

    public async Task TestProjectAsync(int projectId)
    {
        ConsoleUI.PrintStep($"Validating MapRoulette project {projectId}");
        Log.Information("Validating Maproulette project {ProjectId}", projectId);
        try
        {
            var isValid = await _maproulette.ValidateProjectAsync(projectId);
            if (isValid)
            {
                Log.Information("Project {ProjectId} validation succeeded. ID can be used in configuration.", projectId);
                ConsoleUI.PrintSuccess($"Project {projectId} validated. ID can be used in configuration.");
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Project validation failed for {ProjectId}.", projectId);
            ConsoleUI.PrintError($"Project {projectId} validation failed: {ex.Message}");
        }
    }

    private async Task RunBikeShareLocationComparison(BikeShareSystem system, bool projectValidForTasks)
    {
        var summary = new FlowSummary();

        bool newlyCreated = false;
        try
        {
            newlyCreated = await _systemSetup.EnsureAsync(system.Name, system.Name, system.Name, system.GbfsSystemId, system.City);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Error setting up system files for {Name}.", system.Name);
            ConsoleUI.PrintError($"Error setting up system files for {system.Name}: {ex.Message}");
            throw;
        }

        if (newlyCreated)
        {
            Log.Information("Initial scaffold created for {Name}. Re-run the command to fetch and compare data after reviewing instructions.", system.Name);
            ConsoleUI.PrintSuccess($"Initial scaffold created for {system.Name}.");
            ConsoleUI.PrintAction($"Review the instructions in data_results/{system.Name}/ and re-run this command to fetch and compare data.");
            return; // Do not proceed further on the initial scaffolding run
        }

        var geojsonFilePath = _paths.GetSystemFullPath(system.Name, "bikeshare.geojson");
        var lastSyncDate = _git.GetLastCommitDate(geojsonFilePath);
        bool isNewSystem = lastSyncDate == null;

        if (isNewSystem)
        {
            Log.Information("No previous bikeshare.geojson found for {Name}. Treating as new system.", system.Name);
            ConsoleUI.PrintInfo($"No previous bikeshare.geojson found - treating {system.Name} as a new system.");
            lastSyncDate = DateTime.Now;
        }
        else
        {
            Log.Information("Last sync date for {Name}: {LastSync}", system.Name, lastSyncDate);
            ConsoleUI.PrintInfo($"Last sync: {lastSyncDate:yyyy-MM-dd HH:mm}");
        }

        ConsoleUI.PrintStep($"Fetching GBFS stations for {system.Name}");
        List<GeoPoint> locationsList;
        try
        {
            locationsList = await _bikeShareFetcher.FetchStationsAsync(system.GetStationInformationUrl(), system.GetStationStatusUrl());
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed fetching bike share data for {Name}. URL={Url}", system.Name, system.GetStationInformationUrl());
            ConsoleUI.PrintError($"Failed fetching GBFS data for {system.Name}: {ex.Message}");
            throw;
        }
        ConsoleUI.PrintSuccess($"Fetched {locationsList.Count} GBFS stations.");

        // Expand abbreviated street tokens (Ave→Avenue, etc.) before prefixing,
        // so the operator-controlled prefix is never tokenized.
        var expandedCount = StationNameExpander.Apply(locationsList, system.ExpandStreetNames);
        if (expandedCount > 0)
        {
            Log.Information("Expanded street name abbreviations in {Count} stations for {Name}", expandedCount, system.Name);
            ConsoleUI.PrintInfo($"Expanded street name abbreviations in {expandedCount} stations.");
        }

        // Apply optional station name prefix from configuration if provided
        var appliedCount = StationNamePrefixer.Apply(locationsList, system.StationNamePrefix);
        if (appliedCount > 0)
        {
            Log.Information("Applied station name prefix '{Prefix}' to {Count} stations for {Name}", system.StationNamePrefix, appliedCount, system.Name);
            ConsoleUI.PrintInfo($"Applied prefix '{system.StationNamePrefix}' to {appliedCount} stations.");
        }

        await _geoWriter.WriteMainAsync(locationsList, system.Name);
        await CompareAndGenerateDiffFiles(locationsList, system, isNewSystem, summary);
        var osmPoints = await CompareWithOSMData(locationsList, system, summary);

        var duplicatesFile = _paths.GetSystemFullPath(system.Name, "bikeshare_osm_duplicates.geojson");
        summary.DuplicatesFileExists = File.Exists(duplicatesFile);
        if (summary.DuplicatesFileExists)
        {
            // The instruction file is only scaffolded for newer systems.
            await _systemSetup.EnsureDuplicatesInstructionFileAsync(system.Name);
        }

        // Gate task creation entirely if no valid project configured
        if (!(system.MaprouletteProjectId > 0 && projectValidForTasks))
        {
            Log.Warning("Skipping Maproulette task creation for {Name} (no valid project).", system.Name);
            ConsoleUI.PrintWarning($"Skipping MapRoulette task creation for {system.Name} (no valid project).");
            PrintOperatorChecklist(system, summary);
            return;
        }

        // Refuse to touch live challenges on a fetch that looks truncated. Overpass
        // rate-limits, and a half-empty answer is indistinguishable from "everything
        // got fixed overnight" - which would close every open task in the project.
        var manifest = MaprouletteManifest.Load(system.Name);
        var abortReason = ChallengeSyncPlan.CheckFetchSanity(osmPoints.Count, locationsList.Count, manifest.LastOsmCount);
        if (abortReason != null)
        {
            Log.Error("Refusing to sync MapRoulette challenges for {Name}: {Reason}", system.Name, abortReason);
            ConsoleUI.PrintError($"Refusing to sync MapRoulette challenges for {system.Name}: {abortReason}.");
            ConsoleUI.PrintAction("Re-run once the data source is healthy. No tasks were created or closed.");
            var error = $"Fetch sanity check failed: {abortReason}";
            PrintOperatorChecklist(system, summary, error);
            throw new SyncFailedException(error);
        }

        // A dry run changes nothing, so there is nothing to confirm.
        if (!MaprouletteSync.DryRun &&
            char.ToLowerInvariant(_prompt.ReadConfirmation($"Sync MapRoulette challenges for {system.Name}?", 'n')) != 'y')
        {
            Log.Information("User declined challenge sync.");
            ConsoleUI.PrintInfo("Challenge sync skipped.");
            PrintOperatorChecklist(system, summary);
            return;
        }

        var isPartialFeed = ChallengeSyncPlan.IsPartialFeed(osmPoints.Count, locationsList.Count);
        if (isPartialFeed)
        {
            Log.Warning("{Name}: the feed lists {Gbfs} stations but OSM has {Osm}; treating the feed as partial",
                system.Name, locationsList.Count, osmPoints.Count);
            ConsoleUI.PrintWarning(
                $"The feed lists {locationsList.Count} stations but OSM has {osmPoints.Count}, as when a system shrinks for winter. " +
                "No removal tasks will be created, and no task closed for being absent from the feed.");
            summary.PartialFeed = true;
        }

        MaprouletteSync.SyncOutcome outcome;
        try
        {
            _systemSetup.ValidateInstructionFiles(system.Name);

            // Keys as seen by this run's fetches. Both the GBFS ref and the OSM
            // object form go in, because a task's key is whichever of the two
            // identifies its subject.
            var osmKeys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var point in osmPoints)
            {
                if (!string.IsNullOrEmpty(point.id)) osmKeys.Add(point.id);
                if (!string.IsNullOrEmpty(point.osmType) && !string.IsNullOrEmpty(point.osmId))
                {
                    osmKeys.Add($"{point.osmType}/{point.osmId}");
                }
            }

            var gbfsKeys = locationsList
                .Where(p => !string.IsNullOrEmpty(p.id))
                .Select(p => p.id)
                .ToHashSet(StringComparer.Ordinal);

            outcome = await MaprouletteSync.RefreshAsync(system, osmKeys, gbfsKeys, isNewSystem, isPartialFeed);
            summary.NewLocationTasksCreated = outcome.Created > 0 && !MaprouletteSync.DryRun;
            summary.DuplicateTasksCreated = summary.NewLocationTasksCreated && summary.DuplicatesFileExists;
            summary.TasksClosed = outcome.Closed;

            foreach (var note in outcome.Notes)
            {
                ConsoleUI.PrintInfo(note);
            }

            if (MaprouletteSync.DryRun)
            {
                ConsoleUI.PrintInfo($"Dry run: {outcome.Created} task(s) would be created, {outcome.Closed} closed. Nothing was changed.");
            }
            else
            {
                // Remember the healthy OSM count so the next run can spot a bad fetch.
                var saved = MaprouletteManifest.Load(system.Name);
                saved.LastOsmCount = osmPoints.Count;
                saved.Save(system.Name);
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Error syncing Maproulette challenges for {Name}", system.Name);
            var error = $"MapRoulette sync failed: {ex.Message}";
            PrintOperatorChecklist(system, summary, error);
            throw new SyncFailedException(error, ex);
        }

        if (outcome.Failures.Count > 0)
        {
            foreach (var failure in outcome.Failures)
            {
                ConsoleUI.PrintError(failure);
            }
            var error = "MapRoulette sync incomplete: " + string.Join(" | ", outcome.Failures);
            PrintOperatorChecklist(system, summary, error);
            throw new SyncFailedException(error);
        }

        if (!MaprouletteSync.DryRun)
        {
            ConsoleUI.PrintSuccess($"Challenges synced: {outcome.Created} task(s) created, {outcome.Closed} closed.");
        }
        PrintOperatorChecklist(system, summary);
    }

    private async Task CompareAndGenerateDiffFiles(List<GeoPoint> currentPoints, BikeShareSystem system, bool isNewSystem, FlowSummary summary)
    {
        ConsoleUI.PrintStep($"Comparing with last committed version of {system.Name}");
        Log.Information("Comparing current data with last committed version for {Name}", system.Name);
        try
        {
            var geojsonFile = _paths.GetSystemFullPath(system.Name, "bikeshare.geojson");
            string lastCommittedVersion = _git.GetLastCommittedVersion(geojsonFile);
            List<GeoPoint> lastCommittedPoints = lastCommittedVersion
                .Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(GeoPoint.ParseLine)
                .ToList();

            var moveThreshold = system.GetMoveThresholdMeters();
            Log.Debug("Using move threshold: {Threshold}m for {Name}", moveThreshold, system.Name);
            var (addedPoints, removedPoints, movedPoints, renamedPoints) = _comparer.Compare(currentPoints, lastCommittedPoints, moveThreshold);

            await _geoWriter.WriteDiffAsync(addedPoints, removedPoints, movedPoints, renamedPoints, system.Name);
            Log.Information("Diff summary for {Name}: Added={Added} Removed={Removed} Moved={Moved} Renamed={Renamed}", system.Name, addedPoints.Count, removedPoints.Count, movedPoints.Count, renamedPoints.Count);
            ConsoleUI.PrintSuccess("Diff vs last committed version:");
            ConsoleUI.PrintStat("added", addedPoints.Count);
            ConsoleUI.PrintStat("removed", removedPoints.Count);
            ConsoleUI.PrintStat("moved", movedPoints.Count);
            ConsoleUI.PrintStat("renamed", renamedPoints.Count);

            summary.GbfsAddedVsGit = addedPoints.Count;
            summary.GbfsRemovedVsGit = removedPoints.Count;
            summary.GbfsMovedVsGit = movedPoints.Count;
            summary.GbfsRenamedVsGit = renamedPoints.Count;
        }
        catch (FileNotFoundException ex) when (ex.Message.Contains("not found in git repository"))
        {
            Log.Warning("No previous version in git for {Name}; treating all stations as added.", system.Name);
            ConsoleUI.PrintWarning($"No previous version in git for {system.Name}; treating all stations as added.");
            await GenerateNewSystemDiffFiles(currentPoints, system, summary);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Git comparison failed for {Name}; treating all stations as added.", system.Name);
            ConsoleUI.PrintError($"Git comparison failed ({ex.Message}); treating all stations as added.");
            await GenerateNewSystemDiffFiles(currentPoints, system, summary);
        }
    }

    private async Task GenerateNewSystemDiffFiles(List<GeoPoint> currentPoints, BikeShareSystem system, FlowSummary summary)
    {
        var emptyList = new List<GeoPoint>();
        var emptyTupleList = new List<(GeoPoint current, GeoPoint old)>();
        await _geoWriter.WriteDiffAsync(currentPoints, emptyList, emptyList, emptyTupleList, system.Name);
        Log.Information("Generated diff files for new system {Name}: {Count} added", system.Name, currentPoints.Count);
        ConsoleUI.PrintSuccess($"New system {system.Name}: {currentPoints.Count} stations recorded as added.");
        summary.GbfsAddedVsGit = currentPoints.Count;
    }

    /// <summary>
    /// Runs the OSM comparison and returns the fetched OSM stations. The caller needs the stations themselves, not just a flag:
    /// closing a MapRoulette task is only allowed on evidence from this fetch.
    /// </summary>
    private async Task<List<GeoPoint>> CompareWithOSMData(List<GeoPoint> bikeshareApiPoints, BikeShareSystem system, FlowSummary summary)
    {
        ConsoleUI.PrintStep($"Fetching OSM stations for {system.Name}");
        Log.Information("Fetching OSM stations for {Name}", system.Name);
        List<GeoPoint> osmPoints;
        try
        {
            await _osmFetcher.EnsureStationsFileAsync(system.Name, system.City);
            osmPoints = await _osmFetcher.FetchOsmStationsAsync(system.Name, system.City);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "OSM API fetch failed for {Name}. bikeshare.geojson has already been overwritten; run 'dotnet run -- reset {SystemId}' to restore the previous state before retrying.",
                system.Name, system.Id);
            ConsoleUI.PrintError($"OSM API fetch failed for {system.Name}: {ex.Message}");
            ConsoleUI.PrintAction($"bikeshare.geojson has already been overwritten. Run: dotnet run -- reset {system.Id}");
            throw;
        }
        Log.Information("Fetched {Count} OSM stations for {Name}", osmPoints.Count, system.Name);
        ConsoleUI.PrintSuccess($"Fetched {osmPoints.Count} OSM stations.");

        // Generate enhanced duplicate report with GBFS data for comparison
        await OSMDataFetcher.GenerateEnhancedDuplicateReportAsync(osmPoints, bikeshareApiPoints, system.Name);

        var osmComparisonThreshold = system.GetOsmComparisonThresholdMeters();
        Log.Debug("Using OSM comparison threshold: {Threshold}m for {Name}", osmComparisonThreshold, system.Name);
        var (missingInOSM, extraInOSM, differentInOSM, renamedInOSM) = _comparer.Compare(bikeshareApiPoints, osmPoints, osmComparisonThreshold);

        // Closed GBFS stations (station_status reports not-installed, or installed but not renting/returning):
        // don't propose them as new OSM stations and don't auto-generate rename/move edits for any existing
        // OSM entry — surface the full set in bikeshare_closed.geojson for manual review (e.g. disused: retag).
        var closedStations = bikeshareApiPoints.Where(p => p.IsClosed).ToList();
        var closedIds = closedStations.Select(p => p.id).ToHashSet();
        var activeMissingInOSM = missingInOSM.Where(p => !p.IsClosed).ToList();

        if (closedStations.Count > 0)
        {
            var closedAndMissing = missingInOSM.Count(p => p.IsClosed);
            Log.Warning("Detected {Count} closed station(s) in GBFS for {Name} (station_status: not-installed or not renting/returning). " +
                        "{Missing} of them are absent from OSM and excluded from the missing-in-OSM list; see bikeshare_closed.geojson.",
                        closedStations.Count, system.Name, closedAndMissing);
            foreach (var station in closedStations)
            {
                Log.Warning("  Closed station: {Id} \"{StationName}\"", station.id, station.name);
            }
            ConsoleUI.PrintWarning($"Detected {closedStations.Count} closed station(s) in GBFS — excluded from missing-in-OSM; see bikeshare_closed.geojson.");
        }

        // Separate temporarily disused stations from the extra-in-OSM list
        var disusedStations = extraInOSM.Where(p => p.IsDisused).ToList();
        var activeExtraInOSM = extraInOSM.Where(p => !p.IsDisused).ToList();

        if (disusedStations.Count > 0)
        {
            Log.Warning("Skipped {Count} temporarily disused station(s) in OSM for {Name} (tagged disused:amenity=bicycle_rental). " +
                        "These are excluded from the extra-in-OSM removal list.",
                        disusedStations.Count, system.Name);
            foreach (var station in disusedStations)
            {
                Log.Warning("  Disused station skipped: {Id} \"{StationName}\" (OSM {OsmType}/{OsmId})",
                    station.id, station.name, station.osmType ?? "unknown", station.osmId ?? "unknown");
            }
            ConsoleUI.PrintWarning($"Skipped {disusedStations.Count} temporarily disused station(s) from extra-in-OSM (disused:amenity=bicycle_rental).");
        }

        // Reactivations: GBFS station id matches an OSM node tagged disused:amenity=bicycle_rental.
        // The comparer joins by id, so these never land in missingInOSM/extraInOSM. We detect them
        // here and produce a retag OSC; rename/move entries for the same id are suppressed because
        // the reactivation OSC handles the name update and a separate edit would conflict on version.
        var disusedById = osmPoints.Where(p => p.IsDisused).ToDictionary(p => p.id);
        var reactivatedInOSM = bikeshareApiPoints
            .Where(p => disusedById.ContainsKey(p.id))
            .Select(p => (current: p, disused: disusedById[p.id]))
            .ToList();
        var reactivatedIds = reactivatedInOSM.Select(r => r.current.id).ToHashSet();
        var renamedInOSMFiltered = renamedInOSM.Where(r => !reactivatedIds.Contains(r.current.id) && !closedIds.Contains(r.current.id)).ToList();
        var differentInOSMFiltered = differentInOSM.Where(p => !reactivatedIds.Contains(p.id) && !closedIds.Contains(p.id)).ToList();

        if (reactivatedInOSM.Count > 0)
        {
            Log.Warning("Detected {Count} reactivated station(s) in OSM for {Name} (GBFS active, OSM still tagged disused:amenity=bicycle_rental). " +
                        "Generated bikeshare_reactivations.osc to drop the disused prefix.",
                        reactivatedInOSM.Count, system.Name);
            foreach (var (current, disused) in reactivatedInOSM)
            {
                Log.Warning("  Reactivation: {Id} \"{StationName}\" (OSM {OsmType}/{OsmId})",
                    current.id, current.name, disused.osmType ?? "unknown", disused.osmId ?? "unknown");
            }
            ConsoleUI.PrintWarning($"Detected {reactivatedInOSM.Count} reactivated station(s) — see bikeshare_reactivations.osc.");
        }

        // Ref conflicts: OSM elements whose ref tag no longer matches the station GBFS uses that id for
        // (operator recycled the id). "fix-ref" cases (a ref-less OSM node that clearly is a current
        // station) are auto-retagged via bikeshare_ref_conflicts.osc and pulled out of extra-in-OSM;
        // "review-ref" cases are surfaced for manual handling. Either way the affected GBFS ids are
        // dropped from the missing/moved lists so we don't emit bogus tasks for them.
        var refConflictThreshold = system.GetRefConflictThresholdMeters();
        var refResult = RefConflictDetector.Detect(bikeshareApiPoints, osmPoints, osmComparisonThreshold, refConflictThreshold);
        foreach (var w in refResult.Warnings)
        {
            Log.Warning("Ref-conflict (skipped): {Detail}", w);
        }
        if (refResult.Conflicts.Count > 0)
        {
            var conflictOsmKeys = refResult.Conflicts
                .Select(c => $"{c.OsmNode.osmType}/{c.OsmNode.osmId}")
                .ToHashSet();
            var suppressedGbfsIds = refResult.SuppressedGbfsIds;

            activeExtraInOSM = activeExtraInOSM.Where(p => !conflictOsmKeys.Contains($"{p.osmType}/{p.osmId}")).ToList();
            activeMissingInOSM = activeMissingInOSM.Where(p => !suppressedGbfsIds.Contains(p.id)).ToList();
            differentInOSMFiltered = differentInOSMFiltered.Where(p => !suppressedGbfsIds.Contains(p.id)).ToList();
            renamedInOSMFiltered = renamedInOSMFiltered.Where(r => !suppressedGbfsIds.Contains(r.current.id)).ToList();

            var autoFixCount = refResult.AutoFixes.Count();
            Log.Warning("Detected {Count} ref conflict(s) in OSM for {Name} (ref tag points at a station GBFS no longer uses that id for — likely a recycled id). " +
                        "{Auto} auto-fixable (see bikeshare_ref_conflicts.osc); {Review} need manual review (see bikeshare_ref_conflicts.geojson).",
                        refResult.Conflicts.Count, system.Name, autoFixCount, refResult.Conflicts.Count - autoFixCount);
            foreach (var c in refResult.Conflicts)
            {
                if (c.Kind == "fix-ref")
                {
                    Log.Warning("  Ref fix: OSM {Type}/{Id} \"{OsmName}\" -> ref={NewRef} (\"{GbfsName}\", {Dist:F0}m)",
                        c.OsmNode.osmType, c.OsmNode.osmId, c.OsmNode.name, c.ResolvedGbfs!.id, c.ResolvedGbfs!.name, c.ResolvedDistanceMeters ?? 0);
                }
                else
                {
                    Log.Warning("  Ref review: OSM {Type}/{Id} \"{OsmName}\" carries ref={Ref} but GBFS {Ref} is \"{GbfsName}\" {Dist:F0}m away{Likely}",
                        c.OsmNode.osmType, c.OsmNode.osmId, c.OsmNode.name, c.CurrentRef, c.ClaimedGbfsName, c.ClaimedDistanceMeters ?? 0,
                        c.ResolvedGbfs != null ? $" (likely ref={c.ResolvedGbfs.id})" : "");
                }
            }
            ConsoleUI.PrintWarning($"Detected {refResult.Conflicts.Count} ref conflict(s) in OSM — {autoFixCount} auto-fixable (bikeshare_ref_conflicts.osc).");
        }
        await OsmFileFunctions.GenerateRefConflictOsmChangeFile(refResult.Conflicts, system.Name, system.GbfsSystemId);
        await GeoJsonGenerator.GenerateRefConflictsFileAsync(refResult.Conflicts, system.Name);

        await _geoWriter.WriteOsmCompareAsync(activeMissingInOSM, activeExtraInOSM, differentInOSMFiltered, renamedInOSMFiltered, closedStations, system.Name);
        await _osmChangeWriter.WriteRenameChangesAsync(renamedInOSMFiltered, system.Name);
        await _geoWriter.WriteReactivationsAsync(reactivatedInOSM, system.Name);
        await _osmChangeWriter.WriteReactivationChangesAsync(reactivatedInOSM, system.Name);
        await _osmChangeWriter.WriteAddRefGbfsChangesAsync(osmPoints, bikeshareApiPoints, system.Name, system.GbfsSystemId);
        var refConflictAutoFixes = refResult.AutoFixes.Count();
        Log.Information("OSM comparison for {Name}: Missing={Missing} Extra={Extra} Moved={Moved} Renamed={Renamed} DisusedSkipped={Disused} Reactivated={Reactivated} ClosedSkipped={Closed} RefConflicts={RefConflicts}",
            system.Name, activeMissingInOSM.Count, activeExtraInOSM.Count, differentInOSMFiltered.Count, renamedInOSMFiltered.Count, disusedStations.Count, reactivatedInOSM.Count, closedStations.Count, refResult.Conflicts.Count);
        ConsoleUI.PrintSuccess("GBFS vs OSM comparison:");
        ConsoleUI.PrintStat("missing in OSM", activeMissingInOSM.Count);
        ConsoleUI.PrintStat("extra in OSM", activeExtraInOSM.Count);
        ConsoleUI.PrintStat("moved", differentInOSMFiltered.Count);
        ConsoleUI.PrintStat("renamed", renamedInOSMFiltered.Count);
        ConsoleUI.PrintStat("reactivated", reactivatedInOSM.Count);
        ConsoleUI.PrintStat("closed (skipped)", closedStations.Count);
        ConsoleUI.PrintStat("ref conflicts", refResult.Conflicts.Count);

        summary.MissingInOsm = activeMissingInOSM.Count;
        summary.ExtraInOsm = activeExtraInOSM.Count;
        summary.MovedInOsm = differentInOSMFiltered.Count;
        summary.RenamedInOsm = renamedInOSMFiltered.Count;
        summary.ReactivatedInOsm = reactivatedInOSM.Count;
        summary.ClosedSkipped = closedStations.Count;
        summary.RefConflicts = refResult.Conflicts.Count;
        summary.RefConflictAutoFixes = refConflictAutoFixes;
        return osmPoints;
    }

    /// <param name="error">What went wrong, if anything; the report then says FAILED.</param>
    private static void PrintOperatorChecklist(BikeShareSystem system, FlowSummary summary, string? error = null)
    {
        var items = new List<string>();

        if (summary.RenamedInOsm > 0)
        {
            items.Add($"Load data_results/{system.Name}/bikeshare_renames.osc in JOSM, verify, and upload — {summary.RenamedInOsm} rename(s) pending.");
        }

        if (summary.ReactivatedInOsm > 0)
        {
            items.Add($"Load data_results/{system.Name}/bikeshare_reactivations.osc in JOSM, verify, and upload — {summary.ReactivatedInOsm} station(s) to reactivate (drop disused:amenity).");
        }

        if (summary.RefConflictAutoFixes > 0)
        {
            items.Add($"Load data_results/{system.Name}/bikeshare_ref_conflicts.osc in JOSM, verify, and upload — {summary.RefConflictAutoFixes} OSM node(s) to retag with the correct ref/ref:gbfs.");
        }

        if (summary.RefConflicts - summary.RefConflictAutoFixes > 0)
        {
            items.Add($"Review data_results/{system.Name}/bikeshare_ref_conflicts.geojson — {summary.RefConflicts - summary.RefConflictAutoFixes} OSM node(s) with a stale/recycled ref to fix manually.");
        }

        if (summary.ClosedSkipped > 0)
        {
            items.Add($"Review data_results/{system.Name}/bikeshare_closed.geojson — {summary.ClosedSkipped} station(s) closed in GBFS; check whether any need disused:amenity in OSM.");
        }

        if (summary.DuplicatesFileExists)
        {
            if (summary.DuplicateTasksCreated)
            {
                items.Add($"Complete the MapRoulette duplicate-ref tasks created for {system.Name}.");
            }
            else
            {
                items.Add($"Review data_results/{system.Name}/bikeshare_osm_duplicates.geojson and resolve duplicate ref values in OSM.");
            }
        }

        if (summary.MissingInOsm > 0)
        {
            if (summary.NewLocationTasksCreated)
            {
                items.Add($"Complete MapRoulette tasks for {summary.MissingInOsm} station(s) missing in OSM.");
            }
            else
            {
                items.Add($"Add {summary.MissingInOsm} station(s) missing in OSM (see bikeshare_missing_in_osm.geojson) — no MapRoulette tasks were created.");
            }
        }

        if (summary.PartialFeed)
        {
            items.Add($"Nothing to remove: the feed lists far fewer stations than OSM, as in a winter season, so the {summary.ExtraInOsm} OSM station(s) not in it were ignored.");
        }
        else if (summary.ExtraInOsm > 0)
        {
            items.Add($"Review bikeshare_extra_in_osm.geojson — {summary.ExtraInOsm} OSM station(s) not present in GBFS.");
        }

        if (summary.MovedInOsm > 0)
        {
            items.Add($"Review bikeshare_moved_in_osm.geojson — {summary.MovedInOsm} station(s) moved vs OSM.");
        }

        if (summary.HasGbfsDiff && !BaselineCommitter.Enabled)
        {
            items.Add($"Commit updated data_results/{system.Name}/bikeshare.geojson as the next baseline.");
        }

        ConsoleUI.PrintChecklist($"Next steps for {system.Name}:", items);

        // The checklist is the product of the run; persist it so an unattended
        // run still hands its work items to somebody.
        RunReport.Write(new RunReport.Result(
            System: system.Name,
            City: system.City,
            RanAtUtc: DateTime.UtcNow,
            Succeeded: error == null,
            Error: error,
            Counts: new Dictionary<string, int>
            {
                ["Added vs last baseline"] = summary.GbfsAddedVsGit,
                ["Removed vs last baseline"] = summary.GbfsRemovedVsGit,
                ["Moved vs last baseline"] = summary.GbfsMovedVsGit,
                ["Renamed vs last baseline"] = summary.GbfsRenamedVsGit,
                ["Missing in OSM"] = summary.MissingInOsm,
                ["Extra in OSM"] = summary.ExtraInOsm,
                ["Moved vs OSM"] = summary.MovedInOsm,
                ["Renamed vs OSM"] = summary.RenamedInOsm,
                ["To reactivate in OSM"] = summary.ReactivatedInOsm,
                ["Closed in GBFS"] = summary.ClosedSkipped,
                ["Ref conflicts"] = summary.RefConflicts,
            },
            Checklist: items));
    }

    /// <summary>A failed sync whose report has already been written.</summary>
    private sealed class SyncFailedException(string message, Exception? inner = null) : Exception(message, inner);

    private sealed class FlowSummary
    {
        public int GbfsAddedVsGit { get; set; }
        public int GbfsRemovedVsGit { get; set; }
        public int GbfsMovedVsGit { get; set; }
        public int GbfsRenamedVsGit { get; set; }
        public int MissingInOsm { get; set; }
        public int ExtraInOsm { get; set; }
        public int MovedInOsm { get; set; }
        public int RenamedInOsm { get; set; }
        public int ReactivatedInOsm { get; set; }
        public int ClosedSkipped { get; set; }
        public int RefConflicts { get; set; }
        public int RefConflictAutoFixes { get; set; }
        public bool DuplicatesFileExists { get; set; }
        public bool PartialFeed { get; set; }
        public bool DuplicateTasksCreated { get; set; }
        public bool NewLocationTasksCreated { get; set; }
        public int TasksClosed { get; set; }

        public bool HasGbfsDiff => GbfsAddedVsGit + GbfsRemovedVsGit + GbfsMovedVsGit + GbfsRenamedVsGit > 0;
    }
}
