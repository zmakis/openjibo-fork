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
- From `OpenJibo/`: `docker compose --profile self-hosted build api && docker compose --profile self-hosted up -d --no-deps api`.
- An `.env` change alone only needs `docker compose --profile self-hosted up -d --no-deps api` (no rebuild).
- `.env` holds secrets (Home Assistant token etc.): never print or commit it.
