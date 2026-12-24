#!/usr/bin/env bash
set -euo pipefail

# Verifies a published standalone Vellum Unix binary (and optional release archive):
#   - Zero loose native SQLite dynamic libraries in the publish directory
#   - Strictly one executable ('vellum') in the publish dir / release archive
#   - Functional smoke checks in an isolated temporary Library Directory:
#     --version, doctor --json (healthy + FTS5 + static SQLite 3.55.0),
#     completions, temp-dir catalog import + FTS5/diacritic/DOI search.

BINARY_PATH=""
EXPECTED_VERSION=""
PUBLISH_DIR=""
ARCHIVE_PATH=""

while [[ $# -gt 0 ]]; do
  case "$1" in
    --binary)
      BINARY_PATH="$2"
      shift 2
      ;;
    --expected-version)
      EXPECTED_VERSION="$2"
      shift 2
      ;;
    --publish-dir)
      PUBLISH_DIR="$2"
      shift 2
      ;;
    --archive)
      ARCHIVE_PATH="$2"
      shift 2
      ;;
    *)
      echo "Unknown argument: $1" >&2
      exit 2
      ;;
  esac
done

if [[ -z "${BINARY_PATH}" || ! -x "${BINARY_PATH}" ]]; then
  echo "ERROR: Executable binary not found at '${BINARY_PATH}'." >&2
  exit 1
fi

if [[ -n "${PUBLISH_DIR}" ]]; then
  if find "${PUBLISH_DIR}" -type f \( -iname '*sqlite3*.dll' -o -iname '*sqlite3*.so*' -o -iname '*sqlite3*.dylib' \) | grep -q .; then
    echo "ERROR: Found loose native SQLite dynamic libraries in '${PUBLISH_DIR}'." >&2
    find "${PUBLISH_DIR}" -type f \( -iname '*sqlite3*.dll' -o -iname '*sqlite3*.so*' -o -iname '*sqlite3*.dylib' \) >&2
    exit 1
  fi

  FILE_LIST="$(find "${PUBLISH_DIR}" -type f -exec basename {} \;)"
  FILE_COUNT="$(printf '%s\n' "${FILE_LIST}" | sed '/^$/d' | wc -l | tr -d ' ')"
  if [[ "${FILE_COUNT}" -ne 1 || "${FILE_LIST}" != "vellum" ]]; then
    echo "ERROR: Expected strictly one file ('vellum') in '${PUBLISH_DIR}', found (${FILE_COUNT}): ${FILE_LIST}" >&2
    exit 1
  fi
fi

if [[ -n "${ARCHIVE_PATH}" ]]; then
  ENTRIES="$(tar -tzf "${ARCHIVE_PATH}" | sed 's|^\./||' | sed '/^$/d')"
  ENTRY_COUNT="$(printf '%s\n' "${ENTRIES}" | wc -l | tr -d ' ')"
  if [[ "${ENTRY_COUNT}" -ne 1 || "${ENTRIES}" != "vellum" ]]; then
    echo "ERROR: Expected release archive '${ARCHIVE_PATH}' to contain strictly 'vellum', found: ${ENTRIES}" >&2
    exit 1
  fi
fi

TMP_DIR="$(mktemp -d)"
cleanup() {
  rm -rf "${TMP_DIR}"
}
trap cleanup EXIT INT TERM

DATA_DIR="${TMP_DIR}/library"

echo "[smoke] Checking --version..."
VERSION_OUT="$("${BINARY_PATH}" --version | head -n 1 | tr -d '\r')"
if [[ -z "${VERSION_OUT}" ]]; then
  echo "ERROR: --version produced empty output." >&2
  exit 1
fi
if [[ -n "${EXPECTED_VERSION}" && "${VERSION_OUT}" != "${EXPECTED_VERSION}" ]]; then
  echo "ERROR: Expected --version '${EXPECTED_VERSION}', got '${VERSION_OUT}'." >&2
  exit 1
fi
echo "[smoke] Version OK: ${VERSION_OUT}"

echo "[smoke] Checking doctor --json..."
DOCTOR_JSON="$("${BINARY_PATH}" doctor --data-dir "${DATA_DIR}" --json)"
printf '%s\n' "${DOCTOR_JSON}" | grep -q '"healthy"[[:space:]]*:[[:space:]]*true'
printf '%s\n' "${DOCTOR_JSON}" | grep -q '"fts5_available"[[:space:]]*:[[:space:]]*true'
printf '%s\n' "${DOCTOR_JSON}" | grep -q '"sqlite_version"[[:space:]]*:[[:space:]]*"3.55.0"'
echo "[smoke] Doctor OK: SQLite 3.55.0 FTS5"

echo "[smoke] Checking completions..."
for sh_name in bash zsh fish pwsh; do
  COMP_OUT="$("${BINARY_PATH}" completions "${sh_name}")"
  if [[ -z "${COMP_OUT}" ]]; then
    echo "ERROR: completions ${sh_name} produced empty output." >&2
    exit 1
  fi
done
echo "[smoke] Completions OK"

echo "[smoke] Checking temp-dir catalog import + search..."
FIXTURE_PATH="${TMP_DIR}/works.jsonl"
cat > "${FIXTURE_PATH}" <<'EOF'
{"id":"w1","title":"The Art of Computer Programming","authors":"Donald E. Knuth","year":1968,"doi":"10.1000/vellum-smoke-1"}
{"id":"w2","title":"Résumés of Distributed Indexing","authors":"Ada Lovelace","year":2024,"doi":"10.1000/vellum-smoke-2"}
EOF

IMPORT_JSON="$("${BINARY_PATH}" catalog import "${FIXTURE_PATH}" --name smoke --data-dir "${DATA_DIR}" --json)"
printf '%s\n' "${IMPORT_JSON}" | grep -q '"works_imported"[[:space:]]*:[[:space:]]*2'

SEARCH_JSON="$("${BINARY_PATH}" search "knuth" --catalog smoke --data-dir "${DATA_DIR}" --json)"
printf '%s\n' "${SEARCH_JSON}" | grep -q '"10.1000/vellum-smoke-1"'

DIACRITIC_JSON="$("${BINARY_PATH}" search "resumes" --catalog smoke --data-dir "${DATA_DIR}" --json)"
printf '%s\n' "${DIACRITIC_JSON}" | grep -q '"10.1000/vellum-smoke-2"'

DOI_JSON="$("${BINARY_PATH}" search "10.1000/vellum-smoke-1" --catalog smoke --data-dir "${DATA_DIR}" --json)"
printf '%s\n' "${DOI_JSON}" | grep -q '"The Art of Computer Programming"'

echo "[smoke] All release binary smoke checks PASSED."
