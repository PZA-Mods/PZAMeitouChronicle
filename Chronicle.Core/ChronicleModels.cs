// PZA's Chronicle for Meitou (author PZA, GPLv3 or later): immutable DTOs, caps, and input sanitization.
namespace PZA.Chronicle.Core;

public static class ChronicleLimits
{
    public const int MaxIdLength = 128;
    public const int MaxShortText = 256;
    public const int MaxBodyText = 8192;
    public const int MaxQueryLimit = 200;
    public const int DefaultQueryLimit = 50;
    public const int MaxQueueSize = 4096;

    // Collection retention caps to prevent unbounded disk growth.
    public const int MaxTerritoryEvents = 50_000;
    public const int MaxEconomyEvents = 50_000;
    public const int MaxBattles = 4_000;
    public const int MaxBiographies = 10_000;
    public const int MaxSquads = 10_000;
    public const int MaxEconomySnapshots = 20_000;
}

public static class ChronicleSanitize
{
    public static double Finite(double value, double fallback = 0.0)
        => double.IsFinite(value) ? value : fallback;

    public static double NonNegativeFinite(double value, double fallback = 0.0)
        => double.IsFinite(value) && value >= 0.0 ? value : fallback;

    public static int NonNegative(int value) => value < 0 ? 0 : value;

    public static int Clamp(int value, int min, int max)
        => value < min ? min : (value > max ? max : value);

    public static string Clean(string? value, int maxLen = ChronicleLimits.MaxShortText)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        string trimmed = value.Trim();
        if (trimmed.Length > maxLen) trimmed = trimmed[..maxLen];
        return trimmed;
    }

    public static string CleanId(string? value)
    {
        string s = Clean(value, ChronicleLimits.MaxIdLength);
        return s;
    }

    public static int DayFromHours(double gameHours)
    {
        double h = NonNegativeFinite(gameHours);
        double days = Math.Floor(h / 24.0);
        if (days >= int.MaxValue - 1) return int.MaxValue;
        return (int)days + 1;
    }
}

public sealed record ChronicleEvent(
    string Id,
    string Stream, // "territory" or "economy"
    double GameHours,
    int Day,
    string SourceMod,
    string Kind,
    string NodeId,
    string PlaceName,
    string Faction,
    string OtherFaction,
    string Motive,
    int Importance,
    double Amount,
    string GoodKey,
    string Text,
    string? CausalEventId = null,
    long? WarbandId = null,
    string? LeaderBioId = null);

public sealed record BattleRecord(
    string Id,
    double StartHours,
    double EndHours,
    int Day,
    string SourceMod,
    string NodeId,
    string PlaceName,
    string PlaceOwner,
    string Side,
    string Enemy,
    string Outcome,
    bool Raid,
    int OursCount,
    int OursDown,
    int OursDownByUs,
    int EnemyCount,
    int EnemyDown,
    string Title,
    string Body,
    string[] Participants);

public sealed record BiographyRecord(
    string Id, // "lasting:<id>", "dl:<id>", or "name:<normalized>"
    long? LastingId,
    long? DustlifeLeaderId,
    string Name,
    string Epithet,
    string FactionKey,
    bool IsPlayer,
    bool Alive,
    double LastUpdatedHours,
    int Kills,
    int KosDealt,
    int LimbsRemoved,
    double DamageDealt,
    double DamageTaken,
    double BiggestHit,
    string BiggestHitOn,
    int Fights,
    double Merit,
    string Rank,
    int Wounds = 0,
    double Renown = 0.0);

public sealed record SquadRecord(
    long BandId,
    string FactionKey,
    string Role,
    string State,
    string Quality,
    int Size,
    int SizeMax,
    double Skill,
    double Morale,
    string HomeNode,
    string TargetNode,
    string LeaderBioId,
    bool Materialized,
    double FirstSeenHours,
    double LastHours,
    double? DisbandedHours,
    string EndReason,
    double LastX,
    double LastZ);

public sealed record EconomySnapshot(
    int Day,
    string NodeId,
    string PlaceName,
    double Treasury,
    double Hunger,
    double FoodPriceMult,
    double ArmsPriceMult,
    bool Besieged);

public sealed record ChronicleQuery(
    string? Stream = null,
    string? Faction = null,
    string? NodeId = null,
    string? Kind = null,
    double? SinceHours = null,
    int MinImportance = 0,
    int Limit = ChronicleLimits.DefaultQueryLimit);

public sealed record ChronicleStats(
    string PlaythroughId,
    double LastGameHours,
    long TerritoryEvents,
    long EconomyEvents,
    long Battles,
    long Biographies,
    long Squads,
    long DroppedWrites);

public sealed record HistoricalContextRecord(
    int PriorSieges,
    int PriorFalls,
    int PriorFamines,
    int PriorRaids,
    int PriorBattles,
    string LastMajorEvent,
    string CallbackHint);
