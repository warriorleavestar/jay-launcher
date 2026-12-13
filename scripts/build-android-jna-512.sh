#!/usr/bin/env bash
# The 1.20.1 JNA jar needs dispatch ABI 6. Its Android x86_64 AAR predates 16 KiB pages.
set -euo pipefail
ndk=$(cd "$1" && pwd)
out=$(mkdir -p "$2" && cd "$2" && pwd)
case $(uname -s) in
  Darwin) host=darwin-x86_64 ;;
  Linux) host=linux-x86_64 ;;
  *) exit 2 ;;
esac
tools="$ndk/toolchains/llvm/prebuilt/$host/bin"
make="$ndk/prebuilt/$host/bin/make"
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
cd "$work"
work=$(pwd -P)
get() {
    curl --fail --silent --show-error --location --retry 3 "$1" -o "$2"
    [[ $(shasum -a 256 "$2" | cut -d ' ' -f1) == "$3" ]] || { echo "Invalid checksum for $2" >&2; exit 1; }
}

jna=https://raw.githubusercontent.com/java-native-access/jna/3705b849892aa3c37e5608e640eff19047811a5c
get "$jna/native/dispatch.c" dispatch.c 6c823dbaeadcdbf2ec16262255b4f94f014d855751276f957c4a2b7847574ff2
get "$jna/native/dispatch.h" dispatch.h a5b1fe67f1bd6ab411e31a5e0c109c8079cfc299fee38735d59b1b52ed6e773a
get "$jna/native/callback.c" callback.c c93c162e02b5eb7694cd6f45930d28b187f4fafdbee86dda63d0b8a73abfab77
get "$jna/native/protect.h" protect.h 5b5ddb946cd9a1331aabc64fb56e02b608fc0ec88e7f5ab82bf1b8440f482451
get "$jna/LICENSE" JNA-LICENSE.txt 521bb271ac56e0e29a1b1b688b94af17d00d378fc8e63478d8c8b2a7c4a229d0
get https://repo.maven.apache.org/maven2/net/java/dev/jna/jna/5.12.1/jna-5.12.1-sources.jar sources.jar 28f933201a478ff5882fb151cc2a79db68d961934f1d73d35ab8991bf0ed188a
get https://github.com/libffi/libffi/releases/download/v3.5.2/libffi-3.5.2.tar.gz libffi.tar.gz f3a3082a23b37c293a4fcd1053147b371f2ff91fa7ea1b2a52e335676bac82dc
tar -xzf libffi.tar.gz
unzip -q sources.jar -d src
mkdir classes headers
javac --release 8 -sourcepath src -d classes -h headers src/com/sun/jna/{Function,Native}.java

for abi in arm64-v8a x86_64; do
    case "$abi" in arm64-v8a) triple=aarch64-linux-android ;; x86_64) triple=x86_64-linux-android ;; esac
    cc="$tools/${triple}26-clang"
    mkdir -p "$out/$abi" "$work/build-$abi"
    cd "$work/build-$abi"
    CC="$cc" CXX="$tools/${triple}26-clang++" MAKE="$make" AR="$tools/llvm-ar" RANLIB="$tools/llvm-ranlib" \
        STRIP="$tools/llvm-strip" NM="$tools/llvm-nm" OBJDUMP="$tools/llvm-objdump" \
        "$work/libffi-3.5.2/configure" --host="$triple" --disable-shared --enable-static --with-pic \
        --disable-docs --disable-dependency-tracking --disable-exec-static-tramp
    "$make" -j"${JAY_BUILD_JOBS:-4}"
    "$cc" -shared -fPIC -O2 -DNO_JAWT -DNO_WEAK_GLOBALS -DJNA_JNI_VERSION='"6.1.4"' \
        -DCHECKSUM='"147a998f0cbc89681a1ae6c0dd121629"' -I"$work/headers" -Iinclude \
        "$work/dispatch.c" "$work/callback.c" .libs/libffi.a -ldl -lm -llog \
        -Wl,--exclude-libs,ALL -Wl,-z,max-page-size=16384 -o "$out/$abi/libjayjna512.so"
done
mkdir -p "$out/licenses"
cp "$work/JNA-LICENSE.txt" "$out/licenses/JNA-5.12.1.txt"
cp "$work/libffi-3.5.2/LICENSE" "$out/licenses/JNA-libffi.txt"
