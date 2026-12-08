// PZA's Chronicle for Meitou (author PZA, GPLv3 or later): LiteDB storage engine with explicit BsonDocument codecs.
using LiteDB;

namespace PZA.Chronicle.Core;

/// <summary>
/// Manages a single LiteDB database instance with explicit BsonDocument mapping (zero reflection mapper surprises),
/// indexed collections, collection retention caps, and corrupt-file quarantine.
/// </summary>
public sealed class ChronicleStore : IDisposable
{
    public const int SchemaVersion = 1;

    private const string ColMeta = "meta";
    private const string ColTerritory = "territory_log";
    private const string ColEconomy = "economy_events";
    private const string ColBattles = "battles";
    private const string ColBios = "npc_biographies";
    private const string ColSquads = "alife_squads";
    private const string ColEconSnapshots = "economy_snapshots";

    private readonly object _gate = new();
    private readonly LiteDatabase _db;
    private readonly MemoryStream? _ownedMemory;
    private bool _disposed;

    public string? FilePath { get; }
    public bool IsInMemory => FilePath == null;

    private ChronicleStore(LiteDatabase db, string? filePath, MemoryStream? ownedMemory)
    {
        _db = db;
        FilePath = filePath;
        _ownedMemory = ownedMemory;
        EnsureIndexes();
    }

    /// <summary>Opens an in-memory LiteDB store (for headless mod-check, unit tests, and fuzzing).</summary>
    public static ChronicleStore OpenInMemory()
    {
        var ms = new MemoryStream();
        var db = new LiteDatabase(ms);
        return new ChronicleStore(db, null, ms);
    }

    /// <summary>
    /// Opens a Direct-mode file store. If the file is corrupt or unreadable, quarantines it to <c>.corrupt</c>
    /// and creates a fresh database so the game never crashes on damaged save sidecars.
    /// </summary>
    public static ChronicleStore OpenFileSafe(string filePath, Action<string>? log = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        string? dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var conn = new ConnectionString
        {
            Filename = filePath,
            Connection = ConnectionType.Direct,
            Upgrade = false
        };

        try
        {
            if (File.Exists(filePath))
                ValidateExistingFileHeader(filePath);
            var db = new LiteDatabase(conn);
            // Force header/page verification immediately so corruption is caught here, not mid-play.
            _ = db.GetCollection(ColMeta).FindById("world");
            return new ChronicleStore(db, filePath, null);
        }
        catch (Exception ex)
        {
            log?.Invoke($"ChronicleStore: corrupt database at '{filePath}' ({ex.Message}); quarantining and recreating.");
            QuarantineFile(filePath);
            var db = new LiteDatabase(conn);
            return new ChronicleStore(db, filePath, null);
        }
    }

    private static void ValidateExistingFileHeader(string filePath)
    {
        var fi = new FileInfo(filePath);
        if (fi.Length == 0) return;
        if (fi.Length < 8192)
            throw new InvalidDataException($"truncated LiteDB file ({fi.Length} bytes)");
        byte[] header = new byte[64];
        using (var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            if (fs.Read(header, 0, header.Length) < 64)
                throw new InvalidDataException("unable to read LiteDB header");
        }
        // LiteDB v5 header signature at offset 32: "** This is a LiteDB file **"
        string sig = System.Text.Encoding.ASCII.GetString(header, 32, 27);
        if (!string.Equals(sig, "** This is a LiteDB file **", StringComparison.Ordinal))
            throw new InvalidDataException("invalid LiteDB header signature");
    }

    private static void QuarantineFile(string filePath)
    {
        try
        {
            if (File.Exists(filePath))
            {
                string bad = filePath + ".corrupt";
                File.Move(filePath, bad, overwrite: true);
            }
            string logFile = Path.Combine(
                Path.GetDirectoryName(filePath) ?? "",
                Path.GetFileNameWithoutExtension(filePath) + "-log" + Path.GetExtension(filePath));
            if (File.Exists(logFile))
                File.Delete(logFile);
        }
        catch
        {
            // Best-effort quarantine; fallback handled by caller if filesystem is locked.
        }
    }

    private void EnsureIndexes()
    {
        var terr = _db.GetCollection(ColTerritory);
        terr.EnsureIndex("GameHours");
        terr.EnsureIndex("Day");
        terr.EnsureIndex("NodeId");
        terr.EnsureIndex("Faction");
        terr.EnsureIndex("Kind");
        terr.EnsureIndex("Importance");

        var econ = _db.GetCollection(ColEconomy);
        econ.EnsureIndex("GameHours");
        econ.EnsureIndex("Day");
        econ.EnsureIndex("NodeId");
        econ.EnsureIndex("Faction");
        econ.EnsureIndex("Kind");

        var battles = _db.GetCollection(ColBattles);
        battles.EnsureIndex("StartHours");
        battles.EnsureIndex("Day");
        battles.EnsureIndex("NodeId");
        battles.EnsureIndex("Enemy");
        battles.EnsureIndex("Outcome");

        var bios = _db.GetCollection(ColBios);
        bios.EnsureIndex("LastingId");
        bios.EnsureIndex("DustlifeLeaderId");
        bios.EnsureIndex("NameLower");
        bios.EnsureIndex("FactionKey");
        bios.EnsureIndex("IsPlayer");
        bios.EnsureIndex("Merit");

        var squads = _db.GetCollection(ColSquads);
        squads.EnsureIndex("FactionKey");
        squads.EnsureIndex("State");
        squads.EnsureIndex("HomeNode");
        squads.EnsureIndex("TargetNode");
        squads.EnsureIndex("LeaderBioId");

        var snaps = _db.GetCollection(ColEconSnapshots);
        snaps.EnsureIndex("Day");
        snaps.EnsureIndex("NodeId");
    }

    public void UpsertMeta(string playthroughId, long worldSeed, double lastGameHours, long lastTick)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            var doc = new BsonDocument
            {
                ["_id"] = "world",
                ["SchemaVersion"] = SchemaVersion,
                ["PlaythroughId"] = ChronicleSanitize.CleanId(playthroughId),
                ["WorldSeed"] = worldSeed,
                ["LastGameHours"] = ChronicleSanitize.NonNegativeFinite(lastGameHours),
                ["LastTick"] = lastTick < 0 ? 0L : lastTick
            };
            _db.GetCollection(ColMeta).Upsert(doc);
        }
    }

    public void UpsertEvents(IReadOnlyList<ChronicleEvent> events)
    {
        if (events.Count == 0) return;
        lock (_gate)
        {
            ThrowIfDisposed();
            bool started = _db.BeginTrans();
            try
            {
                var terr = _db.GetCollection(ColTerritory);
                var econ = _db.GetCollection(ColEconomy);
                foreach (var ev in events)
                {
                    string id = ChronicleSanitize.CleanId(ev.Id);
                    if (id.Length == 0) continue;

                    bool isEcon = string.Equals(ev.Stream, "economy", StringComparison.OrdinalIgnoreCase);
                    var col = isEcon ? econ : terr;
                    int cap = isEcon ? ChronicleLimits.MaxEconomyEvents : ChronicleLimits.MaxTerritoryEvents;
                    if (col.LongCount() >= cap && col.FindById(id) == null)
                        continue;

                    col.Upsert(ToBson(ev, id));
                }
                if (started) _db.Commit();
            }
            catch
            {
                if (started) _db.Rollback();
                throw;
            }
        }
    }

    public void UpsertBattles(IReadOnlyList<BattleRecord> battles)
    {
        if (battles.Count == 0) return;
        lock (_gate)
        {
            ThrowIfDisposed();
            bool started = _db.BeginTrans();
            try
            {
                var col = _db.GetCollection(ColBattles);
                foreach (var b in battles)
                {
                    string id = ChronicleSanitize.CleanId(b.Id);
                    if (id.Length == 0) continue;
                    if (col.LongCount() >= ChronicleLimits.MaxBattles && col.FindById(id) == null)
                        continue;
                    col.Upsert(ToBson(b, id));
                }
                if (started) _db.Commit();
            }
            catch
            {
                if (started) _db.Rollback();
                throw;
            }
        }
    }

    public void UpsertBiographies(IReadOnlyList<BiographyRecord> bios)
    {
        if (bios.Count == 0) return;
        lock (_gate)
        {
            ThrowIfDisposed();
            bool started = _db.BeginTrans();
            try
            {
                var col = _db.GetCollection(ColBios);
                foreach (var bio in bios)
                {
                    string id = ChronicleSanitize.CleanId(bio.Id);
                    if (id.Length == 0) continue;
                    if (col.LongCount() >= ChronicleLimits.MaxBiographies && col.FindById(id) == null)
                        continue;
                    col.Upsert(ToBson(bio, id));
                }
                if (started) _db.Commit();
            }
            catch
            {
                if (started) _db.Rollback();
                throw;
            }
        }
    }

    public void UpsertSquads(IReadOnlyList<SquadRecord> squads)
    {
        if (squads.Count == 0) return;
        lock (_gate)
        {
            ThrowIfDisposed();
            bool started = _db.BeginTrans();
            try
            {
                var col = _db.GetCollection(ColSquads);
                foreach (var s in squads)
                {
                    if (s.BandId <= 0) continue;
                    if (col.LongCount() >= ChronicleLimits.MaxSquads && col.FindById(s.BandId) == null)
                        continue;
                    col.Upsert(ToBson(s));
                }
                if (started) _db.Commit();
            }
            catch
            {
                if (started) _db.Rollback();
                throw;
            }
        }
    }

    public void UpsertEconomySnapshots(IReadOnlyList<EconomySnapshot> snaps)
    {
        if (snaps.Count == 0) return;
        lock (_gate)
        {
            ThrowIfDisposed();
            bool started = _db.BeginTrans();
            try
            {
                var col = _db.GetCollection(ColEconSnapshots);
                foreach (var s in snaps)
                {
                    string nodeId = ChronicleSanitize.CleanId(s.NodeId);
                    if (nodeId.Length == 0 || s.Day < 1) continue;
                    string id = $"{s.Day}:{nodeId}";
                    if (col.LongCount() >= ChronicleLimits.MaxEconomySnapshots && col.FindById(id) == null)
                        continue;
                    col.Upsert(ToBson(s, id, nodeId));
                }
                if (started) _db.Commit();
            }
            catch
            {
                if (started) _db.Rollback();
                throw;
            }
        }
    }

    public IReadOnlyList<ChronicleEvent> QueryEvents(ChronicleQuery query)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            int limit = ChronicleSanitize.Clamp(query.Limit, 1, ChronicleLimits.MaxQueryLimit);
            var results = new List<ChronicleEvent>(Math.Min(limit, 64));

            bool wantTerritory = string.IsNullOrEmpty(query.Stream)
                || string.Equals(query.Stream, "territory", StringComparison.OrdinalIgnoreCase)
                || string.Equals(query.Stream, "war", StringComparison.OrdinalIgnoreCase);
            bool wantEconomy = string.IsNullOrEmpty(query.Stream)
                || string.Equals(query.Stream, "economy", StringComparison.OrdinalIgnoreCase)
                || string.Equals(query.Stream, "econ", StringComparison.OrdinalIgnoreCase);

            if (wantTerritory)
                CollectEvents(_db.GetCollection(ColTerritory), "territory", query, limit, results);
            if (wantEconomy)
                CollectEvents(_db.GetCollection(ColEconomy), "economy", query, limit, results);

            results.Sort((a, b) =>
            {
                int cmp = b.GameHours.CompareTo(a.GameHours);
                return cmp != 0 ? cmp : string.CompareOrdinal(b.Id, a.Id);
            });
            if (results.Count > limit)
                results.RemoveRange(limit, results.Count - limit);
            return results;
        }
    }

    private static void CollectEvents(
        ILiteCollection<BsonDocument> col,
        string stream,
        ChronicleQuery q,
        int limit,
        List<ChronicleEvent> dest)
    {
        var query = col.Query();
        if (q.SinceHours.HasValue && double.IsFinite(q.SinceHours.Value))
            query = query.Where(x => x["GameHours"].AsDouble >= q.SinceHours.Value);
        if (!string.IsNullOrWhiteSpace(q.NodeId))
        {
            string node = ChronicleSanitize.CleanId(q.NodeId);
            query = query.Where(x => x["NodeId"].AsString == node);
        }
        if (!string.IsNullOrWhiteSpace(q.Kind))
        {
            string kind = ChronicleSanitize.Clean(q.Kind, 64);
            query = query.Where(x => x["Kind"].AsString == kind);
        }
        if (!string.IsNullOrWhiteSpace(q.Faction))
        {
            string fac = ChronicleSanitize.Clean(q.Faction, 128);
            query = query.Where(x => x["Faction"].AsString == fac || x["OtherFaction"].AsString == fac);
        }
        if (q.MinImportance > 0)
            query = query.Where(x => x["Importance"].AsInt32 >= q.MinImportance);

        foreach (var doc in query.OrderByDescending("GameHours").Limit(limit).ToEnumerable())
            dest.Add(FromEventBson(doc, stream));
    }

    public IReadOnlyList<BattleRecord> QueryBattles(double? sinceHours = null, string? enemy = null, int limit = ChronicleLimits.DefaultQueryLimit)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            int cap = ChronicleSanitize.Clamp(limit, 1, ChronicleLimits.MaxQueryLimit);
            var q = _db.GetCollection(ColBattles).Query();
            if (sinceHours.HasValue && double.IsFinite(sinceHours.Value))
                q = q.Where(x => x["StartHours"].AsDouble >= sinceHours.Value);
            if (!string.IsNullOrWhiteSpace(enemy))
            {
                string e = ChronicleSanitize.Clean(enemy, 128);
                q = q.Where(x => x["Enemy"].AsString == e);
            }

            var list = new List<BattleRecord>();
            foreach (var doc in q.OrderByDescending("StartHours").Limit(cap).ToEnumerable())
                list.Add(FromBattleBson(doc));
            return list;
        }
    }

    public BiographyRecord? FindBiographyByName(string name)
    {
        string needle = ChronicleSanitize.Clean(name, ChronicleLimits.MaxShortText).ToLowerInvariant();
        if (needle.Length == 0) return null;
        lock (_gate)
        {
            ThrowIfDisposed();
            var doc = _db.GetCollection(ColBios)
                .Query()
                .Where(x => x["NameLower"].AsString == needle)
                .OrderByDescending("IsPlayer")
                .Limit(1)
                .FirstOrDefault();
            return doc == null ? null : FromBioBson(doc);
        }
    }

    public IReadOnlyList<BiographyRecord> QueryTopBiographies(int limit = 20, bool playerOnly = false)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            int cap = ChronicleSanitize.Clamp(limit, 1, ChronicleLimits.MaxQueryLimit);
            var q = _db.GetCollection(ColBios).Query();
            if (playerOnly) q = q.Where(x => x["IsPlayer"].AsBoolean);
            var list = new List<BiographyRecord>();
            foreach (var doc in q.OrderByDescending("Merit").Limit(cap).ToEnumerable())
                list.Add(FromBioBson(doc));
            return list;
        }
    }

    public IReadOnlyList<SquadRecord> QuerySquads(string? faction = null, bool activeOnly = false, int limit = ChronicleLimits.DefaultQueryLimit)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            int cap = ChronicleSanitize.Clamp(limit, 1, ChronicleLimits.MaxQueryLimit);
            var q = _db.GetCollection(ColSquads).Query();
            if (!string.IsNullOrWhiteSpace(faction))
            {
                string fac = ChronicleSanitize.Clean(faction, 128);
                q = q.Where(x => x["FactionKey"].AsString == fac);
            }
            if (activeOnly)
                q = q.Where(x => x["DisbandedHours"].IsNull);

            var list = new List<SquadRecord>();
            foreach (var doc in q.OrderByDescending("LastHours").Limit(cap).ToEnumerable())
                list.Add(FromSquadBson(doc));
            return list;
        }
    }

    public IReadOnlyList<EconomySnapshot> QueryEconomyTrend(string nodeId, int limit = 30)
    {
        string clean = ChronicleSanitize.CleanId(nodeId);
        if (clean.Length == 0) return [];
        lock (_gate)
        {
            ThrowIfDisposed();
            int cap = ChronicleSanitize.Clamp(limit, 1, ChronicleLimits.MaxQueryLimit);
            var list = new List<EconomySnapshot>();
            foreach (var doc in _db.GetCollection(ColEconSnapshots)
                .Query()
                .Where(x => x["NodeId"].AsString == clean)
                .OrderByDescending("Day")
                .Limit(cap)
                .ToEnumerable())
            {
                list.Add(FromEconSnapBson(doc));
            }
            return list;
        }
    }

    public void AddBiographyTitle(string characterName, long? lastingId, string title, double gameHours)
    {
        string cleanName = ChronicleSanitize.Clean(characterName);
        string cleanTitle = ChronicleSanitize.Clean(title, 128);
        if (cleanName.Length == 0 || cleanTitle.Length == 0) return;

        string id = lastingId.HasValue && lastingId.Value > 0
            ? $"lasting:{lastingId.Value}"
            : $"name:{cleanName.ToLowerInvariant()}";

        lock (_gate)
        {
            ThrowIfDisposed();
            var col = _db.GetCollection(ColBios);
            var doc = col.FindById(id)
                ?? col.Query().Where(x => x["NameLower"].AsString == cleanName.ToLowerInvariant()).Limit(1).FirstOrDefault();

            if (doc == null)
            {
                if (col.LongCount() >= ChronicleLimits.MaxBiographies) return;
                doc = ToBson(new BiographyRecord(
                    Id: id, LastingId: lastingId, DustlifeLeaderId: null,
                    Name: cleanName, Epithet: cleanTitle, FactionKey: string.Empty,
                    IsPlayer: false, Alive: true, LastUpdatedHours: gameHours,
                    Kills: 0, KosDealt: 0, LimbsRemoved: 0, DamageDealt: 0, DamageTaken: 0,
                    BiggestHit: 0, BiggestHitOn: string.Empty, Fights: 0, Merit: 0, Rank: string.Empty), id);
            }

            var arr = doc.ContainsKey("Titles") && doc["Titles"].IsArray ? doc["Titles"].AsArray : new BsonArray();
            bool exists = false;
            for (int i = 0; i < arr.Count; i++)
            {
                if (string.Equals(arr[i].AsString, cleanTitle, StringComparison.OrdinalIgnoreCase))
                {
                    exists = true;
                    break;
                }
            }
            if (!exists && arr.Count < 32)
            {
                arr.Add(cleanTitle);
                doc["Titles"] = arr;
                if (string.IsNullOrEmpty(doc["Epithet"].AsString))
                    doc["Epithet"] = cleanTitle;
                doc["LastUpdatedHours"] = ChronicleSanitize.NonNegativeFinite(gameHours);
                col.Upsert(doc);
            }
        }
    }

    public IReadOnlyList<string> QueryBiographyTitles(string characterName)
    {
        string needle = ChronicleSanitize.Clean(characterName).ToLowerInvariant();
        if (needle.Length == 0) return [];
        lock (_gate)
        {
            ThrowIfDisposed();
            var doc = _db.GetCollection(ColBios)
                .Query()
                .Where(x => x["NameLower"].AsString == needle)
                .OrderByDescending("IsPlayer")
                .Limit(1)
                .FirstOrDefault();
            if (doc == null || !doc.ContainsKey("Titles") || !doc["Titles"].IsArray) return [];
            var arr = doc["Titles"].AsArray;
            var list = new List<string>(arr.Count);
            for (int i = 0; i < arr.Count; i++)
                list.Add(arr[i].AsString);
            return list;
        }
    }

    public HistoricalContextRecord QueryHistoricalContext(string? nodeId, string? factionKey, string? kindHint = null)
    {
        string cleanNode = ChronicleSanitize.CleanId(nodeId);
        string cleanFac = ChronicleSanitize.Clean(factionKey, 128);
        if (cleanNode.Length == 0 && cleanFac.Length == 0)
            return new HistoricalContextRecord(0, 0, 0, 0, 0, string.Empty, string.Empty);

        lock (_gate)
        {
            ThrowIfDisposed();
            var events = QueryEvents(new ChronicleQuery(
                Stream: null,
                Faction: cleanFac.Length > 0 ? cleanFac : null,
                NodeId: cleanNode.Length > 0 ? cleanNode : null,
                Limit: ChronicleLimits.MaxQueryLimit));

            int sieges = 0, falls = 0, famines = 0, raids = 0;
            string lastMajor = string.Empty;
            string placeLabel = string.Empty;

            foreach (var ev in events)
            {
                if (placeLabel.Length == 0 && ev.PlaceName.Length > 0) placeLabel = ev.PlaceName;
                if (lastMajor.Length == 0 && ev.Importance >= 2 && ev.Text.Length > 0) lastMajor = ev.Text;

                string k = ev.Kind.ToLowerInvariant();
                if (k.Contains("siege_began") || k == "war.siege" || k == "siege") sieges++;
                else if (k.Contains("fall") || k.Contains("fell") || k.Contains("capture") || k.Contains("took")) falls++;
                else if (k.Contains("famine")) famines++;
                else if (k.Contains("raid")) raids++;
            }

            int battles = 0;
            if (cleanFac.Length > 0)
                battles = QueryBattles(enemy: cleanFac, limit: 50).Count;
            else if (cleanNode.Length > 0)
            {
                var allB = QueryBattles(limit: 50);
                foreach (var b in allB)
                    if (string.Equals(b.NodeId, cleanNode, StringComparison.OrdinalIgnoreCase)
                        || (placeLabel.Length > 0 && string.Equals(b.PlaceName, placeLabel, StringComparison.OrdinalIgnoreCase)))
                        battles++;
            }

            string target = placeLabel.Length > 0 ? placeLabel : (cleanFac.Length > 0 ? cleanFac : cleanNode);
            string hint = BuildCallbackHint(kindHint, target, sieges, falls, famines, raids, battles);
            return new HistoricalContextRecord(sieges, falls, famines, raids, battles, lastMajor, hint);
        }
    }

    private static string BuildCallbackHint(string? kindHint, string target, int sieges, int falls, int famines, int raids, int battles)
    {
        if (target.Length == 0) return string.Empty;
        string kh = (kindHint ?? string.Empty).ToLowerInvariant();
        if (kh.Contains("siege") && sieges >= 1) return $"{Ordinal(sieges + 1)} Siege of {target}";
        if ((kh.Contains("fall") || kh.Contains("fell")) && falls >= 1) return $"{Ordinal(falls + 1)} Fall of {target}";
        if (kh.Contains("famine") && famines >= 1) return $"{Ordinal(famines + 1)} Famine at {target}";
        if (kh.Contains("raid") && raids >= 1) return $"{Ordinal(raids + 1)} Raid on {target}";

        // Fallback when no kindHint matches: highlight the strongest recurring history.
        if (sieges >= 2) return $"{Ordinal(sieges)} Siege of {target}";
        if (famines >= 2) return $"{Ordinal(famines)} Famine at {target}";
        if (falls >= 2) return $"{Ordinal(falls)} Fall of {target}";
        if (battles >= 2) return $"{Ordinal(battles)} Clash at {target}";
        return string.Empty;
    }

    private static string Ordinal(int n)
    {
        if (n <= 0) return "1st";
        int mod100 = n % 100;
        if (mod100 is >= 11 and <= 13) return $"{n}th";
        return (n % 10) switch { 1 => $"{n}st", 2 => $"{n}nd", 3 => $"{n}rd", _ => $"{n}th" };
    }

    public ChronicleStats GetStats(long droppedWrites = 0)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            var meta = _db.GetCollection(ColMeta).FindById("world");
            string pid = meta?["PlaythroughId"].AsString ?? "";
            double hours = meta != null && meta.ContainsKey("LastGameHours") ? meta["LastGameHours"].AsDouble : 0.0;
            return new ChronicleStats(
                pid,
                hours,
                _db.GetCollection(ColTerritory).LongCount(),
                _db.GetCollection(ColEconomy).LongCount(),
                _db.GetCollection(ColBattles).LongCount(),
                _db.GetCollection(ColBios).LongCount(),
                _db.GetCollection(ColSquads).LongCount(),
                droppedWrites);
        }
    }

    /// <summary>Flushes LiteDB's WAL into the main .db file so copying the single file produces a consistent snapshot.</summary>
    public void Checkpoint()
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            _db.Checkpoint();
        }
    }

    private static BsonDocument ToBson(ChronicleEvent ev, string id)
    {
        double h = ChronicleSanitize.NonNegativeFinite(ev.GameHours);
        return new BsonDocument
        {
            ["_id"] = id,
            ["GameHours"] = h,
            ["Day"] = ev.Day > 0 ? ev.Day : ChronicleSanitize.DayFromHours(h),
            ["SourceMod"] = ChronicleSanitize.Clean(ev.SourceMod, 64),
            ["Kind"] = ChronicleSanitize.Clean(ev.Kind, 64),
            ["NodeId"] = ChronicleSanitize.CleanId(ev.NodeId),
            ["PlaceName"] = ChronicleSanitize.Clean(ev.PlaceName),
            ["Faction"] = ChronicleSanitize.Clean(ev.Faction),
            ["OtherFaction"] = ChronicleSanitize.Clean(ev.OtherFaction),
            ["Motive"] = ChronicleSanitize.Clean(ev.Motive),
            ["Importance"] = ChronicleSanitize.Clamp(ev.Importance, 0, 3),
            ["Amount"] = ChronicleSanitize.Finite(ev.Amount),
            ["GoodKey"] = ChronicleSanitize.Clean(ev.GoodKey, 64),
            ["Text"] = ChronicleSanitize.Clean(ev.Text, ChronicleLimits.MaxBodyText),
            ["CausalEventId"] = ev.CausalEventId == null ? BsonValue.Null : ChronicleSanitize.CleanId(ev.CausalEventId),
            ["WarbandId"] = ev.WarbandId.HasValue ? new BsonValue(ev.WarbandId.Value) : BsonValue.Null,
            ["LeaderBioId"] = ev.LeaderBioId == null ? BsonValue.Null : ChronicleSanitize.CleanId(ev.LeaderBioId)
        };
    }

    private static ChronicleEvent FromEventBson(BsonDocument doc, string stream) => new(
        Id: doc["_id"].AsString,
        Stream: stream,
        GameHours: doc["GameHours"].AsDouble,
        Day: doc["Day"].AsInt32,
        SourceMod: doc["SourceMod"].AsString,
        Kind: doc["Kind"].AsString,
        NodeId: doc["NodeId"].AsString,
        PlaceName: doc["PlaceName"].AsString,
        Faction: doc["Faction"].AsString,
        OtherFaction: doc["OtherFaction"].AsString,
        Motive: doc["Motive"].AsString,
        Importance: doc["Importance"].AsInt32,
        Amount: doc["Amount"].AsDouble,
        GoodKey: doc["GoodKey"].AsString,
        Text: doc["Text"].AsString,
        CausalEventId: doc["CausalEventId"].IsNull ? null : doc["CausalEventId"].AsString,
        WarbandId: doc["WarbandId"].IsNull ? null : doc["WarbandId"].AsInt64,
        LeaderBioId: doc["LeaderBioId"].IsNull ? null : doc["LeaderBioId"].AsString);

    private static BsonDocument ToBson(BattleRecord b, string id)
    {
        var parts = new BsonArray();
        if (b.Participants != null)
        {
            int max = Math.Min(b.Participants.Length, 128);
            for (int i = 0; i < max; i++)
                parts.Add(ChronicleSanitize.Clean(b.Participants[i], 128));
        }
        double start = ChronicleSanitize.NonNegativeFinite(b.StartHours);
        double end = ChronicleSanitize.NonNegativeFinite(b.EndHours, start);
        return new BsonDocument
        {
            ["_id"] = id,
            ["StartHours"] = start,
            ["EndHours"] = end < start ? start : end,
            ["Day"] = b.Day > 0 ? b.Day : ChronicleSanitize.DayFromHours(start),
            ["SourceMod"] = ChronicleSanitize.Clean(b.SourceMod, 64),
            ["NodeId"] = ChronicleSanitize.CleanId(b.NodeId),
            ["PlaceName"] = ChronicleSanitize.Clean(b.PlaceName),
            ["PlaceOwner"] = ChronicleSanitize.Clean(b.PlaceOwner),
            ["Side"] = ChronicleSanitize.Clean(b.Side),
            ["Enemy"] = ChronicleSanitize.Clean(b.Enemy),
            ["Outcome"] = ChronicleSanitize.Clean(b.Outcome, 64),
            ["Raid"] = b.Raid,
            ["OursCount"] = ChronicleSanitize.NonNegative(b.OursCount),
            ["OursDown"] = ChronicleSanitize.NonNegative(b.OursDown),
            ["OursDownByUs"] = ChronicleSanitize.NonNegative(b.OursDownByUs),
            ["EnemyCount"] = ChronicleSanitize.NonNegative(b.EnemyCount),
            ["EnemyDown"] = ChronicleSanitize.NonNegative(b.EnemyDown),
            ["Title"] = ChronicleSanitize.Clean(b.Title),
            ["Body"] = ChronicleSanitize.Clean(b.Body, ChronicleLimits.MaxBodyText),
            ["Participants"] = parts
        };
    }

    private static BattleRecord FromBattleBson(BsonDocument doc)
    {
        var arr = doc["Participants"].AsArray;
        var parts = new string[arr.Count];
        for (int i = 0; i < arr.Count; i++)
            parts[i] = arr[i].AsString;
        return new BattleRecord(
            Id: doc["_id"].AsString,
            StartHours: doc["StartHours"].AsDouble,
            EndHours: doc["EndHours"].AsDouble,
            Day: doc["Day"].AsInt32,
            SourceMod: doc["SourceMod"].AsString,
            NodeId: doc["NodeId"].AsString,
            PlaceName: doc["PlaceName"].AsString,
            PlaceOwner: doc["PlaceOwner"].AsString,
            Side: doc["Side"].AsString,
            Enemy: doc["Enemy"].AsString,
            Outcome: doc["Outcome"].AsString,
            Raid: doc["Raid"].AsBoolean,
            OursCount: doc["OursCount"].AsInt32,
            OursDown: doc["OursDown"].AsInt32,
            OursDownByUs: doc["OursDownByUs"].AsInt32,
            EnemyCount: doc["EnemyCount"].AsInt32,
            EnemyDown: doc["EnemyDown"].AsInt32,
            Title: doc["Title"].AsString,
            Body: doc["Body"].AsString,
            Participants: parts);
    }

    private static BsonDocument ToBson(BiographyRecord bio, string id)
    {
        string name = ChronicleSanitize.Clean(bio.Name);
        return new BsonDocument
        {
            ["_id"] = id,
            ["LastingId"] = bio.LastingId.HasValue ? new BsonValue(bio.LastingId.Value) : BsonValue.Null,
            ["DustlifeLeaderId"] = bio.DustlifeLeaderId.HasValue ? new BsonValue(bio.DustlifeLeaderId.Value) : BsonValue.Null,
            ["Name"] = name,
            ["NameLower"] = name.ToLowerInvariant(),
            ["Epithet"] = ChronicleSanitize.Clean(bio.Epithet),
            ["FactionKey"] = ChronicleSanitize.Clean(bio.FactionKey),
            ["IsPlayer"] = bio.IsPlayer,
            ["Alive"] = bio.Alive,
            ["LastUpdatedHours"] = ChronicleSanitize.NonNegativeFinite(bio.LastUpdatedHours),
            ["Kills"] = ChronicleSanitize.NonNegative(bio.Kills),
            ["KosDealt"] = ChronicleSanitize.NonNegative(bio.KosDealt),
            ["LimbsRemoved"] = ChronicleSanitize.NonNegative(bio.LimbsRemoved),
            ["DamageDealt"] = ChronicleSanitize.NonNegativeFinite(bio.DamageDealt),
            ["DamageTaken"] = ChronicleSanitize.NonNegativeFinite(bio.DamageTaken),
            ["BiggestHit"] = ChronicleSanitize.NonNegativeFinite(bio.BiggestHit),
            ["BiggestHitOn"] = ChronicleSanitize.Clean(bio.BiggestHitOn),
            ["Fights"] = ChronicleSanitize.NonNegative(bio.Fights),
            ["Merit"] = ChronicleSanitize.NonNegativeFinite(bio.Merit),
            ["Rank"] = ChronicleSanitize.Clean(bio.Rank, 64),
            ["Wounds"] = ChronicleSanitize.NonNegative(bio.Wounds),
            ["Renown"] = ChronicleSanitize.NonNegativeFinite(bio.Renown)
        };
    }

    private static BiographyRecord FromBioBson(BsonDocument doc) => new(
        Id: doc["_id"].AsString,
        LastingId: doc["LastingId"].IsNull ? null : doc["LastingId"].AsInt64,
        DustlifeLeaderId: doc["DustlifeLeaderId"].IsNull ? null : doc["DustlifeLeaderId"].AsInt64,
        Name: doc["Name"].AsString,
        Epithet: doc["Epithet"].AsString,
        FactionKey: doc["FactionKey"].AsString,
        IsPlayer: doc["IsPlayer"].AsBoolean,
        Alive: doc["Alive"].AsBoolean,
        LastUpdatedHours: doc["LastUpdatedHours"].AsDouble,
        Kills: doc["Kills"].AsInt32,
        KosDealt: doc["KosDealt"].AsInt32,
        LimbsRemoved: doc["LimbsRemoved"].AsInt32,
        DamageDealt: doc["DamageDealt"].AsDouble,
        DamageTaken: doc["DamageTaken"].AsDouble,
        BiggestHit: doc["BiggestHit"].AsDouble,
        BiggestHitOn: doc["BiggestHitOn"].AsString,
        Fights: doc["Fights"].AsInt32,
        Merit: doc["Merit"].AsDouble,
        Rank: doc["Rank"].AsString,
        Wounds: doc.ContainsKey("Wounds") ? doc["Wounds"].AsInt32 : 0,
        Renown: doc["Renown"].AsDouble);

    private static BsonDocument ToBson(SquadRecord s) => new()
    {
        ["_id"] = s.BandId,
        ["FactionKey"] = ChronicleSanitize.Clean(s.FactionKey),
        ["Role"] = ChronicleSanitize.Clean(s.Role, 64),
        ["State"] = ChronicleSanitize.Clean(s.State, 64),
        ["Quality"] = ChronicleSanitize.Clean(s.Quality, 64),
        ["Size"] = ChronicleSanitize.NonNegative(s.Size),
        ["SizeMax"] = ChronicleSanitize.NonNegative(s.SizeMax),
        ["Skill"] = ChronicleSanitize.NonNegativeFinite(s.Skill),
        ["Morale"] = ChronicleSanitize.Finite(s.Morale),
        ["HomeNode"] = ChronicleSanitize.CleanId(s.HomeNode),
        ["TargetNode"] = ChronicleSanitize.CleanId(s.TargetNode),
        ["LeaderBioId"] = ChronicleSanitize.CleanId(s.LeaderBioId),
        ["Materialized"] = s.Materialized,
        ["FirstSeenHours"] = ChronicleSanitize.NonNegativeFinite(s.FirstSeenHours),
        ["LastHours"] = ChronicleSanitize.NonNegativeFinite(s.LastHours),
        ["DisbandedHours"] = s.DisbandedHours.HasValue ? new BsonValue(ChronicleSanitize.NonNegativeFinite(s.DisbandedHours.Value)) : BsonValue.Null,
        ["EndReason"] = ChronicleSanitize.Clean(s.EndReason, 64),
        ["LastX"] = ChronicleSanitize.Finite(s.LastX),
        ["LastZ"] = ChronicleSanitize.Finite(s.LastZ)
    };

    private static BsonDocument ToBson(EconomySnapshot s, string id, string nodeId) => new()
    {
        ["_id"] = id,
        ["Day"] = s.Day,
        ["NodeId"] = nodeId,
        ["PlaceName"] = ChronicleSanitize.Clean(s.PlaceName),
        ["Treasury"] = ChronicleSanitize.NonNegativeFinite(s.Treasury),
        ["Hunger"] = ChronicleSanitize.NonNegativeFinite(s.Hunger),
        ["FoodPriceMult"] = ChronicleSanitize.NonNegativeFinite(s.FoodPriceMult, 1.0),
        ["ArmsPriceMult"] = ChronicleSanitize.NonNegativeFinite(s.ArmsPriceMult, 1.0),
        ["Besieged"] = s.Besieged
    };

    private static SquadRecord FromSquadBson(BsonDocument doc) => new(
        BandId: doc["_id"].AsInt64,
        FactionKey: doc["FactionKey"].AsString,
        Role: doc["Role"].AsString,
        State: doc["State"].AsString,
        Quality: doc["Quality"].AsString,
        Size: doc["Size"].AsInt32,
        SizeMax: doc["SizeMax"].AsInt32,
        Skill: doc["Skill"].AsDouble,
        Morale: doc["Morale"].AsDouble,
        HomeNode: doc["HomeNode"].AsString,
        TargetNode: doc["TargetNode"].AsString,
        LeaderBioId: doc["LeaderBioId"].AsString,
        Materialized: doc["Materialized"].AsBoolean,
        FirstSeenHours: doc["FirstSeenHours"].AsDouble,
        LastHours: doc["LastHours"].AsDouble,
        DisbandedHours: doc["DisbandedHours"].IsNull ? null : doc["DisbandedHours"].AsDouble,
        EndReason: doc["EndReason"].AsString,
        LastX: doc["LastX"].AsDouble,
        LastZ: doc["LastZ"].AsDouble);

    private static EconomySnapshot FromEconSnapBson(BsonDocument doc) => new(
        Day: doc["Day"].AsInt32,
        NodeId: doc["NodeId"].AsString,
        PlaceName: doc["PlaceName"].AsString,
        Treasury: doc["Treasury"].AsDouble,
        Hunger: doc["Hunger"].AsDouble,
        FoodPriceMult: doc["FoodPriceMult"].AsDouble,
        ArmsPriceMult: doc["ArmsPriceMult"].AsDouble,
        Besieged: doc["Besieged"].AsBoolean);

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _db.Dispose();
            _ownedMemory?.Dispose();
        }
    }
}
