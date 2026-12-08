// PZA's Chronicle for Meitou (author PZA, GPLv3 or later): async write-behind worker & copy-on-save manager.
using System.Collections.Concurrent;

namespace PZA.Chronicle.Core;

/// <summary>
/// Owns a <see cref="ChronicleStore"/> and a single background writer thread so simulation ticks never block on disk I/O.
/// Implements Copy-on-Load / Checkpoint-and-Atomic-Copy-on-Save so save-scumming and forked saves stay strictly isolated.
/// </summary>
public sealed class AsyncChronicleWriter : IDisposable
{
    private readonly ChronicleStore _store;
    private readonly Action<string>? _log;
    private readonly bool _deleteWorkingFileOnDispose;
    private readonly ConcurrentQueue<WriteOp> _queue = new();
    private readonly AutoResetEvent _wake = new(false);
    private readonly object _flushLock = new();
    private readonly Thread _worker;

    private volatile bool _stopping;
    private int _queuedCount;
    private long _droppedWrites;
    private bool _disposed;

    public ChronicleStore Store => _store;
    public long DroppedWrites => Interlocked.Read(ref _droppedWrites);

    private AsyncChronicleWriter(ChronicleStore store, bool deleteWorkingFileOnDispose, Action<string>? log)
    {
        _store = store;
        _deleteWorkingFileOnDispose = deleteWorkingFileOnDispose;
        _log = log;
        _worker = new Thread(WorkerLoop)
        {
            IsBackground = true,
            Name = "PZA.Chronicle.Writer"
        };
        _worker.Start();
    }

    public static AsyncChronicleWriter CreateInMemory(Action<string>? log = null)
        => new(ChronicleStore.OpenInMemory(), deleteWorkingFileOnDispose: false, log);

    /// <summary>
    /// Creates a working copy in <paramref name="workingDir"/>, seeded from <paramref name="sourceSaveDbPath"/> if present.
    /// The save folder's file is never opened directly during gameplay.
    /// </summary>
    public static AsyncChronicleWriter CreateWorkingCopy(
        string workingDir,
        string? sourceSaveDbPath,
        Action<string>? log = null)
    {
        Directory.CreateDirectory(workingDir);
        string workFile = Path.Combine(workingDir, $"chronicle-{Guid.NewGuid():N}.db");

        if (!string.IsNullOrWhiteSpace(sourceSaveDbPath) && File.Exists(sourceSaveDbPath))
        {
            try
            {
                File.Copy(sourceSaveDbPath, workFile, overwrite: true);
            }
            catch (Exception ex)
            {
                log?.Invoke($"AsyncChronicleWriter: failed to copy '{sourceSaveDbPath}' ({ex.Message}); starting fresh.");
            }
        }

        var store = ChronicleStore.OpenFileSafe(workFile, log);
        return new AsyncChronicleWriter(store, deleteWorkingFileOnDispose: true, log);
    }

    public bool EnqueueMeta(string playthroughId, long worldSeed, double lastGameHours, long lastTick)
        => Enqueue(WriteOp.ForMeta(playthroughId, worldSeed, lastGameHours, lastTick));

    public bool EnqueueEvent(ChronicleEvent ev) => Enqueue(WriteOp.ForEvent(ev));
    public bool EnqueueBattle(BattleRecord battle) => Enqueue(WriteOp.ForBattle(battle));
    public bool EnqueueBiography(BiographyRecord bio) => Enqueue(WriteOp.ForBio(bio));
    public bool EnqueueSquad(SquadRecord squad) => Enqueue(WriteOp.ForSquad(squad));
    public bool EnqueueEconomySnapshot(EconomySnapshot snap) => Enqueue(WriteOp.ForEconSnap(snap));
    public bool EnqueueTitle(string characterName, long? lastingId, string title, double gameHours)
        => Enqueue(WriteOp.ForTitle(characterName, lastingId, title, gameHours));

    private bool Enqueue(WriteOp op)
    {
        if (_stopping || _disposed) return false;
        int next = Interlocked.Increment(ref _queuedCount);
        if (next > ChronicleLimits.MaxQueueSize)
        {
            Interlocked.Decrement(ref _queuedCount);
            Interlocked.Increment(ref _droppedWrites);
            return false;
        }
        _queue.Enqueue(op);
        _wake.Set();
        return true;
    }

    /// <summary>Synchronously drains all currently queued writes into LiteDB.</summary>
    public void Flush()
    {
        lock (_flushLock)
        {
            DrainAll();
        }
    }

    /// <summary>
    /// Drains queued writes, calls <see cref="ChronicleStore.Checkpoint"/> to fold the WAL into the single .db file,
    /// and atomically copies the working .db file to <paramref name="targetSaveDbPath"/> via a sibling <c>.tmp</c> file.
    /// Safe to call from Meitou's host-thread <c>AddSaveWritten</c> callback.
    /// </summary>
    public bool FlushAndCopyToSave(string targetSaveDbPath)
    {
        if (_store.IsInMemory || string.IsNullOrWhiteSpace(_store.FilePath))
            return false;

        lock (_flushLock)
        {
            try
            {
                DrainAll();
                _store.Checkpoint();

                string? dir = Path.GetDirectoryName(targetSaveDbPath);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);

                string tmp = targetSaveDbPath + ".tmp";
                // Open with ReadWrite share so we can snapshot the checkpointed Direct-mode file cleanly.
                using (var src = new FileStream(_store.FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                using (var dst = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    src.CopyTo(dst);
                    dst.Flush(flushToDisk: true);
                }
                File.Move(tmp, targetSaveDbPath, overwrite: true);
                return true;
            }
            catch (Exception ex)
            {
                _log?.Invoke($"AsyncChronicleWriter: save copy to '{targetSaveDbPath}' failed: {ex.Message}");
                return false;
            }
        }
    }

    private void WorkerLoop()
    {
        while (!_stopping)
        {
            _wake.WaitOne(250);
            if (_stopping) break;
            lock (_flushLock)
            {
                DrainAll();
            }
        }
    }

    private void DrainAll()
    {
        if (_disposed || _queue.IsEmpty) return;

        var events = new List<ChronicleEvent>();
        var battles = new List<BattleRecord>();
        var bios = new List<BiographyRecord>();
        var squads = new List<SquadRecord>();
        var snaps = new List<EconomySnapshot>();
        var titles = new List<(string Name, long? LastingId, string Title, double Hours)>();
        WriteOp? latestMeta = null;

        while (_queue.TryDequeue(out var op))
        {
            Interlocked.Decrement(ref _queuedCount);
            if (op.Event != null) events.Add(op.Event);
            else if (op.Battle != null) battles.Add(op.Battle);
            else if (op.Bio != null) bios.Add(op.Bio);
            else if (op.Squad != null) squads.Add(op.Squad);
            else if (op.EconSnap != null) snaps.Add(op.EconSnap);
            else if (op.Title != null) titles.Add((op.TitleName!, op.TitleLastingId, op.Title, op.LastGameHours));
            else if (op.IsMeta) latestMeta = op;
        }

        try
        {
            if (latestMeta.HasValue)
                _store.UpsertMeta(latestMeta.Value.PlaythroughId!, latestMeta.Value.WorldSeed, latestMeta.Value.LastGameHours, latestMeta.Value.LastTick);
            if (events.Count > 0) _store.UpsertEvents(events);
            if (battles.Count > 0) _store.UpsertBattles(battles);
            if (bios.Count > 0) _store.UpsertBiographies(bios);
            if (squads.Count > 0) _store.UpsertSquads(squads);
            if (snaps.Count > 0) _store.UpsertEconomySnapshots(snaps);
            foreach (var t in titles)
                _store.AddBiographyTitle(t.Name, t.LastingId, t.Title, t.Hours);
        }
        catch (Exception ex)
        {
            _log?.Invoke($"AsyncChronicleWriter: batch commit error: {ex.Message}");
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _stopping = true;
        _wake.Set();
        if (_worker.IsAlive)
            _worker.Join(TimeSpan.FromSeconds(2));

        string? fileToDelete = _deleteWorkingFileOnDispose ? _store.FilePath : null;
        lock (_flushLock)
        {
            DrainAll();
            _disposed = true;
            _store.Dispose();
        }
        _wake.Dispose();

        if (!string.IsNullOrEmpty(fileToDelete))
        {
            TryDeleteQuiet(fileToDelete);
            string logFile = Path.Combine(
                Path.GetDirectoryName(fileToDelete) ?? "",
                Path.GetFileNameWithoutExtension(fileToDelete) + "-log" + Path.GetExtension(fileToDelete));
            TryDeleteQuiet(logFile);
        }
    }

    private static void TryDeleteQuiet(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch { /* ignore cleanup failure */ }
    }

    private readonly struct WriteOp
    {
        public bool IsMeta { get; init; }
        public string? PlaythroughId { get; init; }
        public long WorldSeed { get; init; }
        public double LastGameHours { get; init; }
        public long LastTick { get; init; }
        public ChronicleEvent? Event { get; init; }
        public BattleRecord? Battle { get; init; }
        public BiographyRecord? Bio { get; init; }
        public SquadRecord? Squad { get; init; }
        public EconomySnapshot? EconSnap { get; init; }
        public string? TitleName { get; init; }
        public long? TitleLastingId { get; init; }
        public string? Title { get; init; }

        public static WriteOp ForMeta(string pid, long seed, double hours, long tick) => new()
        {
            IsMeta = true,
            PlaythroughId = pid,
            WorldSeed = seed,
            LastGameHours = hours,
            LastTick = tick
        };

        public static WriteOp ForEvent(ChronicleEvent e) => new() { Event = e };
        public static WriteOp ForBattle(BattleRecord b) => new() { Battle = b };
        public static WriteOp ForBio(BiographyRecord b) => new() { Bio = b };
        public static WriteOp ForSquad(SquadRecord s) => new() { Squad = s };
        public static WriteOp ForEconSnap(EconomySnapshot s) => new() { EconSnap = s };
        public static WriteOp ForTitle(string name, long? lastingId, string title, double hours) => new()
        {
            TitleName = name,
            TitleLastingId = lastingId,
            Title = title,
            LastGameHours = hours
        };
    }
}
