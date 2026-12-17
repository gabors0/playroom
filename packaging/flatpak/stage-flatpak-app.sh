#!/usr/bin/env bash
# Stages a self-contained linux-x64 publish directory together with host VLC 3
# libraries and plugins (plus non-runtime shared library dependencies) for
# packaging inside the org.freedesktop.Platform//26.08 Flatpak runtime.
#
# Usage: stage-flatpak-app.sh <published-linux-x64-dir> <staged-app-dir>
set -euo pipefail

if [[ $# -ne 2 ]]; then
    echo "Usage: $(basename "$0") <published-linux-x64-dir> <staged-app-dir>" >&2
    exit 1
fi

published="$(realpath "$1")"
staged="$(realpath -m "$2")"

if [[ ! -x "${published}/playroom" ]]; then
    echo "Error: Expected published binary at '${published}/playroom'." >&2
    exit 1
fi

if ! command -v patchelf >/dev/null 2>&1; then
    echo "Error: 'patchelf' is required to isolate bundled VLC library rpaths." >&2
    exit 1
fi

# Detect system VLC library directory (Debian/Ubuntu multiarch or Fedora lib64).
vlc_libdir=""
for candidate in /usr/lib/x86_64-linux-gnu /usr/lib64 /usr/lib; do
    if [[ -e "${candidate}/libvlc.so.5" && -e "${candidate}/libvlccore.so.9" && -d "${candidate}/vlc/plugins" ]]; then
        vlc_libdir="${candidate}"
        break
    fi
done

if [[ -z "${vlc_libdir}" ]]; then
    echo "Error: Could not locate VLC 3 (libvlc.so.5, libvlccore.so.9, vlc/plugins)." >&2
    exit 1
fi

echo "Staging Playroom from ${published} with VLC 3 from ${vlc_libdir} -> ${staged}"

rm -rf "${staged}"
mkdir -p "${staged}/vlc/plugins" "${staged}/vlc/lib"
cp -a "${published}/." "${staged}/"
cp -L "${vlc_libdir}/libvlc.so.5" "${vlc_libdir}/libvlccore.so.9" "${staged}/"

# Copy playback plugins needed by Playroom (no GUI/Qt plugins).
for kind in access audio_filter audio_mixer audio_output codec demux meta_engine misc packetizer \
            spu stream_filter text_renderer video_chroma video_filter; do
    if [[ -d "${vlc_libdir}/vlc/plugins/${kind}" ]]; then
        cp -rL "${vlc_libdir}/vlc/plugins/${kind}" "${staged}/vlc/plugins/"
    fi
done

# Playroom renders video frames itself through LibVLC memory callbacks (vmem).
if [[ ! -e "${vlc_libdir}/vlc/plugins/video_output/libvmem_plugin.so" ]]; then
    echo "Error: Missing libvmem_plugin.so under ${vlc_libdir}/vlc/plugins/video_output." >&2
    exit 1
fi
mkdir -p "${staged}/vlc/plugins/video_output"
cp -L "${vlc_libdir}/vlc/plugins/video_output/libvmem_plugin.so" "${staged}/vlc/plugins/video_output/"

# Libraries already provided by org.freedesktop.Platform//26.08.
# Everything else VLC plugins depend on is bundled under vlc/lib/ so there are
# no host-vs-runtime SONAME mismatches.
runtime_libs='^(ld-linux.*|lib(c|m|dl|rt|pthread|resolv|stdc\+\+|gcc_s|z|asound|pulse|pulse-simple|pulse-mainloop-glib|fontconfig|freetype|expat|X11|X11-xcb|xcb|GL|EGL|GLX|GLdispatch|OpenGL|drm|gbm|ssl|crypto|dbus-1|glib-2\.0|gobject-2\.0|gio-2\.0|gmodule-2\.0|wayland-client|wayland-egl|wayland-cursor|xkbcommon|ICE|SM))\.so'

ldd_out="$(mktemp)"
trap 'rm -f "${ldd_out}"' EXIT

{
    find "${staged}/vlc/plugins" -name '*.so' -print0 | xargs -0 ldd
    ldd "${staged}/libvlc.so.5" "${staged}/libvlccore.so.9" "${staged}/datachannel.so"
} > "${ldd_out}"

if grep 'not found' "${ldd_out}" | grep -v 'libvlccore'; then
    echo "Error: Missing shared libraries while staging VLC." >&2
    exit 1
fi

awk '$2 == "=>" && $3 ~ /^\// { print $1, $3 }' "${ldd_out}" | sort -u |
while read -r name path; do
    if [[ "${name}" =~ ${runtime_libs} || "${name}" == "libvlc.so.5" || "${name}" == "libvlccore.so.9" ]]; then
        continue
    fi
    cp -L "${path}" "${staged}/vlc/lib/${name}"
done

# Isolate bundled library resolution with $ORIGIN rpaths so child processes
# (yt-dlp, deno, ffmpeg) are never affected by LD_LIBRARY_PATH.
chmod -R u+w "${staged}"
patchelf --set-rpath '$ORIGIN:$ORIGIN/vlc/lib' \
    "${staged}/libvlc.so.5" "${staged}/libvlccore.so.9" "${staged}/datachannel.so"
find "${staged}/vlc/lib" -maxdepth 1 -type f -exec patchelf --set-rpath '$ORIGIN:$ORIGIN/../..' {} +
find "${staged}/vlc/plugins" -name '*.so' -exec patchelf --set-rpath '$ORIGIN/../../lib:$ORIGIN/../../..' {} +

chmod 755 "${staged}/playroom"
echo "Staged Playroom app at ${staged} ($(du -sh "${staged}" | cut -f1))"
