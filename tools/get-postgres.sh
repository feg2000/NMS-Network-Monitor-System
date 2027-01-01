#!/usr/bin/env bash
# Downloads a portable PostgreSQL into .tools for the demo. Nothing is installed.
# Production servers should use a properly installed and backed-up PostgreSQL instead.
set -euo pipefail
version=18.7.0
tools="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)/.tools"
target="$tools/postgres"
if [[ -x "$target/bin/postgres" ]]; then echo 'PostgreSQL is already there.'; exit; fi

fail() { echo "$1" >&2; exit 1; }
has() { command -v "$1" > /dev/null; }
case "$(uname -m)" in
    x86_64) platform=linux-amd64 ;;
    aarch64) platform=linux-arm64v8 ;;
    *) fail "There is no portable PostgreSQL for $(uname -m)." ;;
esac
missing=()
has curl || has wget || missing+=(curl)
has unzip || has python3 || missing+=(unzip)
has xz || missing+=('xz (package xz or xz-utils)')
if [[ ${#missing[@]} -gt 0 ]]; then printf 'Please install: %s\n' "${missing[@]}" >&2; exit 1; fi

download() { if has curl; then curl -fsSL "$1" -o "$2"; else wget -q "$1" -O "$2"; fi; }

mkdir -p "$tools"
temp="$(mktemp -d "$tools/download.XXXXXX")"
trap 'rm -rf "$temp"' EXIT
echo 'Downloading PostgreSQL (15 MB).'
name="embedded-postgres-binaries-$platform"
url="https://repo1.maven.org/maven2/io/zonky/test/postgres/$name/$version/$name-$version.jar"
download "$url" "$temp/pg.zip"
download "$url.sha256" "$temp/pg.sha256"
[[ "$(sha256sum "$temp/pg.zip" | cut -c1-64)" == "$(cut -c1-64 "$temp/pg.sha256")" ]] || fail 'The download is damaged. Try again.'
if has unzip; then unzip -q "$temp/pg.zip" -d "$temp/jar"; else python3 -m zipfile -e "$temp/pg.zip" "$temp/jar"; fi
mkdir "$temp/postgres"
tar -xJf "$temp"/jar/*.txz -C "$temp/postgres"
rm -rf "$target"
mv "$temp/postgres" "$target"
echo "PostgreSQL $version is ready in $target"
