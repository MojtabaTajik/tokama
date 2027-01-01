#!/usr/bin/env bash
# Builds extension/recognizer/tinyasr.wasm from the source of TinyASR at one commit, and prints its SHA-256.
#
# usage: build-recognizer.sh <empty work folder>
#
# Needs git, and rustup with the toolchain below and its target wasm32-unknown-unknown:
#   rustup toolchain install 1.101.0 --profile minimal --target wasm32-unknown-unknown
# The same commit and toolchain give the same bytes in any work folder. A change of either needs the new hash in
# extension/README.md and in ExtensionRecognizerTests.
set -euo pipefail
commit=82df8aaa266baacd80f54f80459028dd24e55b31
toolchain=1.101.0
work=$(cd "$1" && pwd)
out=$(git rev-parse --show-toplevel)/extension/recognizer

# Only the source: the repository also holds gigabytes of models.
git clone -q --filter=blob:none --no-checkout https://github.com/dkaraush/tinyasr "$work/tinyasr"
git -C "$work/tinyasr" sparse-checkout set --no-cone '/*' '!/*/' '/src/' '/web/wasm/'
git -C "$work/tinyasr" checkout -q "$commit"

# rustc itself, with paths relative to the checkout: Cargo hashes the folder's address into the code, so its bytes
# would differ from one folder to another. The flags are those of web/wasm/Cargo.toml's release profile.
cd "$work/tinyasr"
flags=(--edition 2024 --target wasm32-unknown-unknown -C target-feature=+simd128,+relaxed-simd -C opt-level=3
  -C codegen-units=1 -C panic=abort -C strip=debuginfo)
rustc "+$toolchain" "${flags[@]}" --crate-name tinyasr --crate-type rlib --cfg 'feature="std"' --cfg 'feature="c-api"' \
  -o "$work/libtinyasr.rlib" src/lib.rs
rustc "+$toolchain" "${flags[@]}" --crate-name tinyasr_web --crate-type cdylib -C lto=fat \
  --extern tinyasr="$work/libtinyasr.rlib" -o "$work/tinyasr.wasm" web/wasm/src/lib.rs

mkdir -p "$out"
cp "$work/tinyasr.wasm" "$out/tinyasr.wasm"
cp "$work/tinyasr/LICENSE" "$out/TinyASR-LICENSE.txt"
shasum -a 256 "$out/tinyasr.wasm"
