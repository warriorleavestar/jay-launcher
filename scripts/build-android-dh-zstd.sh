#!/usr/bin/env bash
set -euo pipefail

# DH 2.4.x relocates the zstd-jni classes, so ordinary Maven Android binaries
# cannot satisfy its JNI methods. Keep the upstream release and the native
# library name paired so other versions can still use their own loader.
sdk="$1"
ndk="$2"
out="$3"
version=1.5.7-6
digest=ff3a5989d1e0f0b51aa3087e276080be97679d0ace64c6f9c195116a5fcd6d28
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
archive="$work/source.tar.gz"
curl --fail --silent --show-error --location --retry 3 \
  "https://codeload.github.com/luben/zstd-jni/tar.gz/refs/tags/v$version" -o "$archive"
if [[ "$(shasum -a 256 "$archive" | cut -d ' ' -f 1)" != "$digest" ]]; then
  echo 'zstd-jni source checksum mismatch' >&2
  exit 1
fi
tar -xzf "$archive" -C "$work"
source_dir="$work/zstd-jni-$version"
for file in "$source_dir"/src/main/native/jni_*.c; do
  sed -e 's/Java_com_github_luben_zstd_/Java_dhcomgithubluben_zstd_/g' \
      -e 's@com/github/luben/zstd/@dhcomgithubluben/zstd/@g' "$file" > "$file.tmp"
  mv "$file.tmp" "$file"
done
# Upstream's source archive omits the optional x86 assembly decoder.
cat >> "$source_dir/CMakeLists.txt" <<'CMAKE'

target_compile_definitions(zstd-jni-${NATIVE_VERSION} PRIVATE ZSTD_DISABLE_ASM)
set_target_properties(zstd-jni-${NATIVE_VERSION} PROPERTIES OUTPUT_NAME zstd-jni_dh-${NATIVE_VERSION})
CMAKE
cmake_dir="$sdk/cmake/3.22.1/bin"
lib="libzstd-jni_dh-$version.so"
for abi in arm64-v8a x86_64; do
  build="$work/$abi"
  "$cmake_dir/cmake" -S "$source_dir" -B "$build" -G Ninja \
    -DCMAKE_MAKE_PROGRAM="$cmake_dir/ninja" -DCMAKE_TOOLCHAIN_FILE="$ndk/build/cmake/android.toolchain.cmake" \
    -DANDROID_ABI="$abi" -DANDROID_PLATFORM=android-26 -DCMAKE_BUILD_TYPE=Release \
    -DCMAKE_DISABLE_FIND_PACKAGE_JNI=TRUE -DCMAKE_SHARED_LINKER_FLAGS_INIT="-Wl,-z,max-page-size=16384"
  "$cmake_dir/cmake" --build "$build" -j 4
  mkdir -p "$out/$abi"
  cp "$build/$lib" "$out/$abi/$lib"
done
mkdir -p "$out/dh-licenses"
cp "$source_dir/LICENSE" "$out/dh-licenses/zstd-jni.txt"
cp "$source_dir/src/main/native/LICENSE" "$out/dh-licenses/zstd.txt"
