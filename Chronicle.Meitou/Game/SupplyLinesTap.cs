// PZA's Chronicle for Meitou (author PZA, GPLv3 or later): passive reflection tap for PZA.SupplyLines.Meitou.EconomyApi.
using System.Reflection;
using PZA.Chronicle.Core;

namespace PZA.Chronicle.Meitou.Game;

internal sealed class SupplyLinesTap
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
                string kind = TapUtil.Str(row, "Key");
                string node = TapUtil.Str(row, "Node");
                string fac = TapUtil.Str(row, "Faction");
                string good = TapUtil.Str(row, "Good");
                double amt = TapUtil.Double(row, "Amount");
                string text = string.IsNullOrEmpty(good)
                    ? $"{kind} at {node} ({fac})"
                    : $"{kind} at {node}: {amt:F0} {good} ({fac})";

                var ev = new ChronicleEvent(
                    Id: $"sl:{seq}",
                    Stream: "economy",
                    GameHours: hours,
                    Day: ChronicleSanitize.DayFromHours(hours),
                    SourceMod: "supplylines",
                    Kind: kind,
                    NodeId: node,
                    PlaceName: TapUtil.Str(row, "Place"),
                    Faction: fac,
                    OtherFaction: TapUtil.Str(row, "OtherNode"),
                    Motive: string.Empty,
                    Importance: kind is "famine" or "route_cut" or "settlement_rebuilt" ? 2 : 1,
                    Amount: amt,
                    GoodKey: good,
                    Text: text);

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
        _apiType = TapUtil.FindType("PZA.SupplyLines.Meitou.EconomyApi");
        if (_apiType == null) return false;
        _activeProp = _apiType.GetProperty("Active", BindingFlags.Public | BindingFlags.Static);
        _newsMethod = _apiType.GetMethod("News", BindingFlags.Public | BindingFlags.Static, [typeof(long)]);
        return _activeProp != null && _newsMethod != null;
    }
}
