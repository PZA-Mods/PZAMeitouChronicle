// PZA's Chronicle for Meitou (author PZA, GPLv3 or later): shared reflection helpers + optional MoonscriptLink.
using System.Collections;
using System.Reflection;

namespace PZA.Chronicle.Meitou.Game;

internal static class TapUtil
{
    public static Type? FindType(string fullName)
    {
        foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
        {
            var t = asm.GetType(fullName, throwOnError: false);
            if (t != null) return t;
        }
        return null;
    }

    public static string Str(IReadOnlyDictionary<string, object> row, string key)
        => row.TryGetValue(key, out var v) ? v?.ToString() ?? string.Empty : string.Empty;

    public static int Int(IReadOnlyDictionary<string, object> row, string key)
        => row.TryGetValue(key, out var v) && v != null ? Convert.ToInt32(v) : 0;

    public static long Long(IReadOnlyDictionary<string, object> row, string key)
        => row.TryGetValue(key, out var v) && v != null ? Convert.ToInt64(v) : 0L;

    public static double Double(IReadOnlyDictionary<string, object> row, string key)
        => row.TryGetValue(key, out var v) && v != null ? Convert.ToDouble(v) : 0.0;

    public static bool Bool(IReadOnlyDictionary<string, object> row, string key)
        => row.TryGetValue(key, out var v) && v is true;

    public static string[] StringList(IReadOnlyDictionary<string, object> row, string key)
    {
        if (!row.TryGetValue(key, out var v) || v is not IEnumerable seq || v is string)
            return [];
        var list = new List<string>();
        foreach (var item in seq)
            if (item != null) list.Add(item.ToString() ?? string.Empty);
        return list.ToArray();
    }
}

/// <summary>
/// Registers the read-only <c>chronicle.read</c> capability with MeitouMoonscript (<c>PZA.Moonscript.IPackExtensionHost</c>)
/// by reflection when Moonscript is loaded. Never throws; silently stays off when Moonscript is absent.
/// </summary>
public static class MoonscriptLink
{
    public const string Owner = "pza.chronicle";
    public const string Capability = "chronicle.read";
    public const string Table = "chronicle";

    public static string SummaryText()
    {
        var s = ChronicleApi.Stats();
        if (!s.TryGetValue("Active", out var a) || a is not true)
            return "Chronicle: inactive (no world running)";
        return $"Chronicle [{s["PlaythroughId"]}]: {s["TerritoryEvents"]} war, {s["EconomyEvents"]} econ, {s["Battles"]} battles, {s["Biographies"]} bios";
    }

    public static bool TryRegister(object? host, Action<string>? log = null)
    {
        if (host == null) return false;
        try
        {
            var hostType = host.GetType();
            var reg = hostType.GetMethod("RegisterPackCapability", BindingFlags.Public | BindingFlags.Instance);
            if (reg == null || reg.GetParameters().Length != 3) return false;

            var asm = hostType.Assembly;
            var hfType = asm.GetType("PZA.Moonscript.HostFunction");
            var svType = asm.GetType("PZA.Moonscript.Core.ScriptValue");
            if (hfType == null || svType == null) return false;

            var ofBool = svType.GetMethod("Of", BindingFlags.Public | BindingFlags.Static, [typeof(bool)]);
            var ofDouble = svType.GetMethod("Of", BindingFlags.Public | BindingFlags.Static, [typeof(double)]);
            var ofString = svType.GetMethod("Of", BindingFlags.Public | BindingFlags.Static, [typeof(string)]);
            var asString = svType.GetMethod("AsString", BindingFlags.Public | BindingFlags.Instance, Type.EmptyTypes)
                        ?? svType.GetProperty("StringValue", BindingFlags.Public | BindingFlags.Instance)?.GetMethod;
            var asNumber = svType.GetMethod("AsNumber", BindingFlags.Public | BindingFlags.Instance, Type.EmptyTypes)
                        ?? svType.GetProperty("NumberValue", BindingFlags.Public | BindingFlags.Instance)?.GetMethod;
            if (ofBool == null || ofDouble == null || ofString == null) return false;

            var listType = typeof(List<>).MakeGenericType(hfType);
            var list = Activator.CreateInstance(listType)!;
            var addMethod = listType.GetMethod("Add")!;

            string Str(object? sv) => sv == null ? "" : (asString?.Invoke(sv, null)?.ToString() ?? sv.ToString() ?? "");
            int IntArg(object? sv, int fallback)
            {
                if (sv == null || asNumber == null) return fallback;
                var v = asNumber.Invoke(sv, null);
                return v is double d && double.IsFinite(d) ? (int)d : fallback;
            }

            void AddFn(string name, Func<IReadOnlyList<object>, object> body)
            {
                var adapterType = typeof(FuncAdapter<>).MakeGenericType(svType);
                var adapter = Activator.CreateInstance(adapterType, body)!;
                var invokeMethod = adapterType.GetMethod("Invoke")!;
                var funcType = typeof(Func<,>).MakeGenericType(typeof(IReadOnlyList<>).MakeGenericType(svType), svType);
                var del = Delegate.CreateDelegate(funcType, adapter, invokeMethod);
                var hf = Activator.CreateInstance(hfType, Table, name, del)!;
                addMethod.Invoke(list, [hf]);
            }

            AddFn("active", _ => ofBool.Invoke(null, [ChronicleApi.Active])!);
            AddFn("summary", _ => ofString.Invoke(null, [SummaryText()])!);
            AddFn("recent", a =>
            {
                string? stream = a.Count >= 1 && Str(a[0]).Length > 0 ? Str(a[0]) : null;
                int limit = a.Count >= 2 ? IntArg(a[1], 10) : 10;
                var rows = ChronicleApi.Events(stream: stream, limit: limit);
                var lines = rows.Select(r => $"D{r["Day"]} [{r["Kind"]}] {r["Text"]}");
                return ofString.Invoke(null, [string.Join("\n", lines)])!;
            });
            AddFn("bio", a =>
            {
                if (a.Count < 1) return ofString.Invoke(null, [""])!;
                var bio = ChronicleApi.Biography(Str(a[0]));
                if (bio == null) return ofString.Invoke(null, ["not found"])!;
                return ofString.Invoke(null, [$"{bio["Name"]} ({bio["Rank"]}) | K:{bio["Kills"]} KO:{bio["KosDealt"]} Fights:{bio["Fights"]} Merit:{bio["Merit"]:F0}"])!;
            });

            bool ok = reg.Invoke(host, [Owner, Capability, list]) is true;
            if (ok) log?.Invoke($"Chronicle linked to MeitouMoonscript: registered '{Capability}'.");
            return ok;
        }
        catch
        {
            return false;
        }
    }

    private sealed class FuncAdapter<TSv>(Func<IReadOnlyList<object>, object> inner)
    {
        public TSv Invoke(IReadOnlyList<TSv> args)
        {
            var boxed = new object[args.Count];
            for (int i = 0; i < args.Count; i++) boxed[i] = args[i]!;
            return (TSv)inner(boxed);
        }
    }
}
