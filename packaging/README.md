# Vellum Release Packaging & Distribution

Every tagged release (`vX.Y.Z`) builds six standalone single-binary Native AOT executables with statically linked SQLite FTS5 (`win-x64`, `win-arm64`, `osx-arm64`, `osx-x64`, `linux-x64`, `linux-arm64`), verifies every binary with automated post-publish smoke checks, publishes deterministic `SHA256SUMS`, packs the RID-specific Native AOT `.NET Tool`, and generates verified manifests for Scoop, Homebrew, and WinGet.

## Install Channels

### Windows (PowerShell)

```powershell
irm https://github.com/francofgp/vellum/releases/latest/download/install.ps1 | iex
```

### macOS / Linux (POSIX `sh`)

```sh
curl -fsSL https://github.com/francofgp/vellum/releases/latest/download/install.sh | sh
```

### .NET Global Tool (RID-specific Native AOT)

```sh
dotnet tool install -g Vellum
```

### Homebrew (`francofgp/homebrew-tap`)

```sh
brew install francofgp/tap/vellum
```

### Scoop (Windows)

```powershell
scoop install https://github.com/francofgp/vellum/releases/latest/download/vellum.json
```

### WinGet (Windows)

Generated manifests under `manifests/winget/manifests/f/Francofgp/Vellum/<version>/` follow the `1.6.0` portable-zip multi-file schema for `microsoft/winget-pkgs` (`PackageIdentifier: Francofgp.Vellum`).

## Optional Release Automation Secrets

The `.github/workflows/release.yml` workflow always builds all 6 RIDs, verifies checksums, uploads all archives + `SHA256SUMS` + `install.ps1` + `install.sh` + `.nupkg` + generated manifests (`vellum.json`, `vellum.rb`, and `vellum-<version>-manifests.tar.gz`) to the GitHub Release without requiring extra secrets.

When configured as repository secrets, optional downstream publication steps activate automatically:

| Secret | Target | Behavior when configured |
|---|---|---|
| `NUGET_API_KEY` | NuGet.org | Pushes `Vellum.<version>.nupkg` and all 6 `Vellum.<rid>.<version>.nupkg` packages (`--skip-duplicate`). |
| `HOMEBREW_TAP_TOKEN` | `francofgp/homebrew-tap` | Commits and pushes updated `Formula/vellum.rb` to `francofgp/homebrew-tap`. |
| `WINGET_GITHUB_TOKEN` | `microsoft/winget-pkgs` | Submits the verified `Francofgp.Vellum` manifest PR via `wingetcreate` / GitHub PR. |
