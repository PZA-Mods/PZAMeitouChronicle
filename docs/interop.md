# PZA's Chronicle — Modder & Ecosystem Interop (`ChronicleApi` v3)

**Author:** PZA  
**Assembly:** `PZA.Chronicle.Meitou`  
**Type:** `PZA.Chronicle.Meitou.ChronicleApi`  
**Dependency:** None required (discover by reflection; safe to call when absent).

`pza.chronicle` provides a shared, per-save LiteDB world-history database for Meitou mods (such as **The Wasteland Remembers / TWR**, **Dustlife**, **Supply Lines**, **Service Record**, **NarkOS**, and **Composer**). All write methods are **non-blocking** (enqueued to a background writer thread) and **never affect `World.StateHash`** or `meitou-tools mod-check`.

---

## Public Static Surface (`ChronicleApi`, `Version = 3`)

All methods use plain .NET primitives (`string`, `int`, `long`, `double`, `bool`, `IReadOnlyList`, `IReadOnlyDictionary`), never throw, and return `false` / empty collections when inactive.

### Status
- `const int Version = 3`
- `bool Active { get; }`
- `long Generation { get; }` — increments on every new game / load
- `IReadOnlyDictionary<string, object> Stats()`

### Writing Events & Lore (TWR / Third-Party Friendly)
- `bool RecordEvent(string sourceMod, string kind, string nodeId, string placeName, string faction, string otherFaction, double gameHours, int importance, string text, string? causalEventId = null, string? externalId = null)`
  - Records any world event (rumors, hunts, outlaw camp clears, player crimes, bounties, quests) into the unified world chronicle.
  - `nodeId` uses Meitou's standard `town:<InstanceId>` (or `player:<n>`).
  - `importance`: `0` (minor) to `3` (headline).
  - Pass `externalId` (e.g., `"hunt-42"`) for idempotent upserts across saves/reloads.
- `bool RecordTitle(string characterName, long? lastingId, string title, double gameHours)`
  - Appends an earned title or epithet to the character's unified biography (deduplicated, capped at 32 titles).

### Querying Shared History (For Barkeeps, Rumors, Quests, UI)
- `IReadOnlyList<IReadOnlyDictionary<string, object>> NodeHistory(string nodeId, double? sinceHours = null, int limit = 30)`
  - Returns war + economy history for a single settlement (`town:<InstanceId>`), newest first.
- `IReadOnlyList<IReadOnlyDictionary<string, object>> FactionHistory(string factionKey, double? sinceHours = null, int limit = 30)`
  - Returns all archived events involving a faction (as actor or target), newest first.
- `IReadOnlyList<IReadOnlyDictionary<string, object>> Events(string? stream = null, string? faction = null, string? nodeId = null, double? sinceHours = null, int minImportance = 0, int limit = 50)`
- `IReadOnlyList<IReadOnlyDictionary<string, object>> Battles(double? sinceHours = null, string? enemy = null, int limit = 50)`
- `IReadOnlyDictionary<string, object>? Biography(string name)`
- `IReadOnlyList<string> Titles(string characterName)`
- `IReadOnlyList<IReadOnlyDictionary<string, object>> TopBiographies(int limit = 20, bool playerOnly = false)`
- `IReadOnlyList<IReadOnlyDictionary<string, object>> Squads(string? faction = null, bool activeOnly = false, int limit = 50)`
- `IReadOnlyList<IReadOnlyDictionary<string, object>> EconomyTrend(string nodeId, int limit = 30)`
- `IReadOnlyDictionary<string, object> HistoricalContext(string? nodeId, string? factionKey = null, string? kindHint = null)` *(v4 — returns `PriorSieges`, `PriorFalls`, `PriorFamines`, `PriorRaids`, `PriorBattles`, `LastMajorEvent`, `CallbackHint` e.g. `"2nd Siege of Stack"`)*
- `bool ExportLegend(string characterName, string epitaph = "")` *(v4 — exports to cross-save Hall of Fame `universe.db`)*
- `IReadOnlyList<IReadOnlyDictionary<string, object>> Legends(int limit = 20, string? faction = null)` *(v4 — reads cross-save Hall of Fame)*

---

## Drop-In Zero-Dependency Reflection Client (Example for TWR)

Copy this ~40-line helper into any Meitou mod (zero NuGet / zero `meitou.json` hard dependency):

```csharp
using System.Reflection;

internal sealed class ChronicleClient
{
    private Type? _api;
    private PropertyInfo? _active;
    private MethodInfo? _recordEvent, _recordTitle, _nodeHistory, _factionHistory, _titles;
    private bool _probed;

    public bool Bound => EnsureBound() && _active?.GetValue(null) is true;

    public bool Report(string kind, string nodeId, string place, string faction, double hours, int importance, string text, string? extId = null)
        => Bound && _recordEvent?.Invoke(null, ["twr", kind, nodeId, place, faction, "", hours, importance, text, null, extId]) is true;

    public bool AddTitle(string name, long? lastingId, string title, double hours)
        => Bound && _recordTitle?.Invoke(null, [name, lastingId, title, hours]) is true;

    public IReadOnlyList<IReadOnlyDictionary<string, object>> TownMemory(string nodeId, double? sinceHours = null, int limit = 20)
        => Bound && _nodeHistory?.Invoke(null, [nodeId, sinceHours, limit]) is IReadOnlyList<IReadOnlyDictionary<string, object>> rows ? rows : [];

    public IReadOnlyList<IReadOnlyDictionary<string, object>> FactionMemory(string faction, double? sinceHours = null, int limit = 20)
        => Bound && _factionHistory?.Invoke(null, [faction, sinceHours, limit]) is IReadOnlyList<IReadOnlyDictionary<string, object>> rows ? rows : [];

    public IReadOnlyList<string> GetTitles(string name)
        => Bound && _titles?.Invoke(null, [name]) is IReadOnlyList<string> list ? list : [];

    private bool EnsureBound()
    {
        if (_probed) return _api != null;
        _probed = true;
        foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
        {
            var t = asm.GetType("PZA.Chronicle.Meitou.ChronicleApi", throwOnError: false);
            if (t == null) continue;
            if (t.GetField("Version", BindingFlags.Public | BindingFlags.Static)?.GetValue(null) is not int v || v < 3)
                return false;
            _api = t;
            _active = t.GetProperty("Active", BindingFlags.Public | BindingFlags.Static);
            _recordEvent = t.GetMethod("RecordEvent", BindingFlags.Public | BindingFlags.Static);
            _recordTitle = t.GetMethod("RecordTitle", BindingFlags.Public | BindingFlags.Static);
            _nodeHistory = t.GetMethod("NodeHistory", BindingFlags.Public | BindingFlags.Static);
            _factionHistory = t.GetMethod("FactionHistory", BindingFlags.Public | BindingFlags.Static);
            _titles = t.GetMethod("Titles", BindingFlags.Public | BindingFlags.Static);
            return true;
        }
        return false;
    }
}
```
