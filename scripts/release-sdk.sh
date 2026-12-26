#!/usr/bin/env bash
# Builds the current version of both SDKs into the packages AuthCenter hosts (src/AuthCenter.Api/wwwroot/sdk).
# Merging them to main publishes the version. Until then it can be built again; afterwards never, because
# the installers of the applications keep the hash of a package. The steps around it are in
# docs/operations/OWNER-ACTIONS.md, OPS-14.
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
# The indexes and the page name one latest version, the last in order: a pre-release would have no place.
if ! [[ "$version" =~ ^(0|[1-9][0-9]*)(\.(0|[1-9][0-9]*)){2}$ ]]; then
  echo "Only versions of the form X.Y.Z are hosted, not $version." >&2
  exit 1
fi
# The README travels inside the package, where it can no longer be corrected.
if ! grep --quiet --fixed-strings -- "--version $version" sdk/dotnet/AuthCenter.Client/README.md; then
  echo "sdk/dotnet/AuthCenter.Client/README.md does not install version $version." >&2
  exit 1
fi
changes=$(git status --porcelain -- sdk)
if [ -n "$changes" ]; then
  echo "Commit the changes in sdk/ first: the packages record the commit they come from." >&2
  exit 1
fi

nuget="$hosted/nuget/flat/authcenter.client"
nupkg="$nuget/$version/authcenter.client.$version.nupkg"
tgz="$hosted/npm/authcenter-client-$version.tgz"
git fetch --quiet origin main
published() { git cat-file -e "FETCH_HEAD:$nuget/$1/authcenter.client.$1.nupkg" 2>/dev/null; }
if published "$version"; then
  echo "Version $version is already published. Raise it in both SDKs." >&2
  exit 1
fi
# Every hosted version goes out with this one, also one that was built on this branch and abandoned.
shopt -s nullglob
for folder in "$nuget"/*/; do
  other=$(basename "$folder")
  if [ "$other" != "$version" ] && ! published "$other"; then
    echo "Version $other was never published. Remove it: rm -r $nuget/$other $hosted/npm/authcenter-client-$other.tgz" >&2
    exit 1
  fi
done

work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
dotnet test tests/AuthCenter.UnitTests/AuthCenter.UnitTests.csproj --configuration Release
# Packing reuses what earlier builds left: assemblies that name the folders of this computer, and the
# output of deleted sources.
rm -rf sdk/dotnet/AuthCenter.Client/{bin,obj} sdk/typescript/dist
dotnet pack "$project" --configuration Release -p:ContinuousIntegrationBuild=true -p:RepositoryBranch=main --output "$work"
(cd sdk/typescript && npm ci && npm test && npm pack --pack-destination "$work")

mkdir -p "$(dirname "$nupkg")" "$(dirname "$tgz")"
cp "$work/AuthCenter.Client.$version.nupkg" "$nupkg"
cp "$work/authcenter-client-$version.tgz" "$tgz"
# NuGet reads the versions. The dates are for the npm registry: Yarn and pnpm hold back what is too new.
node -e '
  const { readdirSync, readFileSync } = require("fs");
  const [nuget, version] = process.argv.slice(1);
  const dates = { ...JSON.parse(readFileSync(`${nuget}/index.json`, "utf8")).published, [version]: new Date().toISOString() };
  const versions = readdirSync(nuget).filter(name => dates[name]).sort(new Intl.Collator("en", { numeric: true }).compare);
  console.log(JSON.stringify({ versions, published: Object.fromEntries(versions.map(name => [name, dates[name]])) }));
' "$nuget" "$version" > "$work/index.json"
mv "$work/index.json" "$nuget/index.json"
# The source of these packages, which CI compares with sdk/.
git rev-parse HEAD:sdk > scripts/release-sdk.tree

echo "Built $version. Values for src/AuthCenter.Api/wwwroot/desarrolladores.html:"
node -p 'new Date().toLocaleDateString("es", { dateStyle: "long", timeZone: "UTC" })'
sha256sum "$nupkg" "$tgz"
wc -c "$nupkg" "$tgz"
