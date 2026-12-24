# Pure C# Bencode and BitTorrent behind ITorrentEngine

Status: accepted

Vellum parses `.torrent` files and computes v1 SHA-1 infohashes using a strict, zero-dependency C# Bencode parser, and isolates all peer-to-peer BitTorrent operations behind an `ITorrentEngine` port backed by pure C# (`MonoTorrent`) with zero external binaries (no `aria2c`, no `libtorrent`).

## Considered Options

- **Shelling out to `aria2c` and/or `libtorrent`:** Rejected. Requiring external native tools breaks the single-binary user experience, complicates cross-platform Windows/macOS/Linux installation, and forces spawning subprocesses to inspect Manifests.
- **Custom BitTorrent client from day one:** Deferred as the fallback path only. Writing a full BitTorrent stack (BEP-3/5/9/10/11/15) from scratch before validating `MonoTorrent` under Native AOT risks unnecessary effort if `MonoTorrent` works cleanly.

## Consequences

- Offline Manifest inspection and infohash verification never touch the network and require no external dependencies.
- Because `MonoTorrent` does not yet declare `IsAotCompatible`, Milestone 1 begins with a mandatory Native AOT validation spike on Windows, macOS, and Linux verifying selective single-file download and BEP-9 metadata retrieval against a loopback (`127.0.0.1`) tracker and seeder.
- If `MonoTorrent` hits unresolvable Native AOT blockers, the contingency is a minimal pure-C# leecher/BEP-9 engine behind the same `ITorrentEngine` port — external binaries remain out of bounds.
- Every BitTorrent Retrieval runs inside an isolated temporary staging directory so boundary-piece neighbor files created during selective file downloads can never leak into the destination directory before integrity verification and atomic publication.
- Automated tests and CI never connect to public BitTorrent swarms or public DHT; all P2P integration tests run exclusively on `127.0.0.1`.
