// PZA's Chronicle for Meitou: fuzz harness (author PZA, GPLv3 or later). Never shipped.
using PZA.Chronicle.Core;
using PZA.MeitouUi.Fuzz;

static class Program
{
    static int Main(string[] a) => PzaFuzz.Run("PZA's Chronicle", a,
    [
        new("chronicle.checkpoint", 2000, CheckpointFuzz, fz =>
        {
            foreach (var rule in new[] { "roundtrip", "corrupt_rejected", "overflow_rejected" })
                fz.Expect(fz.Counted(rule) > 0, $"rule '{rule}' never fired in {fz.Case} cases");
        }),
        new("chronicle.sanitize", 5000, SanitizeFuzz),
        new("chronicle.store", 150, StoreFuzz, fz =>
        {
            foreach (var rule in new[] { "upserted", "queried", "idempotent" })
                fz.Expect(fz.Counted(rule) > 0, $"rule '{rule}' never fired in {fz.Case} cases");
        })
    ]);

    static void CheckpointFuzz(PzaFuzz fz)
    {
        int mode = fz.Int(0, 4);
        var cp = new ChronicleCheckpoint(
            $"seed-{fz.Int(1, 999999)}",
            unchecked((long)fz.NextU64()),
            fz.Int(0, 1_000_000),
            ChronicleSanitize.NonNegativeFinite(fz.Double(0.0, 10_000.0)),
            fz.Int(0, 50_000),
            fz.Int(0, 50_000),
            fz.Int(0, 5_000));

        if (mode == 0)
        {
            // Valid roundtrip
            using var ms = new MemoryStream();
            cp.Write(ms);
            ms.Position = 0;
            var back = ChronicleCheckpoint.Read(ms);
            fz.Expect(back == cp, $"checkpoint mismatch: {back} != {cp}");
            fz.Count("roundtrip");
        }
        else if (mode == 1)
        {
            // Valid checkpoint with corrupted magic byte must be rejected
            using var ms = new MemoryStream();
            cp.Write(ms);
            byte[] bytes = ms.ToArray();
            bytes[0] ^= 0xFF;
            bool ok = ChronicleCheckpoint.TryRead(new MemoryStream(bytes), out var bad, out _);
            fz.Expect(!ok && bad == null, "corrupted magic accepted");
            fz.Count("corrupt_rejected");
        }
        else if (mode == 2)
        {
            // Oversized stream must stop reading promptly (no OOM) and be rejected
            using var endless = new EndlessZeroStream(ChronicleCheckpoint.MaxBytes + 4096);
            bool ok = ChronicleCheckpoint.TryRead(endless, out var bad, out _);
            fz.Expect(!ok && bad == null, "oversized checkpoint accepted");
            fz.Expect(endless.BytesRead <= ChronicleCheckpoint.MaxBytes + 1024,
                $"ReadCapped did not bound stream reads ({endless.BytesRead} bytes read)");
            fz.Count("overflow_rejected");
        }
        else
        {
            // Random garbage bytes must fail cleanly without unhandled exception
            byte[] raw = RandBytes(fz, fz.Int(0, 256));
            bool ok = ChronicleCheckpoint.TryRead(new MemoryStream(raw), out var bad, out _);
            if (!ok)
            {
                fz.Expect(bad == null, "failed checkpoint returned non-null");
                fz.Count("corrupt_rejected");
            }
            else
            {
                fz.Expect(bad != null && double.IsFinite(bad.LastGameHours) && bad.LastGameHours >= 0, "invalid checkpoint accepted");
            }
        }
    }

    sealed class EndlessZeroStream(int maxLen) : Stream
    {
        public int BytesRead { get; private set; }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => maxLen;
        public override long Position { get => BytesRead; set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count)
        {
            int left = maxLen - BytesRead;
            if (left <= 0) return 0;
            int n = Math.Min(count, left);
            Array.Clear(buffer, offset, n);
            BytesRead += n;
            return n;
        }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    static void SanitizeFuzz(PzaFuzz fz)
    {
        double[] nasty = [double.NaN, double.PositiveInfinity, double.NegativeInfinity, -1e9, -0.001, 0.0, 23.99, 24.0, 99999.5];
        double v = nasty[fz.Int(0, nasty.Length - 1)];

        double nf = ChronicleSanitize.NonNegativeFinite(v);
        fz.Expect(double.IsFinite(nf) && nf >= 0.0, $"NonNegativeFinite({v}) = {nf}");

        int day = ChronicleSanitize.DayFromHours(v);
        fz.Expect(day >= 1, $"DayFromHours({v}) = {day}");

        int limit = ChronicleSanitize.Clamp(fz.Int(-500, 1000), 1, ChronicleLimits.MaxQueryLimit);
        fz.Expect(limit is >= 1 and <= ChronicleLimits.MaxQueryLimit, $"Clamp out of range: {limit}");

        string raw = new string('x', fz.Int(0, 400));
        string cleaned = ChronicleSanitize.Clean(raw, ChronicleLimits.MaxIdLength);
        fz.Expect(cleaned.Length <= ChronicleLimits.MaxIdLength, $"Clean exceeded maxLen: {cleaned.Length}");
    }

    static void StoreFuzz(PzaFuzz fz)
    {
        using var store = ChronicleStore.OpenInMemory();
        int count = fz.Int(1, 20);
        var batch = new List<ChronicleEvent>(count);
        for (int i = 0; i < count; i++)
        {
            bool econ = fz.Int(0, 1) == 0;
            double h = fz.Int(0, 4) == 0 ? double.NaN : fz.Double(0.0, 500.0);
            batch.Add(new ChronicleEvent(
                Id: $"{(econ ? "sl" : "dl")}:{i + 1}",
                Stream: econ ? "economy" : "territory",
                GameHours: h,
                Day: fz.Int(-2, 50),
                SourceMod: econ ? "supplylines" : "dustlife",
                Kind: econ ? "famine" : "town_fell",
                NodeId: $"town:{fz.Int(1, 6)}",
                PlaceName: $"Place {fz.Int(1, 6)}",
                Faction: $"fac_{fz.Int(1, 4)}",
                OtherFaction: $"fac_{fz.Int(1, 4)}",
                Motive: "border",
                Importance: fz.Int(-3, 9),
                Amount: fz.Int(0, 4) == 0 ? double.PositiveInfinity : fz.Double(0.0, 100.0),
                GoodKey: econ ? "food" : "",
                Text: $"Event {i}"));
        }

        store.UpsertEvents(batch);
        fz.Count("upserted");
        var stats1 = store.GetStats();
        store.UpsertEvents(batch); // idempotent re-upsert
        var stats2 = store.GetStats();
        fz.Expect(stats1.TerritoryEvents == stats2.TerritoryEvents && stats1.EconomyEvents == stats2.EconomyEvents,
            "duplicate upsert changed counts");
        fz.Count("idempotent");

        var rows = store.QueryEvents(new ChronicleQuery(Limit: fz.Int(-10, 300)));
        fz.Expect(rows.Count <= ChronicleLimits.MaxQueryLimit, $"query exceeded limit: {rows.Count}");
        for (int i = 1; i < rows.Count; i++)
            fz.Expect(rows[i - 1].GameHours >= rows[i].GameHours, "query results not descending by GameHours");
        foreach (var r in rows)
        {
            fz.Expect(double.IsFinite(r.GameHours) && r.GameHours >= 0, $"non-finite GameHours: {r.GameHours}");
            fz.Expect(r.Importance is >= 0 and <= 3, $"Importance out of range: {r.Importance}");
            fz.Expect(r.Day >= 1, $"Day < 1: {r.Day}");
        }
        fz.Count("queried");
    }

    static byte[] RandBytes(PzaFuzz fz, int len)
    {
        var b = new byte[len];
        for (int i = 0; i < len; i++) b[i] = (byte)fz.Int(0, 255);
        return b;
    }
}
