# CLAUDE.md

## Testing rule
- After a change, run only the tests related to what changed (e.g. `--filter "FullyQualifiedName~HouseReportTests"`).
- Run the full test suite only right before a commit.

## Building and testing OpenJibo
- The .NET SDK is not installed on this VM. Build and test inside the `mcr.microsoft.com/dotnet/sdk:10.0` container,
  on a copy of `OpenJibo/` in a scratch directory so no bin/obj folders land in the repo:
  ```bash
  docker run --rm --user $(id -u):$(id -g) -e HOME=/tmp -e DOTNET_CLI_TELEMETRY_OPTOUT=1 \
    -v <copy>:/src -w /src mcr.microsoft.com/dotnet/sdk:10.0 \
    sh -c 'dotnet build OpenJibo.slnx && dotnet test OpenJibo.slnx --no-build --filter "FullyQualifiedName~<TestClass>"'
  ```
  Build and test in the same container: the NuGet cache does not survive between containers.
- Solution file: `OpenJibo/OpenJibo.slnx`. Tests: `OpenJibo/tests/Jibo.Cloud.Tests`.

## Deploying the cloud service
- Small changes ALWAYS use the fast dev loop: `OpenJibo/scripts/dev/fast-api.sh`. It runs `dotnet publish`
  in the SDK container and restarts only the api with the output mounted over `/app/api`
  (`OpenJibo/docker-compose.dev.yml`). About 45 s warm. Whisper, ffmpeg etc. stay as in the last image.
- A full Docker build is ONLY for releases. From `OpenJibo/`:
  `docker compose --profile self-hosted build api && docker compose --profile self-hosted up -d --no-deps api`
  (plain compose, without the dev override, so the image's own api is used again).
- An `.env` change alone: with the dev loop running,
  `docker compose -f docker-compose.yml -f docker-compose.dev.yml --profile self-hosted up -d --no-deps api`;
  otherwise the same command without `-f` options. No rebuild either way.
- Migrations are not part of the fast loop; a schema change needs the release build.
- `.env` holds secrets (Home Assistant token etc.): never print or commit it.
