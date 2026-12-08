// PZA's Chronicle for Meitou (author PZA, GPLv3 or later): hostile-safe binary checkpoint for IModSaveData.
using System.Text;

namespace PZA.Chronicle.Core;

/// <summary>
/// Tiny deterministic checkpoint stored in Meitou's IModSaveData stream (<c>meitou-mods/pza.chronicle.dat</c>).
/// Keeps playthrough identity and ingestion watermarks synchronized with each save without touching LiteDB on the tick thread.
/// </summary>
public sealed record ChronicleCheckpoint(
    string PlaythroughId,
    long WorldSeed,
    long LastTick,
    double LastGameHours,
    long DustlifeSeq,
    long SupplySeq,
    int ServiceRecordBattleNum)
{
    public const uint Magic = 0x48435A50; // "PZCH"
    public const int FormatVersion = 1;
    public const int MaxBytes = 4096;
    public const int MaxIdBytes = 128;

    public static ChronicleCheckpoint CreateNew(long worldSeed, string? playthroughId = null)
    {
        string id = string.IsNullOrWhiteSpace(playthroughId)
            ? $"seed-{unchecked((ulong)worldSeed):x16}"
            : ChronicleSanitize.CleanId(playthroughId);
        return new ChronicleCheckpoint(id, worldSeed, 0, 0.0, 0, 0, 0);
    }

    public void Write(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        string id = ChronicleSanitize.CleanId(PlaythroughId);
        byte[] idBytes = Encoding.UTF8.GetBytes(id);
        if (idBytes.Length > MaxIdBytes)
            idBytes = idBytes[..MaxIdBytes];

        using var bw = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
        bw.Write(Magic);
        bw.Write(FormatVersion);
        bw.Write(idBytes.Length);
        bw.Write(idBytes);
        bw.Write(WorldSeed);
        bw.Write(LastTick < 0 ? 0L : LastTick);
        bw.Write(ChronicleSanitize.NonNegativeFinite(LastGameHours));
        bw.Write(DustlifeSeq < 0 ? 0L : DustlifeSeq);
        bw.Write(SupplySeq < 0 ? 0L : SupplySeq);
        bw.Write(ServiceRecordBattleNum < 0 ? 0 : ServiceRecordBattleNum);
        bw.Flush();
    }

    /// <summary>
    /// Reads and validates a checkpoint from a potentially hostile or truncated stream.
    /// Throws <see cref="InvalidDataException"/> on any violation.
    /// </summary>
    public static ChronicleCheckpoint Read(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        byte[] buffer = ReadCapped(stream, MaxBytes);
        using var ms = new MemoryStream(buffer, writable: false);
        using var br = new BinaryReader(ms, Encoding.UTF8, leaveOpen: false);

        if (buffer.Length < 4 + 4 + 4 + 8 + 8 + 8 + 8 + 8 + 4)
            throw new InvalidDataException("Chronicle checkpoint stream is truncated.");

        uint magic = br.ReadUInt32();
        if (magic != Magic)
            throw new InvalidDataException($"Unexpected chronicle checkpoint magic 0x{magic:X8}.");

        int version = br.ReadInt32();
        if (version != FormatVersion)
            throw new InvalidDataException($"Unsupported chronicle checkpoint version {version}.");

        int idLen = br.ReadInt32();
        if (idLen < 0 || idLen > MaxIdBytes || ms.Position + idLen > ms.Length)
            throw new InvalidDataException($"Invalid PlaythroughId length {idLen}.");

        string id = Encoding.UTF8.GetString(br.ReadBytes(idLen));
        if (string.IsNullOrWhiteSpace(id))
            throw new InvalidDataException("Empty PlaythroughId in chronicle checkpoint.");

        long remaining = ms.Length - ms.Position;
        if (remaining != 8 + 8 + 8 + 8 + 8 + 4)
            throw new InvalidDataException($"Unexpected trailing/missing bytes in chronicle checkpoint ({remaining}).");

        long seed = br.ReadInt64();
        long lastTick = br.ReadInt64();
        double lastHours = br.ReadDouble();
        long dlSeq = br.ReadInt64();
        long slSeq = br.ReadInt64();
        int srBattle = br.ReadInt32();

        if (lastTick < 0) throw new InvalidDataException($"Negative LastTick {lastTick}.");
        if (!double.IsFinite(lastHours) || lastHours < 0.0) throw new InvalidDataException($"Invalid LastGameHours {lastHours}.");
        if (dlSeq < 0) throw new InvalidDataException($"Negative DustlifeSeq {dlSeq}.");
        if (slSeq < 0) throw new InvalidDataException($"Negative SupplySeq {slSeq}.");
        if (srBattle < 0) throw new InvalidDataException($"Negative ServiceRecordBattleNum {srBattle}.");

        return new ChronicleCheckpoint(
            ChronicleSanitize.CleanId(id),
            seed,
            lastTick,
            lastHours,
            dlSeq,
            slSeq,
            srBattle);
    }

    public static bool TryRead(Stream stream, out ChronicleCheckpoint? checkpoint, out string? error)
    {
        try
        {
            checkpoint = Read(stream);
            error = null;
            return true;
        }
        catch (Exception ex)
        {
            checkpoint = null;
            error = ex.Message;
            return false;
        }
    }

    private static byte[] ReadCapped(Stream stream, int maxBytes)
    {
        using var ms = new MemoryStream();
        byte[] chunk = new byte[512];
        int total = 0;
        while (true)
        {
            int n = stream.Read(chunk, 0, chunk.Length);
            if (n <= 0) break;
            total += n;
            if (total > maxBytes)
                throw new InvalidDataException($"Chronicle checkpoint exceeds {maxBytes} bytes.");
            ms.Write(chunk, 0, n);
        }
        return ms.ToArray();
    }
}
