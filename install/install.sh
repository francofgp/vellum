#!/usr/bin/env sh
# Installs Vellum as a standalone single-binary executable on macOS and Linux.
#
# Usage:
#   curl -fsSL https://github.com/francofgp/vellum/releases/latest/download/install.sh | sh
#   curl -fsSL https://github.com/francofgp/vellum/releases/latest/download/install.sh | sh -s -- --version v0.1.0

set -eu

REPO="${VELLUM_REPO:-francofgp/vellum}"
VERSION="${VELLUM_VERSION:-latest}"
INSTALL_DIR="${VELLUM_INSTALL_DIR:-$HOME/.local/bin}"
BASE_URL="${VELLUM_BASE_URL:-}"
NO_PATH_UPDATE=0

usage() {
  cat <<'EOF'
Install Vellum standalone single-binary CLI on macOS or Linux.

Options:
  --version <tag>       Release tag or version to install (default: latest)
  --install-dir <dir>   Target installation directory (default: ~/.local/bin)
  --repo <owner/name>   GitHub repository (default: francofgp/vellum)
  --base-url <url>      Override download base URL (requires --version)
  --no-path-update      Do not modify shell profile files to add install dir to PATH
  -h, --help            Show this help message
EOF
}

while [ "$#" -gt 0 ]; do
  case "$1" in
    --version)
      [ "$#" -ge 2 ] || { echo "Error: --version requires a value." >&2; exit 2; }
      VERSION="$2"
      shift 2
      ;;
    --install-dir)
      [ "$#" -ge 2 ] || { echo "Error: --install-dir requires a value." >&2; exit 2; }
      INSTALL_DIR="$2"
      shift 2
      ;;
    --repo)
      [ "$#" -ge 2 ] || { echo "Error: --repo requires a value." >&2; exit 2; }
      REPO="$2"
      shift 2
      ;;
    --base-url)
      [ "$#" -ge 2 ] || { echo "Error: --base-url requires a value." >&2; exit 2; }
      BASE_URL="$2"
      shift 2
      ;;
    --no-path-update)
      NO_PATH_UPDATE=1
      shift
      ;;
    -h|--help)
      usage
      exit 0
      ;;
    *)
      echo "Error: Unknown argument '$1'." >&2
      usage >&2
      exit 2
      ;;
  esac
done

detect_rid() {
  os_raw="$(uname -s)"
  arch_raw="$(uname -m)"

  case "$os_raw" in
    Linux)
      os_rid="linux"
      ;;
    Darwin)
      os_rid="osx"
      if [ "$arch_raw" = "x86_64" ] && command -v sysctl >/dev/null 2>&1; then
        if [ "$(sysctl -in sysctl.proc_translated 2>/dev/null || echo 0)" = "1" ]; then
          arch_raw="arm64"
        fi
      fi
      ;;
    *)
      echo "Error: Unsupported operating system '$os_raw'. Use install.ps1 on Windows." >&2
      exit 1
      ;;
  esac

  case "$arch_raw" in
    x86_64|amd64)
      arch_rid="x64"
      ;;
    arm64|aarch64)
      arch_rid="arm64"
      ;;
    *)
      echo "Error: Unsupported architecture '$arch_raw'. Vellum ships binaries for x64 and arm64." >&2
      exit 1
      ;;
  esac

  printf '%s-%s\n' "$os_rid" "$arch_rid"
}

download_file() {
  url="$1"
  dest="$2"
  if command -v curl >/dev/null 2>&1; then
    curl -fsSL -H "User-Agent: vellum-installer" -o "$dest" "$url"
  elif command -v wget >/dev/null 2>&1; then
    wget -q -U "vellum-installer" -O "$dest" "$url"
  else
    echo "Error: Neither curl nor wget is installed." >&2
    exit 1
  fi
}

compute_sha256() {
  file="$1"
  if command -v sha256sum >/dev/null 2>&1; then
    sha256sum < "$file" | awk '{print tolower($1)}'
  elif command -v shasum >/dev/null 2>&1; then
    shasum -a 256 < "$file" | awk '{print tolower($1)}'
  else
    echo "Error: Neither sha256sum nor shasum is installed; cannot verify checksum." >&2
    exit 1
  fi
}

resolve_tag() {
  if [ "$VERSION" != "latest" ]; then
    case "$VERSION" in
      v*) printf '%s\n' "$VERSION" ;;
      *)  printf 'v%s\n' "$VERSION" ;;
    esac
    return 0
  fi

  if [ -n "$BASE_URL" ]; then
    echo "Error: --version is required when --base-url is specified." >&2
    exit 2
  fi

  api_url="https://api.github.com/repos/${REPO}/releases/latest"
  meta_file="$1"
  download_file "$api_url" "$meta_file"
  tag="$(sed -n 's/.*"tag_name"[[:space:]]*:[[:space:]]*"\([^"]*\)".*/\1/p' "$meta_file" | head -n 1)"
  if [ -z "$tag" ]; then
    echo "Error: Failed to resolve latest release tag from ${api_url}." >&2
    exit 1
  fi
  printf '%s\n' "$tag"
}

lookup_expected_sha256() {
  checksums_file="$1"
  target_name="$2"
  awk -v target="$target_name" '
    /^[[:space:]]*#/ || /^[[:space:]]*$/ { next }
    {
      hash = tolower($1)
      name = $2
      sub(/^\*/, "", name)
      if (name == target && hash ~ /^[0-9a-f]{64}$/) {
        print hash
        found = 1
        exit 0
      }
    }
    END { if (!found) exit 1 }
  ' "$checksums_file"
}

assert_valid_single_executable_tar() {
  archive_path="$1"
  entries="$(tar -tzf "$archive_path" | sed 's|^\./||' | sed '/^$/d')"
  count="$(printf '%s\n' "$entries" | wc -l | tr -d ' ')"
  if [ "$count" -ne 1 ] || [ "$entries" != "vellum" ]; then
    echo "Error: Release archive '${archive_path}' must contain strictly one entry ('vellum'), found: ${entries}" >&2
    exit 1
  fi
}

update_shell_profile() {
  dir="$1"
  case ":${PATH:-}:" in
    *":${dir}:"*)
      return 1
      ;;
  esac

  shell_name="$(basename "${SHELL:-sh}")"
  case "$shell_name" in
    zsh)  profile="$HOME/.zshrc" ;;
    bash)
      if [ -f "$HOME/.bashrc" ]; then
        profile="$HOME/.bashrc"
      else
        profile="$HOME/.bash_profile"
      fi
      ;;
    *)    profile="$HOME/.profile" ;;
  esac

  export_line="export PATH=\"${dir}:\$PATH\""
  if [ -f "$profile" ] && grep -F "$dir" "$profile" >/dev/null 2>&1; then
    return 1
  fi

  printf '\n# Added by Vellum installer\n%s\n' "$export_line" >> "$profile"
  printf '%s\n' "$profile"
  return 0
}

RID="$(detect_rid)"
TMP_DIR="$(mktemp -d)"
cleanup() {
  rm -rf "$TMP_DIR"
}
trap cleanup EXIT INT TERM

TAG="$(resolve_tag "$TMP_DIR/release.json")"
SEMVER="${TAG#v}"
ARCHIVE_NAME="vellum-${SEMVER}-${RID}.tar.gz"

if [ -n "$BASE_URL" ]; then
  DOWNLOAD_ROOT="${BASE_URL%/}"
else
  DOWNLOAD_ROOT="https://github.com/${REPO}/releases/download/${TAG}"
fi

ARCHIVE_URL="${DOWNLOAD_ROOT}/${ARCHIVE_NAME}"
CHECKSUMS_URL="${DOWNLOAD_ROOT}/SHA256SUMS"
ARCHIVE_PATH="${TMP_DIR}/${ARCHIVE_NAME}"
CHECKSUMS_PATH="${TMP_DIR}/SHA256SUMS"

echo "Downloading Vellum ${TAG} (${RID}) from ${ARCHIVE_URL} ..." >&2
download_file "$ARCHIVE_URL" "$ARCHIVE_PATH"
download_file "$CHECKSUMS_URL" "$CHECKSUMS_PATH"

EXPECTED_SHA256="$(lookup_expected_sha256 "$CHECKSUMS_PATH" "$ARCHIVE_NAME" || true)"
if [ -z "$EXPECTED_SHA256" ]; then
  echo "Error: SHA256SUMS does not contain a checksum entry for '${ARCHIVE_NAME}'." >&2
  exit 1
fi

ACTUAL_SHA256="$(compute_sha256 "$ARCHIVE_PATH")"
if [ "$ACTUAL_SHA256" != "$EXPECTED_SHA256" ]; then
  echo "Error: SHA-256 verification failed for '${ARCHIVE_NAME}'." >&2
  echo "  Expected: ${EXPECTED_SHA256}" >&2
  echo "  Actual:   ${ACTUAL_SHA256}" >&2
  exit 1
fi
echo "Verified SHA-256: ${ACTUAL_SHA256}" >&2

assert_valid_single_executable_tar "$ARCHIVE_PATH"

EXTRACT_DIR="${TMP_DIR}/extract"
mkdir -p "$EXTRACT_DIR"
tar -xzf "$ARCHIVE_PATH" -C "$EXTRACT_DIR" vellum

if [ ! -f "${EXTRACT_DIR}/vellum" ]; then
  echo "Error: Extracted archive did not produce expected 'vellum' binary." >&2
  exit 1
fi

mkdir -p "$INSTALL_DIR"
STAGED_TARGET="${INSTALL_DIR}/.vellum.tmp.$$"
cp "${EXTRACT_DIR}/vellum" "$STAGED_TARGET"
chmod 0755 "$STAGED_TARGET"
mv -f "$STAGED_TARGET" "${INSTALL_DIR}/vellum"

INSTALLED_VERSION="$("${INSTALL_DIR}/vellum" --version | head -n 1)"
echo "Installed Vellum ${INSTALLED_VERSION} to ${INSTALL_DIR}/vellum" >&2

if [ "$NO_PATH_UPDATE" -eq 0 ]; then
  UPDATED_PROFILE="$(update_shell_profile "$INSTALL_DIR" || true)"
  if [ -n "$UPDATED_PROFILE" ]; then
    echo "Added '${INSTALL_DIR}' to ${UPDATED_PROFILE}. Open a new shell or run: export PATH=\"${INSTALL_DIR}:\$PATH\"" >&2
  fi
fi
