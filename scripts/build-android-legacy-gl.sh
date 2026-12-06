#!/usr/bin/env bash
set -euo pipefail
sdk=${1:?Android SDK path}
output=${2:?Android native output path}
ndk=${3:?Android NDK path}
cmake="$sdk/cmake/3.22.1/bin/cmake"
ninja="$sdk/cmake/3.22.1/bin/ninja"
revision=8b1a3da5d2331d0f88b70be25963182d46eed857
digest=1c13cd4064497e12b566fcdb235cf96baacd0e2c2b8f55947e857b17f3b84ac4
work=$(mktemp -d)
trap 'rm -r "$work"' EXIT
mkdir -p "$output"
archive="$output/gl4es-$revision.tar.gz"
if ! printf '%s  %s\n' "$digest" "$archive" | shasum -a 256 -c - >/dev/null 2>&1; then
    curl -fsSL --retry 3 "https://codeload.github.com/ptitSeb/gl4es/tar.gz/$revision" -o "$work/source.tar.gz"
    (cd "$work" && printf '%s  source.tar.gz\n' "$digest" | shasum -a 256 -c -)
    mv "$work/source.tar.gz" "$archive"
fi
for abi in arm64-v8a x86_64; do
    source_dir="$work/$abi"
    mkdir -p "$source_dir" "$output/legacy-gl/$abi"
    tar -xzf "$archive" --strip-components=1 -C "$source_dir"
    # The standalone EGL wrapper references the GLX resolver on X11 builds.
    # Android's NOX11 library exports the same resolver as gl4es_GetProcAddress.
    printf '\nset_source_files_properties(egl/lookup.c PROPERTIES COMPILE_DEFINITIONS "gl4es_glXGetProcAddress=gl4es_GetProcAddress")\n' >> "$source_dir/src/CMakeLists.txt"
    "$cmake" -S "$source_dir" -B "$source_dir/build" -G Ninja \
        -DCMAKE_MAKE_PROGRAM="$ninja" -DCMAKE_TOOLCHAIN_FILE="$ndk/build/cmake/android.toolchain.cmake" \
        -DANDROID_ABI="$abi" -DANDROID_PLATFORM=26 -DCMAKE_BUILD_TYPE=Release \
        -DNOX11=ON -DEGL_WRAPPER=ON -DUSE_ANDROID_LOG=ON -DANDROID_SUPPORT_FLEXIBLE_PAGE_SIZES=ON
    "$cmake" --build "$source_dir/build" --parallel 4
    cp "$source_dir/lib/libGL.so.1" "$source_dir/lib/libEGL.so.1" "$output/legacy-gl/$abi/"
    cp "$source_dir/LICENSE" "$output/legacy-gl/LICENSE"
done
