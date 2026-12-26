#!/usr/bin/env bash
# Adds the current version of both SDKs to the packages AuthCenter hosts (src/AuthCenter.Api/wwwroot/sdk).
# Run it once per version, from a clean checkout: a published package is never replaced, because the
# installers of the applications keep its hash. Then update wwwroot/desarrolladores.html with the values it
# prints (PublicSiteTests compares them) and open a pull request; merging it publishes the version.
set -euo pipefail
cd "$(dirname "$0")/.."

project=sdk/dotnet/AuthCenter.Client/AuthCenter.Client.csproj
hosted=src/AuthCenter.Api/wwwroot/sdk
version=$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' "$project")
npm_version=$(node -p "require('./sdk/typescript/package.json').version")
if [ "$version" != "$npm_version" ]; then
  echo "AuthCenter.Client is $version but @authcenter/client is $npm_version." >&2
  exit 1
fi
if [ -n "$(git status --porcelain -- sdk)" ]; then
  echo "Commit the changes in sdk/ first: the packages record the commit they come from." >&2
  exit 1
fi

nuget="$hosted/nuget/flat/authcenter.client"
nupkg="$nuget/$version/authcenter.client.$version.nupkg"
tgz="$hosted/npm/authcenter-client-$version.tgz"
if [ -e "$nupkg" ] || [ -e "$tgz" ]; then
  echo "Version $version is already published. Raise it in both SDKs." >&2
  exit 1
fi

work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
dotnet pack "$project" --configuration Release -p:ContinuousIntegrationBuild=true --output "$work"
(cd sdk/typescript && npm ci && npm test && npm pack --pack-destination "$work")

mkdir -p "$(dirname "$nupkg")" "$(dirname "$tgz")"
cp "$work/AuthCenter.Client.$version.nupkg" "$nupkg"
cp "$work/authcenter-client-$version.tgz" "$tgz"
(cd "$nuget" && ls -d */ | tr -d / | sort -V | node -e '
  const versions = require("fs").readFileSync(0, "utf8").trim().split("\n");
  console.log(JSON.stringify({ versions }));') > "$work/index.json"
mv "$work/index.json" "$nuget/index.json"

echo "Published $version:"
sha256sum "$nupkg" "$tgz"
wc -c "$nupkg" "$tgz"
