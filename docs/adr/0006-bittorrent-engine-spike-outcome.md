# BitTorrent engine Native AOT spike outcome: GO on MonoTorrent 3.0.2

Status: accepted

Following the mandatory Milestone 1 spike defined in ADR-0004 (`docs/adr/0004-pure-csharp-bittorrent-behind-port.md`), Vellum adopts `MonoTorrent` (`3.0.2`) behind `ITorrentEngine` for Native AOT (`.NET 11`, `PublishAot=true`, `TreatWarningsAsErrors=true`), paired with transitive pinning of `Mono.Nat` to `3.0.4` via Central Package Management (`CentralPackageTransitivePinningEnabled=true`).

## Spike Verification

The offline `127.0.0.1` loopback harness (`tests/Vellum.P2pSpike`, mirrored by xUnit v3 tests in `tests/Vellum.Core.Tests/Retrieval/MonoTorrentLoopbackSpikeTests.cs`) validated:

- **In-process loopback swarm (`127.0.0.1` only):** A raw `TcpListener` HTTP tracker on an ephemeral loopback port, a synthetic 3-file v1 `.torrent` (`file1.bin` = 20 KiB, `file2.bin` = 25 KiB, `file3.bin` = 20 KiB, 16 KiB piece length so `file2.bin` spans shared boundary pieces 1 and 2), and local `ClientEngine` instances bound exclusively to `127.0.0.1:0` with `DhtEndPoint = null`, `AllowLocalPeerDiscovery = false`, `AllowPortForwarding = false`, `AllowDht = false`, and `AllowPeerExchange = false`.
- **Selective single-file Retrieval:** Setting `Priority.DoNotDownload` on `file1.bin`/`file3.bin` and `Priority.Normal` on `file2.bin` inside an isolated staging directory downloaded only the required pieces (skipping pieces 0, 3, and 4), matched the seeder's exact SHA-256 hash, confirmed that boundary-piece neighbor files were created inside staging, moved only `file2.bin` to the destination directory, deleted staging, and verified zero neighbor files escaped into the destination.
- **BEP-9 magnet metadata Retrieval:** `ClientEngine.DownloadMetadataAsync(MagnetLink, CancellationToken)` against the loopback seeder recovered raw metadata matching the exact v1 SHA-1 infohash (verified both via `Torrent.Load` and independent `SHA1.HashData` over the `info` dictionary) and listing all 3 files with exact byte lengths.
- **Native AOT build & execution (`win-x64`, `.NET 11.0.101`):**
  - Baseline `MonoTorrent 3.0.2` (resolving transitive `Mono.Nat 3.0.0`) emitted zero `IL2xxx`/`IL3xxx` warnings across all 11 `MonoTorrent*.dll` assemblies and `ReusableTasks 4.0.0`, and exactly **one** trim warning in `Mono.Nat 3.0.0`: `IL2026` in `Mono.Nat.Logging.Logger.Create()` calling `System.Diagnostics.StackFrame.GetMethod()` (rolled up as `IL2104` under `TrimmerSingleWarn=true`).
  - Pinning transitive `Mono.Nat` to `3.0.4` (`net6.0` TFM, which removes `StackFrame.GetMethod()`) eliminated that warning completely: `dotnet publish -c Release -r win-x64 -p:PublishAot=true -p:TrimmerSingleWarn=false` succeeded with **0 warnings, 0 errors, and zero `<NoWarn>` suppressions**, producing an `11.29 MB` (`11,288,576` bytes) native executable that completed the full selective + BEP-9 loopback suite in `~200-400 ms` across repeated runs.
- **Cross-platform CI gate:** `.github/workflows/ci.yml` publishes and executes `Vellum.P2pSpike` under `PublishAot=true` on Linux (`linux-x64`), Windows (`win-x64`), and macOS (`osx-arm64`) on every push and pull request.

## Considered Options

- **GO on `MonoTorrent 3.0.2` + `Mono.Nat 3.0.4` behind `ITorrentEngine` (Chosen):** Zero trim/AOT warnings without suppressions, full BEP-3/5/9/10/11/15 support in pure managed C#, fast AOT execution, and zero external binaries.
- **Custom minimal pure-C# BitTorrent leecher (Fallback from ADR-0004):** Not triggered. Because `MonoTorrent 3.0.2` + `Mono.Nat 3.0.4` passes Native AOT cleanly with zero runtime reflection failures, building and maintaining a custom wire-protocol stack is unnecessary.

## Consequences

- **Mandatory `Mono.Nat` pin:** `Directory.Packages.props` keeps `CentralPackageTransitivePinningEnabled=true` with `<PackageVersion Include="Mono.Nat" Version="3.0.4" />` so transitive resolution never regresses to `Mono.Nat 3.0.0` (`IL2026`/`IL2104`).
- **Avoid reflection-based engine state serializers:** IL inspection of `MonoTorrent.Client.dll` shows `MonoTorrent.Client.Serializer.Serialize`/`Deserialize` (used by `ClientEngine.SaveStateAsync` and `ClientEngine.RestoreStateAsync`) relies on `Type.GetProperties`/`PropertyInfo.GetValue`/`PropertyInfo.SetValue`. Vellum's `ITorrentEngine` adapter MUST NOT call `SaveStateAsync`/`RestoreStateAsync` and MUST set `AutoSaveLoadDhtCache = false`, `AutoSaveLoadFastResume = false`, and `AutoSaveLoadMagnetLinkMetadata = false` so the trimmer removes `MonoTorrent.Client.Serializer` completely.
- **Explicit cache directory:** Always set `EngineSettingsBuilder.CacheDirectory` explicitly to a temporary/managed directory rather than relying on defaults or test helpers that reference `Assembly.Location`.
- **Staging isolation remains mandatory:** The spike empirically confirmed that selective file downloads across shared piece boundaries create partial neighbor files in the download directory; `ITorrentEngine` MUST always stage in a disposable temp directory, verify integrity, publish only the requested Artifact atomically, and delete staging.
