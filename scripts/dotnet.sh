#!/usr/bin/env bash
# Runs dotnet in the SDK image; the image's named mutex needs root, so files are handed back afterwards.
# DOTNET_ENV_FILE passes an env file through, for the live suite.
set -uo pipefail
cd "$(dirname "$0")/.."
docker run --rm --network host ${DOTNET_ENV_FILE:+--env-file "$DOTNET_ENV_FILE"} -e DOTNET_NOLOGO=1 -e DOTNET_CLI_TELEMETRY_OPTOUT=1 -e NUGET_PACKAGES=/work/.nuget \
  -v "$PWD":/work -w /work mcr.microsoft.com/dotnet/sdk:8.0 \
  sh -c 'dotnet "$@"; s=$?; chown -R '"$(id -u):$(id -g)"' /work; exit $s' dotnet "$@"
