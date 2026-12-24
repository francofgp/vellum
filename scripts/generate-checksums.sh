#!/usr/bin/env bash
set -euo pipefail

# Generates or verifies deterministic SHA256SUMS for Vellum release archives.
#
# Usage:
#   generate-checksums.sh --dir <archives-dir> [--output <path/to/SHA256SUMS>]
#   generate-checksums.sh --dir <archives-dir> --verify [--output <path/to/SHA256SUMS>]

DIR=""
OUTPUT=""
VERIFY=0

while [[ $# -gt 0 ]]; do
  case "$1" in
    --dir)
      DIR="$2"
      shift 2
      ;;
    --output)
      OUTPUT="$2"
      shift 2
      ;;
    --verify)
      VERIFY=1
      shift
      ;;
    -h|--help)
      echo "Usage: $0 --dir <archives-dir> [--output <SHA256SUMS>] [--verify]"
      exit 0
      ;;
    *)
      echo "Unknown argument: $1" >&2
      exit 2
      ;;
  esac
done

if [[ -z "${DIR}" || ! -d "${DIR}" ]]; then
  echo "ERROR: Valid --dir is required." >&2
  exit 2
fi

if [[ -z "${OUTPUT}" ]]; then
  OUTPUT="${DIR}/SHA256SUMS"
fi

sha256_file() {
  local file="$1"
  if command -v sha256sum >/dev/null 2>&1; then
    sha256sum < "$file" | awk '{print tolower($1)}'
  elif command -v shasum >/dev/null 2>&1; then
    shasum -a 256 < "$file" | awk '{print tolower($1)}'
  else
    echo "ERROR: Neither sha256sum nor shasum is available." >&2
    exit 1
  fi
}

if [[ "${VERIFY}" -eq 1 ]]; then
  if [[ ! -f "${OUTPUT}" ]]; then
    echo "ERROR: Checksums file not found: ${OUTPUT}" >&2
    exit 1
  fi

  count=0
  while IFS= read -r line || [[ -n "${line}" ]]; do
    line="${line%$'\r'}"
    [[ -z "${line}" ]] && continue
    if [[ ! "${line}" =~ ^([0-9a-f]{64})[[:space:]]{2}([^/[:space:]]+)$ ]]; then
      echo "ERROR: Malformed SHA256SUMS line: '${line}'" >&2
      exit 1
    fi

    expected="${BASH_REMATCH[1]}"
    filename="${BASH_REMATCH[2]}"
    filepath="${DIR}/${filename}"

    if [[ ! -f "${filepath}" ]]; then
      echo "ERROR: File listed in SHA256SUMS is missing: ${filepath}" >&2
      exit 1
    fi

    actual="$(sha256_file "${filepath}")"
    if [[ "${actual}" != "${expected}" ]]; then
      echo "ERROR: Checksum mismatch for '${filename}': expected ${expected}, actual ${actual}" >&2
      exit 1
    fi

    count=$((count + 1))
  done < "${OUTPUT}"

  if [[ "${count}" -eq 0 ]]; then
    echo "ERROR: SHA256SUMS contains zero entries." >&2
    exit 1
  fi

  echo "Verified ${count} checksum(s) in ${OUTPUT}"
  exit 0
fi

# Collect release archives in deterministic LC_ALL=C sorted order (Bash 3.2 / macOS compatible).
ARCHIVES=()
while IFS= read -r archive_name; do
  archive_name="${archive_name%$'\r'}"
  [[ -n "${archive_name}" ]] && ARCHIVES+=("${archive_name}")
done < <(
  find "${DIR}" -maxdepth 1 -type f \( -name 'vellum-*.zip' -o -name 'vellum-*.tar.gz' \) \
    -exec basename {} \; | LC_ALL=C sort
)

if [[ "${#ARCHIVES[@]}" -eq 0 ]]; then
  echo "ERROR: No vellum-*.zip or vellum-*.tar.gz archives found in '${DIR}'." >&2
  exit 1
fi

TMP_OUT="${OUTPUT}.tmp.$$"
: > "${TMP_OUT}"

for archive in "${ARCHIVES[@]}"; do
  hash="$(sha256_file "${DIR}/${archive}")"
  printf '%s  %s\n' "${hash}" "${archive}" >> "${TMP_OUT}"
done

mv -f "${TMP_OUT}" "${OUTPUT}"
echo "Generated ${OUTPUT} covering ${#ARCHIVES[@]} archive(s)."
