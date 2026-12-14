# SPDX-License-Identifier: Apache-2.0
# Licensed to the Ed-Fi Alliance under one or more agreements.
# The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
# See the LICENSE and NOTICES files in the project root for more information.

param()

Describe "Azure VM lifecycle safety" {
    BeforeAll {
        $script:azureVmRoot = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot "../../azure-vm"))
        $script:downSource = Join-Path $script:azureVmRoot "compose/down.sh"
        $script:resetSource = Join-Path $script:azureVmRoot "compose/reset.sh"
        $script:upSource = Join-Path $script:azureVmRoot "compose/up.sh"
        $script:updateSource = Join-Path $script:azureVmRoot "compose/update.sh"
        $script:recordKeycloakImageSource = Join-Path $script:azureVmRoot "compose/record-keycloak-image.sh"
        $script:legacyEnvWarningSource = Join-Path $script:azureVmRoot "compose/legacy-env-warning.sh"
        $script:composeFilesSource = Join-Path $script:azureVmRoot "compose/compose-files.sh"
        # Matches the pin in compose/keycloak.compose.yml, as `docker compose config --images` and
        # `docker inspect --format {{.Config.Image}}` both report a tag@digest reference.
        $script:keycloakImage = "quay.io/keycloak/keycloak:26.8.2-4@sha256:b12c63c23040beff917078db3d32acfefae21383dc96362cd4b47dd7a9e3ec43"
    }

    BeforeEach {
        $script:work = Join-Path ([System.IO.Path]::GetTempPath()) "dms-azure-vm-$([Guid]::NewGuid().ToString('N'))"
        $script:composeRoot = Join-Path $script:work "compose"
        $script:binRoot = Join-Path $script:work "bin"
        New-Item -ItemType Directory -Path (Join-Path $script:composeRoot ".bootstrap") -Force | Out-Null
        New-Item -ItemType Directory -Path (Join-Path $script:composeRoot ".bootstrap/ApiSchema") -Force | Out-Null
        New-Item -ItemType Directory -Path (Join-Path $script:composeRoot "ssl") -Force | Out-Null
        New-Item -ItemType Directory -Path $script:binRoot -Force | Out-Null
        Copy-Item -LiteralPath $script:downSource -Destination (Join-Path $script:composeRoot "down.sh")
        Copy-Item -LiteralPath $script:resetSource -Destination (Join-Path $script:composeRoot "reset.sh")
        Copy-Item -LiteralPath $script:upSource -Destination (Join-Path $script:composeRoot "up.sh")
        Copy-Item -LiteralPath $script:updateSource -Destination (Join-Path $script:composeRoot "update.sh")
        Copy-Item -LiteralPath $script:recordKeycloakImageSource -Destination (Join-Path $script:composeRoot "record-keycloak-image.sh")
        Copy-Item -LiteralPath $script:legacyEnvWarningSource -Destination (Join-Path $script:composeRoot "legacy-env-warning.sh")
        Copy-Item -LiteralPath $script:composeFilesSource -Destination (Join-Path $script:composeRoot "compose-files.sh")
        Set-Content -LiteralPath (Join-Path $script:composeRoot ".env") -Value "PUBLIC_HOST=test.example" -NoNewline
        Set-Content -LiteralPath (Join-Path $script:composeRoot ".bootstrap/ApiSchema/core.json") -Value "{}" -NoNewline
        Set-Content -LiteralPath (Join-Path $script:composeRoot "ssl/server.crt") -Value "test" -NoNewline

        & chmod +x (Join-Path $script:composeRoot "down.sh")
        & chmod +x (Join-Path $script:composeRoot "reset.sh")
        & chmod +x (Join-Path $script:composeRoot "up.sh")
        & chmod +x (Join-Path $script:composeRoot "update.sh")
        & chmod +x (Join-Path $script:composeRoot "record-keycloak-image.sh")

        $script:dockerLog = Join-Path $script:work "docker.log"
        $script:curlLog = Join-Path $script:work "curl.log"
        $script:dockerState = Join-Path $script:work "docker-state"
        New-Item -ItemType Directory -Path $script:dockerState -Force | Out-Null
        $dockerStub = Join-Path $script:binRoot "docker"
        Set-Content -LiteralPath $dockerStub -Value @'
#!/usr/bin/env bash
printf '%s\n' "$*" >> "$DOCKER_LOG"

state="${DOCKER_STATE_DIR:?}"
configured="${DOCKER_CONFIGURED_KEYCLOAK:-quay.io/keycloak/keycloak:26.8.2-4@sha256:b12c63c23040beff917078db3d32acfefae21383dc96362cd4b47dd7a9e3ec43}"
deployed="${DOCKER_DEPLOYED_KEYCLOAK:-quay.io/keycloak/keycloak:26.8.2-4@sha256:b12c63c23040beff917078db3d32acfefae21383dc96362cd4b47dd7a9e3ec43}"

if [ "${1:-}" = "compose" ] && [[ "$*" == *" config --images"* ]]; then
  printf '%s\n' "$configured" "${DOCKER_CONFIGURED_POSTGRES-postgres:19.0-alpine}"
  exit 0
fi
# The PostgreSQL volume is modeled as a directory: present when it exists, holding whatever files a
# test puts in it. Listing or reading it fails on demand.
if [ "${1:-}" = "volume" ] && [ "${2:-}" = "ls" ]; then
  [ "${DOCKER_VOLUME_LS_FAIL:-0}" = "1" ] && exit 1
  if [ -d "$state/postgres-volume" ]; then printf '%s\n' dms-security-review_dms-sec-postgres; fi
  if [ -f "$state/keycloak-volume" ]; then printf '%s\n' dms-security-review_dms-sec-keycloak; fi
  exit 0
fi
if [ "${1:-}" = "run" ] && [[ "$*" == *"dms-security-review_dms-sec-postgres:/volume:ro"* ]]; then
  [ "${DOCKER_RUN_FAIL:-0}" = "1" ] && exit 125
  # Run the actual read-only probe against the fixture with the configured image's major version.
  [[ "$*" == *" --workdir /volume "* ]] || exit 1
  cd "$state/postgres-volume" || exit 1
  PG_MAJOR=19 exec sh -c "${!#}"
fi
if [ "${1:-}" = "inspect" ] && [[ "$*" == *"dms-sec-keycloak"* ]]; then
  [ -f "$state/keycloak-present" ] || exit 1
  if [[ "$*" == *".Config.Image"* ]]; then printf '%s\n' "$deployed"; fi
  exit 0
fi
if [ "${1:-}" = "volume" ] && [ "${2:-}" = "inspect" ]; then
  [ -f "$state/keycloak-volume" ]
  exit $?
fi
if [ "${1:-}" = "compose" ] && [[ "$*" == *" up "* ]] && [[ "$*" == *" keycloak "* ]]; then
  : > "$state/keycloak-present"
  : > "$state/keycloak-volume"
fi
if [ "${1:-}" = "compose" ] && [[ "$*" == *" down"* ]]; then
  rm -f "$state/keycloak-present"
  if [[ "$*" == *" -v"* ]] || [[ "$*" == *"--volumes"* ]] || [[ "$*" == *"--volume"* ]]; then
    rm -f "$state/keycloak-volume"
  fi
fi
exit 0
'@ -NoNewline
        & chmod +x $dockerStub

        $curlStub = Join-Path $script:binRoot "curl"
        Set-Content -LiteralPath $curlStub -Value @'
#!/usr/bin/env bash
printf '%s\n' "$*" >> "$CURL_LOG"
if [ "${CURL_READY:-1}" != "1" ]; then
  if [[ "$*" == *"mt-config/health"* ]]; then printf '\n000'; else printf '000'; fi
  exit 7
fi
case "$*" in
  *mt-config/health*)
    printf '%s\n400' '{"message":"The '\''Tenant'\'' header is required when multi-tenancy is enabled"}'
    ;;
  *st-config/health* | *auth/realms/master*) printf '200' ;;
  *) printf '200' ;;
esac
'@ -NoNewline
        & chmod +x $curlStub

        $script:originalPath = $env:PATH
        $env:PATH = "$script:binRoot$([IO.Path]::PathSeparator)$env:PATH"
        $env:DOCKER_LOG = $script:dockerLog
        $env:CURL_LOG = $script:curlLog
        $env:DOCKER_STATE_DIR = $script:dockerState
        $env:DOCKER_CONFIGURED_KEYCLOAK = $script:keycloakImage
        $env:DOCKER_DEPLOYED_KEYCLOAK = $script:keycloakImage
        $env:DMS_STARTUP_TIMEOUT_SECONDS = "2"
        $env:DMS_STARTUP_POLL_SECONDS = "0"
    }

    AfterEach {
        $env:PATH = $script:originalPath
        foreach ($name in @(
                "DOCKER_LOG",
                "CURL_LOG",
                "DOCKER_STATE_DIR",
                "DOCKER_CONFIGURED_KEYCLOAK",
                "DOCKER_DEPLOYED_KEYCLOAK",
                "CURL_READY",
                "DMS_STARTUP_TIMEOUT_SECONDS",
                "DMS_STARTUP_POLL_SECONDS",
                "SKIP_GIT",
                "DOCKER_CONFIGURED_POSTGRES",
                "DOCKER_VOLUME_LS_FAIL",
                "DOCKER_RUN_FAIL"
            )) {
            Remove-Item "Env:$name" -ErrorAction SilentlyContinue
        }
        if (Test-Path -LiteralPath $script:work) {
            Remove-Item -LiteralPath $script:work -Recurse -Force -ErrorAction SilentlyContinue
        }
    }

    It "refuses the equals-form volumes flag without confirmation" {
        $output = & bash (Join-Path $script:composeRoot "down.sh") --volumes=true 2>&1

        $LASTEXITCODE | Should -Be 1
        $output | Out-String | Should -Match "refusing to drop all volumes"
        Test-Path -LiteralPath $script:dockerLog | Should -BeFalse
    }

    It "refuses every Docker-truthy equals-form volumes flag without confirmation" {
        $output = & bash (Join-Path $script:composeRoot "down.sh") -v=1 2>&1

        $LASTEXITCODE | Should -Be 1
        $output | Out-String | Should -Match "refusing to drop all volumes"
        Test-Path -LiteralPath $script:dockerLog | Should -BeFalse
    }

    It "refuses a bundled short-flag cluster containing -v without confirmation" {
        $output = & bash (Join-Path $script:composeRoot "down.sh") -vt 0 2>&1

        $LASTEXITCODE | Should -Be 1
        $output | Out-String | Should -Match "refusing to drop all volumes"
        Test-Path -LiteralPath $script:dockerLog | Should -BeFalse
    }

    It "refuses the deprecated --volume alias without confirmation" {
        $output = & bash (Join-Path $script:composeRoot "down.sh") --volume 2>&1

        $LASTEXITCODE | Should -Be 1
        $output | Out-String | Should -Match "refusing to drop all volumes"
        Test-Path -LiteralPath $script:dockerLog | Should -BeFalse
    }

    It "honors Compose last-value semantics for repeated volume flags" {
        $attempted = Join-Path $script:composeRoot ".bootstrap/bootstrap-attempted"
        $complete = Join-Path $script:composeRoot ".bootstrap/bootstrap-complete"
        New-Item -ItemType File -Path $attempted, $complete -Force | Out-Null

        # Compose resolves `-v --volumes=false` to FALSE (last value wins), so the wrapper must
        # neither prompt nor clear the markers -- the volumes are preserved.
        & bash (Join-Path $script:composeRoot "down.sh") -v --volumes=false

        $LASTEXITCODE | Should -Be 0
        Get-Content -LiteralPath $script:dockerLog -Raw | Should -Match "compose .* down -v --volumes=false"
        Test-Path -LiteralPath $attempted | Should -BeTrue
        Test-Path -LiteralPath $complete | Should -BeTrue
        Test-Path -LiteralPath (Join-Path $script:composeRoot ".bootstrap/reset-pending") | Should -BeFalse
    }

    It "clears bootstrap markers for a forced bundled volume drop" {
        $attempted = Join-Path $script:composeRoot ".bootstrap/bootstrap-attempted"
        $complete = Join-Path $script:composeRoot ".bootstrap/bootstrap-complete"
        New-Item -ItemType File -Path $attempted, $complete -Force | Out-Null

        & bash (Join-Path $script:composeRoot "down.sh") -vt 0 --force

        $LASTEXITCODE | Should -Be 0
        Get-Content -LiteralPath $script:dockerLog -Raw | Should -Match "compose .* down -vt 0"
        Test-Path -LiteralPath $attempted | Should -BeFalse
        Test-Path -LiteralPath $complete | Should -BeFalse
    }

    It "clears bootstrap markers for a forced equals-form volume drop" {
        $attempted = Join-Path $script:composeRoot ".bootstrap/bootstrap-attempted"
        $complete = Join-Path $script:composeRoot ".bootstrap/bootstrap-complete"
        $keycloakRef = Join-Path $script:composeRoot ".bootstrap/keycloak-image"
        New-Item -ItemType File -Path $attempted, $complete, $keycloakRef -Force | Out-Null

        & bash (Join-Path $script:composeRoot "down.sh") -v=true --force

        $LASTEXITCODE | Should -Be 0
        Get-Content -LiteralPath $script:dockerLog -Raw | Should -Match "compose .* down -v=true"
        Test-Path -LiteralPath $attempted | Should -BeFalse
        Test-Path -LiteralPath $complete | Should -BeFalse
        Test-Path -LiteralPath $keycloakRef | Should -BeFalse
        Test-Path -LiteralPath (Join-Path $script:composeRoot ".bootstrap/reset-pending") | Should -BeFalse
    }

    It "clears bootstrap markers before a failing destructive volume attempt" {
        $attempted = Join-Path $script:composeRoot ".bootstrap/bootstrap-attempted"
        $complete = Join-Path $script:composeRoot ".bootstrap/bootstrap-complete"
        New-Item -ItemType File -Path $attempted, $complete -Force | Out-Null
        $dockerStub = Join-Path $script:binRoot "docker"
        Set-Content -LiteralPath $dockerStub -Value @'
#!/usr/bin/env bash
printf '%s\n' "$*" >> "$DOCKER_LOG"
exit 17
'@ -NoNewline
        & chmod +x $dockerStub

        & bash (Join-Path $script:composeRoot "down.sh") -v --force 2>&1 | Out-Null

        $LASTEXITCODE | Should -Be 17
        Test-Path -LiteralPath $attempted | Should -BeFalse
        Test-Path -LiteralPath $complete | Should -BeFalse
        # The sentinel must survive the failed attempt: the volumes may still hold live state, and
        # bootstrap.ps1 refuses to run (and duplicate identity/CMS objects) while it exists.
        Test-Path -LiteralPath (Join-Path $script:composeRoot ".bootstrap/reset-pending") | Should -BeTrue
    }

    It "supports an empty argument list under nounset" {
        & bash (Join-Path $script:composeRoot "down.sh")

        $LASTEXITCODE | Should -Be 0
        (Get-Content -LiteralPath $script:dockerLog -Raw).Trim() | Should -Match " down$"
    }

    It "starts infrastructure before DMS and records the deployed Keycloak image" {
        $output = & bash (Join-Path $script:composeRoot "up.sh") 2>&1

        $LASTEXITCODE | Should -Be 0
        $output | Out-String | Should -Match "Keycloak and Configuration Service instances ready"
        $stop = Select-String -LiteralPath $script:dockerLog -Pattern "stop st-dms mt-dms"
        $infra = Select-String -LiteralPath $script:dockerLog -Pattern "up -d --no-deps postgres keycloak st-config mt-config pgadmin swagger-ui gateway"
        $dms = Select-String -LiteralPath $script:dockerLog -Pattern "up -d st-dms mt-dms"
        $stop.LineNumber | Should -BeLessThan $infra.LineNumber
        $infra.LineNumber | Should -BeLessThan $dms.LineNumber

        $keycloakRef = Join-Path $script:composeRoot ".bootstrap/keycloak-image"
        Get-Content -LiteralPath $keycloakRef -Raw | Should -Be "$script:keycloakImage`n"
        @(Get-ChildItem -LiteralPath (Join-Path $script:composeRoot ".bootstrap") -Filter "keycloak-image.tmp.*").Count | Should -Be 0
    }

    It "does not start DMS when infrastructure readiness times out" {
        $env:CURL_READY = "0"
        $env:DMS_STARTUP_TIMEOUT_SECONDS = "0"

        $output = & bash (Join-Path $script:composeRoot "up.sh") 2>&1

        $LASTEXITCODE | Should -Be 1
        $output | Out-String | Should -Match "were not ready within 0s"
        Get-Content -LiteralPath $script:dockerLog -Raw | Should -Not -Match "up -d st-dms mt-dms"
    }

    It "warns about a retired variable name in .env and still starts the stack" {
        Add-Content -LiteralPath (Join-Path $script:composeRoot ".env") -Value "`nDMS_CONFIG_CLAIMS_SOURCE=SENTINEL-DO-NOT-LEAK"

        $output = & bash (Join-Path $script:composeRoot "up.sh") 2>&1

        $LASTEXITCODE | Should -Be 0
        $text = $output | Out-String
        $text | Should -Match "WARNING: Environment variable 'DMS_CONFIG_CLAIMS_SOURCE' in '\.env' is no longer read\. Rename it to 'CONFIGURATION_SERVICE_CLAIMS_SOURCE'\."
        $text | Should -Not -Match "SENTINEL-DO-NOT-LEAK"
    }

    It "warns about a retired variable name before update.sh calls Docker" {
        Add-Content -LiteralPath (Join-Path $script:composeRoot ".env") -Value "`nDMS_CONFIG_DATABASE_ENCRYPTION_KEY=SENTINEL-DO-NOT-LEAK"
        $env:SKIP_GIT = "1"
        # The first Docker call fails, so a warning in the output can only come from before it.
        $env:DOCKER_VOLUME_LS_FAIL = "1"

        $output = & bash (Join-Path $script:composeRoot "update.sh") 2>&1

        $LASTEXITCODE | Should -Be 1
        $text = $output | Out-String
        $text | Should -Match "WARNING: Environment variable 'DMS_CONFIG_DATABASE_ENCRYPTION_KEY' in '\.env' is no longer read\. Rename it to 'CONFIGURATION_SERVICE_DATABASE_ENCRYPTION_KEY'\."
        $text | Should -Match "cannot list Docker volumes"
        $text | Should -Not -Match "SENTINEL-DO-NOT-LEAK"
    }

    It "supports the first update after a plain down with the same Keycloak pin" {
        & bash (Join-Path $script:composeRoot "up.sh") 2>&1 | Out-Null
        $LASTEXITCODE | Should -Be 0
        & bash (Join-Path $script:composeRoot "down.sh") 2>&1 | Out-Null
        $LASTEXITCODE | Should -Be 0

        $keycloakRef = Join-Path $script:composeRoot ".bootstrap/keycloak-image"
        Get-Content -LiteralPath $keycloakRef -Raw | Should -Be "$script:keycloakImage`n"
        $env:SKIP_GIT = "1"

        $output = & bash (Join-Path $script:composeRoot "update.sh") 2>&1

        $LASTEXITCODE | Should -Be 0
        $output | Out-String | Should -Match "Update complete"
        Get-Content -LiteralPath $script:dockerLog -Raw | Should -Match "compose .* pull"
    }

    It "restarts the gateway and Swagger UI after an update so pulled template changes apply" {
        & bash (Join-Path $script:composeRoot "up.sh") 2>&1 | Out-Null
        $LASTEXITCODE | Should -Be 0
        $env:SKIP_GIT = "1"
        Set-Content -LiteralPath $script:dockerLog -Value "" -NoNewline

        $output = & bash (Join-Path $script:composeRoot "update.sh") 2>&1

        $LASTEXITCODE | Should -Be 0 -Because ($output | Out-String)
        # Both render bind-mounted files only at container start, and Compose does not recreate a
        # container whose definition is unchanged, so only a restart picks up a pulled change.
        $dms = Select-String -LiteralPath $script:dockerLog -Pattern "up -d st-dms mt-dms"
        $restart = Select-String -LiteralPath $script:dockerLog -Pattern "compose .* restart gateway swagger-ui"
        $restart | Should -Not -BeNullOrEmpty
        $dms.LineNumber | Should -BeLessThan $restart.LineNumber
    }

    Context "reader credential override" {
        BeforeAll {
            # Runs up.sh, update.sh and reset.sh in turn and returns every Compose call they made.
            function Invoke-EveryComposeScript {
                $env:SKIP_GIT = "1"
                foreach ($run in @(@("up.sh"), @("update.sh"), @("reset.sh", "--force"))) {
                    $output = & bash (Join-Path $script:composeRoot $run[0]) @($run | Select-Object -Skip 1) 2>&1
                    $LASTEXITCODE | Should -Be 0 -Because ($output | Out-String)
                }
                return @(Get-Content -LiteralPath $script:dockerLog | Where-Object { $_ -like "compose *" })
            }

            # Every call that renders the configuration or creates, recreates, restarts or removes services.
            $script:composeSubcommands = @(
                "config --images",
                "pull",
                "stop st-dms mt-dms",
                "up -d --no-deps postgres keycloak st-config mt-config pgadmin swagger-ui gateway",
                "up -d st-dms mt-dms",
                "restart gateway swagger-ui",
                "down -v"
            )

            # Runs up.sh, update.sh, reset.sh --force and an unconfirmed reset.sh in turn, asserting that each refuses
            # with the placeholder diagnostic before any Docker call and before reset.sh touches its markers. Returns
            # each script's output.
            function Invoke-EveryComposeScriptRefusal {
                $env:SKIP_GIT = "1"
                $complete = Join-Path $script:composeRoot ".bootstrap/bootstrap-complete"
                Set-Content -LiteralPath $complete -Value "" -NoNewline
                $outputs = foreach ($run in @(@("up.sh"), @("update.sh"), @("reset.sh", "--force"), @("reset.sh"))) {
                    $output = & bash (Join-Path $script:composeRoot $run[0]) @($run | Select-Object -Skip 1) 2>&1 | Out-String
                    $LASTEXITCODE | Should -Be 1 -Because $output
                    $output | Should -BeLikeExactly "*ERROR: reader.compose.override.yml still holds example CHANGEME_ values*" -Because ($run -join " ")
                    $output | Should -BeLikeExactly "*delete the entries*you do not need (see reader.compose.override.example.yml)*" -Because ($run -join " ")
                    $output | Should -BeLikeExactly "*No services were started, recreated or removed.*" -Because ($run -join " ")
                    $output
                }
                Test-Path -LiteralPath $script:dockerLog | Should -BeFalse
                Test-Path -LiteralPath $complete | Should -BeTrue
                Test-Path -LiteralPath (Join-Path $script:composeRoot ".bootstrap/reset-pending") | Should -BeFalse
                return $outputs
            }
        }

        It "passes only the stack's two Compose files when no reader override exists" {
            $calls = Invoke-EveryComposeScript

            foreach ($subcommand in $script:composeSubcommands) {
                @($calls | Where-Object { $_.EndsWith(" $subcommand") }) | Should -Not -BeNullOrEmpty -Because $subcommand
            }
            foreach ($call in $calls) {
                $call | Should -BeLikeExactly "compose -f docker-compose.yml -f keycloak.compose.yml --env-file .env *"
            }
        }

        It "loads the reader override last in every Compose call of up.sh, update.sh and reset.sh when it exists" {
            Set-Content -LiteralPath (Join-Path $script:composeRoot "reader.compose.override.yml") -Value "services: {}" -NoNewline

            $calls = Invoke-EveryComposeScript

            foreach ($subcommand in $script:composeSubcommands) {
                @($calls | Where-Object { $_.EndsWith(" $subcommand") }) | Should -Not -BeNullOrEmpty -Because $subcommand
            }
            foreach ($call in $calls) {
                $call | Should -BeLikeExactly "compose -f docker-compose.yml -f keycloak.compose.yml -f reader.compose.override.yml --env-file .env *"
            }
        }

        It "refuses an untouched copy of the example in up.sh, update.sh and reset.sh before any Docker call" {
            $example = Join-Path $script:azureVmRoot "compose/reader.compose.override.example.yml"
            Copy-Item -LiteralPath $example -Destination (Join-Path $script:composeRoot "reader.compose.override.yml")
            # Only the assignments; the example's comments that mention CHANGEME_ are not reported.
            $placeholderLines = @(Select-String -LiteralPath $example -Pattern "CHANGEME_" |
                    Where-Object { $_.Line -notmatch "^\s*#" } | ForEach-Object LineNumber)
            $placeholderLines.Count | Should -Be 6

            foreach ($output in Invoke-EveryComposeScriptRefusal) {
                $output | Should -BeLikeExactly "*(line(s) $($placeholderLines -join ', ')).*"
                $output | Should -Not -BeLike "*CHANGEME_st*"
                $output | Should -Not -BeLike "*CHANGEME_tenant*"
            }
        }

        It "refuses configured tenant entries beside a leftover single-tenant placeholder, without printing a value" {
            # Synthetic sentinel credentials: none of them, nor any key or placeholder of the file, may be printed.
            Set-Content -LiteralPath (Join-Path $script:composeRoot "reader.compose.override.yml") -Value @'
services:
  st-config:
    environment:
      DmsEducationOrganizationProjectionSettings__Credentials__ClientId: "CHANGEME_st_reader_key"
      DmsEducationOrganizationProjectionSettings__Credentials__ClientSecret: 'CHANGEME_st_reader_secret'
  mt-config:
    environment:
      DmsEducationOrganizationProjectionSettings__TenantCredentials__tenant1__ClientId: "Sentinel-t1-key"
      DmsEducationOrganizationProjectionSettings__TenantCredentials__tenant1__ClientSecret: "Sentinel-t1-secret1!"
      DmsEducationOrganizationProjectionSettings__TenantCredentials__tenant2__ClientId: "Sentinel-t2-key"
      DmsEducationOrganizationProjectionSettings__TenantCredentials__tenant2__ClientSecret: "Sentinel-t2-secret1!"
'@

            foreach ($output in Invoke-EveryComposeScriptRefusal) {
                $output | Should -BeLikeExactly "*(line(s) 4, 5).*"
                $output | Should -Not -BeLike "*Sentinel*"
                $output | Should -Not -BeLike "*CHANGEME_st*"
                $output | Should -Not -BeLike "*DmsEducationOrganizationProjectionSettings*"
            }
        }

        It "accepts a tenant-only override whose comments mention CHANGEME_, loading it in every Compose call" {
            Set-Content -LiteralPath (Join-Path $script:composeRoot "reader.compose.override.yml") -Value @'
# Copied from reader.compose.override.example.yml; the st-config block (CHANGEME_st_reader_key) was deleted.
services:
#  st-config:
#    environment:
#      DmsEducationOrganizationProjectionSettings__Credentials__ClientId: "CHANGEME_st_reader_key"
  mt-config:
    environment:
      # Was "CHANGEME_tenant1_reader_key".
      # DmsEducationOrganizationProjectionSettings__TenantCredentials__tenant2__ClientId: CHANGEME_tenant2_reader_key
      DmsEducationOrganizationProjectionSettings__TenantCredentials__tenant1__ClientId: "tenant1-reader"
      DmsEducationOrganizationProjectionSettings__TenantCredentials__tenant1__ClientSecret: "Tenant1-secret1!"
      DmsEducationOrganizationProjectionSettings__TenantCredentials__tenant2__ClientId: "tenant2-reader"
      DmsEducationOrganizationProjectionSettings__TenantCredentials__tenant2__ClientSecret: "Tenant2-secret1!"
'@

            $calls = Invoke-EveryComposeScript

            foreach ($subcommand in $script:composeSubcommands) {
                @($calls | Where-Object { $_.EndsWith(" $subcommand") }) | Should -Not -BeNullOrEmpty -Because $subcommand
            }
            foreach ($call in $calls) {
                $call | Should -BeLikeExactly "compose -f docker-compose.yml -f keycloak.compose.yml -f reader.compose.override.yml --env-file .env *"
            }
        }
    }

    It "rejects a changed Keycloak pin after a plain down before pulling images" {
        & bash (Join-Path $script:composeRoot "up.sh") 2>&1 | Out-Null
        $LASTEXITCODE | Should -Be 0
        & bash (Join-Path $script:composeRoot "down.sh") 2>&1 | Out-Null
        $LASTEXITCODE | Should -Be 0

        $env:DOCKER_CONFIGURED_KEYCLOAK = "quay.io/keycloak/keycloak:27.0"
        $env:SKIP_GIT = "1"
        Set-Content -LiteralPath $script:dockerLog -Value "" -NoNewline

        $output = & bash (Join-Path $script:composeRoot "update.sh") 2>&1

        $LASTEXITCODE | Should -Be 1
        $output | Out-String | Should -Match "changes the Keycloak image"
        Get-Content -LiteralPath $script:dockerLog -Raw | Should -Not -Match "compose .* pull"
    }

    It "rejects a Keycloak digest change under the same tag before pulling images" {
        & bash (Join-Path $script:composeRoot "up.sh") 2>&1 | Out-Null
        $LASTEXITCODE | Should -Be 0

        $env:DOCKER_CONFIGURED_KEYCLOAK = "quay.io/keycloak/keycloak:26.8.2-4@sha256:$('0' * 64)"
        $env:SKIP_GIT = "1"
        Set-Content -LiteralPath $script:dockerLog -Value "" -NoNewline

        $output = & bash (Join-Path $script:composeRoot "update.sh") 2>&1

        $LASTEXITCODE | Should -Be 1
        $output | Out-String | Should -Match "changes the Keycloak image"
        Get-Content -LiteralPath $script:dockerLog -Raw | Should -Not -Match "compose .* pull"
    }

    It "runs the pulled update.sh rather than the copy it started from" {
        $git = @("-c", "user.name=test", "-c", "user.email=test@example.invalid", "-c", "commit.gpgsign=false")
        & git init --quiet $script:composeRoot
        & git -C $script:composeRoot add --all
        & git -C $script:composeRoot @git commit --quiet -m "deployed"
        $clone = Join-Path $script:work "clone"
        & git clone --quiet $script:composeRoot $clone
        Set-Content -LiteralPath (Join-Path $script:composeRoot "update.sh") -Value "#!/usr/bin/env bash`necho `"pulled update.sh SKIP_GIT=`$SKIP_GIT`"`n" -NoNewline
        & git -C $script:composeRoot @git commit --quiet -am "upstream"

        $output = & bash (Join-Path $clone "update.sh") 2>&1

        $LASTEXITCODE | Should -Be 0 -Because ($output | Out-String)
        $output | Out-String | Should -Match "pulled update.sh SKIP_GIT=1"
        Get-Content -LiteralPath $script:dockerLog -Raw -ErrorAction SilentlyContinue | Should -BeNullOrEmpty
    }

    It "pins the same Keycloak image by tag and digest in both compose files" {
        $repoRoot = Join-Path $script:azureVmRoot "../.."
        $pinned = foreach ($file in @("eng/azure-vm/compose/keycloak.compose.yml", "eng/docker-compose/keycloak.compose.yml")) {
            $images = @(Select-String -LiteralPath (Join-Path $repoRoot $file) -Pattern '^\s*image:\s*(\S+)\s*$' |
                    ForEach-Object { $_.Matches[0].Groups[1].Value })
            $images.Count | Should -Be 1 -Because $file
            $pin = [regex]::Match($images[0], '^quay\.io/keycloak/keycloak:(?<version>\d+\.\d+\.\d+)(?:-\d+)?@sha256:[0-9a-f]{64}$')
            $pin.Success | Should -BeTrue -Because $file
            [version]$pin.Groups['version'].Value | Should -BeGreaterOrEqual ([version]"26.7.0") -Because $file
            $images[0]
        }
        $pinned[0] | Should -Be $pinned[1]
    }

    Context "PostgreSQL volume layout" {
        BeforeEach {
            $script:postgresVolume = Join-Path $script:dockerState "postgres-volume"
            $env:SKIP_GIT = "1"
        }

        It "refuses a pre-18 cluster at the volume root before pulling or recreating anything" {
            New-Item -ItemType Directory -Path $script:postgresVolume -Force | Out-Null
            $pgVersion = Join-Path $script:postgresVolume "PG_VERSION"
            Set-Content -LiteralPath $pgVersion -Value "16`n" -NoNewline

            $output = & bash (Join-Path $script:composeRoot "update.sh") 2>&1

            $LASTEXITCODE | Should -Be 1
            $text = $output | Out-String
            $text | Should -Match "holds a PostgreSQL 16 cluster"
            $text | Should -Match "No deployment images were refreshed, no containers were recreated"
            $text | Should -Match "REDEPLOY\.md"
            $text | Should -Match "Removing the volume does not keep the keys"
            $calls = Get-Content -LiteralPath $script:dockerLog -Raw
            $calls | Should -Match "run --rm --network none --volume dms-security-review_dms-sec-postgres:/volume:ro"
            $calls | Should -Not -Match "compose .* pull"
            $calls | Should -Not -Match "compose .* up "
            $calls | Should -Not -Match "compose .* restart"
            Get-Content -LiteralPath $pgVersion -Raw | Should -Be "16`n"
        }

        It "refuses an empty root PG_VERSION as the old layout" {
            New-Item -ItemType Directory -Path $script:postgresVolume -Force | Out-Null
            Set-Content -LiteralPath (Join-Path $script:postgresVolume "PG_VERSION") -Value "" -NoNewline

            $output = & bash (Join-Path $script:composeRoot "update.sh") 2>&1

            $LASTEXITCODE | Should -Be 1
            $output | Out-String | Should -Match "holds a PostgreSQL \(unknown version\) cluster"
            Get-Content -LiteralPath $script:dockerLog -Raw | Should -Not -Match "compose .* (pull|up |restart)"
        }

        It "refuses a pre-18 cluster after a plain down removed the PostgreSQL container" {
            & bash (Join-Path $script:composeRoot "up.sh") 2>&1 | Out-Null
            $LASTEXITCODE | Should -Be 0
            & bash (Join-Path $script:composeRoot "down.sh") 2>&1 | Out-Null
            $LASTEXITCODE | Should -Be 0
            New-Item -ItemType Directory -Path $script:postgresVolume -Force | Out-Null
            Set-Content -LiteralPath (Join-Path $script:postgresVolume "PG_VERSION") -Value "16`n" -NoNewline
            Set-Content -LiteralPath $script:dockerLog -Value "" -NoNewline

            $output = & bash (Join-Path $script:composeRoot "update.sh") 2>&1

            $LASTEXITCODE | Should -Be 1
            $output | Out-String | Should -Match "holds a PostgreSQL 16 cluster"
            Get-Content -LiteralPath $script:dockerLog -Raw | Should -Not -Match "compose .* pull"
        }

        It "refuses a PostgreSQL 18 cluster before pulling or recreating containers for 19" {
            $cluster = Join-Path $script:postgresVolume "18/docker"
            New-Item -ItemType Directory -Path $cluster -Force | Out-Null
            Set-Content -LiteralPath (Join-Path $cluster "PG_VERSION") -Value "18`n" -NoNewline

            $output = & bash (Join-Path $script:composeRoot "update.sh") 2>&1

            $LASTEXITCODE | Should -Be 1
            $output | Out-String | Should -Match "holds a PostgreSQL 18 cluster"
            $output | Out-String | Should -Match "pg_upgrade"
            Get-Content -LiteralPath $script:dockerLog -Raw | Should -Not -Match "compose .* (pull|up |restart)"
        }

        It "updates a PostgreSQL 19 cluster <Layout> a retained PostgreSQL 18 cluster" -ForEach @(
            @{ Layout = "without" },
            @{ Layout = "with" }
        ) {
            if ($Layout -eq "with") {
                $old = New-Item -ItemType Directory -Path (Join-Path $script:postgresVolume "18/docker") -Force
                Set-Content -LiteralPath (Join-Path $old.FullName "PG_VERSION") -Value "18`n" -NoNewline
            }
            $cluster = Join-Path $script:postgresVolume "19/docker"
            New-Item -ItemType Directory -Path $cluster -Force | Out-Null
            Set-Content -LiteralPath (Join-Path $cluster "PG_VERSION") -Value "19`n" -NoNewline

            $output = & bash (Join-Path $script:composeRoot "update.sh") 2>&1

            $LASTEXITCODE | Should -Be 0 -Because ($output | Out-String)
            $output | Out-String | Should -Match "Update complete"
            Get-Content -LiteralPath $script:dockerLog -Raw | Should -Match "compose .* pull"
        }

        It "does not inspect or block when the PostgreSQL volume does not exist" {
            $output = & bash (Join-Path $script:composeRoot "update.sh") 2>&1

            $LASTEXITCODE | Should -Be 0 -Because ($output | Out-String)
            $calls = Get-Content -LiteralPath $script:dockerLog -Raw
            $calls | Should -Not -Match "(?m)^run "
            $calls | Should -Match "compose .* pull"
        }

        It "fails closed when Docker volumes cannot be listed" {
            $env:DOCKER_VOLUME_LS_FAIL = "1"

            $output = & bash (Join-Path $script:composeRoot "update.sh") 2>&1

            $LASTEXITCODE | Should -Be 1
            $output | Out-String | Should -Match "cannot list Docker volumes"
            Get-Content -LiteralPath $script:dockerLog -Raw | Should -Not -Match "compose .* pull"
        }

        It "fails closed when the PostgreSQL volume cannot be read" {
            New-Item -ItemType Directory -Path $script:postgresVolume -Force | Out-Null
            $env:DOCKER_RUN_FAIL = "1"

            $output = & bash (Join-Path $script:composeRoot "update.sh") 2>&1

            $LASTEXITCODE | Should -Be 1
            $output | Out-String | Should -Match "cannot read the layout of the PostgreSQL volume"
            Get-Content -LiteralPath $script:dockerLog -Raw | Should -Not -Match "compose .* pull"
        }

        It "fails closed when the configuration names no PostgreSQL image to inspect with" {
            New-Item -ItemType Directory -Path $script:postgresVolume -Force | Out-Null
            $env:DOCKER_CONFIGURED_POSTGRES = ""

            $output = & bash (Join-Path $script:composeRoot "update.sh") 2>&1

            $LASTEXITCODE | Should -Be 1
            $output | Out-String | Should -Match "cannot read the layout of the PostgreSQL volume"
            Get-Content -LiteralPath $script:dockerLog -Raw | Should -Not -Match "(?m)^run "
        }
    }

    It "drops Keycloak with application state during reset" {
        $attempted = Join-Path $script:composeRoot ".bootstrap/bootstrap-attempted"
        $complete = Join-Path $script:composeRoot ".bootstrap/bootstrap-complete"
        $keycloakRef = Join-Path $script:composeRoot ".bootstrap/keycloak-image"
        New-Item -ItemType File -Path $attempted, $complete, $keycloakRef -Force | Out-Null

        & bash (Join-Path $script:composeRoot "reset.sh") --force

        $LASTEXITCODE | Should -Be 0
        $calls = Get-Content -LiteralPath $script:dockerLog -Raw
        $calls | Should -Match 'compose -f docker-compose\.yml -f keycloak\.compose\.yml --env-file \.env down -v'
        $calls | Should -Match 'compose -f docker-compose\.yml -f keycloak\.compose\.yml --env-file \.env up -d --no-deps'
        Test-Path -LiteralPath $attempted | Should -BeFalse
        Test-Path -LiteralPath $complete | Should -BeFalse
        Test-Path -LiteralPath (Join-Path $script:composeRoot ".bootstrap/reset-pending") | Should -BeFalse
        # The old volume/reference is gone, and the freshly recreated Keycloak container records
        # the actual image associated with its new H2 volume.
        Get-Content -LiteralPath $keycloakRef -Raw | Should -Be "$script:keycloakImage`n"
    }

    It "retains the reset sentinel when the destructive reset fails" {
        $dockerStub = Join-Path $script:binRoot "docker"
        Set-Content -LiteralPath $dockerStub -Value @'
#!/usr/bin/env bash
printf '%s\n' "$*" >> "$DOCKER_LOG"
exit 17
'@ -NoNewline
        & chmod +x $dockerStub

        & bash (Join-Path $script:composeRoot "reset.sh") --force 2>&1 | Out-Null

        $LASTEXITCODE | Should -Be 17
        Test-Path -LiteralPath (Join-Path $script:composeRoot ".bootstrap/reset-pending") | Should -BeTrue
    }

    It "refuses a non-interactive reset without an explicit force flag" {
        $output = & bash (Join-Path $script:composeRoot "reset.sh") 2>&1

        $LASTEXITCODE | Should -Be 1
        $output | Out-String | Should -Match "refusing to drop"
        Test-Path -LiteralPath $script:dockerLog | Should -BeFalse
    }
}

Describe "Azure VM populated template seed" {
    BeforeAll {
        $script:grandbendSource = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot "../../azure-vm/compose/seed/grandbend.sh"))
    }

    BeforeEach {
        $script:work = Join-Path ([System.IO.Path]::GetTempPath()) "dms-azure-vm-seed-$([Guid]::NewGuid().ToString('N'))"
        $script:composeRoot = Join-Path $script:work "compose"
        $script:binRoot = Join-Path $script:work "bin"
        New-Item -ItemType Directory -Path (Join-Path $script:composeRoot "seed") -Force | Out-Null
        New-Item -ItemType Directory -Path $script:binRoot -Force | Out-Null
        Copy-Item -LiteralPath $script:grandbendSource -Destination (Join-Path $script:composeRoot "seed/grandbend.sh")
        Set-Content -LiteralPath (Join-Path $script:composeRoot ".env") -Value "DATABASE_TEMPLATE_PACKAGE_VERSION=1.0.0" -NoNewline

        $script:dockerLog = Join-Path $script:work "docker.log"
        $script:dockerStdinLog = Join-Path $script:work "docker-stdin.log"
        $dockerStub = Join-Path $script:binRoot "docker"
        Set-Content -LiteralPath $dockerStub -Value @'
#!/usr/bin/env bash
printf '%s\n' "$*" >> "$DOCKER_LOG"
if [ "${1:-}" = "exec" ] && [ "${2:-}" = "-i" ]; then
  cat >> "$DOCKER_STDIN_LOG"
  [ "${ROLE_SETUP_FAILS:-0}" = "1" ] && exit 1
fi
exit 0
'@ -NoNewline
        & chmod +x $dockerStub

        $curlStub = Join-Path $script:binRoot "curl"
        Set-Content -LiteralPath $curlStub -Value @'
#!/usr/bin/env bash
out=""
while [ $# -gt 0 ]; do
  if [ "$1" = "-o" ]; then out="$2"; shift; fi
  shift
done
[ -n "$out" ] || exit 1
python3 - "$out" <<'PY'
import sys, zipfile
with zipfile.ZipFile(sys.argv[1], "w") as z:
    z.writestr("template.sql", 'CREATE SCHEMA edfi;\nCREATE TABLE dms."EffectiveSchema" ();\n')
PY
'@ -NoNewline
        & chmod +x $curlStub

        $script:originalPath = $env:PATH
        $env:PATH = "$script:binRoot$([IO.Path]::PathSeparator)$env:PATH"
        $env:DOCKER_LOG = $script:dockerLog
        $env:DOCKER_STDIN_LOG = $script:dockerStdinLog
    }

    AfterEach {
        $env:PATH = $script:originalPath
        foreach ($name in @("DOCKER_LOG", "DOCKER_STDIN_LOG", "ROLE_SETUP_FAILS")) {
            Remove-Item "Env:$name" -ErrorAction SilentlyContinue
        }
        if (Test-Path -LiteralPath $script:work) {
            Remove-Item -LiteralPath $script:work -Recurse -Force -ErrorAction SilentlyContinue
        }
    }

    It "creates the locked-down enqueue owner role before restoring the template" {
        $output = & bash (Join-Path $script:composeRoot "seed/grandbend.sh") edfi_st edfi_mt 2>&1

        $LASTEXITCODE | Should -Be 0 -Because ($output | Out-String)
        $roleSetup = Select-String -LiteralPath $script:dockerLog -Pattern "exec -i dms-sec-postgres psql .*-d postgres"
        $restores = @(Select-String -LiteralPath $script:dockerLog -Pattern "-f /tmp/grandbend.sql")
        $roleSetup | Should -Not -BeNullOrEmpty
        $restores.Count | Should -Be 2
        $roleSetup.LineNumber | Should -BeLessThan $restores[0].LineNumber
        $roleSql = Get-Content -LiteralPath $script:dockerStdinLog -Raw
        $roleSql | Should -Match 'CREATE ROLE "edfi_dms_enqueue_owner" WITH NOLOGIN NOINHERIT NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS;'
        $roleSql | Should -Match "exists but is not locked down"
    }

    It "reseeds the data store source identity inside each restore transaction" {
        $output = & bash (Join-Path $script:composeRoot "seed/grandbend.sh") edfi_st edfi_mt 2>&1

        $LASTEXITCODE | Should -Be 0 -Because ($output | Out-String)
        $log = Get-Content -LiteralPath $script:dockerLog -Raw
        $restores = [regex]::Matches($log, '(?s)psql -v ON_ERROR_STOP=1 --single-transaction -U postgres -d (edfi_st|edfi_mt) -f /tmp/grandbend\.sql -c (.*?)END\s*\$\$;')
        $restores.Count | Should -Be 2
        foreach ($restore in $restores) {
            $reseed = $restore.Groups[2].Value
            $reseed | Should -Match 'UPDATE "dms"\."DataStoreIdentity"'
            $reseed | Should -Match 'SET "SourceIdentity" = gen_random_uuid\(\)'
            $reseed | Should -Match 'GET DIAGNOSTICS _updated_count = ROW_COUNT'
        }
    }

    It "does not restore when the enqueue owner role cannot be ensured" {
        $env:ROLE_SETUP_FAILS = "1"

        $output = & bash (Join-Path $script:composeRoot "seed/grandbend.sh") edfi_st 2>&1

        $LASTEXITCODE | Should -Be 1
        $output | Out-String | Should -Match "edfi_dms_enqueue_owner"
        Get-Content -LiteralPath $script:dockerLog -Raw | Should -Not -Match "-f /tmp/grandbend.sql"
    }
}

Describe "Azure VM Data Standard selection" {
    BeforeAll {
        $script:composeRoot = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot "../../azure-vm/compose"))
    }

    It "passes CONFIGURATION_SERVICE_DATA_STANDARD_VERSION to both config services, defaulting to 5.2" {
        $compose = Get-Content -LiteralPath (Join-Path $script:composeRoot "docker-compose.yml") -Raw

        $sharedEnvironment = [regex]::Match($compose, '(?ms)^x-cms-common-env: &cms-common-env\s*\n(.*?)(?=^\S)').Groups[1].Value
        $sharedEnvironment | Should -Match 'ClaimsOptions__DataStandardVersion:\s*"\$\{CONFIGURATION_SERVICE_DATA_STANDARD_VERSION:-5\.2\}"'
        foreach ($service in @("st-config", "mt-config")) {
            $serviceBlock = [regex]::Match($compose, "(?ms)^  ${service}:\s*\n(.*?)(?=^  \S)").Groups[1].Value
            $serviceBlock | Should -Match '<<: \*cms-common-env' -Because "$service must inherit the shared claims settings"
        }
    }

    It "declares the Data Standard 5.2 default in .env.example" {
        Get-Content -LiteralPath (Join-Path $script:composeRoot ".env.example") -Raw |
            Should -Match '(?m)^CONFIGURATION_SERVICE_DATA_STANDARD_VERSION=5\.2\r?$'
    }

    It "disables data store management in both config services, because provisioning is not configured" {
        $compose = Get-Content -LiteralPath (Join-Path $script:composeRoot "docker-compose.yml") -Raw

        $compose | Should -Not -Match 'DmsDataStoreProvisioning__'
        $sharedEnvironment = [regex]::Match($compose, '(?ms)^x-cms-common-env: &cms-common-env\s*\n(.*?)(?=^\S)').Groups[1].Value
        $sharedEnvironment | Should -Match '(?m)^\s*AppSettings__EnableDataStoreManagement:\s*"false"\r?$'
        foreach ($service in @("st-config", "mt-config")) {
            $serviceBlock = [regex]::Match($compose, "(?ms)^  ${service}:\s*\n(.*?)(?=^  \S)").Groups[1].Value
            $serviceBlock | Should -Match '<<: \*cms-common-env' -Because "$service must inherit the shared management setting"
            $serviceBlock | Should -Not -Match 'EnableDataStoreManagement' -Because "$service must not override the shared setting"
        }
    }
}

Describe "Azure VM review variant applications" {
    BeforeAll {
        Import-Module ([System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot "../../azure-vm/compose/bootstrap/review-variants.psm1"))) -Force
    }

    AfterAll {
        Remove-Module review-variants -ErrorAction SilentlyContinue
    }

    BeforeEach {
        $script:existingApplications = @()
        $script:existingVendors = @()
        $script:dataStores = @(
            [pscustomobject]@{ id = 3; name = "Some Other Store" },
            [pscustomobject]@{ id = 7; name = "Single-Tenant Data Store" },
            [pscustomobject]@{ id = 8; name = "MT Data Store (tenant1 2025)" },
            [pscustomobject]@{ id = 9; name = "MT Data Store (tenant2 2025)" }
        )
        Mock Get-CmsToken -ModuleName review-variants { "token" }
        # Invoke-RestMethod emits a JSON array as ONE object; the mocks reproduce that.
        Mock Invoke-RestMethod -ModuleName review-variants -ParameterFilter { $Uri -like "*v3/dataStores*" } {
            Write-Output -NoEnumerate -InputObject @($script:dataStores)
        }
        Mock Invoke-RestMethod -ModuleName review-variants -ParameterFilter { $Uri -like "*v3/applications*" } {
            Write-Output -NoEnumerate -InputObject @($script:existingApplications)
        }
        Mock Invoke-RestMethod -ModuleName review-variants -ParameterFilter { $Uri -like "*v3/vendors*" } {
            Write-Output -NoEnumerate -InputObject @($script:existingVendors)
        }
        Mock Add-Vendor -ModuleName review-variants { 100 }
        Mock Add-Application -ModuleName review-variants { @{ Id = 1; Key = "key"; Secret = "secret" } }
    }

    It "defines the four requested claim-set, EdOrg and namespace variants" {
        $variants = @(Get-ReviewVariant)

        @($variants | ForEach-Object { "$($_.ClaimSet)|$($_.EducationOrganizationIds -join ',')|$($_.NamespacePrefixes)" }) | Should -Be @(
            "SISVendor|255901|uri://ed-fi.org",
            "SISVendor|255901107|uri://ed-fi.org",
            "AssessmentVendor|255901|uri://one.example.com",
            "EdFiSandbox|255901|uri://ed-fi.org"
        )
    }

    It "gives the Ed-Fi namespace variants the full-access applications' namespace prefix" {
        # Namespace authorization is a starts-with match, and the sample data stores some records
        # under exactly uri://ed-fi.org, so a trailing slash would hide them from these keys only.
        $bootstrap = Get-Content -LiteralPath (Join-Path $PSScriptRoot "../../azure-vm/compose/bootstrap/bootstrap.ps1") -Raw
        $fullAccess = [regex]::Match($bootstrap, '(?s)function New-ReviewApplication\b.*?-NamespacePrefixes "([^"]+)"').Groups[1].Value
        $fullAccess | Should -Be "uri://ed-fi.org"

        @(Get-ReviewVariant | Where-Object { $_.ClaimSet -ne "AssessmentVendor" } | ForEach-Object { $_.NamespacePrefixes } | Sort-Object -Unique) |
            Should -Be @($fullAccess)
    }

    It "creates every variant in all three deployments, bound to each deployment's data store" {
        $created = @(Add-ReviewVariantSet -Deployment (Get-ReviewDeployment -BaseUrl "https://host/") -AdminClientId "admin" -AdminClientSecret "secret")

        $created.Count | Should -Be 12
        foreach ($expected in @(@{ Tenant = ""; DataStoreId = 7 }, @{ Tenant = "tenant1"; DataStoreId = 8 }, @{ Tenant = "tenant2"; DataStoreId = 9 })) {
            Should -Invoke Add-Application -ModuleName review-variants -Times 4 -Exactly -ParameterFilter {
                $Tenant -eq $expected.Tenant -and $DataStoreIds.Count -eq 1 -and $DataStoreIds[0] -eq $expected.DataStoreId
            }
        }
        Should -Invoke Add-Application -ModuleName review-variants -Times 1 -Exactly -ParameterFilter {
            $Tenant -eq "tenant2" -and $ClaimSetName -eq "SISVendor" -and $EducationOrganizationIds -contains 255901107
        }
        Should -Invoke Add-Vendor -ModuleName review-variants -Times 3 -Exactly -ParameterFilter { $NamespacePrefixes -eq "uri://one.example.com" }
    }

    It "keeps every application name within the 50-character API client name limit" {
        $created = @(Add-ReviewVariantSet -Deployment (Get-ReviewDeployment -BaseUrl "https://host") -AdminClientId "admin" -AdminClientSecret "secret")

        foreach ($name in $created.Application) {
            $name.Length | Should -BeLessOrEqual 50 -Because $name
        }
    }

    It "reuses an existing vendor, because vendor creation is create-only" {
        $script:existingVendors = @([pscustomobject]@{ id = 55; company = "Security Review Vendor (ST SISVendor School)" })

        Add-ReviewVariantSet -Deployment (Get-ReviewDeployment -BaseUrl "https://host") -AdminClientId "admin" -AdminClientSecret "secret" | Out-Null

        Should -Invoke Add-Vendor -ModuleName review-variants -Times 11 -Exactly
        Should -Invoke Add-Application -ModuleName review-variants -Times 1 -Exactly -ParameterFilter { $VendorId -eq 55 }
    }

    It "skips a variant whose application already exists" {
        $script:existingApplications = @([pscustomobject]@{ id = 4; applicationName = "Security Review ST EdFiSandbox District" })

        $created = @(Add-ReviewVariantSet -Deployment (Get-ReviewDeployment -BaseUrl "https://host") -AdminClientId "admin" -AdminClientSecret "secret" 3>$null)

        $created.Count | Should -Be 11
        Should -Invoke Add-Application -ModuleName review-variants -Times 0 -Exactly -ParameterFilter { $ApplicationName -eq "Security Review ST EdFiSandbox District" }
    }

    It "fails before creating anything when a deployment's data store is missing" {
        $script:dataStores = @([pscustomobject]@{ id = 7; name = "Single-Tenant Data Store" })

        { Add-ReviewVariantSet -Deployment (Get-ReviewDeployment -BaseUrl "https://host") -AdminClientId "admin" -AdminClientSecret "secret" } |
            Should -Throw "*MT Data Store (tenant1 2025)*"
        Should -Invoke Add-Application -ModuleName review-variants -Times 0 -Exactly
    }

    It "prints the credentials it created before a failure, because a re-run skips those applications" {
        $script:applicationCalls = 0
        Mock Add-Application -ModuleName review-variants {
            $script:applicationCalls++
            if ($script:applicationCalls -eq 2) { throw "CMS answered 500" }
            @{ Id = $script:applicationCalls; Key = "key-$script:applicationCalls"; Secret = "secret-$script:applicationCalls" }
        }

        $failure = $null
        $printed = try {
            Add-ReviewVariantSet -Deployment (Get-ReviewDeployment -BaseUrl "https://host") -AdminClientId "admin" -AdminClientSecret "secret" 6>&1
        }
        catch { $failure = $_ }

        "$failure" | Should -BeLike "*CMS answered 500*"
        $text = $printed | Out-String
        $text | Should -Match "Security Review ST SISVendor District"
        $text | Should -Match "key-1"
        $text | Should -Match "secret-1"
    }
}

Describe "Azure VM educator-prep load" {
    BeforeAll {
        Import-Module ([System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot "../../azure-vm/compose/seed/educator-prep.psm1"))) -Force
    }

    AfterAll {
        Remove-Module educator-prep -ErrorAction SilentlyContinue
    }

    BeforeEach {
        $script:work = Join-Path ([System.IO.Path]::GetTempPath()) "dms-azure-vm-edprep-$([Guid]::NewGuid().ToString('N'))"
        New-Item -ItemType Directory -Path $script:work -Force | Out-Null
    }

    AfterEach {
        if (Test-Path -LiteralPath $script:work) {
            Remove-Item -LiteralPath $script:work -Recurse -Force -ErrorAction SilentlyContinue
        }
    }

    It "selects exactly the educator-prep files the populated template excludes" {
        foreach ($name in @(
                "Candidate.xml", "Path.xml", "PerformanceEvaluation.xml", "ProfessionalDevelopment.xml", "RecruitmentAndStaffing.xml",
                "EducationOrganization-EdPrep.xml", "Survey-EdPrep.xml", "AssessmentMetadata-EdPrep.xml", "Student.xml", "StudentAssessmentSample.xml")) {
            Set-Content -LiteralPath (Join-Path $script:work $name) -Value "<x/>"
        }

        @(Get-EducatorPrepLoadFile -SampleDataDirectory $script:work) | Should -Be @(
            "Candidate.xml", "EducationOrganization-EdPrep.xml", "Path.xml", "PerformanceEvaluation.xml",
            "ProfessionalDevelopment.xml", "RecruitmentAndStaffing.xml", "Survey-EdPrep.xml"
        )
    }

    It "re-posts only kept files that reference students defined in the educator-prep files" {
        Set-Content -LiteralPath (Join-Path $script:work "Candidate.xml") -Value "<Student><StudentUniqueId>C1</StudentUniqueId></Student>"
        Set-Content -LiteralPath (Join-Path $script:work "Student.xml") -Value "<Student><StudentUniqueId>S1</StudentUniqueId></Student>"
        Set-Content -LiteralPath (Join-Path $script:work "StudentAssessmentSample.xml") -Value "<StudentReference><StudentIdentity><StudentUniqueId>C1</StudentUniqueId></StudentIdentity></StudentReference>"
        Set-Content -LiteralPath (Join-Path $script:work "StudentAssessment-ACT.xml") -Value "<StudentReference><StudentIdentity><StudentUniqueId>S1</StudentUniqueId></StudentIdentity></StudentReference>"

        @(Get-EducatorPrepRepostFile -SampleDataDirectory $script:work) | Should -Be @("StudentAssessmentSample.xml")
    }

    It "removes the loader application by the id it created, never from a listing" {
        Mock Invoke-RestMethod -ModuleName educator-prep -ParameterFilter { $Method -ne "Delete" } {
            [pscustomobject]@{ id = 42; applicationName = "EdPrep Loader (tenant1)" }
        }
        Mock Invoke-RestMethod -ModuleName educator-prep -ParameterFilter { $Method -eq "Delete" } { }

        Remove-ReviewLoaderApplication -CmsUrl "https://host/mt-config/" -Headers @{} -ApplicationId 42 -ExpectedName "EdPrep Loader (tenant1)" -Confirm:$false

        Should -Invoke Invoke-RestMethod -ModuleName educator-prep -Times 1 -Exactly -ParameterFilter {
            $Method -eq "Delete" -and $Uri -eq "https://host/mt-config/v3/applications/42"
        }
        Should -Invoke Invoke-RestMethod -ModuleName educator-prep -Times 0 -Exactly -ParameterFilter { $Uri -match 'v3/applications\?' }
    }

    It "refuses to delete when the id no longer names the loader application" {
        Mock Invoke-RestMethod -ModuleName educator-prep -ParameterFilter { $Method -ne "Delete" } {
            [pscustomobject]@{ id = 42; applicationName = "Security Review (multi-tenant/tenant1)" }
        }
        Mock Invoke-RestMethod -ModuleName educator-prep -ParameterFilter { $Method -eq "Delete" } { }

        { Remove-ReviewLoaderApplication -CmsUrl "https://host/mt-config/" -Headers @{} -ApplicationId 42 -ExpectedName "EdPrep Loader (tenant1)" -Confirm:$false } |
            Should -Throw "*refusing to delete*"
        Should -Invoke Invoke-RestMethod -ModuleName educator-prep -Times 0 -Exactly -ParameterFilter { $Method -eq "Delete" }
    }

    It "skips certificate checks for its CMS calls under -Insecure but never for the BulkLoadClient download" {
        # Template-Management force-reimports Dms-Management, so the instance educator-prep calls can be
        # one that Get-Module no longer lists; only resolving the commands themselves reaches it. The
        # download comes from the public package feed with no hash check, so it keeps TLS verification.
        Import-Module ([System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot "../../azure-vm/compose/bootstrap/review-variants.psm1"))) -Force
        $educatorPrep = Get-Module educator-prep

        try {
            Disable-ReviewCertificateCheck -Module $educatorPrep

            $skips = & $educatorPrep {
                $result = @{ "educator-prep" = [bool]$PSDefaultParameterValues["Invoke-RestMethod:SkipCertificateCheck"] }
                foreach ($name in @("Get-CmsToken", "Add-Vendor", "Add-Application", "Get-BulkLoadClient")) {
                    $result[$name] = & (Get-Command $name).Module {
                        "{0}/{1}" -f [bool]$PSDefaultParameterValues["Invoke-RestMethod:SkipCertificateCheck"], [bool]$PSDefaultParameterValues["Invoke-WebRequest:SkipCertificateCheck"]
                    }
                }
                $result
            }
            $skips["educator-prep"] | Should -BeTrue
            foreach ($name in @("Get-CmsToken", "Add-Vendor", "Add-Application")) {
                $skips[$name] | Should -Be "True/True" -Because "$name calls the CMS through the gateway"
            }
            $skips["Get-BulkLoadClient"] | Should -Be "False/False"
        }
        finally {
            $global:PSDefaultParameterValues.Remove("Invoke-RestMethod:SkipCertificateCheck")
            $global:PSDefaultParameterValues.Remove("Invoke-WebRequest:SkipCertificateCheck")
            Remove-Module review-variants -ErrorAction SilentlyContinue
        }
    }

    It "clears the BulkLoadClient's record cache before every pass so a re-run sends every record" {
        # The client skips every record listed in the newest *.hash file in its working folder, so a
        # re-run into recreated databases would silently miss records; Build-Template's -ForceReloadData
        # clears the same files.
        $script:clientWork = (New-Item -ItemType Directory -Path (Join-Path $script:work "work-ST/client") -Force).FullName
        foreach ($name in @("639269944027118911.hash", "639269945459902762.hash", "metadata.json")) {
            Set-Content -LiteralPath (Join-Path $script:clientWork $name) -Value "cached"
        }
        $script:hashesAtRun = $null
        Mock docker -ModuleName educator-prep {
            $script:hashesAtRun = @(Get-ChildItem -LiteralPath $script:clientWork -Filter "*.hash")
            $global:LASTEXITCODE = 0
        }

        $exitCode = Invoke-BulkLoadClientContainer -ClientDirectory (Join-Path $script:work "client/tools/net10.0/any") -DataDirectory $script:work `
            -WorkDirectory (Join-Path $script:work "work-ST") -DmsUrl "http://st-dms:8080/st-dms" -Key "key" -Secret "secret" `
            -LogPath (Join-Path $script:work "bulkload.log") -MaxConcurrentConnections 5 -MaxSimultaneousRequests 5 -MaxBufferedTasks 2 -RetryCount 5

        $exitCode | Should -Be 0
        Should -Invoke docker -ModuleName educator-prep -Times 1 -Exactly
        $script:hashesAtRun | Should -BeNullOrEmpty
        Test-Path -LiteralPath (Join-Path $script:clientWork "metadata.json") | Should -BeTrue
    }

    It "passes the bulk-load tuning to the client's -c, -l, -t and -r flags" {
        $script:dockerArgs = $null
        Mock docker -ModuleName educator-prep {
            $script:dockerArgs = @($args)
            $global:LASTEXITCODE = 0
        }

        Invoke-BulkLoadClientContainer -ClientDirectory (Join-Path $script:work "client/tools/net10.0/any") -DataDirectory $script:work `
            -WorkDirectory (Join-Path $script:work "work-ST") -DmsUrl "http://st-dms:8080/st-dms" -Key "key" -Secret "secret" `
            -LogPath (Join-Path $script:work "bulkload.log") -MaxConcurrentConnections 3 -MaxSimultaneousRequests 4 -MaxBufferedTasks 2 -RetryCount 6 | Out-Null

        $flags = @{}
        for ($i = 0; $i -lt $script:dockerArgs.Count - 1; $i++) {
            if ("$($script:dockerArgs[$i])" -in @("-c", "-l", "-t", "-r")) { $flags["$($script:dockerArgs[$i])"] = "$($script:dockerArgs[$i + 1])" }
        }
        $flags["-c"] | Should -Be "3"
        $flags["-l"] | Should -Be "4"
        $flags["-t"] | Should -Be "2"
        $flags["-r"] | Should -Be "6"
    }

    It "loads with Build-Template's bulk-load tuning so the two loaders cannot drift" {
        $script:tuning = & (Get-Module educator-prep) { Get-TemplateBulkLoadTuning -DatabaseEngine "postgresql" }
        @($script:tuning.Keys | Sort-Object) | Should -Be @("MaxBufferedTasks", "MaxConcurrentConnections", "MaxSimultaneousRequests", "RetryCount")
        Mock Get-CmsToken -ModuleName educator-prep { "token" }
        Mock Invoke-RestMethod -ModuleName educator-prep -ParameterFilter { $Uri -like "*v3/dataStores*" } {
            Write-Output -NoEnumerate -InputObject @([pscustomobject]@{ id = 7; name = "Single-Tenant Data Store" })
        }
        Mock Invoke-RestMethod -ModuleName educator-prep -ParameterFilter { $Uri -like "*v3/vendors*" } { Write-Output -NoEnumerate -InputObject @() }
        Mock Add-Vendor -ModuleName educator-prep { 100 }
        Mock Add-Application -ModuleName educator-prep { @{ Id = 42; Key = "key"; Secret = "secret" } }
        Mock Invoke-BulkLoadClientContainer -ModuleName educator-prep { 0 }
        Mock Remove-ReviewLoaderApplication -ModuleName educator-prep { }
        Set-Content -LiteralPath (Join-Path $script:work "Candidate.xml") -Value "<x/>"

        $deployment = @{ Label = "single-tenant"; Code = "ST"; CmsUrl = "https://host/st-config/"; Tenant = ""; DataStoreName = "Single-Tenant Data Store"; DmsUrl = "http://st-dms:8080/st-dms" }
        Invoke-EducatorPrepLoad -Deployment $deployment -DataDirectory $script:work -LogDirectory $script:work `
            -AdminClientId "admin" -AdminClientSecret "secret" -BulkLoadClientDirectory $script:work | Out-Null

        Should -Invoke Invoke-BulkLoadClientContainer -ModuleName educator-prep -Times 1 -Exactly -ParameterFilter {
            $MaxConcurrentConnections -eq $script:tuning.MaxConcurrentConnections -and $MaxSimultaneousRequests -eq $script:tuning.MaxSimultaneousRequests -and
            $MaxBufferedTasks -eq $script:tuning.MaxBufferedTasks -and $RetryCount -eq $script:tuning.RetryCount
        }
    }

    It "resolves the pinned BulkLoadClient from the package it downloads" {
        Mock Get-BulkLoadClient -ModuleName educator-prep { ".packages/edfi.suite3.bulkloadclient.console.1.2.3" }
        $clientDirectory = Join-Path $script:work ".packages/edfi.suite3.bulkloadclient.console.1.2.3/tools/net10.0/any"
        New-Item -ItemType Directory -Path $clientDirectory -Force | Out-Null
        Set-Content -LiteralPath (Join-Path $clientDirectory "EdFi.BulkLoadClient.Console.dll") -Value "stub"

        Get-ReviewBulkLoadClientDirectory -WorkDirectory $script:work | Should -Be (Get-Item -LiteralPath $clientDirectory).FullName
    }

    It "removes the loader application even when the bulk load fails" {
        Mock Get-CmsToken -ModuleName educator-prep { "token" }
        Mock Invoke-RestMethod -ModuleName educator-prep -ParameterFilter { $Uri -like "*v3/dataStores*" } {
            Write-Output -NoEnumerate -InputObject @([pscustomobject]@{ id = 8; name = "MT Data Store (tenant1 2025)" })
        }
        Mock Invoke-RestMethod -ModuleName educator-prep -ParameterFilter { $Uri -like "*v3/vendors*" } { Write-Output -NoEnumerate -InputObject @() }
        Mock Add-Vendor -ModuleName educator-prep { 100 }
        Mock Add-Application -ModuleName educator-prep { @{ Id = 42; Key = "key"; Secret = "secret" } }
        Mock Invoke-BulkLoadClientContainer -ModuleName educator-prep { 1 }
        Mock Remove-ReviewLoaderApplication -ModuleName educator-prep { }
        Set-Content -LiteralPath (Join-Path $script:work "Candidate.xml") -Value "<x/>"

        $deployment = @{ Label = "multi-tenant/tenant1"; Code = "T1"; CmsUrl = "https://host/mt-config/"; Tenant = "tenant1"; DataStoreName = "MT Data Store (tenant1 2025)"; DmsUrl = "http://mt-dms:8080/mt-dms/tenant1/2025" }
        $result = Invoke-EducatorPrepLoad -Deployment $deployment -DataDirectory $script:work -LogDirectory $script:work `
            -AdminClientId "admin" -AdminClientSecret "secret" -BulkLoadClientDirectory $script:work

        $result.ExitCode | Should -Be 1
        Should -Invoke Remove-ReviewLoaderApplication -ModuleName educator-prep -Times 1 -Exactly -ParameterFilter { $ApplicationId -eq 42 }
    }
}

Describe "Azure VM entry scripts" {
    BeforeAll {
        $script:seedRoot = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot "../../azure-vm/compose/seed"))
        $script:bootstrapRoot = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot "../../azure-vm/compose/bootstrap"))
    }

    BeforeEach {
        $script:work = Join-Path ([System.IO.Path]::GetTempPath()) "dms-azure-vm-entry-$([Guid]::NewGuid().ToString('N'))"
        New-Item -ItemType Directory -Path $script:work -Force | Out-Null
    }

    AfterEach {
        if (Test-Path -LiteralPath $script:work) {
            Remove-Item -LiteralPath $script:work -Recurse -Force -ErrorAction SilentlyContinue
        }
    }

    It "load-educator-prep.ps1 resolves every helper it calls after its imports" {
        # Template-Management force-reimports Package-Management and Dms-Management as nested modules,
        # which can drop copies imported earlier; the script must still resolve every helper.
        $output = & pwsh -NoProfile -File (Join-Path $script:seedRoot "load-educator-prep.ps1") -SampleDataDirectory $script:work 2>&1

        $LASTEXITCODE | Should -Not -Be 0
        $output | Out-String | Should -Match "No educator-prep files found"
    }

    It "add-review-variants.ps1 refuses an existing -OutFile before anything else, so a re-run cannot overwrite saved secrets" {
        # The env file is missing on purpose: the refusal must come before the script reads it.
        $outFile = Join-Path $script:work "review-variants.json"
        Set-Content -LiteralPath $outFile -Value '[{"Key":"saved"}]' -NoNewline

        $output = & pwsh -NoProfile -File (Join-Path $script:bootstrapRoot "add-review-variants.ps1") -OutFile $outFile -EnvFile (Join-Path $script:work "missing.env") 2>&1

        $LASTEXITCODE | Should -Not -Be 0
        $output | Out-String | Should -Match "already exists"
        Get-Content -LiteralPath $outFile -Raw | Should -Be '[{"Key":"saved"}]'
    }
}

Describe "Azure VM Swagger UI" {
    BeforeAll {
        $script:azureVmRoot = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot "../../azure-vm"))
        $script:initializer = Join-Path $script:azureVmRoot "compose/swagger-ui/swagger-initializer.js"
        # Loads the initializer into a bare `window`, exposes its pure helpers, and prints the JSON
        # result of the expression in $args[1]. The Pester DMS lane runs on ubuntu-latest, which ships Node.js.
        $script:runHelper = {
            param([string]$Expression)
            $program = "const fs = require('fs'); const window = {}; eval(fs.readFileSync(process.argv[1], 'utf8')); " +
                "const h = window.EdFiReviewSwagger; console.log(JSON.stringify($Expression));"
            $output = & node -e $program $script:initializer 2>&1
            $LASTEXITCODE | Should -Be 0 -Because ($output | Out-String)
            return ($output | Out-String | ConvertFrom-Json)
        }
    }

    It "serves Swagger UI behind the gateway at /swagger/" {
        $compose = Get-Content -LiteralPath (Join-Path $script:azureVmRoot "compose/docker-compose.yml") -Raw
        $service = [regex]::Match($compose, "(?ms)^  swagger-ui:\s*\n(.*?)(?=^  \S|^\S)").Groups[1].Value
        $service | Should -Match '<<: \*app-defaults' -Because "the service needs the shared logging cap and network"
        $service | Should -Match 'image: nginx:1\.31-alpine'
        $service | Should -Match '\.\./\.\./docker-compose/custom-swagger-ui:[^\s]*:ro'
        $service | Should -Match '\./swagger-ui:[^\s]*:ro'

        $gateway = Get-Content -LiteralPath (Join-Path $script:azureVmRoot "compose/nginx/default.conf.template") -Raw
        $gateway | Should -Match '(?ms)location /swagger/ \{.*?set \$u_swagger swagger-ui;.*?proxy_pass http://\$u_swagger:80'
        $gateway | Should -Match 'location = /swagger \{\s*return 301 /swagger/;'
        $gateway | Should -Match '<a href="/swagger/">'
    }

    It "starts Swagger UI with the infrastructure in every start path" {
        foreach ($file in @("compose/up.sh", "compose/reset.sh", "provision/setup-env.ps1", "provision/MANUAL.md")) {
            Get-Content -LiteralPath (Join-Path $script:azureVmRoot $file) -Raw |
                Should -Match 'postgres keycloak st-config mt-config pgadmin swagger-ui gateway' -Because $file
        }
    }

    It "lists every DMS and Configuration Service definition, without Discovery, as same-origin paths" {
        $stList = '[{"name":"Resources","endpointUri":"https://host.example/st-dms/metadata/specifications/resources-spec.json"},{"name":"Discovery","endpointUri":"https://host.example/st-dms/metadata/specifications/discovery-spec.json"},{"name":"Change-Queries","endpointUri":"https://host.example/st-dms/metadata/changequeries/v1/swagger.json"}]'
        $mtList = '[{"name":"Resources","endpointUri":"https://host.example/mt-dms/t1/2025/metadata/specifications/resources-spec.json"}]'

        $definitions = & $script:runHelper "h.buildDefinitions($stList, $mtList, ['t1', 't2'], '2025')"

        @($definitions | ForEach-Object { "$($_.name)|$($_.url)" }) | Should -Be @(
            "Single-tenant DMS: Resources|/st-dms/metadata/specifications/resources-spec.json",
            "Single-tenant DMS: Change-Queries|/st-dms/metadata/changequeries/v1/swagger.json",
            "Multi-tenant DMS: Resources|/mt-dms/t1/2025/metadata/specifications/resources-spec.json",
            "Single-tenant Configuration Service|/st-config/openapi/v1.json",
            "Multi-tenant Configuration Service (t1)|/mt-config/openapi/v1.json?tenant=t1",
            "Multi-tenant Configuration Service (t2)|/mt-config/openapi/v1.json?tenant=t2"
        )
    }

    It "falls back to the default DMS definitions when a stack's specification list is unavailable" {
        $definitions = & $script:runHelper "h.buildDefinitions([], null, ['t1', 't2'], '2025')"

        @($definitions | Select-Object -First 4 | ForEach-Object { "$($_.name)|$($_.url)" }) | Should -Be @(
            "Single-tenant DMS: Resources|/st-dms/metadata/specifications/resources-spec.json",
            "Single-tenant DMS: Descriptors|/st-dms/metadata/specifications/descriptors-spec.json",
            "Multi-tenant DMS: Resources|/mt-dms/t1/2025/metadata/specifications/resources-spec.json",
            "Multi-tenant DMS: Descriptors|/mt-dms/t1/2025/metadata/specifications/descriptors-spec.json"
        )
    }

    It "groups a lone untagged operation under its path in both Swagger UIs (shared plugin)" {
        $plugin = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot "../custom-swagger-ui/edfi-single-operation-group.js"))
        $program = "const fs = require('fs'); const window = {}; eval(fs.readFileSync(process.argv[1], 'utf8')); " +
            "const wrap = window.EdFiSingleOperationGroup().statePlugins.spec.wrapActions.updateSpec; let seen; " +
            "wrap(s => { seen = s; })(JSON.stringify({ paths: { '/availableChangeVersions': { get: { description: 'Versions' } } } })); const lone = JSON.parse(seen); " +
            "wrap(s => { seen = s; })({ paths: { '/a': { get: { tags: ['a'] } } } }); " +
            "console.log(JSON.stringify({ tags: lone.paths['/availableChangeVersions'].get.tags, groups: lone.tags, tagged: seen.paths['/a'].get.tags }));"
        $output = & node -e $program $plugin 2>&1
        $LASTEXITCODE | Should -Be 0 -Because ($output | Out-String)
        $result = $output | Out-String | ConvertFrom-Json

        @($result.tags) | Should -Be @("availableChangeVersions")
        $result.groups[0].name | Should -Be "availableChangeVersions"
        $result.groups[0].description | Should -Be "Versions"
        @($result.tagged) | Should -Be @("a")
        foreach ($index in @("../custom-swagger-ui/index.html", "../../azure-vm/compose/swagger-ui/index.html")) {
            Get-Content -LiteralPath ([System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot $index))) -Raw |
                Should -Match '<script src="edfi-single-operation-group\.js"></script>' -Because $index
        }
    }

    It "adds the missing OAuth2 client-credentials scheme to the Configuration Service specs only" {
        $patched = & $script:runHelper "h.withConfigurationServiceSecurity({openapi:'3.1.1', paths:{}}, '/mt-config/openapi/v1.json?tenant=t1', 'https://host.example')"
        $scheme = $patched.components.securitySchemes.oauth2_client_credentials
        $scheme.flows.clientCredentials.tokenUrl | Should -Be "https://host.example/mt-config/connect/token"
        @($scheme.flows.clientCredentials.scopes.PSObject.Properties.Name) | Should -Be @("edfi_admin_api/full_access", "edfi_admin_api/readonly_access")
        $patched.security[0].PSObject.Properties.Name | Should -Be "oauth2_client_credentials"

        $dms = & $script:runHelper "h.withConfigurationServiceSecurity({openapi:'3.0.0', paths:{}}, '/st-dms/metadata/specifications/resources-spec.json', 'https://host.example')"
        $dms.PSObject.Properties.Name | Should -Not -Contain "components"
    }

    It "sends the Tenant header only to the multi-tenant Configuration Service, for the selected tenant" {
        $results = & $script:runHelper "[h.tenantForRequest('https://host.example/mt-config/openapi/v1.json?tenant=t2', null), h.tenantForRequest('https://host.example/mt-config/v3/vendors', '/mt-config/openapi/v1.json?tenant=t1'), h.tenantForRequest('https://host.example/mt-config/connect/token', '/mt-config/openapi/v1.json?tenant=t2'), h.tenantForRequest('https://host.example/st-config/v3/vendors', '/st-config/openapi/v1.json'), h.tenantForRequest('https://host.example/mt-dms/t1/2025/data/ed-fi/schools', '/mt-config/openapi/v1.json?tenant=t1')]"

        @($results) | Should -Be @("t2", "t1", "t2", $null, $null)
    }

    It "moves the client credentials Swagger UI sends as HTTP Basic into the Configuration Service token form" {
        # Swagger UI's client-credentials flow only sends an Authorization: Basic header; Configuration Service
        # images up to 8.1.0-beta.0.1 read client_id and client_secret only from the form body under Keycloak
        # and answer 400 without them.
        $results = & $script:runHelper ("[" +
            "h.withClientCredentialsInBody({ url: 'https://host.example/mt-config/connect/token', headers: { Authorization: 'Basic ' + btoa('cid:se:cret'), Tenant: 't1' }, body: 'grant_type=client_credentials&scope=edfi_admin_api%2Ffull_access' }), " +
            "h.withClientCredentialsInBody({ url: 'https://host.example/st-dms/oauth/token', headers: { Authorization: 'Basic ' + btoa('key:secret') }, body: 'grant_type=client_credentials' }), " +
            "h.withClientCredentialsInBody({ url: 'https://host.example/st-config/v3/vendors', headers: { Authorization: 'Bearer token' } })]")

        $form = [System.Web.HttpUtility]::ParseQueryString($results[0].body)
        $form["grant_type"] | Should -Be "client_credentials"
        $form["scope"] | Should -Be "edfi_admin_api/full_access"
        $form["client_id"] | Should -Be "cid"
        $form["client_secret"] | Should -Be "se:cret"
        @($results[0].headers.PSObject.Properties.Name) | Should -Be @("Tenant")
        $results[1].headers.Authorization | Should -BeLike "Basic *" -Because "the DMS token endpoint takes HTTP Basic"
        $results[1].body | Should -Be "grant_type=client_credentials"
        $results[2].headers.Authorization | Should -Be "Bearer token"
    }
}

Describe "Azure VM gateway security headers" {
    BeforeAll {
        $template = Join-Path $PSScriptRoot "../../azure-vm/compose/nginx/default.conf.template"
        $gateway = Get-Content -LiteralPath ([System.IO.Path]::GetFullPath($template)) -Raw
        $tlsServer = [regex]::Match($gateway, '(?ms)^server \{\s*\n    listen 443 ssl;\s*\n.*?^\}').Value
        $parts = $tlsServer -split '(?m)^    location '
        $script:serverLevel = $parts[0]
        $script:locations = @($parts | Select-Object -Skip 1)
    }

    It "keeps its own HSTS policy authoritative over the applications'" {
        $script:serverLevel | Should -Match 'proxy_hide_header Strict-Transport-Security;' -Because "nginx appends add_header after the upstream field, and browsers honor only the first"
        $script:serverLevel | Should -Match 'add_header Strict-Transport-Security "max-age=31536000; includeSubDomains" always;'
    }

    It "sets no headers inside a location, which would stop the server-level header directives from being inherited" {
        $script:locations.Count | Should -BeGreaterThan 0
        foreach ($location in $script:locations) {
            $location | Should -Not -Match '(?m)^\s*(add_header|proxy_hide_header)\s' -Because "location $($location.Split("`n")[0])"
        }
    }
}

Describe "Azure VM ODS parity check" {
    BeforeAll {
        $script:paritySource = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot "../../azure-vm/compose/seed/check-ods-parity.py"))
    }

    BeforeEach {
        $script:work = Join-Path ([System.IO.Path]::GetTempPath()) "dms-azure-vm-parity-$([Guid]::NewGuid().ToString('N'))"
        $script:binRoot = Join-Path $script:work "bin"
        New-Item -ItemType Directory -Path $script:binRoot -Force | Out-Null
        $script:template = Join-Path $script:work "template.nupkg"
        @'
import sys, zipfile
sql = (
    "COPY edfi.school (schoolid) FROM stdin;\n1\n2\n\\.\n"
    "COPY edfi.student (studentusi) FROM stdin;\n1\n2\n3\n\\.\n"
    "COPY edfi.schoolyeartype (schoolyear) FROM stdin;\n2025\n2050\n\\.\n"
    "COPY edfi.descriptor (descriptorid) FROM stdin;\n1\n\\.\n"
)
with zipfile.ZipFile(sys.argv[1], "w") as z:
    z.writestr("EdFi.Ods.Populated.Template.sql", sql)
'@ | & python3 - $script:template
        $dockerStub = Join-Path $script:binRoot "docker"
        Set-Content -LiteralPath $dockerStub -Value @'
#!/usr/bin/env bash
printf 'school|2\nstudent|%s\nschoolyeartype|1\n__descriptors__|1\n' "${DMS_STUDENTS:-3}"
'@ -NoNewline
        & chmod +x $dockerStub
        $script:originalPath = $env:PATH
        $env:PATH = "$script:binRoot$([IO.Path]::PathSeparator)$env:PATH"
    }

    AfterEach {
        $env:PATH = $script:originalPath
        Remove-Item Env:DMS_STUDENTS -ErrorAction SilentlyContinue
        if (Test-Path -LiteralPath $script:work) {
            Remove-Item -LiteralPath $script:work -Recurse -Force -ErrorAction SilentlyContinue
        }
    }

    It "passes when only allowed tables differ" {
        $output = & python3 $script:paritySource --template $script:template --database edfi_st --allow-diff schoolyeartype 2>&1

        $LASTEXITCODE | Should -Be 0 -Because ($output | Out-String)
        $output | Out-String | Should -Match "schoolyeartype .*allowed"
    }

    It "fails when a table that must match differs" {
        $env:DMS_STUDENTS = "2"

        $output = & python3 $script:paritySource --template $script:template --database edfi_st --allow-diff schoolyeartype 2>&1

        $LASTEXITCODE | Should -Be 1
        $output | Out-String | Should -Match "student .*3.*2"
    }
}

# setup-env.ps1 and bootstrap.ps1 run against a copied deployment folder, with Docker, curl and bash replaced by
# functions and Start-Sleep mocked, so no container starts. Docker calls are logged without values; no secret is printed.
Describe "Azure VM setup-env.ps1 reader credential override and dollar guards" {
    BeforeAll {
        $script:azureVmRoot = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot "../../azure-vm"))
        $script:dockerComposeRoot = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot ".."))
        $script:setupEnv = Join-Path $script:azureVmRoot "provision/setup-env.ps1"
        $script:bootstrap = Join-Path $script:azureVmRoot "compose/bootstrap/bootstrap.ps1"

        function docker { Add-Content -LiteralPath $env:AZURE_SETUP_DOCKER_LOG -Value ($args -join " ") }
        function curl { "200" }
        function bash { }
        Mock Start-Sleep { }

        function Invoke-SetupEnv {
            $global:LASTEXITCODE = 0
            $null = & $script:setupEnv -PublicHost "test.example" -RepoDir $script:repoDir -SkipBootstrap -StartDms
        }

        function Get-ComposeUpCall {
            if (-not (Test-Path -LiteralPath $env:AZURE_SETUP_DOCKER_LOG)) { return @() }
            return @(Get-Content -LiteralPath $env:AZURE_SETUP_DOCKER_LOG | Where-Object { $_ -like "compose * up *" })
        }

        function Write-EnvironmentFileValue {
            param([string] $Path, [string] $Key, [string] $Value)
            $lines = @(Get-Content -LiteralPath $Path | Where-Object { $_ -notmatch "^$([regex]::Escape($Key))=" }) + "$Key=$Value"
            Set-Content -LiteralPath $Path -Value $lines
        }

        # A synthetic secret in the CMS generator's alphabet: single quotes do not lift the deployment scripts' rule.
        $script:dollarSecret = "'Synthetic1!`$NAME-`${NAME}@#'"
    }

    BeforeEach {
        $work = Join-Path $TestDrive ([Guid]::NewGuid().ToString("N"))
        $script:repoDir = Join-Path $work "azure-vm"
        $script:deployDir = Join-Path $script:repoDir "compose"
        New-Item -ItemType Directory -Force -Path @(
            (Join-Path $script:deployDir "ssl"),
            (Join-Path $script:deployDir ".bootstrap/ApiSchema"),
            (Join-Path $work "docker-compose")
        ) | Out-Null
        Copy-Item -LiteralPath (Join-Path $script:azureVmRoot "compose/.env.example") -Destination $script:deployDir
        foreach ($module in "env-utility.psm1", "database-safety.psm1") {
            Copy-Item -LiteralPath (Join-Path $script:dockerComposeRoot $module) -Destination (Join-Path $work "docker-compose")
        }
        Set-Content -LiteralPath (Join-Path $script:deployDir "ssl/server.crt") -Value "test" -NoNewline
        Set-Content -LiteralPath (Join-Path $script:deployDir ".bootstrap/ApiSchema/core.json") -Value "{}" -NoNewline
        $env:AZURE_SETUP_DOCKER_LOG = Join-Path $work "docker.log"
    }

    AfterEach {
        Remove-Item Env:AZURE_SETUP_DOCKER_LOG -ErrorAction SilentlyContinue
        # setup-env.ps1 and bootstrap.ps1 import the copied env-utility and database-safety modules. Remove those copies,
        # or later test files that address a module by name (Get-Module env-utility) find several.
        Get-Module | Where-Object { $_.Path -and $_.Path.StartsWith($TestDrive, [StringComparison]::OrdinalIgnoreCase) } |
            Remove-Module -Force
    }

    It "starts the services with only the stack's two Compose files when no reader override exists" {
        Invoke-SetupEnv

        $calls = Get-ComposeUpCall
        $calls.Count | Should -Be 2
        $calls[0] | Should -BeExactly "compose -f docker-compose.yml -f keycloak.compose.yml --env-file .env up -d --no-deps postgres keycloak st-config mt-config pgadmin swagger-ui gateway"
        $calls[1] | Should -BeExactly "compose -f docker-compose.yml -f keycloak.compose.yml --env-file .env up -d st-dms mt-dms"
    }

    It "adds the reader override last to every service start when it exists, holding escaped dollars outside .env" {
        Set-Content -LiteralPath (Join-Path $script:deployDir "reader.compose.override.yml") -Value @'
services:
  st-config:
    environment:
      DmsEducationOrganizationProjectionSettings__Credentials__ClientSecret: "Synthetic1!$$NAME"
'@

        Invoke-SetupEnv

        $calls = Get-ComposeUpCall
        $calls.Count | Should -Be 2
        $calls[0] | Should -BeExactly "compose -f docker-compose.yml -f keycloak.compose.yml -f reader.compose.override.yml --env-file .env up -d --no-deps postgres keycloak st-config mt-config pgadmin swagger-ui gateway"
        $calls[1] | Should -BeExactly "compose -f docker-compose.yml -f keycloak.compose.yml -f reader.compose.override.yml --env-file .env up -d st-dms mt-dms"
    }

    It "refuses an untouched copy of the example before writing .env or starting any service" {
        $example = Join-Path $script:azureVmRoot "compose/reader.compose.override.example.yml"
        Copy-Item -LiteralPath $example -Destination (Join-Path $script:deployDir "reader.compose.override.yml")
        $placeholderLines = @(Select-String -LiteralPath $example -Pattern "CHANGEME_" |
                Where-Object { $_.Line -notmatch "^\s*#" } | ForEach-Object LineNumber)

        $failure = { Invoke-SetupEnv } | Should -Throw -PassThru

        $failure.Exception.Message | Should -BeLikeExactly "reader.compose.override.yml still holds example CHANGEME_ values (line(s) $($placeholderLines -join ', '))*delete the entries you do not need (see reader.compose.override.example.yml)*"
        $failure.Exception.Message | Should -Not -BeLike "*CHANGEME_st*"
        Test-Path -LiteralPath (Join-Path $script:deployDir ".env") | Should -BeFalse
        # Only the read-only Docker reachability check ran before the refusal.
        @(Get-Content -LiteralPath $env:AZURE_SETUP_DOCKER_LOG) | Should -BeExactly @("info")
    }

    It "refuses configured tenant entries beside a leftover single-tenant placeholder, without revealing a value" {
        Set-Content -LiteralPath (Join-Path $script:deployDir "reader.compose.override.yml") -Value @'
services:
  st-config:
    environment:
      DmsEducationOrganizationProjectionSettings__Credentials__ClientId: CHANGEME_st_reader_key
      DmsEducationOrganizationProjectionSettings__Credentials__ClientSecret: "Sentinel-st-secret1!"
  mt-config:
    environment:
      DmsEducationOrganizationProjectionSettings__TenantCredentials__tenant1__ClientId: "Sentinel-t1-key"
      DmsEducationOrganizationProjectionSettings__TenantCredentials__tenant1__ClientSecret: "Sentinel-t1-secret1!"
'@

        $failure = { Invoke-SetupEnv } | Should -Throw -PassThru

        $failure.Exception.Message | Should -BeLikeExactly "*(line(s) 4).*"
        $failure.Exception.Message | Should -Not -BeLike "*Sentinel*"
        $failure.Exception.Message | Should -Not -BeLike "*CHANGEME_st*"
        $failure.Exception.Message | Should -Not -BeLike "*DmsEducationOrganizationProjectionSettings*"
        Get-ComposeUpCall | Should -BeNullOrEmpty
    }

    It "accepts a tenant-only override whose comments mention CHANGEME_" {
        Set-Content -LiteralPath (Join-Path $script:deployDir "reader.compose.override.yml") -Value @'
# Copied from reader.compose.override.example.yml; the st-config block (CHANGEME_st_reader_key) was deleted.
services:
#  st-config:
#    environment:
#      DmsEducationOrganizationProjectionSettings__Credentials__ClientId: "CHANGEME_st_reader_key"
  mt-config:
    environment:
      # Was "CHANGEME_tenant1_reader_key".
      # DmsEducationOrganizationProjectionSettings__TenantCredentials__tenant2__ClientId: CHANGEME_tenant2_reader_key
      DmsEducationOrganizationProjectionSettings__TenantCredentials__tenant1__ClientId: "tenant1-reader"
      DmsEducationOrganizationProjectionSettings__TenantCredentials__tenant1__ClientSecret: "Tenant1-secret1!"
'@

        Invoke-SetupEnv

        $calls = Get-ComposeUpCall
        $calls.Count | Should -Be 2
        $calls | ForEach-Object { $_ | Should -BeLikeExactly "compose -f docker-compose.yml -f keycloak.compose.yml -f reader.compose.override.yml --env-file .env up *" }
    }

    It "still refuses a single-quoted reader secret containing a dollar in .env before starting any service" {
        $envFile = Join-Path $script:deployDir ".env"
        Copy-Item -LiteralPath (Join-Path $script:deployDir ".env.example") -Destination $envFile
        Write-EnvironmentFileValue -Path $envFile -Key "CONFIGURATION_SERVICE_ST_DMS_EDORG_CLIENT_SECRET" -Value $script:dollarSecret

        $failure = { Invoke-SetupEnv } | Should -Throw -PassThru

        $failure.Exception.Message | Should -BeLikeExactly "*contain '`$'*CONFIGURATION_SERVICE_ST_DMS_EDORG_CLIENT_SECRET*"
        $failure.Exception.Message | Should -Not -BeLike "*Synthetic1*"
        Get-ComposeUpCall | Should -BeNullOrEmpty
    }

    It "bootstrap.ps1 still refuses a single-quoted reader secret containing a dollar in .env" {
        $envFile = Join-Path $script:deployDir ".env"
        Copy-Item -LiteralPath (Join-Path $script:deployDir ".env.example") -Destination $envFile
        Write-EnvironmentFileValue -Path $envFile -Key "CONFIGURATION_SERVICE_MT_DMS_EDORG_CLIENT_SECRET" -Value $script:dollarSecret

        $failure = { & $script:bootstrap -EnvFile $envFile -BaseUrl "https://localhost" -SkipLegacyEnvironmentVariableWarning } |
            Should -Throw -PassThru

        $failure.Exception.Message | Should -BeLikeExactly "*contain '`$'*CONFIGURATION_SERVICE_MT_DMS_EDORG_CLIENT_SECRET*"
        $failure.Exception.Message | Should -Not -BeLike "*Synthetic1*"
    }
}
