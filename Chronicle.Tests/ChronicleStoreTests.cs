// PZA's Chronicle for Meitou (author PZA, GPLv3 or later): unit & save-lifecycle tests.
using PZA.Chronicle.Core;
using Xunit;

namespace PZA.Chronicle.Tests;

public sealed class ChronicleStoreTests
{
    [Fact]
    public void Checkpoint_RoundTrips_And_Rejects_Corrupt_And_Oversized_Streams()
    {
        var cp = new ChronicleCheckpoint("seed-0000000000001234", 0x1234, 900, 125.5, 42, 17, 3);
        using var ms = new MemoryStream();
        cp.Write(ms);
        ms.Position = 0;

        var back = ChronicleCheckpoint.Read(ms);
        Assert.Equal(cp, back);

        // Corrupt magic
        byte[] bytes = ms.ToArray();
        bytes[0] ^= 0xFF;
        Assert.False(ChronicleCheckpoint.TryRead(new MemoryStream(bytes), out _, out _));

        // Oversized stream
        byte[] huge = new byte[ChronicleCheckpoint.MaxBytes + 64];
        Assert.False(ChronicleCheckpoint.TryRead(new MemoryStream(huge), out _, out _));
    }

    [Fact]
    public void InMemoryStore_Upserts_Idempotently_And_Queries_By_Filters()
    {
        using var store = ChronicleStore.OpenInMemory();
        store.UpsertMeta("seed-abc", 123, 48.0, 1440);

        var ev1 = new ChronicleEvent("dl:1", "territory", 24.0, 2, "dustlife", "town_fell", "town:stack", "Stack", "shek", "holy_nation", "border", 3, 0, "", "Stack fell to Shek Kingdom");
        var ev2 = new ChronicleEvent("sl:1", "economy", 36.0, 2, "supplylines", "famine", "town:hub", "The Hub", "trade_ninjas", "", "", 2, 120, "food", "Famine at The Hub");

        // Upsert twice to verify idempotency
        store.UpsertEvents([ev1, ev2]);
        store.UpsertEvents([ev1, ev2]);

        var stats = store.GetStats();
        Assert.Equal(1, stats.TerritoryEvents);
        Assert.Equal(1, stats.EconomyEvents);

        var warOnly = store.QueryEvents(new ChronicleQuery(Stream: "territory", Faction: "shek"));
        Assert.Single(warOnly);
        Assert.Equal("Stack", warOnly[0].PlaceName);

        var all = store.QueryEvents(new ChronicleQuery(Limit: 10));
        Assert.Equal(2, all.Count);
        Assert.Equal("sl:1", all[0].Id); // newest GameHours first
    }

    [Fact]
    public void WorkingCopy_And_SaveCopy_Isolate_SaveScumming_And_Forks()
    {
        string root = Path.Combine(Path.GetTempPath(), "pza-chronicle-test-" + Guid.NewGuid().ToString("N"));
        string workDir = Path.Combine(root, "working");
        string saveA = Path.Combine(root, "SaveA", "meitou-mods", "pza.chronicle.db");
        string saveB = Path.Combine(root, "SaveB", "meitou-mods", "pza.chronicle.db");

        try
        {
            // Session 1: play to Day 2, save to SaveA, then play to Day 5 WITHOUT saving (simulates death + reload).
            using (var w1 = AsyncChronicleWriter.CreateWorkingCopy(workDir, sourceSaveDbPath: null))
            {
                w1.EnqueueEvent(new ChronicleEvent("dl:1", "territory", 24.0, 2, "dustlife", "siege_began", "town:stack", "Stack", "shek", "holy_nation", "", 2, 0, "", "Siege of Stack"));
                Assert.True(w1.FlushAndCopyToSave(saveA));

                // Unsaved Day 5 event ("future ghost" that must NOT appear in SaveA!)
                w1.EnqueueEvent(new ChronicleEvent("dl:2", "territory", 120.0, 6, "dustlife", "town_fell", "town:blister", "Blister Hill", "shek", "holy_nation", "", 3, 0, "", "Ghost event"));
                w1.Flush();
            }

            // Session 2: reload SaveA — must see ONLY Day 2 event, zero Day 5 ghost!
            using (var w2 = AsyncChronicleWriter.CreateWorkingCopy(workDir, sourceSaveDbPath: saveA))
            {
                var loaded = w2.Store.QueryEvents(new ChronicleQuery(Limit: 20));
                Assert.Single(loaded);
                Assert.Equal("dl:1", loaded[0].Id);

                // Fork into SaveB with a different Day 3 event
                w2.EnqueueEvent(new ChronicleEvent("dl:3", "territory", 48.0, 3, "dustlife", "siege_lifted", "town:stack", "Stack", "holy_nation", "shek", "", 2, 0, "", "Siege lifted"));
                Assert.True(w2.FlushAndCopyToSave(saveB));
            }

            // Verify SaveA still has 1 event while SaveB has 2 events
            using (var verifyA = ChronicleStore.OpenFileSafe(saveA))
                Assert.Equal(1, verifyA.GetStats().TerritoryEvents);
            using (var verifyB = ChronicleStore.OpenFileSafe(saveB))
                Assert.Equal(2, verifyB.GetStats().TerritoryEvents);
        }
        finally
        {
            try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void CorruptDatabaseFile_Is_Quarantined_And_Recovered_Cleanly()
    {
        string root = Path.Combine(Path.GetTempPath(), "pza-chronicle-corrupt-" + Guid.NewGuid().ToString("N"));
        string dbPath = Path.Combine(root, "bad.db");
        try
        {
            Directory.CreateDirectory(root);
            File.WriteAllBytes(dbPath, new byte[] { 0xDE, 0xAD, 0xBE, 0xEF, 0x01, 0x02, 0x03, 0x04 });

            string? logged = null;
            using var store = ChronicleStore.OpenFileSafe(dbPath, msg => logged = msg);
            Assert.NotNull(logged);
            Assert.True(File.Exists(dbPath + ".corrupt"));
            Assert.Equal(0, store.GetStats().TerritoryEvents);
        }
        finally
        {
            try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void BiographyTitles_Merge_And_Deduplicate_For_Twr_Interop()
    {
        using var store = ChronicleStore.OpenInMemory();
        store.AddBiographyTitle("Beep", 42L, "Cyber-Beep", 24.0);
        store.AddBiographyTitle("Beep", 42L, "Cyber-Beep", 30.0); // duplicate ignored
        store.AddBiographyTitle("Beep", 42L, "Scourge of the Fog", 48.0);

        var titles = store.QueryBiographyTitles("beep");
        Assert.Equal(2, titles.Count);
        Assert.Contains("Cyber-Beep", titles);
        Assert.Contains("Scourge of the Fog", titles);

        var bio = store.FindBiographyByName("Beep");
        Assert.NotNull(bio);
        Assert.Equal("Cyber-Beep", bio!.Epithet);
    }

    [Fact]
    public void HistoricalContext_Counts_Prior_Events_And_Formats_Ordinal_Callbacks()
    {
        using var store = ChronicleStore.OpenInMemory();
        store.UpsertEvents([
            new ChronicleEvent("dl:1", "territory", 24.0, 2, "dustlife", "siege_began", "town:stack", "Stack", "shek", "holy_nation", "", 2, 0, "", "First siege of Stack"),
            new ChronicleEvent("dl:2", "territory", 96.0, 5, "dustlife", "siege_began", "town:stack", "Stack", "shek", "holy_nation", "", 3, 0, "", "Second siege of Stack"),
            new ChronicleEvent("sl:1", "economy", 120.0, 6, "supplylines", "famine", "town:stack", "Stack", "holy_nation", "", "", 2, 50, "food", "Famine at Stack")
        ]);

        var ctx = store.QueryHistoricalContext("town:stack", null, "war.siege");
        Assert.Equal(2, ctx.PriorSieges);
        Assert.Equal(1, ctx.PriorFamines);
        Assert.Equal("3rd Siege of Stack", ctx.CallbackHint);
        Assert.Equal("Famine at Stack", ctx.LastMajorEvent);
    }

    [Fact]
    public void HallOfFame_CompoundKeys_Isolate_Forked_Playthroughs()
    {
        var hall = HallOfFameStore.CreateInMemory();
        var run1 = new LegendRecord("seed-a:lasting:7", "seed-a", "lasting:7", "Beep", "Cyber-Beep", "player", "Legend", 120, 40, 15, 25, 890, 50, 145, "Bugmaster", false, 88, "Strongest warrior", ["Cyber-Beep"]);
        var run2 = new LegendRecord("seed-b:lasting:7", "seed-b", "lasting:7", "Kang", "Iron", "player", "Champion", 90, 30, 10, 20, 520, 30, 110, "Inquisitor", true, 64, "Held the gate", []);

        Assert.True(hall.UpsertLegend(run1));
        Assert.True(hall.UpsertLegend(run2));

        var legends = hall.QueryLegends(10);
        Assert.Equal(2, legends.Count);
        Assert.Equal("Beep", legends[0].Name); // highest Merit first
        Assert.Equal("Kang", legends[1].Name);
    }
}
