// PZA's Chronicle for Meitou (author PZA, GPLv3 or later): cross-save Shared-Universe Hall of Fame (universe.db).
// Strictly opt-in / explicit export, compound-keyed by (PlaythroughId, BioId) so LastingIds from forked saves never collide.
using LiteDB;

namespace PZA.Chronicle.Core;

public sealed record LegendRecord(
    string Id,              // "{PlaythroughId}:{BioId}"
    string PlaythroughId,
    string BioId,
    string Name,
    string Epithet,
    string FactionKey,
    string Rank,
    int Kills,
    int KosDealt,
    int LimbsRemoved,
    int Fights,
    double Merit,
    double Renown,
    double BiggestHit,
    string BiggestHitOn,
    bool AliveAtExport,
    int ExportedDay,
    string Epitaph,
    string[] Titles);

/// <summary>
/// Cross-save archive (<c>%LOCALAPPDATA%\kenshi\PZAChronicle\universe.db</c>) for immortalized legends across playthroughs.
/// Uses short-lived Direct-mode opens (or an injected MemoryStream in tests) and never affects simulation determinism.
/// </summary>
public sealed class HallOfFameStore
{
    public const int MaxLegends = 5_000;
    private const string ColLegends = "legends";

    private readonly string? _filePath;
    private readonly MemoryStream? _memory;
    private readonly object _gate = new();

    public bool IsInMemory => _filePath == null;

    public HallOfFameStore(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        _filePath = filePath;
    }

    private HallOfFameStore(MemoryStream memory)
    {
        _memory = memory;
    }

    public static HallOfFameStore CreateInMemory() => new(new MemoryStream());

    public static string DefaultUniversePath() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "kenshi",
        "PZAChronicle",
        "universe.db");

    public bool UpsertLegend(LegendRecord legend, Action<string>? log = null)
    {
        string pid = ChronicleSanitize.CleanId(legend.PlaythroughId);
        string bioId = ChronicleSanitize.CleanId(legend.BioId);
        string name = ChronicleSanitize.Clean(legend.Name);
        if (pid.Length == 0 || bioId.Length == 0 || name.Length == 0) return false;

        string key = $"{pid}:{bioId}";
        if (key.Length > ChronicleLimits.MaxIdLength) key = key[..ChronicleLimits.MaxIdLength];

        lock (_gate)
        {
            return WithDb(db =>
            {
                var col = db.GetCollection(ColLegends);
                col.EnsureIndex("Merit");
                col.EnsureIndex("FactionKey");
                col.EnsureIndex("PlaythroughId");
                col.EnsureIndex("NameLower");

                if (col.LongCount() >= MaxLegends && col.FindById(key) == null)
                    return false;

                var titlesArr = new BsonArray();
                if (legend.Titles != null)
                {
                    int max = Math.Min(legend.Titles.Length, 32);
                    for (int i = 0; i < max; i++)
                        titlesArr.Add(ChronicleSanitize.Clean(legend.Titles[i], 128));
                }

                var doc = new BsonDocument
                {
                    ["_id"] = key,
                    ["PlaythroughId"] = pid,
                    ["BioId"] = bioId,
                    ["Name"] = name,
                    ["NameLower"] = name.ToLowerInvariant(),
                    ["Epithet"] = ChronicleSanitize.Clean(legend.Epithet),
                    ["FactionKey"] = ChronicleSanitize.Clean(legend.FactionKey),
                    ["Rank"] = ChronicleSanitize.Clean(legend.Rank, 64),
                    ["Kills"] = ChronicleSanitize.NonNegative(legend.Kills),
                    ["KosDealt"] = ChronicleSanitize.NonNegative(legend.KosDealt),
                    ["LimbsRemoved"] = ChronicleSanitize.NonNegative(legend.LimbsRemoved),
                    ["Fights"] = ChronicleSanitize.NonNegative(legend.Fights),
                    ["Merit"] = ChronicleSanitize.NonNegativeFinite(legend.Merit),
                    ["Renown"] = ChronicleSanitize.NonNegativeFinite(legend.Renown),
                    ["BiggestHit"] = ChronicleSanitize.NonNegativeFinite(legend.BiggestHit),
                    ["BiggestHitOn"] = ChronicleSanitize.Clean(legend.BiggestHitOn),
                    ["AliveAtExport"] = legend.AliveAtExport,
                    ["ExportedDay"] = Math.Max(1, legend.ExportedDay),
                    ["Epitaph"] = ChronicleSanitize.Clean(legend.Epitaph, 512),
                    ["Titles"] = titlesArr
                };
                col.Upsert(doc);
                db.Checkpoint();
                return true;
            }, fallback: false, log);
        }
    }

    public IReadOnlyList<LegendRecord> QueryLegends(int limit = 20, string? faction = null, Action<string>? log = null)
    {
        int cap = ChronicleSanitize.Clamp(limit, 1, ChronicleLimits.MaxQueryLimit);
        lock (_gate)
        {
            if (_filePath != null && !File.Exists(_filePath))
                return [];

            return WithDb<IReadOnlyList<LegendRecord>>(db =>
            {
                var col = db.GetCollection(ColLegends);
                col.EnsureIndex("Merit");
                var q = col.Query();
                if (!string.IsNullOrWhiteSpace(faction))
                {
                    string fac = ChronicleSanitize.Clean(faction, 128);
                    q = q.Where(x => x["FactionKey"].AsString == fac);
                }

                var list = new List<LegendRecord>();
                foreach (var doc in q.OrderByDescending("Merit").Limit(cap).ToEnumerable())
                    list.Add(FromBson(doc));
                return list;
            }, fallback: [], log);
        }
    }

    private T WithDb<T>(Func<LiteDatabase, T> action, T fallback, Action<string>? log)
    {
        if (_memory != null)
        {
            using var db = new LiteDatabase(_memory);
            return action(db);
        }

        string path = _filePath!;
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var conn = new ConnectionString { Filename = path, Connection = ConnectionType.Direct, Upgrade = false };
        try
        {
            using var db = new LiteDatabase(conn);
            return action(db);
        }
        catch (Exception ex)
        {
            log?.Invoke($"HallOfFameStore: error on '{path}' ({ex.Message}); quarantining.");
            try
            {
                if (File.Exists(path)) File.Move(path, path + ".corrupt", overwrite: true);
            }
            catch { }
            return fallback;
        }
    }

    private static LegendRecord FromBson(BsonDocument doc)
    {
        var titles = doc.ContainsKey("Titles") && doc["Titles"].IsArray
            ? doc["Titles"].AsArray.Select(v => v.AsString).ToArray()
            : [];
        return new LegendRecord(
            Id: doc["_id"].AsString,
            PlaythroughId: doc["PlaythroughId"].AsString,
            BioId: doc["BioId"].AsString,
            Name: doc["Name"].AsString,
            Epithet: doc["Epithet"].AsString,
            FactionKey: doc["FactionKey"].AsString,
            Rank: doc["Rank"].AsString,
            Kills: doc["Kills"].AsInt32,
            KosDealt: doc["KosDealt"].AsInt32,
            LimbsRemoved: doc["LimbsRemoved"].AsInt32,
            Fights: doc["Fights"].AsInt32,
            Merit: doc["Merit"].AsDouble,
            Renown: doc["Renown"].AsDouble,
            BiggestHit: doc["BiggestHit"].AsDouble,
            BiggestHitOn: doc["BiggestHitOn"].AsString,
            AliveAtExport: doc["AliveAtExport"].AsBoolean,
            ExportedDay: doc["ExportedDay"].AsInt32,
            Epitaph: doc["Epitaph"].AsString,
            Titles: titles);
    }
}
