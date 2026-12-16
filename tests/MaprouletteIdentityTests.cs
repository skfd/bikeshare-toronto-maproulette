using NUnit.Framework;
using System.Linq;

namespace prepareBikeParking.Tests;

/// <summary>
/// Task identity: the join between a MapRoulette task and the station it is about.
/// Without a stable key a refresh cannot tell an existing task from a new one, and
/// every run duplicates the whole challenge.
/// </summary>
public class MaprouletteIdentityTests
{
    private const string Rs = "";

    private static string Line(string properties) =>
        "{\"type\":\"FeatureCollection\",\"features\":[{\"type\":\"Feature\"," +
        "\"geometry\":{\"type\":\"Point\",\"coordinates\":[-79.4,43.65]}," +
        "\"properties\":{" + properties + "}}]}";

    [Test]
    public void GbfsStationIdIsTheKeyWhenThereIsNoOsmObject()
    {
        var key = MaprouletteSync.TaskKey(Line("\"address\":\"7042\",\"name\":\"Bay St\""));
        Assert.That(key, Is.EqualTo("7042"));
    }

    [Test]
    public void OsmObjectIdentifiesItself()
    {
        // Duplicate-ref tasks need this: refs repeat there by definition, so the
        // ref alone would not be unique within the challenge.
        var key = MaprouletteSync.TaskKey(
            Line("\"address\":\"7042\",\"osmType\":\"node\",\"osmId\":\"123456\""));
        Assert.That(key, Is.EqualTo("node/123456"));
    }

    [Test]
    public void StationWithNoRefFallsBackToItsPositionRatherThanBeingDropped()
    {
        var key = MaprouletteSync.TaskKey(
            Line("\"address\":\"\",\"latitude\":\"43.65\",\"longitude\":\"-79.4\""));
        Assert.That(key, Is.EqualTo("@43.65,-79.4"));
    }

    [Test]
    public void UnparseableLineYieldsNoKey()
    {
        Assert.That(MaprouletteSync.TaskKey("not json at all"), Is.Null);
    }

    [Test]
    public void RepeatedKeysCollapseToOneEntry()
    {
        // The duplicates file lists the same node once under its duplicated ref
        // and once under its duplicated ref:gbfs. That must become one task, not
        // a duplicate-dictionary-key crash that aborts the whole upload.
        var node = Line("\"address\":\"7042\",\"osmType\":\"node\",\"osmId\":\"123456\"");
        var other = Line("\"address\":\"7042\",\"osmType\":\"node\",\"osmId\":\"999999\"");

        var entries = MaprouletteSync.ReadEntryLines(new[] { Rs + node, Rs + node, Rs + other });

        Assert.That(entries.Select(e => e.Key), Is.EqualTo(new[] { "node/123456", "node/999999" }));
    }

    [Test]
    public void UploadedFeatureIsIdentifiedByTheStableKey()
    {
        var feature = MaprouletteApi.ToFeature(Line("\"address\":\"7042\",\"name\":\"Bay St\""), "7042")!;

        Assert.That((string?)feature["type"], Is.EqualTo("Feature"), "v3 rejects a FeatureCollection");
        Assert.That((string?)feature["id"], Is.EqualTo("7042"), "v3 matches tasks by the feature id");
        Assert.That((string?)feature["properties"]!["@id"], Is.EqualTo("7042"));
        Assert.That((string?)feature["properties"]!["name"], Is.EqualTo("Bay St"));
        Assert.That((string?)feature["properties"]!["address"], Is.EqualTo("7042"));
        Assert.That(feature["geometry"]!["coordinates"]!.ToJsonString(), Is.EqualTo("[-79.4,43.65]"));
    }

    [Test]
    public void OnlyACollectionOfOneFeatureCanBeUploaded()
    {
        Assert.That(MaprouletteApi.ToFeature("{\"type\":\"FeatureCollection\",\"features\":[]}", "x"), Is.Null);
    }
}
