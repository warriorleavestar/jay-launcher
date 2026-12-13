#!/usr/bin/env bash
# Build the arm64 compatibility worker for the original VS 2.3.0-beta.10 engine.
# Its native physics binary is read from the player's installed mod at runtime.
set -euo pipefail
toolchain=$(cd "$1" && pwd)
out=$(mkdir -p "$2" && cd "$2" && pwd)
src=$(cd "$(dirname "$0")/../src/Amber.Android.Native/krunch" && pwd)
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
cd "$tmp"
fetch() {
    curl --fail --silent --show-error --location --retry 3 "$1" -o "$2"
    [[ $(shasum -a 256 "$2" | cut -d ' ' -f 1) == "$3" ]] || { echo "$2 checksum mismatch" >&2; exit 1; }
}
unpack_deb() {
    local archive=$1 destination=$2 member
    member=$("$toolchain/bin/llvm-ar" t "$archive" | awk '/^data\.tar\./ {print $1}')
    test -n "$member"
    mkdir -p "$destination"
    "$toolchain/bin/llvm-ar" p "$archive" "$member" > "$member"
    tar -xf "$member" -C "$destination"
}
deb=https://deb.debian.org/debian/pool/main/g/gcc-12
fetch https://github.com/adoptium/temurin17-binaries/releases/download/jdk-17.0.21.1%2B2/OpenJDK17U-jre_aarch64_linux_hotspot_17.0.21.1_2.tar.gz guest.tgz ed968eb2cde06ba38c3d957956cab7faced9181aaeebed4904f89e2e6efa8d11
fetch https://packages-cf.termux.dev/apt/termux-glibc/pool/stable/g/glibc/glibc_2.44_aarch64.deb glibc.deb 5392d254e84c436e96783bcb6ffffe429d6b24c7ad00490f23f06f66c4769fb6
fetch "$deb/libgcc-s1_12.2.0-14+deb12u1_arm64.deb" gcc.deb 576926b283613db80168ddf76380a3bd877602778cf0d226caa7bfbfa71eacf3
fetch "$deb/gcc-12-base_12.2.0-14+deb12u1_arm64.deb" gcc-notice.deb 674cf6cba6d432bd200c45fe866c1652c7a53523cc2e7a613e05bc4abf7b5440
fetch https://deb.debian.org/debian/pool/main/b/base-files/base-files_12.4+deb12u15_arm64.deb common-licenses.deb b1272fbdc197f7d5bd22c05b741a03840f8bec66ca68c8d797f567ff2c99d42d
fetch https://repo.maven.apache.org/maven2/org/joml/joml/1.10.5/joml-1.10.5.jar joml.jar cac9f22f83a7aa33eebda73c16ff5261e3cb4911b6bafcf4c79ea486099d0c9a
mkdir -p jre worker client "$out/arm64-v8a" "$out/krunch"
tar -xf guest.tgz -C jre --strip-components 1
unpack_deb glibc.deb glibc
unpack_deb gcc.deb gcc
unpack_deb gcc-notice.deb gcc
unpack_deb common-licenses.deb licenses
pkg=glibc/data/data/com.termux/files/usr/glibc
native="$out/arm64-v8a"
assets="$out/krunch"
# Package each executable in the APK's native library directory.
install -m 755 "$pkg/lib/ld-linux-aarch64.so.1" "$native/libguestloader.so"
install -m 755 "$pkg/lib/libc.so.6" "$native/libguestc.so"
install -m 755 "$pkg/lib/libm.so.6" "$native/libguestm.so"
install -m 755 "$pkg/lib/libdl.so.2" "$native/libguestlibdl.so"
install -m 755 "$pkg/lib/libpthread.so.0" "$native/libguestlibpthread.so"
install -m 755 "$pkg/lib/librt.so.1" "$native/libguestlibrt.so"
install -m 755 gcc/lib/aarch64-linux-gnu/libgcc_s.so.1 "$native/libguestgcc.so"
install -m 755 jre/bin/java "$native/libguestjava.so"
mkdir -p jre/legal/guest-glibc jre/legal/guest-libgcc
cp licenses/usr/share/common-licenses/{GPL-2,GPL-3,LGPL-2.1,LGPL-3} jre/legal/guest-glibc/
cp gcc/usr/share/doc/gcc-12-base/copyright jre/legal/guest-libgcc/
# Keep the asset CRC stable across clean builds so upgrading the APK can reuse the extracted JRE.
(
    cd jre
    export TZ=UTC
    find lib conf release legal NOTICE -exec touch -h -t 200001010000 {} +
    find lib conf release legal NOTICE \( -type f -o -type l \) | LC_ALL=C sort | zip -q -X ../guest.zip -@
)
python3 "$src/generate.py" gen
find gen/worker -name '*.java' >worker-sources
javac --release 17 -cp joml.jar -d worker "$src/Wire.java" "$src/Worker.java" @worker-sources
javac --release 17 -d client "$src/Wire.java" "$src/Bridge.java" "$src/RegistryBatch.java" "$src/RuntimeFiles.java" gen/client/Calls.java
javac --release 17 -cp client -d tests "$src/../../../tests/android-java/"{KrunchCacheTest,KrunchRegistryBatchTest}.java
java -cp "client:tests" nz.work.minecraft.jay.krunch.KrunchCacheTest "$PWD"
java -cp "client:tests" nz.work.minecraft.jay.krunch.KrunchRegistryBatchTest
jar cf worker.jar -C worker . -C "$src" abi.tsv
jar cf client.jar -C client . -C "$src" abi.tsv
"$toolchain/bin/aarch64-linux-android26-clang" -D_GNU_SOURCE -O2 -fPIC -shared -I"$src" -Igen \
    -Wl,-z,max-page-size=16384 gen/channel.c -ldl -o "$native/libjaykrunchbridge.so"
mv guest.zip worker.jar client.jar "$assets/"
