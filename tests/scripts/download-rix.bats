#!/usr/bin/env bats
# Unit tests for .github/actions/download-rix/download-rix.sh. They source the script (which
# guards its main entry point) and exercise the pure OS/asset-resolution functions with stubbed
# uname output and a canned releases-API payload — no network, no real download.

setup() {
  source "${BATS_TEST_DIRNAME}/../../.github/actions/download-rix/download-rix.sh"

  # A realistic /releases/latest payload covering every published RID.
  RELEASE_JSON='{"assets":[
    {"browser_download_url":"https://github.com/Tim-Pohlmann/rix/releases/download/v1.2.0/rix-1.2.0-linux-x64.tar.gz"},
    {"browser_download_url":"https://github.com/Tim-Pohlmann/rix/releases/download/v1.2.0/rix-1.2.0-linux-arm64.tar.gz"},
    {"browser_download_url":"https://github.com/Tim-Pohlmann/rix/releases/download/v1.2.0/rix-1.2.0-osx-x64.tar.gz"},
    {"browser_download_url":"https://github.com/Tim-Pohlmann/rix/releases/download/v1.2.0/rix-1.2.0-osx-arm64.tar.gz"},
    {"browser_download_url":"https://github.com/Tim-Pohlmann/rix/releases/download/v1.2.0/rix-1.2.0-win-x64.zip"}
  ]}'
}

# --- rix_detect_target: platform -> "<rid> <ext>" ---

@test "detect: linux x86_64 -> linux-x64 tar.gz" {
  RIX_UNAME_S=Linux RIX_UNAME_M=x86_64 run rix_detect_target
  [ "$status" -eq 0 ]
  [ "$output" = "linux-x64 tar.gz" ]
}

@test "detect: linux aarch64 -> linux-arm64 tar.gz" {
  RIX_UNAME_S=Linux RIX_UNAME_M=aarch64 run rix_detect_target
  [ "$status" -eq 0 ]
  [ "$output" = "linux-arm64 tar.gz" ]
}

@test "detect: macOS arm64 -> osx-arm64 tar.gz" {
  RIX_UNAME_S=Darwin RIX_UNAME_M=arm64 run rix_detect_target
  [ "$status" -eq 0 ]
  [ "$output" = "osx-arm64 tar.gz" ]
}

@test "detect: Windows (MINGW) x86_64 -> win-x64 zip" {
  RIX_UNAME_S=MINGW64_NT-10.0 RIX_UNAME_M=x86_64 run rix_detect_target
  [ "$status" -eq 0 ]
  [ "$output" = "win-x64 zip" ]
}

@test "detect: unsupported OS fails with a message" {
  RIX_UNAME_S=Plan9 RIX_UNAME_M=x86_64 run rix_detect_target
  [ "$status" -ne 0 ]
  [[ "$output" == *"Unsupported OS: Plan9"* ]]
}

@test "detect: unsupported arch fails with a message" {
  RIX_UNAME_S=Linux RIX_UNAME_M=riscv64 run rix_detect_target
  [ "$status" -ne 0 ]
  [[ "$output" == *"Unsupported architecture: riscv64"* ]]
}

# --- rix_asset_url: pick the matching asset, and only that one ---

@test "asset: linux-x64 selects exactly the linux-x64 tarball" {
  run bash -c "printf '%s' '$RELEASE_JSON' | { source '${BATS_TEST_DIRNAME}/../../.github/actions/download-rix/download-rix.sh'; rix_asset_url linux-x64 tar.gz; }"
  [ "$status" -eq 0 ]
  [ "$output" = "https://github.com/Tim-Pohlmann/rix/releases/download/v1.2.0/rix-1.2.0-linux-x64.tar.gz" ]
}

@test "asset: linux-x64 does not match linux-arm64" {
  run bash -c "printf '%s' '$RELEASE_JSON' | { source '${BATS_TEST_DIRNAME}/../../.github/actions/download-rix/download-rix.sh'; rix_asset_url linux-x64 tar.gz; }"
  [[ "$output" != *"arm64"* ]]
}

@test "asset: win-x64 selects the zip" {
  run bash -c "printf '%s' '$RELEASE_JSON' | { source '${BATS_TEST_DIRNAME}/../../.github/actions/download-rix/download-rix.sh'; rix_asset_url win-x64 zip; }"
  [ "$status" -eq 0 ]
  [ "$output" = "https://github.com/Tim-Pohlmann/rix/releases/download/v1.2.0/rix-1.2.0-win-x64.zip" ]
}

@test "asset: a RID with no published asset (win-arm64) yields nothing" {
  run bash -c "printf '%s' '$RELEASE_JSON' | { source '${BATS_TEST_DIRNAME}/../../.github/actions/download-rix/download-rix.sh'; rix_asset_url win-arm64 zip; }"
  [ "$status" -eq 0 ]
  [ -z "$output" ]
}

# --- rix_verify_checksum: archive integrity against a sha256sum-style sidecar ---

@test "checksum: a matching digest passes" {
  local f="$BATS_TEST_TMPDIR/archive.tar.gz"
  printf 'rix-archive-contents' > "$f"
  local line; line="$(rix_sha256 "$f")  archive.tar.gz"
  run rix_verify_checksum "$f" "$line"
  [ "$status" -eq 0 ]
}

@test "checksum: a wrong digest fails with a message" {
  local f="$BATS_TEST_TMPDIR/archive.tar.gz"
  printf 'rix-archive-contents' > "$f"
  run rix_verify_checksum "$f" "0000000000000000000000000000000000000000000000000000000000000000  archive.tar.gz"
  [ "$status" -ne 0 ]
  [[ "$output" == *"Checksum mismatch"* ]]
}

@test "checksum: no SHA-256 tool fails clearly instead of a bogus mismatch" {
  local f="$BATS_TEST_TMPDIR/archive.tar.gz"
  printf 'rix-archive-contents' > "$f"
  # Empty PATH removes sha256sum and shasum while shell builtins (command, printf) still work.
  PATH= run rix_sha256 "$f"
  [ "$status" -ne 0 ]
  [[ "$output" == *"No SHA-256 tool found"* ]]
}

@test "checksum: a hashing failure propagates, not a bogus mismatch" {
  local f="$BATS_TEST_TMPDIR/archive.tar.gz"
  printf 'rix-archive-contents' > "$f"
  # No SHA-256 tool on PATH: verification must surface the real error, not "Checksum mismatch".
  PATH= run rix_verify_checksum "$f" "deadbeef  archive.tar.gz"
  [ "$status" -ne 0 ]
  [[ "$output" == *"No SHA-256 tool found"* ]]
  [[ "$output" != *"Checksum mismatch"* ]]
}

@test "checksum: an empty sidecar fails rather than passing vacuously" {
  local f="$BATS_TEST_TMPDIR/archive.tar.gz"
  printf 'rix-archive-contents' > "$f"
  run rix_verify_checksum "$f" ""
  [ "$status" -ne 0 ]
}

@test "asset: a sibling .sig asset does not produce a truncated match" {
  local json='{"assets":[
    {"browser_download_url":"https://github.com/Tim-Pohlmann/rix/releases/download/v1.2.0/rix-1.2.0-linux-x64.tar.gz.sig"},
    {"browser_download_url":"https://github.com/Tim-Pohlmann/rix/releases/download/v1.2.0/rix-1.2.0-linux-x64.tar.gz"}
  ]}'
  run bash -c "printf '%s' '$json' | { source '${BATS_TEST_DIRNAME}/../../.github/actions/download-rix/download-rix.sh'; rix_asset_url linux-x64 tar.gz; }"
  [ "$status" -eq 0 ]
  [ "$output" = "https://github.com/Tim-Pohlmann/rix/releases/download/v1.2.0/rix-1.2.0-linux-x64.tar.gz" ]
}

# --- edge: the build of this checkout's own commit, out of a release holding several ---

@test "asset: a name selects that edge build among several" {
  local a=1111111111111111111111111111111111111111 b=2222222222222222222222222222222222222222
  local json='{"assets":[
    {"browser_download_url":"https://github.com/Tim-Pohlmann/rix/releases/download/edge/rix-'$a'-linux-x64.tar.gz"},
    {"browser_download_url":"https://github.com/Tim-Pohlmann/rix/releases/download/edge/rix-'$b'-linux-x64.tar.gz"},
    {"browser_download_url":"https://github.com/Tim-Pohlmann/rix/releases/download/edge/rix-'$b'-osx-arm64.tar.gz"}
  ]}'
  run bash -c "printf '%s' '$json' | { source '${BATS_TEST_DIRNAME}/../../.github/actions/download-rix/download-rix.sh'; rix_asset_url linux-x64 tar.gz $b; }"
  [ "$status" -eq 0 ]
  [ "$output" = "https://github.com/Tim-Pohlmann/rix/releases/download/edge/rix-$b-linux-x64.tar.gz" ]
}

@test "asset: a name with no build for this RID yields nothing, not another commit's" {
  local a=1111111111111111111111111111111111111111 b=2222222222222222222222222222222222222222
  local json='{"assets":[
    {"browser_download_url":"https://github.com/Tim-Pohlmann/rix/releases/download/edge/rix-'$a'-linux-x64.tar.gz"}
  ]}'
  run bash -c "printf '%s' '$json' | { source '${BATS_TEST_DIRNAME}/../../.github/actions/download-rix/download-rix.sh'; rix_asset_url linux-x64 tar.gz $b; }"
  [ "$status" -eq 0 ]
  [ -z "$output" ]
}

@test "edge commit: echoes the HEAD of the checkout holding the directory" {
  local repo="$BATS_TEST_TMPDIR/repo"
  mkdir -p "$repo/.github/actions/download-rix"
  git -C "$repo" init -q
  git -C "$repo" -c user.name=t -c user.email=t@t commit -q --allow-empty -m init
  run rix_edge_commit "$repo/.github/actions/download-rix"
  [ "$status" -eq 0 ]
  [ "$output" = "$(git -C "$repo" rev-parse HEAD)" ]
}

@test "edge commit: outside a git checkout fails with a message" {
  local dir="$BATS_TEST_TMPDIR/plain"
  mkdir -p "$dir"
  GIT_CEILING_DIRECTORIES="$BATS_TEST_TMPDIR" run rix_edge_commit "$dir"
  [ "$status" -ne 0 ]
  [[ "$output" == *"needs download-rix to run from a git checkout"* ]]
}

@test "edge: a release with no build of this commit fails and names the @edge ref" {
  # The script sits in this repo's checkout, whose HEAD has no asset in the canned payload.
  RIX_RELEASE_JSON="$RELEASE_JSON" RIX_UNAME_S=Linux RIX_UNAME_M=x86_64 run rix_main edge
  [ "$status" -ne 0 ]
  [[ "$output" == *"No edge build of $(git -C "$BATS_TEST_DIRNAME" rev-parse HEAD) for linux-x64"* ]]
  [[ "$output" == *"@edge"* ]]
}
