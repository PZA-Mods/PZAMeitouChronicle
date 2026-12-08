// PZA's Chronicle for Meitou (author PZA, GPLv3 or later): determinism-safe ITickSystem + IWorldReady + IModSaveData.
using Meitou.Modding;
using Meitou.Simulation;
using PZA.Chronicle.Core;
using PZA.Chronicle.Meitou.Game;

namespace PZA.Chronicle.Meitou;

/// <summary>
/// Passive observer system at <see cref="SystemAnchor.End"/>. Intentionally does NOT implement <see cref="IStateHashed"/>
/// and performs zero disk I/O on the tick thread, guaranteeing <c>World.StateHash</c> invariance in <c>meitou-tools mod-check</c>.
/// </summary>
public sealed class ChronicleSystem : ITickSystem, IModSaveData, IWorldReady
{
    private const int PollIntervalTicks = 30; // ~1 sim second

    private readonly Action<string> _log;
    private readonly DustlifeTap _dustlife = new();
    private readonly SupplyLinesTap _supply = new();
    private readonly ServiceRecordTap _service = new();

    private ChronicleCheckpoint? _pendingCheckpoint;
    private ChronicleCheckpoint _checkpoint = ChronicleCheckpoint.CreateNew(0);
    private AsyncChronicleWriter? _writer;
    private long _lastPollTick = -PollIntervalTicks;
    private bool _ready;

    public ChronicleSystem(Action<string> log)
    {
        _log = log;
        // Clear any previous world's writer immediately when a new world is constructed.
        ChronicleApi.ClearWriter();
    }

    public void Read(Stream stream)
    {
        if (ChronicleCheckpoint.TryRead(stream, out var cp, out var err) && cp != null)
            _pendingCheckpoint = cp;
        else
            _log($"ChronicleSystem: ignoring invalid checkpoint ({err}); will start fresh.");
    }

    public void Write(Stream stream)
    {
        _checkpoint.Write(stream);
    }

    public void Ready(World world, bool fromSave)
    {
        var start = world.Start;
        bool isLoad = fromSave && start.Kind == WorldStartKind.Load;

        if (isLoad && _pendingCheckpoint != null)
            _checkpoint = _pendingCheckpoint;
        else
            _checkpoint = ChronicleCheckpoint.CreateNew(unchecked((long)world.Seed));

        _pendingCheckpoint = null;

        if (string.IsNullOrWhiteSpace(start.SaveFolder))
        {
            // Headless mod-check, tests, or unknown start: zero disk touches.
            _writer = AsyncChronicleWriter.CreateInMemory(_log);
        }
        else
        {
            string workDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "kenshi",
                "PZAChronicle",
                "working");
            string? sourceDb = isLoad
                ? Path.Combine(start.SaveFolder, "meitou-mods", ChronicleApi.SidecarFileName)
                : null;
            _writer = AsyncChronicleWriter.CreateWorkingCopy(workDir, sourceDb, _log);
        }

        _dustlife.SeedWatermark(_checkpoint.DustlifeSeq);
        _supply.SeedWatermark(_checkpoint.SupplySeq);
        _service.SeedWatermark(_checkpoint.ServiceRecordBattleNum);

        _writer.EnqueueMeta(_checkpoint.PlaythroughId, _checkpoint.WorldSeed, world.GameHours, world.Tick);
        ChronicleApi.AttachWriter(_writer);
        _ready = true;
    }

    public void SlowWorld(World world)
    {
        if (!_ready || _writer == null) return;
        if (world.Tick - _lastPollTick < PollIntervalTicks) return;
        _lastPollTick = world.Tick;

        long dlSeq = _dustlife.Poll(_writer);
        long slSeq = _supply.Poll(_writer);
        int srBattle = _service.Poll(_writer, world.GameHours);

        _checkpoint = _checkpoint with
        {
            LastTick = world.Tick,
            LastGameHours = world.GameHours,
            DustlifeSeq = dlSeq,
            SupplySeq = slSeq,
            ServiceRecordBattleNum = srBattle
        };

        _writer.EnqueueMeta(_checkpoint.PlaythroughId, _checkpoint.WorldSeed, world.GameHours, world.Tick);
    }
}
