#!/usr/bin/env bash
# Usage: pack-sdk.sh <commit> <folder>
# Tests @authcenter/client and builds the packages of both SDKs from the sdk folder of a commit, copied
# alone to a clean place. With the .NET SDK that sdk/dotnet/global.json pins, a commit gives the same
# contents on any computer: release-sdk.sh hosts them and verify-sdk.sh checks the hosted ones.
set -euo pipefail
cd "$(dirname "$0")/.."

commit=$(git rev-parse --verify "$1^{commit}")
mkdir -p "$2"
output=$(cd "$2" && pwd)
source=$(mktemp -d)
trap 'git worktree remove --force "$source"' EXIT
git worktree add --quiet --detach --no-checkout "$source" "$commit"
git -C "$source" checkout --quiet HEAD -- sdk
(cd "$source/sdk/dotnet" && dotnet pack AuthCenter.Client/AuthCenter.Client.csproj --configuration Release \
  -p:ContinuousIntegrationBuild=true -p:RepositoryBranch=main --output "$output")
(cd "$source/sdk/typescript" && npm ci && npm test && npm pack --pack-destination "$output")
