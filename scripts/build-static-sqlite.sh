#!/usr/bin/env bash
set -euo pipefail

# Downloads the pinned official SQLite amalgamation, verifies its SHA-256 checksum,
# and compiles it into a static archive (libe_sqlite3.a) for Native AOT DirectPInvoke.

SQLITE_VERSION="3.55.0"
AMALGAMATION_NAME="sqlite-amalgamation-3550000"
DOWNLOAD_URL="https://www.sqlite.org/2026/${AMALGAMATION_NAME}.zip"
EXPECTED_SHA256="c3408626159420e3096ff78825648787eb92e3e1250ecbae1ea096cfeb1fd782"

COMPILE_DEFINES=(
  -DSQLITE_ENABLE_FTS5
  -DSQLITE_ENABLE_JSON1
  -DSQLITE_ENABLE_COLUMN_METADATA
  -DSQLITE_THREADSAFE=1
  -DSQLITE_OMIT_LOAD_EXTENSION
  -DSQLITE_DQS=0
)

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "${SCRIPT_DIR}/.." && pwd)"

detect_rid() {
  local os arch
  os="$(uname -s)"
  arch="$(uname -m)"
  case "${os}" in
    Linux)
      case "${arch}" in
        x86_64|amd64) echo "linux-x64" ;;
        aarch64|arm64) echo "linux-arm64" ;;
        *) echo "Unsupported Linux architecture: ${arch}" >&2; exit 1 ;;
      esac
      ;;
    Darwin)
      case "${arch}" in
        arm64) echo "osx-arm64" ;;
        x86_64) echo "osx-x64" ;;
        *) echo "Unsupported macOS architecture: ${arch}" >&2; exit 1 ;;
      esac
      ;;
    *)
      echo "Unsupported OS for build-static-sqlite.sh: ${os}" >&2
      exit 1
      ;;
  esac
}

sha256_file() {
  local file="$1"
  if command -v sha256sum >/dev/null 2>&1; then
    sha256sum "$file" | awk '{print tolower($1)}'
  elif command -v shasum >/dev/null 2>&1; then
    shasum -a 256 "$file" | awk '{print tolower($1)}'
  else
    echo "Neither sha256sum nor shasum is available." >&2
    exit 1
  fi
}

RID=""
WORK_DIR=""
OUTPUT_PATH=""
FORCE=0

while [[ $# -gt 0 ]]; do
  case "$1" in
    --rid)
      RID="$2"
      shift 2
      ;;
    --work-dir)
      WORK_DIR="$2"
      shift 2
      ;;
    --output)
      OUTPUT_PATH="$2"
      shift 2
      ;;
    --force)
      FORCE=1
      shift
      ;;
    -h|--help)
      echo "Usage: $0 [--rid linux-x64|linux-arm64|osx-arm64|osx-x64] [--work-dir DIR] [--output PATH] [--force]"
      exit 0
      ;;
    *)
      echo "Unknown argument: $1" >&2
      exit 1
      ;;
  esac
done

if [[ -z "${RID}" ]]; then
  RID="$(detect_rid)"
fi

if [[ -z "${WORK_DIR}" ]]; then
  WORK_DIR="${REPO_ROOT}/.sqlite-build"
fi

if [[ -z "${OUTPUT_PATH}" ]]; then
  OUTPUT_PATH="${WORK_DIR}/${RID}/libe_sqlite3.a"
fi

OUTPUT_DIR="$(dirname "${OUTPUT_PATH}")"
BUILD_INFO_PATH="${OUTPUT_PATH}.buildinfo"
STUBS_SOURCE_FILE="${SCRIPT_DIR}/sqlite3_omit_load_ext_stubs.c"
if [[ ! -f "${STUBS_SOURCE_FILE}" ]]; then
  echo "Missing companion stubs file: ${STUBS_SOURCE_FILE}" >&2
  exit 1
fi
STUBS_HASH="$(sha256_file "${STUBS_SOURCE_FILE}")"
DEFINES_KEY="$(IFS=,; echo "${COMPILE_DEFINES[*]}")"
EXPECTED_BUILD_INFO="version=${SQLITE_VERSION};rid=${RID};sha256=${EXPECTED_SHA256};stubs=${STUBS_HASH};defines=${DEFINES_KEY}"

if [[ "${FORCE}" -eq 0 && -f "${OUTPUT_PATH}" && -f "${BUILD_INFO_PATH}" ]]; then
  if [[ "$(cat "${BUILD_INFO_PATH}")" == "${EXPECTED_BUILD_INFO}" ]]; then
    echo "Static SQLite ${SQLITE_VERSION} (${RID}) is already up to date: ${OUTPUT_PATH}"
    exit 0
  fi
fi

mkdir -p "${WORK_DIR}" "${OUTPUT_DIR}"

ZIP_PATH="${WORK_DIR}/${AMALGAMATION_NAME}.zip"
NEED_DOWNLOAD=1

if [[ -f "${ZIP_PATH}" ]]; then
  EXISTING_HASH="$(sha256_file "${ZIP_PATH}")"
  if [[ "${EXISTING_HASH}" == "${EXPECTED_SHA256}" ]]; then
    NEED_DOWNLOAD=0
    echo "Using verified cached archive: ${ZIP_PATH}"
  else
    echo "Cached archive checksum mismatch (${EXISTING_HASH} != ${EXPECTED_SHA256}); re-downloading." >&2
    rm -f "${ZIP_PATH}"
  fi
fi

if [[ "${NEED_DOWNLOAD}" -eq 1 ]]; then
  echo "Downloading SQLite ${SQLITE_VERSION} amalgamation from ${DOWNLOAD_URL} ..."
  curl -fsSL -o "${ZIP_PATH}" "${DOWNLOAD_URL}"
  ACTUAL_HASH="$(sha256_file "${ZIP_PATH}")"
  if [[ "${ACTUAL_HASH}" != "${EXPECTED_SHA256}" ]]; then
    rm -f "${ZIP_PATH}"
    echo "SHA-256 verification failed for ${ZIP_PATH}. Expected: ${EXPECTED_SHA256}, Actual: ${ACTUAL_HASH}" >&2
    exit 1
  fi
  echo "Verified SHA-256: ${ACTUAL_HASH}"
fi

EXTRACT_DIR="${WORK_DIR}/${AMALGAMATION_NAME}"
SOURCE_FILE="${EXTRACT_DIR}/sqlite3.c"

if [[ "${FORCE}" -eq 1 || ! -f "${SOURCE_FILE}" ]]; then
  rm -rf "${EXTRACT_DIR}"
  unzip -q -o "${ZIP_PATH}" -d "${WORK_DIR}"
fi

if [[ ! -f "${SOURCE_FILE}" ]]; then
  echo "Expected SQLite amalgamation source at '${SOURCE_FILE}' after extracting '${ZIP_PATH}'." >&2
  exit 1
fi

COMPILER="${CC:-}"
if [[ -z "${COMPILER}" ]]; then
  if command -v clang >/dev/null 2>&1; then
    COMPILER="clang"
  elif command -v cc >/dev/null 2>&1; then
    COMPILER="cc"
  elif command -v gcc >/dev/null 2>&1; then
    COMPILER="gcc"
  else
    echo "No C compiler (clang, cc, or gcc) found in PATH." >&2
    exit 1
  fi
fi

EXTRA_CFLAGS=()
case "${RID}" in
  osx-arm64)
    EXTRA_CFLAGS+=(-arch arm64 -mmacosx-version-min=14.0)
    ;;
  osx-x64)
    EXTRA_CFLAGS+=(-arch x86_64 -mmacosx-version-min=14.0)
    ;;
  linux-x64|linux-arm64)
    ;;
  *)
    echo "Unsupported RID for build-static-sqlite.sh: ${RID}" >&2
    exit 1
    ;;
esac

OBJ_PATH="${OUTPUT_DIR}/sqlite3.o"
STUBS_OBJ_PATH="${OUTPUT_DIR}/sqlite3_omit_load_ext_stubs.o"

echo "Compiling SQLite ${SQLITE_VERSION} (${RID}) with ${COMPILER}..."
"${COMPILER}" -c -O2 -fPIC -DNDEBUG -w \
  ${EXTRA_CFLAGS[@]+"${EXTRA_CFLAGS[@]}"} \
  "${COMPILE_DEFINES[@]}" \
  -o "${OBJ_PATH}" \
  "${SOURCE_FILE}"

"${COMPILER}" -c -O2 -fPIC -DNDEBUG -Wall -Wextra -Werror \
  ${EXTRA_CFLAGS[@]+"${EXTRA_CFLAGS[@]}"} \
  -I"${EXTRACT_DIR}" \
  -o "${STUBS_OBJ_PATH}" \
  "${STUBS_SOURCE_FILE}"

rm -f "${OUTPUT_PATH}"
ar rcs "${OUTPUT_PATH}" "${OBJ_PATH}" "${STUBS_OBJ_PATH}"

if [[ ! -s "${OUTPUT_PATH}" ]]; then
  echo "Static SQLite archive was not created or is empty: ${OUTPUT_PATH}" >&2
  exit 1
fi

printf '%s\n' "${EXPECTED_BUILD_INFO}" > "${BUILD_INFO_PATH}"
SIZE_BYTES="$(wc -c < "${OUTPUT_PATH}" | tr -d ' ')"
echo "Built static SQLite ${SQLITE_VERSION} (${RID}): ${OUTPUT_PATH} (${SIZE_BYTES} bytes)"
