#!/usr/bin/env bash
set -euo pipefail

out=${1:?supply the Android native build directory}
tag=vv8m
base="https://github.com/MojoLauncher/lwjgl2-glfw/releases/download/$tag"
dir="$out/lwjgl2"
mkdir -p "$dir"
fetch() {
  local name=$1 url=$2 digest=$3
  if ! (cd "$dir" && printf '%s  %s\n' "$digest" "$name" | shasum -a 256 -c - >/dev/null 2>&1); then
    curl --fail --location --retry 3 "$url" --output "$dir/$name.part"
    (cd "$dir" && printf '%s  %s.part\n' "$digest" "$name" | shasum -a 256 -c -)
    mv "$dir/$name.part" "$dir/$name"
  fi
}
fetch lwjgl.jar "$base/lwjgl.jar" 8258d85e165e291aaea9c3888af9da516fa8c51135288d108b26503eab7b97b9
fetch lwjgl_util.jar "$base/lwjgl_util.jar" b179364eb59daafe022a9d836f84a3d7c3a561783bfb5af4fba5bc6ee17f870d
fetch LICENSE "https://raw.githubusercontent.com/MojoLauncher/lwjgl2-glfw/$tag/doc/LICENSE" 7007b7976073dd69906ee2701cb25ca3857c1ad72c356702194944bc07c87808
fetch lwjgl-native-arm64-v8a.jar "$base/lwjgl-native-arm64-v8a.jar" 93126ae6975f1850d25bf9a7c5d26012a12e40ada2b2c101e504f3e8187007a5
fetch lwjgl-native-x86_64.jar "$base/lwjgl-native-x86_64.jar" 4129e73bfb44415db29ef9ff9c4057db46cfceafec308c372a41db8bab72a55d
for abi in arm64-v8a x86_64; do
  mkdir -p "$out/$abi"
  unzip -p "$dir/lwjgl-native-$abi.jar" liblwjgl64.so > "$out/$abi/liblwjgl64.so"
done
