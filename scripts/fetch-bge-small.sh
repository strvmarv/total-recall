#!/bin/sh
# Fetch the bge-small-en-v1.5 fp32 ONNX model + tokenizer.json into <dest-dir>
# (default: models/bge-small-en-v1.5). Pins an immutable HuggingFace revision and
# SHA256-verifies model.onnx and tokenizer.json so the bytes are byte-identical to the
# eval-validated model. The 133 MB fp32 model is fetched (not committed) — over GitHub's
# 100 MB limit.
#
# The directory is checked first, so a run on a restored CI cache, or a rerun, downloads
# nothing: a file that already passes its SHA256 is left alone, and only a missing or wrong
# one is fetched again. Anything in <dest-dir> except the regular files model.onnx and
# tokenizer.json (and .verified, which the engine writes next to them, and .DS_Store) stops
# the script before any download: the whole directory is packed into the npm package and the
# release archives, so nothing unverified may sit in it. A download goes to a temporary file
# outside <dest-dir> and is moved in only after it passes its SHA256.
#
# curl retries a 429, 408 or a transient 5xx (500, 502, 503, 504) with a growing delay
# (1, 2, 4 ... 64 s, 127 s in all) and obeys Retry-After.
#
# Usage: scripts/fetch-bge-small.sh [dest-dir]
set -eu

DEST="${1:-models/bge-small-en-v1.5}"
REV="5c38ec7c405ec4b44b94cc5a9bb96e735b38267a"
BASE="https://huggingface.co/BAAI/bge-small-en-v1.5/resolve/${REV}"
MODEL_SHA="828e1496d7fabb79cfa4dcd84fa38625c0d3d21da474a00f08db0f559940cf35"
TOKENIZER_SHA="d241a60d5e8f04cc1b2b3e9ef7a4921b27bf526d9f6050ab90f9267a1f9e5c66"

# Portable SHA-256 check (macOS runner has shasum, not sha256sum).
verify() {  # $1=expected-hex  $2=path
    if command -v sha256sum >/dev/null 2>&1; then
        echo "$1  $2" | sha256sum -c -
    else
        echo "$1  $2" | shasum -a 256 -c -
    fi
}

fail() {  # $1=message
    echo "fetch-bge-small: $1" >&2
    exit 1
}

# 1. Refuse anything in the directory that is not one of the expected regular files.
if [ -e "$DEST" ] || [ -L "$DEST" ]; then
    [ -d "$DEST" ] || fail "$DEST exists and is not a directory: remove it and run again"
    # The trailing slash makes find look inside a directory that is itself a symlink.
    entries=$(find "${DEST%/}/" -mindepth 1 -maxdepth 1)
    while IFS= read -r entry; do
        [ -n "$entry" ] || continue
        case "${entry##*/}" in
            model.onnx | tokenizer.json | .verified | .DS_Store)
                if [ -L "$entry" ] || [ ! -f "$entry" ]; then
                    fail "$entry is not a regular file: remove it (or the whole $DEST) and run again"
                fi
                ;;
            *)
                fail "unexpected entry $entry: remove it (or the whole $DEST) and run again"
                ;;
        esac
    done <<EOF
$entries
EOF
fi

# 2. Fetch only what does not already pass its checksum.
TMP=""
trap '[ -z "$TMP" ] || rm -f "$TMP"' EXIT

fetch() {  # $1=file name  $2=path below $BASE  $3=expected sha256
    if [ -f "$DEST/$1" ] && verify "$3" "$DEST/$1" >/dev/null 2>&1; then
        echo "$1 already verified"
        return 0
    fi
    mkdir -p "$DEST"
    TMP=$(mktemp "${TMPDIR:-/tmp}/bge-small.XXXXXX")
    curl -fsSL --retry 7 --retry-max-time 300 "${BASE}/$2" -o "$TMP"
    verify "$3" "$TMP"
    chmod 644 "$TMP"
    mv -f "$TMP" "$DEST/$1"
    TMP=""
}

fetch model.onnx onnx/model.onnx "$MODEL_SHA"
fetch tokenizer.json tokenizer.json "$TOKENIZER_SHA"

echo "fetched + verified bge-small-en-v1.5 (fp32 onnx + tokenizer.json) into ${DEST}"
