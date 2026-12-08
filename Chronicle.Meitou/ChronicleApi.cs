// PZA's Chronicle for Meitou (author PZA, GPLv3 or later): public static reflection facade (ChronicleApi v1).
using PZA.Chronicle.Core;

namespace PZA.Chronicle.Meitou;

/// <summary>
/// Stable, plain-types reflection API for other Meitou mods (NarkOS, Moonscript, Dustlife, SupplyLines, ServiceRecord).
/// Never throws; returns empty collections or neutral values when inactive.
/// </summary>
public static class ChronicleApi
{
    public const int Version = 4;
    public const string SidecarFileName = "pza.chronicle.db";
    private static long s_extSeq;
    private static HallOfFameStore? s_hall;

    private static readonly object s_lock = new();
    private static AsyncChronicleWriter? s_writer;
    private static long s_generation;

    public static long Generation => Interlocked.Read(ref s_generation);
    public static bool Active
    {
        get { lock (s_lock) return s_writer != null; }
    }

    internal static long AttachWriter(AsyncChronicleWriter writer)
    {
        AsyncChronicleWriter? old;
        long gen;
        lock (s_lock)
        {
            old = s_writer;
            s_writer = writer;
            gen = Interlocked.Increment(ref s_generation);
        }
        old?.Dispose();
        return gen;
    }

    internal static void ClearWriter()
    {
        AsyncChronicleWriter? old;
        lock (s_lock)
        {
            old = s_writer;
            s_writer = null;
            Interlocked.Increment(ref s_generation);
        }
        old?.Dispose();
    }

    /// <summary>Host-thread save hook invoked by <c>ModContext.AddSaveWritten</c>. Never touches simulation World.</summary>
    internal static void OnSaveWritten(string saveFolder, Action<string>? log = null)
    {
        if (string.IsNullOrWhiteSpace(saveFolder)) return;
        AsyncChronicleWriter? writer;
        lock (s_lock) writer = s_writer;
        if (writer == null) return;

        string target = Path.Combine(saveFolder, "meitou-mods", SidecarFileName);
        if (writer.FlushAndCopyToSave(target))
            log?.Invoke($"Chronicle saved snapshot to '{target}'.");
    }

    public static IReadOnlyDictionary<string, object> Stats()
    {
        try
        {
            AsyncChronicleWriter? writer;
            lock (s_lock) writer = s_writer;
            if (writer == null)
                return new Dictionary<string, object> { ["Active"] = false };

            var s = writer.Store.GetStats(writer.DroppedWrites);
            return new Dictionary<string, object>
            {
                ["Active"] = true,
                ["PlaythroughId"] = s.PlaythroughId,
                ["LastGameHours"] = s.LastGameHours,
                ["TerritoryEvents"] = s.TerritoryEvents,
                ["EconomyEvents"] = s.EconomyEvents,
                ["Battles"] = s.Battles,
                ["Biographies"] = s.Biographies,
                ["Squads"] = s.Squads,
                ["DroppedWrites"] = s.DroppedWrites
            };
        }
        catch
        {
            return new Dictionary<string, object> { ["Active"] = false };
        }
    }

    public static IReadOnlyList<IReadOnlyDictionary<string, object>> Events(
        string? stream = null,
        string? faction = null,
        string? nodeId = null,
        double? sinceHours = null,
        int minImportance = 0,
        int limit = ChronicleLimits.DefaultQueryLimit)
    {
        try
        {
            AsyncChronicleWriter? writer;
            lock (s_lock) writer = s_writer;
            if (writer == null) return [];

            var rows = writer.Store.QueryEvents(new ChronicleQuery(
                Stream: stream,
                Faction: faction,
                NodeId: nodeId,
                SinceHours: sinceHours,
                MinImportance: minImportance,
                Limit: limit));

            var result = new List<IReadOnlyDictionary<string, object>>(rows.Count);
            foreach (var ev in rows)
            {
                result.Add(new Dictionary<string, object>
                {
                    ["Id"] = ev.Id,
                    ["Stream"] = ev.Stream,
                    ["GameHours"] = ev.GameHours,
                    ["Day"] = ev.Day,
                    ["SourceMod"] = ev.SourceMod,
                    ["Kind"] = ev.Kind,
                    ["NodeId"] = ev.NodeId,
                    ["PlaceName"] = ev.PlaceName,
                    ["Faction"] = ev.Faction,
                    ["OtherFaction"] = ev.OtherFaction,
                    ["Motive"] = ev.Motive,
                    ["Importance"] = ev.Importance,
                    ["Amount"] = ev.Amount,
                    ["GoodKey"] = ev.GoodKey,
                    ["Text"] = ev.Text
                });
            }
            return result;
        }
        catch
        {
            return [];
        }
    }

    public static IReadOnlyList<IReadOnlyDictionary<string, object>> Battles(
        double? sinceHours = null,
        string? enemy = null,
        int limit = ChronicleLimits.DefaultQueryLimit)
    {
        try
        {
            AsyncChronicleWriter? writer;
            lock (s_lock) writer = s_writer;
            if (writer == null) return [];

            var rows = writer.Store.QueryBattles(sinceHours, enemy, limit);
            var result = new List<IReadOnlyDictionary<string, object>>(rows.Count);
            foreach (var b in rows)
            {
                result.Add(new Dictionary<string, object>
                {
                    ["Id"] = b.Id,
                    ["StartHours"] = b.StartHours,
                    ["EndHours"] = b.EndHours,
                    ["Day"] = b.Day,
                    ["PlaceName"] = b.PlaceName,
                    ["Side"] = b.Side,
                    ["Enemy"] = b.Enemy,
                    ["Outcome"] = b.Outcome,
                    ["Raid"] = b.Raid,
                    ["OursCount"] = b.OursCount,
                    ["OursDown"] = b.OursDown,
                    ["EnemyCount"] = b.EnemyCount,
                    ["EnemyDown"] = b.EnemyDown,
                    ["Title"] = b.Title,
                    ["Body"] = b.Body
                });
            }
            return result;
        }
        catch
        {
            return [];
        }
    }

    public static IReadOnlyDictionary<string, object>? Biography(string name)
    {
        try
        {
            AsyncChronicleWriter? writer;
            lock (s_lock) writer = s_writer;
            if (writer == null) return null;

            var bio = writer.Store.FindBiographyByName(name);
            if (bio == null) return null;
            return new Dictionary<string, object>
            {
                ["Id"] = bio.Id,
                ["Name"] = bio.Name,
                ["Epithet"] = bio.Epithet,
                ["FactionKey"] = bio.FactionKey,
                ["IsPlayer"] = bio.IsPlayer,
                ["Alive"] = bio.Alive,
                ["Kills"] = bio.Kills,
                ["KosDealt"] = bio.KosDealt,
                ["LimbsRemoved"] = bio.LimbsRemoved,
                ["DamageDealt"] = bio.DamageDealt,
                ["DamageTaken"] = bio.DamageTaken,
                ["BiggestHit"] = bio.BiggestHit,
                ["BiggestHitOn"] = bio.BiggestHitOn,
                ["Fights"] = bio.Fights,
                ["Merit"] = bio.Merit,
                ["Rank"] = bio.Rank,
                ["Wounds"] = bio.Wounds,
                ["Renown"] = bio.Renown
            };
        }
        catch
        {
            return null;
        }
    }

    public static IReadOnlyList<IReadOnlyDictionary<string, object>> TopBiographies(int limit = 20, bool playerOnly = false)
    {
        try
        {
            AsyncChronicleWriter? writer;
            lock (s_lock) writer = s_writer;
            if (writer == null) return [];

            var rows = writer.Store.QueryTopBiographies(limit, playerOnly);
            var result = new List<IReadOnlyDictionary<string, object>>(rows.Count);
            foreach (var bio in rows)
            {
                result.Add(new Dictionary<string, object>
                {
                    ["Id"] = bio.Id,
                    ["Name"] = bio.Name,
                    ["Epithet"] = bio.Epithet,
                    ["FactionKey"] = bio.FactionKey,
                    ["IsPlayer"] = bio.IsPlayer,
                    ["Alive"] = bio.Alive,
                    ["Kills"] = bio.Kills,
                    ["KosDealt"] = bio.KosDealt,
                    ["Fights"] = bio.Fights,
                    ["Merit"] = bio.Merit,
                    ["Rank"] = bio.Rank,
                    ["Wounds"] = bio.Wounds,
                    ["Renown"] = bio.Renown
                });
            }
            return result;
        }
        catch
        {
            return [];
        }
    }

    public static IReadOnlyList<IReadOnlyDictionary<string, object>> Squads(
        string? faction = null,
        bool activeOnly = false,
        int limit = ChronicleLimits.DefaultQueryLimit)
    {
        try
        {
            AsyncChronicleWriter? writer;
            lock (s_lock) writer = s_writer;
            if (writer == null) return [];

            var rows = writer.Store.QuerySquads(faction, activeOnly, limit);
            var result = new List<IReadOnlyDictionary<string, object>>(rows.Count);
            foreach (var s in rows)
            {
                result.Add(new Dictionary<string, object>
                {
                    ["BandId"] = s.BandId,
                    ["FactionKey"] = s.FactionKey,
                    ["Role"] = s.Role,
                    ["State"] = s.State,
                    ["Quality"] = s.Quality,
                    ["Size"] = s.Size,
                    ["SizeMax"] = s.SizeMax,
                    ["Skill"] = s.Skill,
                    ["Morale"] = s.Morale,
                    ["HomeNode"] = s.HomeNode,
                    ["TargetNode"] = s.TargetNode,
                    ["LeaderBioId"] = s.LeaderBioId,
                    ["Materialized"] = s.Materialized,
                    ["FirstSeenHours"] = s.FirstSeenHours,
                    ["LastHours"] = s.LastHours,
                    ["DisbandedHours"] = s.DisbandedHours ?? -1.0,
                    ["EndReason"] = s.EndReason
                });
            }
            return result;
        }
        catch
        {
            return [];
        }
    }

    public static IReadOnlyList<IReadOnlyDictionary<string, object>> EconomyTrend(string nodeId, int limit = 30)
    {
        try
        {
            AsyncChronicleWriter? writer;
            lock (s_lock) writer = s_writer;
            if (writer == null) return [];

            var rows = writer.Store.QueryEconomyTrend(nodeId, limit);
            var result = new List<IReadOnlyDictionary<string, object>>(rows.Count);
            foreach (var s in rows)
            {
                result.Add(new Dictionary<string, object>
                {
                    ["Day"] = s.Day,
                    ["NodeId"] = s.NodeId,
                    ["PlaceName"] = s.PlaceName,
                    ["Treasury"] = s.Treasury,
                    ["Hunger"] = s.Hunger,
                    ["FoodPriceMult"] = s.FoodPriceMult,
                    ["ArmsPriceMult"] = s.ArmsPriceMult,
                    ["Besieged"] = s.Besieged
                });
            }
            return result;
        }
        catch
        {
            return [];
        }
    }

    // --- Non-blocking push endpoints (called by Dustlife, SupplyLines, ServiceRecord via reflection) ---

    public static bool RecordSquad(
        long bandId, string factionKey, string role, string state, string quality,
        int size, int sizeMax, double skill, double morale,
        string homeNode, string targetNode, string leaderBioId, bool materialized,
        double firstSeenHours, double lastHours, double? disbandedHours, string endReason,
        double lastX, double lastZ)
    {
        try
        {
            AsyncChronicleWriter? writer;
            lock (s_lock) writer = s_writer;
            if (writer == null || bandId <= 0) return false;
            return writer.EnqueueSquad(new SquadRecord(
                bandId, factionKey, role, state, quality, size, sizeMax, skill, morale,
                homeNode, targetNode, leaderBioId, materialized, firstSeenHours, lastHours,
                disbandedHours, endReason, lastX, lastZ));
        }
        catch { return false; }
    }

    public static bool RecordLeaderBio(
        long leaderId, long? lastingId, string name, string epithet, string factionKey,
        bool alive, double hours, int kills, int fights, int wounds, double renown)
    {
        try
        {
            AsyncChronicleWriter? writer;
            lock (s_lock) writer = s_writer;
            if (writer == null || leaderId <= 0) return false;
            string id = lastingId.HasValue && lastingId.Value > 0 ? $"lasting:{lastingId.Value}" : $"dl:{leaderId}";
            return writer.EnqueueBiography(new BiographyRecord(
                Id: id,
                LastingId: lastingId,
                DustlifeLeaderId: leaderId,
                Name: name,
                Epithet: epithet,
                FactionKey: factionKey,
                IsPlayer: false,
                Alive: alive,
                LastUpdatedHours: hours,
                Kills: kills,
                KosDealt: 0,
                LimbsRemoved: 0,
                DamageDealt: 0,
                DamageTaken: 0,
                BiggestHit: 0,
                BiggestHitOn: string.Empty,
                Fights: fights,
                Merit: renown,
                Rank: string.IsNullOrEmpty(epithet) ? "Captain" : epithet,
                Wounds: wounds,
                Renown: renown));
        }
        catch { return false; }
    }

    public static bool RecordFighterBio(
        long? lastingId, string name, string factionKey, bool isPlayer, bool alive, double hours,
        int kills, int kosDealt, int limbsRemoved, double damageDealt, double damageTaken,
        double biggestHit, string biggestHitOn, int fights, double merit, string rank)
    {
        try
        {
            AsyncChronicleWriter? writer;
            lock (s_lock) writer = s_writer;
            if (writer == null) return false;
            string clean = ChronicleSanitize.Clean(name);
            if (clean.Length == 0) return false;
            string id = lastingId.HasValue && lastingId.Value > 0
                ? $"lasting:{lastingId.Value}"
                : $"name:{clean.ToLowerInvariant()}";
            return writer.EnqueueBiography(new BiographyRecord(
                Id: id,
                LastingId: lastingId,
                DustlifeLeaderId: null,
                Name: clean,
                Epithet: string.Empty,
                FactionKey: factionKey,
                IsPlayer: isPlayer,
                Alive: alive,
                LastUpdatedHours: hours,
                Kills: kills,
                KosDealt: kosDealt,
                LimbsRemoved: limbsRemoved,
                DamageDealt: damageDealt,
                DamageTaken: damageTaken,
                BiggestHit: biggestHit,
                BiggestHitOn: biggestHitOn,
                Fights: fights,
                Merit: merit,
                Rank: rank));
        }
        catch { return false; }
    }

    public static bool RecordEconomySnapshot(
        int day, string nodeId, string placeName,
        double treasury, double hunger, double foodPriceMult, double armsPriceMult, bool besieged)
    {
        try
        {
            AsyncChronicleWriter? writer;
            lock (s_lock) writer = s_writer;
            if (writer == null || day < 1 || string.IsNullOrWhiteSpace(nodeId)) return false;
            return writer.EnqueueEconomySnapshot(new EconomySnapshot(
                day, nodeId, placeName, treasury, hunger, foodPriceMult, armsPriceMult, besieged));
        }
        catch { return false; }
    }

    // --- Ecosystem / TWR-friendly general-purpose endpoints (ChronicleApi v3) ---

    /// <summary>
    /// Records a world event from any mod (e.g. TWR rumors, hunts, outlaw camps, crimes, quests).
    /// Non-blocking, never throws. Pass <paramref name="externalId"/> for idempotent upserts, or null for auto-ID.
    /// </summary>
    public static bool RecordEvent(
        string sourceMod,
        string kind,
        string nodeId,
        string placeName,
        string faction,
        string otherFaction,
        double gameHours,
        int importance,
        string text,
        string? causalEventId = null,
        string? externalId = null)
    {
        try
        {
            AsyncChronicleWriter? writer;
            lock (s_lock) writer = s_writer;
            if (writer == null || string.IsNullOrWhiteSpace(sourceMod) || string.IsNullOrWhiteSpace(kind))
                return false;

            string src = ChronicleSanitize.Clean(sourceMod, 48).ToLowerInvariant();
            string id = !string.IsNullOrWhiteSpace(externalId)
                ? $"{src}:{ChronicleSanitize.CleanId(externalId)}"
                : $"{src}:e{Interlocked.Increment(ref s_extSeq)}";

            return writer.EnqueueEvent(new ChronicleEvent(
                Id: id,
                Stream: "territory",
                GameHours: gameHours,
                Day: ChronicleSanitize.DayFromHours(gameHours),
                SourceMod: src,
                Kind: kind,
                NodeId: nodeId ?? string.Empty,
                PlaceName: placeName ?? string.Empty,
                Faction: faction ?? string.Empty,
                OtherFaction: otherFaction ?? string.Empty,
                Motive: string.Empty,
                Importance: importance,
                Amount: 0.0,
                GoodKey: string.Empty,
                Text: text ?? string.Empty,
                CausalEventId: causalEventId));
        }
        catch { return false; }
    }

    /// <summary>Records an earned title or epithet for a character (e.g. TWR titles) into their unified biography.</summary>
    public static bool RecordTitle(string characterName, long? lastingId, string title, double gameHours)
    {
        try
        {
            AsyncChronicleWriter? writer;
            lock (s_lock) writer = s_writer;
            if (writer == null || string.IsNullOrWhiteSpace(characterName) || string.IsNullOrWhiteSpace(title))
                return false;
            return writer.EnqueueTitle(characterName, lastingId, title, gameHours);
        }
        catch { return false; }
    }

    /// <summary>Returns all archived titles recorded for a character across mods.</summary>
    public static IReadOnlyList<string> Titles(string characterName)
    {
        try
        {
            AsyncChronicleWriter? writer;
            lock (s_lock) writer = s_writer;
            if (writer == null) return [];
            return writer.Store.QueryBiographyTitles(characterName);
        }
        catch { return []; }
    }

    /// <summary>Convenience query for TWR / town dialogue: all archived events (war + econ) at one place (<c>town:&lt;id&gt;</c>).</summary>
    public static IReadOnlyList<IReadOnlyDictionary<string, object>> NodeHistory(
        string nodeId, double? sinceHours = null, int limit = 30)
        => Events(stream: null, faction: null, nodeId: nodeId, sinceHours: sinceHours, minImportance: 0, limit: limit);

    /// <summary>Convenience query for TWR / faction dialogue: all archived events involving a faction.</summary>
    public static IReadOnlyList<IReadOnlyDictionary<string, object>> FactionHistory(
        string factionKey, double? sinceHours = null, int limit = 30)
        => Events(stream: null, faction: factionKey, nodeId: null, sinceHours: sinceHours, minImportance: 0, limit: limit);

    // --- Historical callbacks for Composer / TWR & Cross-Save Hall of Fame (ChronicleApi v4) ---

    /// <summary>
    /// Returns historical context (prior sieges, falls, famines, raids, battles, and an ordinal callback hint like
    /// <c>"2nd Siege of Stack"</c>) for narrative callbacks in Composer, TWR, or NarkOS.
    /// </summary>
    public static IReadOnlyDictionary<string, object> HistoricalContext(
        string? nodeId, string? factionKey = null, string? kindHint = null)
    {
        try
        {
            AsyncChronicleWriter? writer;
            lock (s_lock) writer = s_writer;
            if (writer == null)
                return new Dictionary<string, object> { ["CallbackHint"] = string.Empty };

            var h = writer.Store.QueryHistoricalContext(nodeId, factionKey, kindHint);
            return new Dictionary<string, object>
            {
                ["PriorSieges"] = h.PriorSieges,
                ["PriorFalls"] = h.PriorFalls,
                ["PriorFamines"] = h.PriorFamines,
                ["PriorRaids"] = h.PriorRaids,
                ["PriorBattles"] = h.PriorBattles,
                ["LastMajorEvent"] = h.LastMajorEvent,
                ["CallbackHint"] = h.CallbackHint
            };
        }
        catch
        {
            return new Dictionary<string, object> { ["CallbackHint"] = string.Empty };
        }
    }

    /// <summary>
    /// Exports a character's biography + titles from the active save into the cross-save Hall of Fame (<c>universe.db</c>),
    /// compound-keyed by <c>(PlaythroughId, BioId)</c> so forked saves never collide.
    /// </summary>
    public static bool ExportLegend(string characterName, string epitaph = "")
    {
        try
        {
            AsyncChronicleWriter? writer;
            HallOfFameStore hall;
            lock (s_lock)
            {
                writer = s_writer;
                if (writer == null) return false;
                hall = s_hall ??= writer.Store.IsInMemory
                    ? HallOfFameStore.CreateInMemory()
                    : new HallOfFameStore(HallOfFameStore.DefaultUniversePath());
            }

            var bio = writer.Store.FindBiographyByName(characterName);
            if (bio == null) return false;
            var stats = writer.Store.GetStats();
            var titles = writer.Store.QueryBiographyTitles(bio.Name);
            string pid = string.IsNullOrEmpty(stats.PlaythroughId) ? "unknown" : stats.PlaythroughId;

            var legend = new LegendRecord(
                Id: $"{pid}:{bio.Id}",
                PlaythroughId: pid,
                BioId: bio.Id,
                Name: bio.Name,
                Epithet: bio.Epithet,
                FactionKey: bio.FactionKey,
                Rank: bio.Rank,
                Kills: bio.Kills,
                KosDealt: bio.KosDealt,
                LimbsRemoved: bio.LimbsRemoved,
                Fights: bio.Fights,
                Merit: bio.Merit,
                Renown: bio.Renown,
                BiggestHit: bio.BiggestHit,
                BiggestHitOn: bio.BiggestHitOn,
                AliveAtExport: bio.Alive,
                ExportedDay: ChronicleSanitize.DayFromHours(stats.LastGameHours),
                Epitaph: epitaph ?? string.Empty,
                Titles: titles.ToArray());

            return hall.UpsertLegend(legend);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Reads top immortalized legends across all playthroughs from <c>universe.db</c>.</summary>
    public static IReadOnlyList<IReadOnlyDictionary<string, object>> Legends(int limit = 20, string? faction = null)
    {
        try
        {
            HallOfFameStore hall;
            lock (s_lock)
            {
                hall = s_hall ??= (s_writer?.Store.IsInMemory == true
                    ? HallOfFameStore.CreateInMemory()
                    : new HallOfFameStore(HallOfFameStore.DefaultUniversePath()));
            }

            var rows = hall.QueryLegends(limit, faction);
            var result = new List<IReadOnlyDictionary<string, object>>(rows.Count);
            foreach (var l in rows)
            {
                result.Add(new Dictionary<string, object>
                {
                    ["Id"] = l.Id,
                    ["PlaythroughId"] = l.PlaythroughId,
                    ["Name"] = l.Name,
                    ["Epithet"] = l.Epithet,
                    ["FactionKey"] = l.FactionKey,
                    ["Rank"] = l.Rank,
                    ["Kills"] = l.Kills,
                    ["KosDealt"] = l.KosDealt,
                    ["Fights"] = l.Fights,
                    ["Merit"] = l.Merit,
                    ["Renown"] = l.Renown,
                    ["AliveAtExport"] = l.AliveAtExport,
                    ["ExportedDay"] = l.ExportedDay,
                    ["Epitaph"] = l.Epitaph
                });
            }
            return result;
        }
        catch
        {
            return [];
        }
    }
}
