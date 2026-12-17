#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd -- "${SCRIPT_DIR}/../.." && pwd)"

APP_ID="io.github.gabors0.Playroom"
FLATHUB_REPO_URL="https://flathub.org/repo/flathub.flatpakrepo"

DO_INSTALL=0
BUNDLE_OUT=""
SKIP_PUBLISH=0
DRY_RUN=0

usage() {
    cat <<EOF
Usage: $(basename "$0") [OPTIONS]

Build, install, or bundle the Playroom Flatpak (${APP_ID}).

Options:
  --skip-publish        Reuse existing dist/flatpak/published-linux-x64 output
  --install             Install the built Flatpak to the current user (--user)
  --bundle <out.flatpak>
                        Export a single-file .flatpak bundle to <out.flatpak>
  --dry-run             Print planned commands without modifying anything
  -h, --help            Show this help message and exit

Examples:
  $(basename "$0") --install
  $(basename "$0") --bundle dist/playroom.flatpak
EOF
}

while [[ $# -gt 0 ]]; do
    case "$1" in
        --skip-publish)
            SKIP_PUBLISH=1
            shift
            ;;
        --install)
            DO_INSTALL=1
            shift
            ;;
        --bundle)
            if [[ $# -lt 2 || -z "$2" ]]; then
                echo "Error: --bundle requires an output .flatpak file path." >&2
                exit 1
            fi
            BUNDLE_OUT="$2"
            shift 2
            ;;
        --bundle=*)
            BUNDLE_OUT="${1#*=}"
            if [[ -z "${BUNDLE_OUT}" ]]; then
                echo "Error: --bundle requires a non-empty output .flatpak file path." >&2
                exit 1
            fi
            shift
            ;;
        --dry-run)
            DRY_RUN=1
            shift
            ;;
        -h|--help)
            usage
            exit 0
            ;;
        *)
            echo "Error: Unknown option: $1" >&2
            echo "Run '$(basename "$0") --help' for usage." >&2
            exit 1
            ;;
    esac
done

MANIFEST="${SCRIPT_DIR}/${APP_ID}.yml"
FLATPAK_WORK_DIR="${REPO_ROOT}/dist/flatpak"
PUBLISHED_DIR="${FLATPAK_WORK_DIR}/published-linux-x64"
STAGED_DIR="${FLATPAK_WORK_DIR}/staged-app"
BUILD_DIR="${FLATPAK_WORK_DIR}/build"
STATE_DIR="${FLATPAK_WORK_DIR}/state"
REPO_DIR="${FLATPAK_WORK_DIR}/repo"

run_cmd() {
    if [[ "${DRY_RUN}" -eq 1 ]]; then
        printf '[dry-run]'
        printf ' %q' "$@"
        printf '\n'
    else
        "$@"
    fi
}

if [[ "${DRY_RUN}" -eq 0 ]]; then
    for tool in flatpak-builder patchelf; do
        if ! command -v "${tool}" >/dev/null 2>&1; then
            echo "Error: '${tool}' not found in PATH." >&2
            exit 1
        fi
    done
    if [[ "${DO_INSTALL}" -eq 1 || -n "${BUNDLE_OUT}" ]]; then
        if ! command -v flatpak >/dev/null 2>&1; then
            echo "Error: 'flatpak' not found in PATH." >&2
            exit 1
        fi
    fi
fi

# 1. Publish self-contained linux-x64 output unless skipped.
if [[ "${SKIP_PUBLISH}" -eq 0 ]]; then
    run_cmd rm -rf "${PUBLISHED_DIR}"
    run_cmd dotnet publish "${REPO_ROOT}/playroom.csproj" \
        -c Release -r linux-x64 --self-contained true \
        -o "${PUBLISHED_DIR}" --disable-build-servers -warnaserror
fi

# 2. Stage published output + VLC 3 libraries/plugins.
run_cmd "${SCRIPT_DIR}/stage-flatpak-app.sh" "${PUBLISHED_DIR}" "${STAGED_DIR}"

# 3. Build Flatpak with flatpak-builder.
run_cmd mkdir -p "${FLATPAK_WORK_DIR}"
BUILDER_ARGS=(
    --user
    --force-clean
    --install-deps-from=flathub
    --default-branch=stable
    "--state-dir=${STATE_DIR}"
)

if [[ -n "${BUNDLE_OUT}" || "${DO_INSTALL}" -eq 0 ]]; then
    BUILDER_ARGS+=("--repo=${REPO_DIR}")
fi

if [[ "${DO_INSTALL}" -eq 1 ]]; then
    BUILDER_ARGS+=(--install)
fi

run_cmd flatpak-builder "${BUILDER_ARGS[@]}" "${BUILD_DIR}" "${MANIFEST}"

# 4. Export single-file .flatpak bundle if requested.
if [[ -n "${BUNDLE_OUT}" ]]; then
    BUNDLE_DIR="$(dirname -- "${BUNDLE_OUT}")"
    if [[ "${BUNDLE_DIR}" != "." ]]; then
        run_cmd mkdir -p "${BUNDLE_DIR}"
    fi
    run_cmd flatpak build-bundle \
        "--runtime-repo=${FLATHUB_REPO_URL}" \
        "${REPO_DIR}" \
        "${BUNDLE_OUT}" \
        "${APP_ID}" \
        stable
fi

echo ""
if [[ "${DRY_RUN}" -eq 1 ]]; then
    echo "Dry run complete. No files were modified."
else
    echo "Flatpak build complete (${APP_ID})."
fi
