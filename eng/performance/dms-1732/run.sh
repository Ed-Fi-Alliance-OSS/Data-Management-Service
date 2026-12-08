#!/usr/bin/env bash
# SPDX-License-Identifier: Apache-2.0
set -euo pipefail

inputs=$(cd "$(dirname "$0")" && pwd)
cd "$inputs/../../.."
project=src/dms/frontend/EdFi.DataManagementService.Frontend.AspNetCore.Tests.Unit
schema=$(mktemp -d)
trap 'rm -rf -- "$schema"' EXIT
cp src/dms/backend/Fixtures/authoritative/ds-5.2/inputs/ds-5.2-api-schema-authoritative.json "$schema/ApiSchema.json"
cat > "$schema/bootstrap-api-schema-manifest.json" <<'JSON'
{"version":1,"projects":[{"projectName":"Ed-Fi","projectEndpointName":"ed-fi","isExtensionProject":false,"schemaPath":"ApiSchema.json"}]}
JSON

dotnet build "$project" -c Release -p:RestoreLockedMode=true >&2
export DMS1732_INPUT_DIR="$inputs" DMS1732_SCHEMA_DIR="$schema"
export DOTNET_TieredCompilation=0 DOTNET_gcServer=0
echo 'process,batch,spelling,requests,us_per_request,managed_bytes_per_request'
for process in 1 2 3; do
    taskset -c "${DMS1732_CPU:-0}" dotnet test "$project" -c Release --no-build \
        --filter 'FullyQualifiedName~Given_The_Attendance_Event_Post.It_measures_the_path_to_the_identifier_guard' \
        --logger 'console;verbosity=normal' | tee "$schema/run.log" >&2
    awk -v process="$process" '/^[0-9]+,(canonical|mixed),/ {print process "," $0; rows++} END {exit rows != 12}' "$schema/run.log"
done
