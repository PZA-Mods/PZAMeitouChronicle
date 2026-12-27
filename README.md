# PZA's Chronicle for Meitou (`pza.chronicle`)

[![ko-fi](https://ko-fi.com/img/githubbutton_sm.svg)](https://ko-fi.com/V1V52D7I3O)

**Author:** PZA  
**License:** GPLv3 or later (bundles LiteDB, MIT — see `NOTICES.md`)

Shared, determinism-safe embedded NoSQL world-history database (LiteDB) for PZA's Meitou mod ecosystem (`DustlifeMeitou`, `PZASupplyLines`, `PZAMeitouServiceRecord`, `PZAMeitouNarkOS`, `MeitouMoonscript`).

## Architecture
- **Encapsulated LiteDB:** `LiteDB.dll` sits privately in the mod folder and is **not** exported in `meitou.json`'s `assemblies` list, avoiding cross-mod version collisions and file-lock contention.
- **Determinism-safe:** `ChronicleSystem` does not implement `IStateHashed`, performs zero disk I/O on `Meitou.Tick`, and never feeds back into deterministic simulation decisions.
- **Save-scum & fork safe:** Copies `<SaveFolder>\meitou-mods\pza.chronicle.db` to a session working file on `IWorldReady`, drains & calls `Checkpoint()` on `ModContext.AddSaveWritten(folder)`, and atomically copies the single `.db` back beside the save. Headless/test runs use `:memory:`.

## Layout
- `Chronicle.Core/` — Pure C# + LiteDB store, explicit `BsonDocument` codecs, binary checkpoint codec, async write-behind worker (zero Meitou dependencies).
- `Chronicle.Meitou/` — Meitou `IMod`, `ChronicleSystem`, `ChronicleApi` v1, passive reflection taps (`DustlifeApi`, `EconomyApi`, `ServiceRecordApi`), and optional `MeitouMoonscript` `chronicle.read` bridge.
- `Chronicle.Tests/` — `xunit.v3` unit and lifecycle tests.
- `tests/fuzz/` — PZA fuzz harness + `mutants.txt` mutation gate.
