# SPDX-License-Identifier: Apache-2.0
# Licensed to the Ed-Fi Alliance under one or more agreements.
# The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
# See the LICENSE and NOTICES files in the project root for more information.

#Requires -Version 7

# Behavioral specs for the On DMS Pull Request change classifier. These import the real module and
# call it; document coverage also reads the checked-input inventory. The classifier decides which CI lanes
# run, and until it was extracted from an inline bash step there was no way to exercise it outside a
# CI run.

Describe "DMS pull request change classifier" {
    BeforeAll {
        $script:repoRoot = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot "../../.."))
        Import-Module (Join-Path $script:repoRoot "eng/ci/dms-change-categories.psm1") -Force
    }

    AfterAll {
        Remove-Module dms-change-categories -Force -ErrorAction SilentlyContinue
    }

    Context "Events that always validate the full tree" {
        It "runs everything for workflow_dispatch, whatever the file list says" {
            $result = Get-DmsChangeCategory -EventName "workflow_dispatch" -ChangedFile @("docs/README.md")

            $result.fresh_build_required | Should -BeTrue
            $result.dms_relevant | Should -BeTrue
        }

        It "runs everything for an event the classifier does not model" {
            # The bash this replaces had an explicit unreachable branch that ran the full suite
            # rather than infer a diff base. Adding a trigger must not silently start narrowing.
            $result = Get-DmsChangeCategory -EventName "schedule" -ChangedFile @("docs/README.md")

            $result.fresh_build_required | Should -BeTrue
            $result.dms_relevant | Should -BeTrue
        }

        It "runs everything for <EventName> when no trustworthy diff could be produced" -ForEach @(
            @{ EventName = "merge_group" }
            @{ EventName = "pull_request" }
        ) {
            # Narrowing needs a trustworthy file list. Without one the only safe answer is the full
            # suite - skipping a lane because git failed would hide the failure behind a green gate.
            $result = Get-DmsChangeCategory -EventName $EventName -ChangedFile @() -DiffUnavailable

            $result.fresh_build_required | Should -BeTrue
            $result.dms_relevant | Should -BeTrue
        }
    }

    Context "Promoted-suite categories" {
        BeforeAll {
            $script:allCategory = @(
                'backend_mssql_relevant'
                'dms_api_relevant'
                'schematools_relevant'
                'cdc_relevant'
            )

            function Get-SetCategory {
                # The promoted categories a single changed path turns on, for a ready pull request.
                param([Parameter(Mandatory)] [string] $Path)

                $result = Get-DmsChangeCategory -EventName "pull_request" -ChangedFile @($Path)

                return @(
                    $script:allCategory | Where-Object { $result.$_ }
                ) | Sort-Object
            }
        }

        Context "Events that never narrow" {
            It "reports every category for <EventName>" -ForEach @(
                @{ EventName = "merge_group" }
                @{ EventName = "workflow_dispatch" }
            ) {
                # The merge queue is the recovery path for everything a pull request skipped, so it
                # must never inherit a category decision.
                $result = Get-DmsChangeCategory -EventName $EventName -ChangedFile @("docs/README.md")

                foreach ($name in $script:allCategory) {
                    $result.$name | Should -BeTrue -Because "$name must be true for $EventName"
                }
            }

            It "reports every category when the diff could not be produced" {
                $result = Get-DmsChangeCategory -EventName "pull_request" -ChangedFile @() -DiffUnavailable

                foreach ($name in $script:allCategory) {
                    $result.$name | Should -BeTrue -Because "$name must be true when nothing can be classified"
                }
            }
        }

        Context "Shared paths reach every promoted lane" {
            It "<Path> sets every category" -ForEach @(
                @{ Path = "src/dms/core/EdFi.DataManagementService.Core/Something.cs" }
                @{ Path = "src/dms/backend/EdFi.DataManagementService.Backend/Something.cs" }
                @{ Path = "src/dms/backend/EdFi.DataManagementService.Backend.External/Something.cs" }
                @{ Path = "src/dms/backend/EdFi.DataManagementService.Backend.RelationalModel/Something.cs" }
                @{ Path = "src/dms/backend/EdFi.DataManagementService.Backend.Plans/Something.cs" }
                @{ Path = "src/dms/backend/EdFi.DataManagementService.Backend.Ddl/Something.cs" }
                @{ Path = "src/dms/backend/Fixtures/authoritative/ds-5.2/inputs/x.json" }
                @{ Path = "src/dms/backend/EdFi.DataManagementService.Backend.Tests.Integration.Common/Something.cs" }
                # The SQL Server provider backs every MSSQL lane, and CDC is SQL-Server-only.
                @{ Path = "src/dms/backend/EdFi.DataManagementService.Backend.Mssql/Something.cs" }
                @{ Path = "build-dms.ps1" }
                # Imported by build-dms.ps1, so it is classified exactly like build-dms.ps1.
                @{ Path = "package-helpers.psm1" }
                # Pins the dotnet local tools build-dms.ps1 runs, the coverage merge's
                # reportgenerator among them.
                @{ Path = ".config/dotnet-tools.json" }
                @{ Path = "eng/build-helpers.psm1" }
                @{ Path = ".github/workflows/on-dms-pullrequest.yml" }
                @{ Path = "src/Directory.Packages.props" }
                # Copied into both Docker build contexts beside Directory.Packages.props, and its
                # severity settings are build-affecting under TreatWarningsAsErrors, so it is
                # classified exactly like that file.
                @{ Path = "src/.editorconfig" }
                @{ Path = "src/dms/Directory.Build.props" }
                @{ Path = "src/dms/EdFi.DataManagementService.sln" }
            ) {
                Get-SetCategory -Path $Path |
                    Should -Be @('backend_mssql_relevant', 'cdc_relevant', 'dms_api_relevant', 'schematools_relevant')
            }
        }

        Context "Narrow paths reach only their own lanes" {
            It "<Path> sets exactly <Expected>" -ForEach @(
                @{
                    Path     = "src/dms/backend/EdFi.DataManagementService.Backend.Mssql.Tests.Integration/Something.cs"
                    Expected = @('backend_mssql_relevant')
                }
                @{
                    # CDC source reaches the backend MSSQL lane as well; see the dedicated spec below.
                    Path     = "src/dms/backend/EdFi.DataManagementService.Backend.Cdc/Something.cs"
                    Expected = @('backend_mssql_relevant', 'cdc_relevant')
                }
                @{
                    Path     = "src/dms/backend/EdFi.DataManagementService.Backend.Cdc.Tests.Integration/Something.cs"
                    Expected = @('cdc_relevant')
                }
                @{
                    Path     = "src/dms/backend/EdFi.DataManagementService.Backend.Cdc.Tests.Unit/Something.cs"
                    Expected = @('cdc_relevant')
                }
                @{
                    Path     = "src/dms/frontend/EdFi.DataManagementService.Frontend.AspNetCore/Something.cs"
                    Expected = @('dms_api_relevant')
                }
                @{
                    Path     = "src/dms/tests/EdFi.DataManagementService.Tests.Integration/Something.cs"
                    Expected = @('dms_api_relevant')
                }
                @{
                    Path     = "src/dms/clis/EdFi.DataManagementService.DocumentCacheAdmin/Something.cs"
                    Expected = @('cdc_relevant')
                }
                @{
                    Path     = "src/dms/clis/EdFi.DataManagementService.DocumentCacheAdmin.Tests.Integration/CdcPublicationHistoryTests.cs"
                    Expected = @('cdc_relevant')
                }
                @{
                    Path     = "src/dms/clis/EdFi.DataManagementService.SchemaTools/Something.cs"
                    Expected = @('cdc_relevant', 'schematools_relevant')
                }
                @{
                    Path     = "src/dms/clis/EdFi.DataManagementService.SchemaTools.Tests.Integration/Something.cs"
                    Expected = @('cdc_relevant', 'schematools_relevant')
                }
                @{
                    Path     = "src/dms/backend/EdFi.DataManagementService.Backend.Postgresql/Something.cs"
                    Expected = @('cdc_relevant', 'dms_api_relevant', 'schematools_relevant')
                }
                @{
                    # The plugin contract is compiled by both main solutions but exercised by no
                    # promoted lane today. It is classified to the DMS API lane rather than left to
                    # the fail-open default, because that is the lane the frontend's coming
                    # ProjectReference will make it genuinely reachable from.
                    Path     = "src/plugins/EdFi.Api.Plugins/EdFiApiPlugin.cs"
                    Expected = @('dms_api_relevant')
                }
                @{
                    Path     = "src/plugins/EdFi.Api.Plugins.Hosting/EdFi.Api.Plugins.Hosting.csproj"
                    Expected = @('dms_api_relevant')
                }
                @{
                    Path     = "src/plugins/Directory.Build.props"
                    Expected = @('dms_api_relevant')
                }
            ) {
                Get-SetCategory -Path $Path | Should -Be (@($Expected) | Sort-Object)
            }
        }

        Context "Known paths that no promoted lane exercises" {
            It "<Path> sets no category" -ForEach @(
                # Backend PostgreSQL Integration is deliberately not promoted, so its own test
                # project must not promote anything either - but it is a known path, so it must not
                # fail open.
                @{ Path = "src/dms/backend/EdFi.DataManagementService.Backend.Postgresql.Tests.Integration/Something.cs" }
                # Only the always-on unit-test job runs Backend.Tests.Unit, so it must not fail
                # open into every promoted lane.
                @{ Path = "src/dms/backend/EdFi.DataManagementService.Backend.Tests.Unit/Something.cs" }
                @{ Path = "src/dms/clis/EdFi.DataManagementService.OpenApiGenerator/Something.cs" }
                @{ Path = "src/dms/tests/EdFi.DataManagementService.Tests.E2E/Something.cs" }
                @{ Path = "src/dms/tests/EdFi.InstanceManagement.Tests.E2E/Something.cs" }
                @{ Path = "src/dms/tests/EdFi.DataManagementService.Tests.Unit/Something.cs" }
                @{ Path = "src/config/backend/Something.cs" }
                @{ Path = "docs/README.md" }
            ) {
                Get-SetCategory -Path $Path | Should -BeNullOrEmpty
            }

            It "still reports those DMS paths as DMS-relevant" {
                # Not promoting a lane must not stop the file's own lanes from running.
                (Get-DmsChangeCategory -EventName "pull_request" -ChangedFile @("src/config/backend/Something.cs")).dms_relevant |
                    Should -BeTrue
            }
        }

        Context "Unclassified DMS paths fail open" {
            It "<Path> sets every category" -ForEach @(
                @{ Path = "src/dms/backend/EdFi.DataManagementService.Backend.SomethingNew/File.cs" }
                @{ Path = "src/dms/somethingnew/File.cs" }
                @{ Path = "src/dms/Dockerfile" }
                @{ Path = "src/dms/run.sh" }
            ) {
                # A directory nobody has classified yet is validated by everything. The opposite
                # failure - a new directory silently skipping every promoted lane - is the one this
                # design cannot afford.
                Get-SetCategory -Path $Path |
                    Should -Be @('backend_mssql_relevant', 'cdc_relevant', 'dms_api_relevant', 'schematools_relevant')
            }

            It "does not fail open for a path that is not DMS-relevant at all" {
                Get-SetCategory -Path "docs/architecture/notes.md" | Should -BeNullOrEmpty
            }
        }

        Context "Category matching respects directory boundaries" {
            It "treats Backend and Backend.Mssql.Tests.Integration as different projects" {
                # A prefix that ignored the boundary would fold the narrow lane into the shared one
                # and silently promote everything.
                Get-SetCategory -Path "src/dms/backend/EdFi.DataManagementService.Backend.Mssql.Tests.Integration/x.cs" |
                    Should -Be @('backend_mssql_relevant')
            }

            It "treats Postgresql and Postgresql.Tests.Integration as different projects" {
                Get-SetCategory -Path "src/dms/backend/EdFi.DataManagementService.Backend.Postgresql/x.cs" |
                    Should -Be @('cdc_relevant', 'dms_api_relevant', 'schematools_relevant')

                Get-SetCategory -Path "src/dms/backend/EdFi.DataManagementService.Backend.Postgresql.Tests.Integration/x.cs" |
                    Should -BeNullOrEmpty
            }

            It "promotes the backend MSSQL lane for a change to CDC source" {
                # Provider-position adapter tests remain in the backend MSSQL project;
                # controller qualification supplements rather than replaces that coverage.
                Get-SetCategory -Path "src/dms/backend/EdFi.DataManagementService.Backend.Cdc/CdcSourcePositionAdapter.cs" |
                    Should -Contain 'backend_mssql_relevant'
            }

            It "leaves the CDC test projects reaching only the CDC lane" {
                # The reference runs from the MSSQL integration project to CDC *source*, not to the
                # CDC test projects, so those stay narrow.
                foreach ($path in @(
                        "src/dms/backend/EdFi.DataManagementService.Backend.Cdc.Tests.Integration/x.cs"
                        "src/dms/backend/EdFi.DataManagementService.Backend.Cdc.Tests.Unit/x.cs"
                    )) {
                    Get-SetCategory -Path $path | Should -Be @('cdc_relevant')
                }
            }

            It "matches category paths case-sensitively, as Git does" {
                Get-SetCategory -Path "SRC/DMS/backend/EdFi.DataManagementService.Backend.Cdc/x.cs" |
                    Should -BeNullOrEmpty
            }
        }

        Context "Categories combine across a file list" {
            It "unions the categories of every changed file" {
                # Deliberately the CDC integration test project rather than CDC source: that path
                # reaches one lane, so this stays a test about unioning rather than about the
                # backend MSSQL promotion, which has its own spec.
                $result = Get-DmsChangeCategory -EventName "pull_request" -ChangedFile @(
                    "src/dms/backend/EdFi.DataManagementService.Backend.Cdc.Tests.Integration/x.cs",
                    "src/dms/frontend/EdFi.DataManagementService.Frontend.AspNetCore/y.cs"
                )

                $result.cdc_relevant | Should -BeTrue
                $result.dms_api_relevant | Should -BeTrue
                $result.backend_mssql_relevant | Should -BeFalse
                $result.schematools_relevant | Should -BeFalse
            }

            It "lets one shared file promote everything regardless of its neighbours" {
                $result = Get-DmsChangeCategory -EventName "pull_request" -ChangedFile @(
                    "src/dms/tests/EdFi.DataManagementService.Tests.E2E/x.cs",
                    "src/dms/core/EdFi.DataManagementService.Core/y.cs"
                )

                foreach ($name in $script:allCategory) {
                    $result.$name | Should -BeTrue -Because "$name must follow a core change"
                }
            }

            It "reports no category for an empty file list on a pull request" {
                $result = Get-DmsChangeCategory -EventName "pull_request" -ChangedFile @()

                foreach ($name in $script:allCategory) {
                    $result.$name | Should -BeFalse
                }
            }
        }
    }

    Context "merge_group never narrows" {
        It "reports DMS-relevant even for a docs-only merge group" {
            $result = Get-DmsChangeCategory -EventName "merge_group" -ChangedFile @("docs/README.md")

            $result.dms_relevant | Should -BeTrue
            $result.fresh_build_required | Should -BeFalse
        }

        It "still detects a fresh-rebuild path in a merge group" {
            $result = Get-DmsChangeCategory -EventName "merge_group" -ChangedFile @("eng/docker-compose/postgresql.compose.yml")

            $result.dms_relevant | Should -BeTrue
            $result.fresh_build_required | Should -BeTrue
        }
    }

    Context "pull_request narrows to the changed area" {
        It "reports nothing relevant for an empty file list" {
            $result = Get-DmsChangeCategory -EventName "pull_request" -ChangedFile @()

            $result.fresh_build_required | Should -BeFalse
            $result.dms_relevant | Should -BeFalse
        }

        It "ignores blank entries left by a trailing newline" {
            $result = Get-DmsChangeCategory -EventName "pull_request" -ChangedFile @("", "   ", $null)

            $result.fresh_build_required | Should -BeFalse
            $result.dms_relevant | Should -BeFalse
        }

        It "treats <Path> as DMS-relevant" -ForEach @(
            @{ Path = "build-dms.ps1" }
            @{ Path = "package-helpers.psm1" }
            @{ Path = ".config/dotnet-tools.json" }
            @{ Path = ".github/actions/pull-ci-images/action.yml" }
            @{ Path = ".github/workflows/on-dms-pullrequest.yml" }
            @{ Path = "eng/build-helpers.psm1" }
            @{ Path = "eng/ci/tests/DmsChangeCategories.Tests.ps1" }
            @{ Path = "src/dms/core/EdFi.DataManagementService.Core/Something.cs" }
            @{ Path = "src/config/backend/Something.cs" }
            @{ Path = "src/plugins/Directory.Build.props" }
            @{ Path = "src/plugins/EdFi.Api.Plugins/EdFiApiPlugin.cs" }
            @{ Path = "src/plugins/EdFi.Api.Plugins.Hosting/EdFi.Api.Plugins.Hosting.csproj" }
            @{ Path = "src/shared/EdFi.TimingAnalyzers/TimingAnalyzer.cs" }
            @{ Path = "src/shared/EdFi.TimingAnalyzers/TimingAnalyzers.targets" }
            @{ Path = "src/shared/EdFi.TimingAnalyzers.Tests.Unit/ClockScopePropertyTests.cs" }
            @{ Path = "src/Directory.Packages.props" }
            @{ Path = "src/nuget.config" }
            @{ Path = "src/.editorconfig" }
        ) {
            (Get-DmsChangeCategory -EventName "pull_request" -ChangedFile @($Path)).dms_relevant |
                Should -BeTrue
        }

        It "does not treat <Path> as DMS-relevant" -ForEach @(
            @{ Path = "docs/README.md" }
            # Only .github/actions and .github/workflows qualify, not all of .github.
            @{ Path = ".github/dependabot.yml" }
            @{ Path = ".github/CODEOWNERS" }
            # Prefix matching must not spill past the directory boundary.
            @{ Path = "engineering/notes.md" }
            @{ Path = "src/Directory.Build.props" }
            # Exact-path entries are whole paths, not prefixes.
            @{ Path = "build-dms.ps1.bak" }
            @{ Path = "README.md" }
        ) {
            (Get-DmsChangeCategory -EventName "pull_request" -ChangedFile @($Path)).dms_relevant |
                Should -BeFalse
        }

        It "requires a fresh rebuild for <Path>" -ForEach @(
            @{ Path = "src/Directory.Packages.props" }
            @{ Path = "src/nuget.config" }
            @{ Path = "src/.editorconfig" }
            @{ Path = "src/dms/Dockerfile" }
            @{ Path = "src/config/Dockerfile" }
            @{ Path = "eng/docker-compose/postgresql.compose.yml" }
            # The bash glob this replaces matched across directory separators, so a nested
            # docker-compose file counts too.
            @{ Path = "eng/docker-compose/tests/BootstrapSeedDelivery.Tests.ps1" }
        ) {
            (Get-DmsChangeCategory -EventName "pull_request" -ChangedFile @($Path)).fresh_build_required |
                Should -BeTrue
        }

        It "does not require a fresh rebuild for <Path>" -ForEach @(
            @{ Path = "src/dms/core/EdFi.DataManagementService.Core/Something.cs" }
            @{ Path = "eng/build-helpers.psm1" }
            @{ Path = "build-dms.ps1" }
            # Exact match only: a differently named Dockerfile is DMS-relevant but not a rebuild
            # trigger.
            @{ Path = "src/dms/Dockerfile.other" }
            @{ Path = "src/dms/Nuget.Dockerfile" }
        ) {
            (Get-DmsChangeCategory -EventName "pull_request" -ChangedFile @($Path)).fresh_build_required |
                Should -BeFalse
        }

        It "matches paths case-sensitively, as Git does" {
            $result = Get-DmsChangeCategory -EventName "pull_request" -ChangedFile @("SRC/DMS/Core/Something.cs")

            $result.dms_relevant | Should -BeFalse
            $result.fresh_build_required | Should -BeFalse
        }

        It "combines flags across a mixed file list" {
            $result = Get-DmsChangeCategory -EventName "pull_request" -ChangedFile @(
                "docs/README.md",
                "src/dms/core/EdFi.DataManagementService.Core/Something.cs",
                "src/dms/Dockerfile"
            )

            $result.dms_relevant | Should -BeTrue
            $result.fresh_build_required | Should -BeTrue
        }

        It "reports DMS-relevant without a fresh rebuild when only source changed" {
            $result = Get-DmsChangeCategory -EventName "pull_request" -ChangedFile @(
                "src/dms/core/EdFi.DataManagementService.Core/Something.cs",
                "src/dms/backend/EdFi.DataManagementService.Backend/Other.cs"
            )

            $result.dms_relevant | Should -BeTrue
            $result.fresh_build_required | Should -BeFalse
        }
    }

    Context "Checked CDC documents select Contract without broadening other flags" {
        BeforeDiscovery {
            $linkTestsPath = Join-Path $PSScriptRoot '../../../src/dms/clis/EdFi.DataManagementService.SchemaTools.Tests.Unit/CdcRunbookLinkTests.cs'
            $source = Get-Content -LiteralPath $linkTestsPath -Raw
            $inventory = [regex]::Match($source, '(?s)string\[\] Documents =\s*\[(.*?)\];')
            if (-not $inventory.Success) {
                throw 'Could not read CdcRunbookLinkTests.Documents; keep the checked-input guard aligned.'
            }
            $checkedDocument = @([regex]::Matches($inventory.Groups[1].Value, '"([^"]+)"') | ForEach-Object {
                @{ Path = $_.Groups[1].Value }
            })
            if ($checkedDocument.Count -eq 0) {
                throw 'CdcRunbookLinkTests.Documents must not be empty.'
            }
        }

        It "selects Contract for the checked input <Path> alone and preserves other flags" -ForEach $checkedDocument {
            $result = Get-DmsChangeCategory -EventName 'pull_request' -ChangedFile @($Path)
            $result.cdc_relevant | Should -BeTrue

            # An unchecked sibling follows the existing directory rules, including broader flags
            # already set for src/ and eng/. The new document rule may change only cdc_relevant.
            $sibling = $Path.Substring(0, $Path.LastIndexOf('/') + 1) + 'unchecked-document.md'
            $baseline = Get-DmsChangeCategory -EventName 'pull_request' -ChangedFile @($sibling)
            foreach ($flag in $baseline.PSObject.Properties.Name | Where-Object { $_ -ne 'cdc_relevant' }) {
                $result.$flag | Should -Be $baseline.$flag -Because "$Path must preserve $flag"
            }
        }

        It "selects only Contract for the linked design target <Path>" -ForEach @(
            @{ Path = 'reference/design/backend-redesign/design-docs/cdc/cdc-streaming.md' }
            @{ Path = 'reference/design/backend-redesign/design-docs/cdc/0001-relational-cdc-projector-and-sources.md' }
            @{ Path = 'reference/design/backend-redesign/design-docs/cdc/0002-kafka-topic-and-message-contract.md' }
            @{ Path = 'reference/design/backend-redesign/epics/19-cdc-kafka/07-ops-docs-runbooks.md' }
            @{ Path = 'reference/design/backend-redesign/design-docs/data-model.md' }
            @{ Path = 'reference/design/backend-redesign/design-docs/ddl-generation.md' }
        ) {
            $result = Get-DmsChangeCategory -EventName 'pull_request' -ChangedFile @($Path)
            $result.cdc_relevant | Should -BeTrue
            foreach ($flag in $result.PSObject.Properties.Name | Where-Object { $_ -ne 'cdc_relevant' }) {
                $result.$flag | Should -BeFalse -Because "$Path must not select $flag"
            }
        }

        It "does not promote unrelated or near-match document <Path>" -ForEach @(
            @{ Path = 'docs/README.md' }
            @{ Path = 'reference/cdc-documentation/notes.md' }
            @{ Path = 'reference/document-cache-documentation/notes.md' }
            @{ Path = 'reference/cdc-documentation/operations-runbook.md.bak' }
            @{ Path = 'reference/cdc-documentation/Operations-runbook.md' }
            @{ Path = 'reference/cdc-documentation-extra/operations-runbook.md' }
            @{ Path = 'reference/design/backend-redesign/design-docs/overview.md' }
            @{ Path = 'reference/design/backend-redesign/design-docs/cdc-extra/cdc-streaming.md' }
            @{ Path = 'reference/design/backend-redesign/design-docs/data-model.md.bak' }
            @{ Path = 'reference/design/backend-redesign/epics/19-cdc-kafka/07-ops-docs-runbooks.md.bak' }
        ) {
            $result = Get-DmsChangeCategory -EventName 'pull_request' -ChangedFile @($Path)
            $result.cdc_relevant | Should -BeFalse
            $result.dms_relevant | Should -BeFalse
            $result.fresh_build_required | Should -BeFalse
            $result.backend_mssql_relevant | Should -BeFalse
            $result.dms_api_relevant | Should -BeFalse
            $result.schematools_relevant | Should -BeFalse
        }
    }

    Context "The document-embed check gets its own relevance flag" {
        BeforeAll {
            $script:embedChecks = Join-Path $script:repoRoot "eng/verification/Invoke-DocumentEmbedChecks.ps1"
        }

        It "routes <Path> to the embed check" -ForEach @(
            @{ Path = "docs/OPERATIONS.md" }
            @{ Path = "eng/docker-compose/plugins-dms.yml" }
            @{ Path = "eng/verification/Assert-DocumentEmbeds.ps1" }
            @{ Path = "eng/verification/PluginsConsumer/AcmePlugin.cs" }
            @{ Path = "src/plugins/EdFi.Api.Plugins/PLUGINS.md" }
            @{ Path = "eng/fixtures/plugins/Acme.UniqueIdValidation/UniqueIdValidator.cs" }
            @{ Path = "src/config/contracts/EdFi.DmsConfigurationService.Secrets/README.md" }
            @{ Path = "src/dms/core/EdFi.DataManagementService.Identity/IDENTITY.md" }
        ) {
            (Get-DmsChangeCategory -EventName "pull_request" -ChangedFile @($Path)).document_embeds_relevant |
                Should -BeTrue
        }

        It "reports docs/OPERATIONS.md embed-relevant while it stays DMS-irrelevant" {
            # The whole reason for a separate flag. dms_relevant excludes docs/, so a pull request
            # that edits only a documented Compose recipe reaches no DMS lane at all, and the
            # equality assertion it should fail would not run until the merge queue.
            $result = Get-DmsChangeCategory -EventName "pull_request" -ChangedFile @("docs/OPERATIONS.md")

            $result.document_embeds_relevant | Should -BeTrue
            $result.dms_relevant | Should -BeFalse
        }

        It "does not route <Path> to the embed check" -ForEach @(
            @{ Path = "README.md" }
            @{ Path = "src/dms/core/EdFi.DataManagementService.Core/Something.cs" }
            @{ Path = "eng/smoke_test/Invoke-NonDestructiveApiTests.ps1" }
            # Prefix matching must not spill past the directory boundary.
            @{ Path = "docsite/index.md" }
        ) {
            (Get-DmsChangeCategory -EventName "pull_request" -ChangedFile @($Path)).document_embeds_relevant |
                Should -BeFalse
        }

        It "reports the check relevant for every path its runner reads" {
            # The guard that keeps the two halves together, and the one no test of either half alone
            # could be. A document added to the runner's table but landing outside the prefixes above
            # would leave the check gated behind a lane that a pull request changing that document
            # never reaches, which is a silent hole rather than a failure.
            foreach ($path in @(& $script:embedChecks -ListPath)) {
                (Get-DmsChangeCategory -EventName "pull_request" -ChangedFile @($path)).document_embeds_relevant |
                    Should -BeTrue -Because "'$path' is read by the document-embed check"
            }
        }

        It "never narrows for merge_group" {
            (Get-DmsChangeCategory -EventName "merge_group" -ChangedFile @("README.md")).document_embeds_relevant |
                Should -BeTrue
        }
    }
}

Describe "Write-DmsChangeCategories output contract" {
    BeforeAll {
        $script:repoRoot = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot "../../.."))
        $script:writeScript = Join-Path $script:repoRoot "eng/ci/Write-DmsChangeCategories.ps1"
    }

    BeforeEach {
        $script:outputPath = Join-Path $TestDrive ([guid]::NewGuid().ToString() + ".txt")
        $script:changedFilePath = Join-Path $TestDrive ([guid]::NewGuid().ToString() + ".list")
    }

    It "writes lowercase flags the workflow if: expressions can compare against" {
        Set-Content -LiteralPath $script:changedFilePath -Value @(
            "docs/README.md"
            "src/dms/Dockerfile"
        )

        & $script:writeScript `
            -EventName "pull_request" `
            -ChangedFilePath $script:changedFilePath `
            -OutputPath $script:outputPath | Out-Null

        $written = @(Get-Content -LiteralPath $script:outputPath)

        $written | Should -Contain "fresh_build_required=true"
        $written | Should -Contain "dms_relevant=true"
    }

    It "writes false rather than omitting a flag when nothing is relevant" {
        Set-Content -LiteralPath $script:changedFilePath -Value "docs/README.md"

        & $script:writeScript `
            -EventName "pull_request" `
            -ChangedFilePath $script:changedFilePath `
            -OutputPath $script:outputPath | Out-Null

        $written = @(Get-Content -LiteralPath $script:outputPath)

        $written | Should -Contain "fresh_build_required=false"
        $written | Should -Contain "dms_relevant=false"
    }

    It "emits the document-embed flag the embed check gates on" {
        Set-Content -LiteralPath $script:changedFilePath -Value "docs/OPERATIONS.md"

        & $script:writeScript `
            -EventName "pull_request" `
            -ChangedFilePath $script:changedFilePath `
            -OutputPath $script:outputPath | Out-Null

        $written = @(Get-Content -LiteralPath $script:outputPath)

        # Both halves matter: an output declared but never true would skip the job forever, and a
        # docs-only pull request is exactly the case where dms_relevant cannot stand in for it.
        $written | Should -Contain "document_embeds_relevant=true"
        $written | Should -Contain "dms_relevant=false"
    }

    It "writes the document-embed flag false when nothing reaches it" {
        Set-Content -LiteralPath $script:changedFilePath -Value "README.md"

        & $script:writeScript `
            -EventName "pull_request" `
            -ChangedFilePath $script:changedFilePath `
            -OutputPath $script:outputPath | Out-Null

        @(Get-Content -LiteralPath $script:outputPath) | Should -Contain "document_embeds_relevant=false"
    }

    It "treats a missing changed-file list as an empty list" {
        # workflow_dispatch never computes a diff, so the file the workflow names does not exist.
        & $script:writeScript `
            -EventName "workflow_dispatch" `
            -ChangedFilePath (Join-Path $TestDrive "never-written.list") `
            -OutputPath $script:outputPath | Out-Null

        $written = @(Get-Content -LiteralPath $script:outputPath)

        $written | Should -Contain "fresh_build_required=true"
        $written | Should -Contain "dms_relevant=true"
    }

    It "emits every promoted category flag the workflow gates on" {
        # The CDC integration test project, not CDC source: this spec needs categories that stay
        # false to prove a false flag is still written.
        Set-Content -LiteralPath $script:changedFilePath -Value "src/dms/backend/EdFi.DataManagementService.Backend.Cdc.Tests.Integration/x.cs"

        & $script:writeScript `
            -EventName "pull_request" `
            -ChangedFilePath $script:changedFilePath `
            -OutputPath $script:outputPath | Out-Null

        $written = @(Get-Content -LiteralPath $script:outputPath)

        # Written whether true or false: an omitted output evaluates to the empty string, which
        # never equals 'true', so a missing flag would look exactly like a deliberate skip.
        $written | Should -Contain "cdc_relevant=true"
        $written | Should -Contain "backend_mssql_relevant=false"
        $written | Should -Contain "dms_api_relevant=false"
        $written | Should -Contain "schematools_relevant=false"
    }

    It "appends rather than replacing, so it cannot clobber another step's outputs" {
        Set-Content -LiteralPath $script:outputPath -Value "existing_output=kept"
        Set-Content -LiteralPath $script:changedFilePath -Value "docs/README.md"

        & $script:writeScript `
            -EventName "pull_request" `
            -ChangedFilePath $script:changedFilePath `
            -OutputPath $script:outputPath | Out-Null

        @(Get-Content -LiteralPath $script:outputPath) | Should -Contain "existing_output=kept"
    }
}
