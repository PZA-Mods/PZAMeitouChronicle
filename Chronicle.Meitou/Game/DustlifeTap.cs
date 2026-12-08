// PZA's Chronicle for Meitou (author PZA, GPLv3 or later): passive reflection tap for Dustlife.DustlifeApi.
using System.Reflection;
using PZA.Chronicle.Core;

namespace PZA.Chronicle.Meitou.Game;

internal sealed class DustlifeTap
{
    private Type? _apiType;
    private PropertyInfo? _activeProp;
    private MethodInfo? _newsMethod;
    private bool _probed;
    private long _lastSeq;

    public void SeedWatermark(long seq) => _lastSeq = seq < 0 ? 0 : seq;

    public long Poll(AsyncChronicleWriter writer)
    {
        if (!EnsureBound()) return _lastSeq;
        try
        {
            if (_activeProp?.GetValue(null) is not true) return _lastSeq;
            if (_newsMethod?.Invoke(null, [_lastSeq]) is not IReadOnlyList<IReadOnlyDictionary<string, object>> rows)
                return _lastSeq;

            foreach (var row in rows)
            {
                long seq = TapUtil.Long(row, "Seq");
                if (seq <= _lastSeq) continue;

                double hours = TapUtil.Double(row, "Hours");
                var ev = new ChronicleEvent(
                    Id: $"dl:{seq}",
                    Stream: "territory",
                    GameHours: hours,
                    Day: ChronicleSanitize.DayFromHours(hours),
                    SourceMod: "dustlife",
                    Kind: TapUtil.Str(row, "Key"),
                    NodeId: TapUtil.Str(row, "Node"),
                    PlaceName: TapUtil.Str(row, "Place"),
                    Faction: TapUtil.Str(row, "Faction"),
                    OtherFaction: TapUtil.Str(row, "Other"),
                    Motive: string.Empty,
                    Importance: TapUtil.Int(row, "Importance"),
                    Amount: 0.0,
                    GoodKey: string.Empty,
                    Text: TapUtil.Str(row, "Text"));

                writer.EnqueueEvent(ev);
                if (seq > _lastSeq) _lastSeq = seq;
            }
        }
        catch
        {
            // Never throw from a passive reflection tap.
        }
        return _lastSeq;
    }

    private bool EnsureBound()
    {
        if (_probed) return _apiType != null;
        _probed = true;
        _apiType = TapUtil.FindType("Dustlife.DustlifeApi");
        if (_apiType == null) return false;
        _activeProp = _apiType.GetProperty("Active", BindingFlags.Public | BindingFlags.Static);
        _newsMethod = _apiType.GetMethod("News", BindingFlags.Public | BindingFlags.Static, [typeof(long)]);
        return _activeProp != null && _newsMethod != null;
    }
}
