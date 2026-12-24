#!/usr/bin/env bash
set -euo pipefail

# Generates verified package manager manifests for a Vellum release:
#   - Scoop:        <out-dir>/scoop/vellum.json
#   - Homebrew Tap: <out-dir>/homebrew/Formula/vellum.rb   (francofgp/homebrew-tap)
#   - WinGet 1.6.0: <out-dir>/winget/manifests/f/Francofgp/Vellum/<version>/
#                     Francofgp.Vellum.yaml
#                     Francofgp.Vellum.installer.yaml
#                     Francofgp.Vellum.locale.en-US.yaml
#
# Usage:
#   generate-release-manifests.sh --version <vX.Y.Z|X.Y.Z> --checksums <SHA256SUMS> --out-dir <dir> [--repo francofgp/vellum]

VERSION_RAW=""
CHECKSUMS_FILE=""
OUT_DIR=""
REPO="francofgp/vellum"

while [[ $# -gt 0 ]]; do
  case "$1" in
    --version)
      VERSION_RAW="$2"
      shift 2
      ;;
    --checksums)
      CHECKSUMS_FILE="$2"
      shift 2
      ;;
    --out-dir)
      OUT_DIR="$2"
      shift 2
      ;;
    --repo)
      REPO="$2"
      shift 2
      ;;
    -h|--help)
      echo "Usage: $0 --version <vX.Y.Z|X.Y.Z> --checksums <SHA256SUMS> --out-dir <dir> [--repo owner/name]"
      exit 0
      ;;
    *)
      echo "Unknown argument: $1" >&2
      exit 2
      ;;
  esac
done

if [[ -z "${VERSION_RAW}" || -z "${CHECKSUMS_FILE}" || -z "${OUT_DIR}" ]]; then
  echo "ERROR: --version, --checksums, and --out-dir are required." >&2
  exit 2
fi

if [[ ! -f "${CHECKSUMS_FILE}" ]]; then
  echo "ERROR: Checksums file not found: ${CHECKSUMS_FILE}" >&2
  exit 1
fi

VERSION="${VERSION_RAW#v}"
TAG="v${VERSION}"

if [[ ! "${VERSION}" =~ ^[0-9]+\.[0-9]+\.[0-9]+([-.][0-9A-Za-z.+-]+)?$ ]]; then
  echo "ERROR: Invalid semantic version '${VERSION_RAW}'." >&2
  exit 2
fi

lookup_hash() {
  local target="$1"
  local result
  result="$(awk -v target="${target}" '
    { sub(/\r$/, "") }
    /^[[:space:]]*#/ || /^[[:space:]]*$/ { next }
    {
      h = tolower($1)
      f = $2
      sub(/^\*/, "", f)
      if (f == target && h ~ /^[0-9a-f]{64}$/) {
        print h
        found = 1
        exit 0
      }
    }
    END { if (!found) exit 1 }
  ' "${CHECKSUMS_FILE}" || true)"

  if [[ -z "${result}" ]]; then
    echo "ERROR: Missing or invalid SHA-256 hash for '${target}' in '${CHECKSUMS_FILE}'." >&2
    exit 1
  fi

  printf '%s' "${result}"
}

WIN_X64_FILE="vellum-${VERSION}-win-x64.zip"
WIN_ARM64_FILE="vellum-${VERSION}-win-arm64.zip"
OSX_ARM64_FILE="vellum-${VERSION}-osx-arm64.tar.gz"
OSX_X64_FILE="vellum-${VERSION}-osx-x64.tar.gz"
LINUX_X64_FILE="vellum-${VERSION}-linux-x64.tar.gz"
LINUX_ARM64_FILE="vellum-${VERSION}-linux-arm64.tar.gz"

SHA_WIN_X64="$(lookup_hash "${WIN_X64_FILE}")"
SHA_WIN_ARM64="$(lookup_hash "${WIN_ARM64_FILE}")"
SHA_OSX_ARM64="$(lookup_hash "${OSX_ARM64_FILE}")"
SHA_OSX_X64="$(lookup_hash "${OSX_X64_FILE}")"
SHA_LINUX_X64="$(lookup_hash "${LINUX_X64_FILE}")"
SHA_LINUX_ARM64="$(lookup_hash "${LINUX_ARM64_FILE}")"

SHA_WIN_X64_UPPER="$(printf '%s' "${SHA_WIN_X64}" | tr '[:lower:]' '[:upper:]')"
SHA_WIN_ARM64_UPPER="$(printf '%s' "${SHA_WIN_ARM64}" | tr '[:lower:]' '[:upper:]')"

BASE_URL="https://github.com/${REPO}/releases/download/${TAG}"
HOMEPAGE="https://github.com/${REPO}"
DESCRIPTION="Offline-first, single-binary bibliographic catalog search and verified file retrieval CLI."

# --- 1. Scoop manifest ---
SCOOP_DIR="${OUT_DIR}/scoop"
mkdir -p "${SCOOP_DIR}"
cat > "${SCOOP_DIR}/vellum.json" <<EOF
{
  "version": "${VERSION}",
  "description": "${DESCRIPTION}",
  "homepage": "${HOMEPAGE}",
  "license": "MIT",
  "architecture": {
    "64bit": {
      "url": "${BASE_URL}/${WIN_X64_FILE}",
      "hash": "${SHA_WIN_X64}"
    },
    "arm64": {
      "url": "${BASE_URL}/${WIN_ARM64_FILE}",
      "hash": "${SHA_WIN_ARM64}"
    }
  },
  "bin": "vellum.exe",
  "checkver": {
    "github": "${HOMEPAGE}"
  },
  "autoupdate": {
    "architecture": {
      "64bit": {
        "url": "${HOMEPAGE}/releases/download/v\$version/vellum-\$version-win-x64.zip"
      },
      "arm64": {
        "url": "${HOMEPAGE}/releases/download/v\$version/vellum-\$version-win-arm64.zip"
      }
    },
    "hash": {
      "url": "\$baseurl/SHA256SUMS"
    }
  }
}
EOF

# --- 2. Homebrew Tap formula (francofgp/homebrew-tap) ---
BREW_DIR="${OUT_DIR}/homebrew/Formula"
mkdir -p "${BREW_DIR}"
cat > "${BREW_DIR}/vellum.rb" <<EOF
class Vellum < Formula
  desc "Offline-first bibliographic catalog search and verified file retrieval CLI"
  homepage "${HOMEPAGE}"
  version "${VERSION}"
  license "MIT"

  on_macos do
    on_arm do
      url "${BASE_URL}/${OSX_ARM64_FILE}"
      sha256 "${SHA_OSX_ARM64}"
    end

    on_intel do
      url "${BASE_URL}/${OSX_X64_FILE}"
      sha256 "${SHA_OSX_X64}"
    end
  end

  on_linux do
    on_arm do
      url "${BASE_URL}/${LINUX_ARM64_FILE}"
      sha256 "${SHA_LINUX_ARM64}"
    end

    on_intel do
      url "${BASE_URL}/${LINUX_X64_FILE}"
      sha256 "${SHA_LINUX_X64}"
    end
  end

  def install
    bin.install "vellum"
  end

  test do
    assert_match version.to_s, shell_output("#{bin}/vellum --version")
  end
end
EOF

# --- 3. WinGet multi-file manifests (schema 1.6.0) ---
WINGET_DIR="${OUT_DIR}/winget/manifests/f/Francofgp/Vellum/${VERSION}"
mkdir -p "${WINGET_DIR}"

cat > "${WINGET_DIR}/Francofgp.Vellum.yaml" <<EOF
# yaml-language-server: \$schema=https://aka.ms/winget-manifest.version.1.6.0.schema.json
PackageIdentifier: Francofgp.Vellum
PackageVersion: ${VERSION}
DefaultLocale: en-US
ManifestType: version
ManifestVersion: 1.6.0
EOF

cat > "${WINGET_DIR}/Francofgp.Vellum.installer.yaml" <<EOF
# yaml-language-server: \$schema=https://aka.ms/winget-manifest.installer.1.6.0.schema.json
PackageIdentifier: Francofgp.Vellum
PackageVersion: ${VERSION}
InstallerType: zip
NestedInstallerType: portable
NestedInstallerFiles:
  - RelativeFilePath: vellum.exe
    PortableCommandAlias: vellum
Installers:
  - Architecture: x64
    InstallerUrl: ${BASE_URL}/${WIN_X64_FILE}
    InstallerSha256: ${SHA_WIN_X64_UPPER}
  - Architecture: arm64
    InstallerUrl: ${BASE_URL}/${WIN_ARM64_FILE}
    InstallerSha256: ${SHA_WIN_ARM64_UPPER}
ManifestType: installer
ManifestVersion: 1.6.0
EOF

cat > "${WINGET_DIR}/Francofgp.Vellum.locale.en-US.yaml" <<EOF
# yaml-language-server: \$schema=https://aka.ms/winget-manifest.defaultLocale.1.6.0.schema.json
PackageIdentifier: Francofgp.Vellum
PackageVersion: ${VERSION}
PackageLocale: en-US
Publisher: Vellum Contributors
PublisherUrl: ${HOMEPAGE}
PublisherSupportUrl: ${HOMEPAGE}/issues
PackageName: Vellum
PackageUrl: ${HOMEPAGE}
License: MIT
LicenseUrl: ${HOMEPAGE}/blob/main/LICENSE
ShortDescription: Offline-first bibliographic catalog search and verified file retrieval CLI.
Moniker: vellum
Tags:
  - cli
  - bibliographic
  - catalog
  - sqlite
  - fts5
  - bittorrent
ReleaseNotesUrl: ${HOMEPAGE}/releases/tag/${TAG}
ManifestType: defaultLocale
ManifestVersion: 1.6.0
EOF

echo "Generated Scoop, Homebrew Tap, and WinGet manifests for Vellum ${VERSION} in '${OUT_DIR}'."
