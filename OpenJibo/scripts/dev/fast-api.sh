#!/usr/bin/env bash
# Fast dev loop for the api: dotnet publish (in the .NET SDK container, since the host has no SDK),
# then restart only the api container with the published output mounted over /app/api.
# Whisper, ffmpeg and the rest stay exactly as in the last normal image build.
#
#   scripts/dev/fast-api.sh            publish + restart the api
#   scripts/dev/fast-api.sh --no-restart   publish only
#
# Releases still use the normal Docker build (see docker-compose.dev.yml).
set -euo pipefail

repo="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
cd "$repo"

sdk_image="mcr.microsoft.com/dotnet/sdk:10.0"
work="$repo/artifacts/dev"          # git-ignored
publish_dir="$work/publish/api"      # mounted into the api container
next_dir="$work/publish/api.next"    # published here first, so a failed build never reaches the container
compose=(docker compose -f docker-compose.yml -f docker-compose.dev.yml --profile self-hosted)

restart=true
[[ "${1:-}" == "--no-restart" ]] && restart=false

if ! docker image inspect "${OPENJIBO_RUNTIME_IMAGE:-openjibo-cloud:self-hosted}" >/dev/null 2>&1; then
  echo "No api image yet: run a normal build first (docker compose --profile self-hosted build api)." >&2
  exit 1
fi

mkdir -p "$work/build" "$work/nuget" "$publish_dir"
rm -rf "$next_dir"

echo "==> dotnet publish (Release)"
start=$(date +%s)
# The repo is mounted read-only; bin/obj go to artifacts/dev/build so the source tree stays clean
# and incremental builds are reused. NuGet packages are cached in artifacts/dev/nuget.
docker run --rm \
  --user "$(id -u):$(id -g)" \
  -e HOME=/tmp -e DOTNET_CLI_TELEMETRY_OPTOUT=1 -e DOTNET_NOLOGO=1 -e NUGET_PACKAGES=/nuget \
  -v "$repo":/src:ro \
  -v "$work":/work \
  -v "$work/nuget":/nuget \
  -w /src \
  "$sdk_image" \
  dotnet publish "src/Jibo.Cloud/dotnet/src/Jibo.Cloud.Api/Jibo.Cloud.Api.csproj" \
    -c Release \
    --artifacts-path /work/build \
    -o /work/publish/api.next \
    /p:UseAppHost=false \
    -v quiet -nologo

# Copy into the mounted directory in place (a bind mount keeps pointing at the same directory).
rsync -a --delete "$next_dir/" "$publish_dir/"
rm -rf "$next_dir"
echo "==> published in $(( $(date +%s) - start ))s"

$restart || exit 0

echo "==> restarting api"
since=$(date -u +%Y-%m-%dT%H:%M:%SZ)
"${compose[@]}" up -d --no-deps --force-recreate api

# Wait for Kestrel to listen (or a startup failure).
if timeout 120 bash -c "until docker logs --since '$since' openjibo-api-1 2>&1 | grep -qiE 'now listening|unhandled exception|fatal'; do sleep 1; done"; then
  docker logs --since "$since" openjibo-api-1 2>&1 | grep -iE 'now listening|unhandled exception|fatal' | head -3
else
  echo "api did not report listening within 120s; check: docker logs openjibo-api-1" >&2
  exit 1
fi
echo "==> api restarted in $(( $(date +%s) - start ))s total"
