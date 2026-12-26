#!/usr/bin/env bash
# Builds the current version of both SDKs again, from the commit its packages name, and fails unless the
# hosted packages (src/AuthCenter.Api/wwwroot/sdk) have the same contents. Nobody can review a binary in
# a pull request: this proves that it comes from the source that was reviewed.
set -euo pipefail
cd "$(dirname "$0")/.."

hosted=src/AuthCenter.Api/wwwroot/sdk
version=$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' sdk/dotnet/AuthCenter.Client/AuthCenter.Client.csproj)
nupkg="$hosted/nuget/flat/authcenter.client/$version/authcenter.client.$version.nupkg"
tgz="$hosted/npm/authcenter-client-$version.tgz"
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT

commit=$(unzip -p "$nupkg" AuthCenter.Client.nuspec | sed -n 's/.*<repository [^>]*commit="\([0-9a-f]\{40\}\)".*/\1/p')
if [ -z "$commit" ]; then
  echo "$nupkg does not name the commit it comes from." >&2
  exit 1
fi
git cat-file -e "$commit^{commit}" 2>/dev/null || git fetch --quiet --depth=1 origin "$commit"
if [ "$(git rev-parse "$commit:sdk")" != "$(cat scripts/release-sdk.tree)" ]; then
  echo "The packages name commit $commit, whose sdk folder is not the one in scripts/release-sdk.tree." >&2
  exit 1
fi
./scripts/pack-sdk.sh "$commit" "$work"

# The archives also keep the time they were made, so their contents are compared. The lists of names tell
# apart an archive that repeats one.
contents() { # <archive> <folder>
  mkdir "$2"
  case "$1" in
    *.nupkg) unzip -Z1 "$1" | sort > "$2.names" && unzip -qo "$1" -d "$2" ;;
    *) tar -tzf "$1" | sort > "$2.names" && tar -xzf "$1" -C "$2" ;;
  esac
}
contents "$nupkg" "$work/hosted-nuget"
contents "$work/AuthCenter.Client.$version.nupkg" "$work/built-nuget"
contents "$tgz" "$work/hosted-npm"
contents "$work/authcenter-client-$version.tgz" "$work/built-npm"
for registry in nuget npm; do
  if ! diff "$work/built-$registry.names" "$work/hosted-$registry.names" || ! diff --recursive "$work/built-$registry" "$work/hosted-$registry"; then
    echo "The hosted $registry package does not come from commit $commit. Run scripts/release-sdk.sh again." >&2
    exit 1
  fi
done
echo "The packages of $version come from commit $commit."
