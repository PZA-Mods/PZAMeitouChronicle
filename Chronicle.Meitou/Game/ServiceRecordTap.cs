// PZA's Chronicle for Meitou (author PZA, GPLv3 or later): passive reflection tap for PZA.ServiceRecord.Meitou.ServiceRecordApi.
using System.Reflection;
using PZA.Chronicle.Core;

namespace PZA.Chronicle.Meitou.Game;

internal sealed class ServiceRecordTap
{
    private Type? _apiType;
    private PropertyInfo? _readyProp;
    private MethodInfo? _battlesMethod;
    private MethodInfo? _statsMethod;
    private bool _probed;
    private int _lastBattleNum;
    private double _lastBattleHours;

    public void SeedWatermark(int battleNum) => _lastBattleNum = battleNum < 0 ? 0 : battleNum;

    public int Poll(AsyncChronicleWriter writer, double currentGameHours)
    {
        if (!EnsureBound()) return _lastBattleNum;
        try
        {
            if (_readyProp?.GetValue(null) is not true) return _lastBattleNum;
            if (_battlesMethod?.Invoke(null, [_lastBattleHours]) is not IReadOnlyList<IReadOnlyDictionary<string, object>> rows)
                return _lastBattleNum;

            var touchedFighters = new HashSet<string>(StringComparer.Ordinal);
            foreach (var row in rows)
            {
                int num = TapUtil.Int(row, "Number");
                if (num <= _lastBattleNum) continue;

                double start = TapUtil.Double(row, "StartHours");
                double end = TapUtil.Double(row, "EndHours");
                var ours = TapUtil.StringList(row, "Ours");
                foreach (string name in ours)
                    if (!string.IsNullOrWhiteSpace(name)) touchedFighters.Add(name);

                var battle = new BattleRecord(
                    Id: $"sr:{num}",
                    StartHours: start,
                    EndHours: end,
                    Day: TapUtil.Int(row, "Day"),
                    SourceMod: "servicerecord",
                    NodeId: string.Empty,
                    PlaceName: TapUtil.Str(row, "Place"),
                    PlaceOwner: TapUtil.Str(row, "PlaceOwner"),
                    Side: TapUtil.Str(row, "Side"),
                    Enemy: TapUtil.Str(row, "Enemy"),
                    Outcome: TapUtil.Str(row, "Outcome"),
                    Raid: TapUtil.Bool(row, "Raid"),
                    OursCount: TapUtil.Int(row, "OursCount"),
                    OursDown: TapUtil.Int(row, "OursDown"),
                    OursDownByUs: TapUtil.Int(row, "OursDownByUs"),
                    EnemyCount: TapUtil.Int(row, "EnemyCount"),
                    EnemyDown: TapUtil.Int(row, "EnemyDown"),
                    Title: TapUtil.Str(row, "Title"),
                    Body: TapUtil.Str(row, "Text"),
                    Participants: ours);

                writer.EnqueueBattle(battle);
                if (num > _lastBattleNum) _lastBattleNum = num;
                if (start > _lastBattleHours) _lastBattleHours = start;
            }

            if (_statsMethod != null)
            {
                foreach (string fighter in touchedFighters)
                    PollFighterStats(writer, fighter, currentGameHours);
            }
        }
        catch
        {
            // Never throw from a passive reflection tap.
        }
        return _lastBattleNum;
    }

    private void PollFighterStats(AsyncChronicleWriter writer, string name, double hours)
    {
        if (_statsMethod?.Invoke(null, [name]) is not IReadOnlyDictionary<string, object> row || row.Count == 0)
            return;

        string clean = ChronicleSanitize.Clean(TapUtil.Str(row, "Name"));
        if (clean.Length == 0) clean = ChronicleSanitize.Clean(name);
        if (clean.Length == 0) return;

        var bio = new BiographyRecord(
            Id: $"name:{clean.ToLowerInvariant()}",
            LastingId: null,
            DustlifeLeaderId: null,
            Name: clean,
            Epithet: string.Empty,
            FactionKey: "player",
            IsPlayer: true,
            Alive: true,
            LastUpdatedHours: hours,
            Kills: TapUtil.Int(row, "Kills"),
            KosDealt: TapUtil.Int(row, "KnockoutsDealt"),
            LimbsRemoved: TapUtil.Int(row, "LimbsTaken"),
            DamageDealt: TapUtil.Double(row, "DamageDealt"),
            DamageTaken: TapUtil.Double(row, "DamageTaken"),
            BiggestHit: TapUtil.Double(row, "BiggestHit"),
            BiggestHitOn: TapUtil.Str(row, "BiggestHitOn"),
            Fights: TapUtil.Int(row, "Fights"),
            Merit: TapUtil.Double(row, "Merit"),
            Rank: TapUtil.Str(row, "Rank"));

        writer.EnqueueBiography(bio);
    }

    private bool EnsureBound()
    {
        if (_probed) return _apiType != null;
        _probed = true;
        _apiType = TapUtil.FindType("PZA.ServiceRecord.Meitou.ServiceRecordApi");
        if (_apiType == null) return false;
        _readyProp = _apiType.GetProperty("Ready", BindingFlags.Public | BindingFlags.Static);
        _battlesMethod = _apiType.GetMethod("Battles", BindingFlags.Public | BindingFlags.Static, [typeof(double)]);
        _statsMethod = _apiType.GetMethod("Stats", BindingFlags.Public | BindingFlags.Static, [typeof(string)]);
        return _readyProp != null && _battlesMethod != null;
    }
}
