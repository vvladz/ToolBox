#!/bin/sh
set -eu

[ "$(uname -s)/$(uname -m)" = Linux/x86_64 ] || { echo 'This installer requires Linux x64.' >&2; exit 1; }
repository=${TOOLBOX_REPOSITORY:-vvladz/ToolBox}
if [ "$#" -gt 0 ]; then
    [ "$#" -eq 2 ] && [ "$1" = --repository ] || { echo 'Usage: install.sh [--repository OWNER/REPO]' >&2; exit 2; }
    repository=$2
fi

asset=toolbox-linux-x64
work=$(mktemp -d)
trap 'rm -rf -- "$work"' EXIT
base="https://github.com/$repository/releases/latest/download"
curl -fsSL "$base/SHA256SUMS" -o "$work/SHA256SUMS"
curl -fsSL "$base/$asset" -o "$work/$asset"

(
    cd "$work"
    awk -v file="$asset" '$2 == file || $2 == "*" file { print; n++ } END { if (n != 1) exit 1 }' SHA256SUMS > selected
    sha256sum -c selected
    chmod u+x "$asset"
    "./$asset" install
)
