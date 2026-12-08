// PZA's Chronicle for Meitou (author PZA, GPLv3 or later): IMod entry point.
using Meitou.Modding;
using Meitou.Simulation;
using PZA.Chronicle.Meitou.Game;

namespace PZA.Chronicle.Meitou;

public sealed class ChronicleMod : IMod
{
    public const string ModId = "pza.chronicle";

    public void Initialize(ModContext context)
    {
        context.AddSystem("chronicle", _ => new ChronicleSystem(context.Log), SystemAnchor.End);
        context.AddSaveWritten(folder => ChronicleApi.OnSaveWritten(folder, context.Log));

        if (context.HasDependency("pza.moonscript"))
        {
            var host = context.Dependency<object>("pza.moonscript");
            MoonscriptLink.TryRegister(host, context.Log);
        }

        context.Log("PZA's Chronicle initialized (per-save LiteDB archive, determinism-safe write-behind).");
    }
}
