# SPDX-License-Identifier: Apache-2.0
# Licensed to the Ed-Fi Alliance under one or more agreements.
# The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
# See the LICENSE and NOTICES files in the project root for more information.

param(
    [Parameter(Mandatory)] [object[]] $Jobs,
    [Parameter(Mandatory)] [string] $Branch,
    [Parameter(Mandatory)] [int] $RunNumber,
    [Parameter(Mandatory)] [int] $Attempt,
    [Parameter(Mandatory)] [string] $RunUrl
)

function ConvertTo-SlackText([string] $Text) {
    $Text.Replace('&', '&amp;').Replace('<', '&lt;').Replace('>', '&gt;')
}

function Get-JobLabel([string] $Name) {
    if ($Name -eq $specJob) { return 'DMS startup and OpenAPI download' }
    switch -Regex ($Name) {
        '^Build DMS with Visual Studio MSBuild$' { 'Visual Studio MSBuild' }
        '^Build and Run Tests \((.+)\)$' { "$(ConvertTo-SlackText $Matches[1]) tests" }
        '^Validate (.+) Spec$' { "$(ConvertTo-SlackText $Matches[1]) spec" }
        default { ConvertTo-SlackText $Name }
    }
}

$specJob = 'Build and Start DMS, Download OpenAPI Specs'
$jobsToReport = @($Jobs | Where-Object name -ne 'Notify Results')
$failed = @($jobsToReport | Where-Object conclusion -in 'failure', 'timed_out', 'startup_failure', 'action_required', 'stale')
if (!$failed.Count) {
    throw 'GitHub did not return the failed job for this run attempt.'
}

$headline = if ($failed.Count -eq 1) { Get-JobLabel $failed[0].name } else { "$($failed.Count) jobs" }
$runLabel = "Run #$RunNumber"
if ($Attempt -gt 1) { $runLabel += ", attempt $Attempt" }
$passed = @($jobsToReport | Where-Object conclusion -eq 'success')
$skipped = @($jobsToReport | Where-Object conclusion -eq 'skipped')
$counts = "$($passed.Count) of $($jobsToReport.Count) jobs passed"
if ($skipped.Count) {
    $counts = "$($passed.Count) passed | $($failed.Count) failed | $($skipped.Count) skipped"
}
$cancelled = @($jobsToReport | Where-Object conclusion -eq 'cancelled')
if ($cancelled.Count) { $counts += " | $($cancelled.Count) cancelled" }

$lines = @(
    ":x: *DMS Weekend Build failed - $headline*"
    "$(ConvertTo-SlackText $Branch) | $runLabel | $counts"
    foreach ($job in $failed) {
        $step = $job.steps | Where-Object conclusion -eq 'failure' | Select-Object -First 1
        $label = Get-JobLabel $job.name
        $url = $job.html_url
        if ($step) {
            $url += "#step:$($step.number):1"
            $stepName = ConvertTo-SlackText $step.name
            $label = if ($failed.Count -eq 1) { $stepName } else { "$label - $stepName" }
        }
        "<$url|$label>"
    }
    if ($passed.Count) {
        ":white_check_mark: Passed: $(($passed | ForEach-Object { Get-JobLabel $_.name }) -join ', ')"
    }
    if ($skipped.Count) {
        $reason = if ($specJob -in $failed.name -and !($skipped | Where-Object name -notlike 'Validate * Spec')) {
            ' (OpenAPI specs unavailable)'
        }
        ":fast_forward: Skipped${reason}: $(($skipped | ForEach-Object { Get-JobLabel $_.name }) -join ', ')"
    }
    "<$RunUrl|View full run>"
)
$lines -join "`n"
