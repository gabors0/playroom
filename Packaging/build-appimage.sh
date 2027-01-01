#!/usr/bin/env bash
# Wraps a published linux-x64 folder and this machine's VLC 3 into an AppImage.
# Run on Ubuntu 24.04 with libvlc5, vlc-plugin-base, vlc-plugin-video-output, patchelf and file installed.
# usage: build-appimage.sh <published-folder> <work-folder> <output.AppImage>
set -euo pipefail

published=$(realpath "$1")
mkdir -p "$2"
work=$(realpath "$2")
output=$(realpath -m "$3")
here=$(dirname "$(realpath "$0")")
system=/usr/lib/x86_64-linux-gnu
appdir=$work/AppDir
app=$appdir/app

fetch() { # url sha256 target
    curl -fsSL --retry 3 -o "$3" "https://github.com/AppImage/$1"
    echo "$2  $3" | sha256sum -c --quiet
}

rm -rf "$appdir"
mkdir -p "$app/vlc/plugins" "$app/vlc/lib"
cp -a "$published/." "$app/"
cp -L "$system/libvlc.so.5" "$system/libvlccore.so.9" "$app/"

# libvlccore looks for vlc/plugins next to itself, so no environment variables are needed
for kind in access audio_filter audio_mixer audio_output codec demux meta_engine misc packetizer \
            spu stream_filter text_renderer video_chroma video_filter; do
    if [ -d "$system/vlc/plugins/$kind" ]; then cp -rL "$system/vlc/plugins/$kind" "$app/vlc/plugins/"; fi
done
# the app draws video itself through memory callbacks
mkdir "$app/vlc/plugins/video_output"
cp -L "$system/vlc/plugins/video_output/libvmem_plugin.so" "$app/vlc/plugins/video_output/"

# these must come from the user's system: glibc, the C++ runtime, graphics, ALSA and fonts
host='^(ld-linux.*|lib(c|m|dl|rt|pthread|resolv|stdc\+\+|gcc_s|z|asound|fontconfig|freetype|expat|X11|X11-xcb|xcb|GL|EGL|GLX|GLdispatch|OpenGL|drm|gbm))\.so'
{ find "$app/vlc/plugins" -name '*.so' -print0 | xargs -0 ldd
  ldd "$app/libvlc.so.5" "$app/libvlccore.so.9" "$app/datachannel.so"; } > "$work/ldd.txt"
if grep 'not found' "$work/ldd.txt" | grep -v libvlccore; then echo 'Missing libraries' >&2; exit 1; fi
awk '$2 == "=>" && $3 ~ /^\// { print $1, $3 }' "$work/ldd.txt" | sort -u |
while read -r name path; do
    if [[ $name =~ $host || $name == libvlc.so.5 || $name == libvlccore.so.9 ]]; then continue; fi
    # OpenSSL sits beside the app, where .NET and the WebRTC library also look
    case $name in
        libssl.so.3|libcrypto.so.3) cp -L "$path" "$app/$name" ;;
        *) cp -L "$path" "$app/vlc/lib/$name" ;;
    esac
done

# rpaths keep the bundled libraries out of child processes such as yt-dlp
chmod -R u+w "$app"
patchelf --set-rpath '$ORIGIN:$ORIGIN/vlc/lib' "$app"/{libvlc.so.5,libvlccore.so.9,datachannel.so,libssl.so.3,libcrypto.so.3}
find "$app/vlc/lib" -type f -exec patchelf --set-rpath '$ORIGIN:$ORIGIN/../..' {} +
find "$app/vlc/plugins" -name '*.so' -exec patchelf --set-rpath '$ORIGIN/../../lib:$ORIGIN/../../..' {} +

cat > "$appdir/AppRun" <<'RUN'
#!/bin/sh
exec "$(dirname "$(readlink -f "$0")")/app/playroom" "$@"
RUN
chmod +x "$appdir/AppRun"
cp "$here/playroom.desktop" "$here/../Assets/playroom.png" "$appdir/"
ln -s playroom.png "$appdir/.DirIcon"

fetch appimagetool/releases/download/1.9.1/appimagetool-x86_64.AppImage \
    ed4ce84f0d9caff66f50bcca6ff6f35aae54ce8135408b3fa33abfc3cb384eb0 "$work/appimagetool"
fetch type2-runtime/releases/download/20251108/runtime-x86_64 \
    2fca8b443c92510f1483a883f60061ad09b46b978b2631c807cd873a47ec260d "$work/runtime"
chmod +x "$work/appimagetool"
ARCH=x86_64 APPIMAGE_EXTRACT_AND_RUN=1 "$work/appimagetool" --no-appstream \
    --runtime-file "$work/runtime" "$appdir" "$output"
