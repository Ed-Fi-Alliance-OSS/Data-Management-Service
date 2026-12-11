# SPDX-License-Identifier: Apache-2.0
# Licensed to the Ed-Fi Alliance under one or more agreements.
# The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
# See the LICENSE and NOTICES files in the project root for more information.

#Requires -Version 7

# Decides whether a dms-pre- or cs-pre- prerelease was built for a v tag (a tagged release build) or
# for an ordinary merge to main. The merge-or-tag workflows create the same kind of prerelease for
# both, so on-prerelease.yml and on-release.yml read the answer from here.
#
# The rule is "the v tag for this version exists". It replaces "the version does not contain
# alpha", which only held while the newest v tag was a final release: MinVer then gives main builds
# X.Y.Z-alpha.0.N. After a prerelease v tag such as v8.1.0-beta.0.1, main builds are
# 8.1.0-beta.0.1.N, which carry no "alpha" and are still not releases.

$script:PrereleasePrefix = @('dms-pre-', 'cs-pre-')

function Get-PrereleaseVersion {
    <#
    .SYNOPSIS
        Returns the version a dms-pre- or cs-pre- prerelease names, or nothing for any other ref.
    #>
    [CmdletBinding()]
    [OutputType([string])]
    param(
        [Parameter(Mandatory)]
        [AllowEmptyString()]
        [string]
        $ReleaseRef
    )

    foreach ($prefix in $script:PrereleasePrefix) {
        if ($ReleaseRef.StartsWith($prefix, [StringComparison]::Ordinal) -and $ReleaseRef.Length -gt $prefix.Length) {
            return $ReleaseRef.Substring($prefix.Length)
        }
    }
}

function Get-ReleaseTagVersion {
    <#
    .SYNOPSIS
        Returns the version of every v tag on the remote, once each.
    .DESCRIPTION
        ls-remote lists an annotated tag twice, as the tag and as its peeled commit (^{}); both
        name the same version. A remote that cannot be read throws: answering "not tagged" would
        publish a release build as an ordinary one.
    #>
    [CmdletBinding()]
    [OutputType([string[]])]
    param(
        [Parameter(Mandatory)]
        [string]
        $Remote
    )

    $lines = & git ls-remote --tags $Remote 'refs/tags/v*' 2>&1
    if ($LASTEXITCODE -ne 0) {
        throw "Could not list the v tags on '$Remote' (git ls-remote exited $LASTEXITCODE): $($lines -join ' ')"
    }

    return [string[]]@(
        $lines |
            ForEach-Object { ([string]$_).Split("`t")[-1] } |
            Where-Object { $_.StartsWith('refs/tags/v', [StringComparison]::Ordinal) } |
            ForEach-Object { $_.Substring('refs/tags/v'.Length) -replace '\^\{\}$', '' } |
            Sort-Object -Unique
    )
}

function Test-TaggedReleaseBuild {
    <#
    .SYNOPSIS
        Returns whether a dms-pre- or cs-pre- prerelease was built for a v tag.
    .PARAMETER TaggedVersion
        The versions Get-ReleaseTagVersion returned, read once and reused across many refs.
    #>
    [CmdletBinding()]
    [OutputType([bool])]
    param(
        [Parameter(Mandatory)]
        [string]
        $ReleaseRef,

        [Parameter(Mandatory)]
        [AllowEmptyCollection()]
        [string[]]
        $TaggedVersion
    )

    $version = Get-PrereleaseVersion -ReleaseRef $ReleaseRef
    if (-not $version) {
        throw "'$ReleaseRef' is not a dms-pre- or cs-pre- prerelease, so it has no version to classify."
    }

    return $TaggedVersion -ccontains $version
}

function Test-DeletablePrerelease {
    <#
    .SYNOPSIS
        Returns whether on-release.yml's cleanup deletes a GitHub release: a dms-pre- or cs-pre-
        prerelease built for an ordinary main build. Every other release, including the build for
        a v tag, is kept.
    .DESCRIPTION
        The cleanup deletes the release and its git tag permanently. An empty tag list throws: the
        cleanup runs where v tags exist, so an empty list means the read went wrong, and deleting
        on it would remove every tagged build's prerelease as well.
    .PARAMETER Prerelease
        The release's prerelease flag, as the GitHub API reports it.
    .PARAMETER TaggedVersion
        The versions Get-ReleaseTagVersion returned, read once and reused across many releases.
    #>
    [CmdletBinding()]
    [OutputType([bool])]
    param(
        [Parameter(Mandatory)]
        [AllowEmptyString()]
        [string]
        $ReleaseRef,

        [Parameter(Mandatory)]
        [bool]
        $Prerelease,

        [Parameter(Mandatory)]
        [AllowEmptyCollection()]
        [string[]]
        $TaggedVersion
    )

    if ($TaggedVersion.Count -eq 0) {
        throw "No v tags were read, so no prerelease can be told apart from a tagged release build. Nothing is deleted."
    }

    if (-not $Prerelease -or -not (Get-PrereleaseVersion -ReleaseRef $ReleaseRef)) {
        return $false
    }

    return -not (Test-TaggedReleaseBuild -ReleaseRef $ReleaseRef -TaggedVersion $TaggedVersion)
}

function Assert-ReleaseRef {
    <#
    .SYNOPSIS
        Throws unless a tag or release ref is exactly one prefix followed by a version.
    .DESCRIPTION
        A release workflow reads its ref from the event, and git allows shell metacharacters in tag
        names. The ref is passed to the shell through env, so it is data there; this check is what
        stops a ref that is not a version before anything is computed, published or deleted from it.
        The pattern is anchored to the whole string with \A and \z, because $ also matches before a
        trailing newline, it is case-sensitive, and [0-9] is used because \d also matches non-ASCII
        digits.
    .PARAMETER Prefix
        The prefixes the caller accepts: v for a release tag, dms-pre- or cs-pre- for a prerelease.
    #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)]
        [AllowEmptyString()]
        [string]
        $ReleaseRef,

        [Parameter(Mandatory)]
        [ValidateSet('v', 'dms-pre-', 'cs-pre-')]
        [string[]]
        $Prefix
    )

    $alternatives = ($Prefix | ForEach-Object { [regex]::Escape($_) }) -join '|'
    $pattern = "\A(?:$alternatives)[0-9]+\.[0-9]+\.[0-9]+(?:-[0-9A-Za-z.-]+)?\z"

    if ($ReleaseRef -cnotmatch $pattern) {
        # Only printable ASCII reaches the log, so the refused value cannot start a workflow command.
        $shown = [regex]::Replace($ReleaseRef, '[^\x20-\x7E]', '?')
        throw "Release ref '$shown' is not a $($Prefix -join ', ') version such as $($Prefix[0])1.2.3 or $($Prefix[0])1.2.3-beta.0.1. It is refused before anything uses it."
    }
}

function Get-GitHubApiHeader {
    <#
    .SYNOPSIS
        Returns the request headers for the GitHub REST API, with GITHUB_TOKEN as a bearer token when set.
    #>
    [CmdletBinding()]
    [OutputType([hashtable])]
    param()

    $headers = @{ Accept = 'application/vnd.github+json' }
    if (-not [string]::IsNullOrWhiteSpace($env:GITHUB_TOKEN)) {
        $headers.Authorization = "Bearer $env:GITHUB_TOKEN"
    }

    return $headers
}

function Get-GitHubReleasePage {
    <#
    .SYNOPSIS
        Returns one page of a repository's releases, newest first, as the GitHub API reports them.
    .PARAMETER Page
        The 1-based page number; a page past the last one is empty.
    #>
    [CmdletBinding()]
    [OutputType([object[]])]
    param(
        [Parameter(Mandatory)]
        [string]
        $Repository,

        [Parameter(Mandatory)]
        [int]
        $Page
    )

    # Invoke-RestMethod writes the page's JSON array as one object. Assigned first, it is returned one
    # release at a time, so the caller sees each release, and nothing at all for a page past the last.
    $releases = Invoke-RestMethod -Uri "https://api.github.com/repos/$Repository/releases?per_page=100&page=$Page" -Headers (Get-GitHubApiHeader) -Method Get
    return @($releases)
}

function Get-PrereleaseTagName {
    <#
    .SYNOPSIS
        Returns the name of every dms-pre- and cs-pre- tag on the remote, once each.
    .DESCRIPTION
        Read with git ls-remote, as Get-ReleaseTagVersion reads the v tags: one call returns the whole
        list with no paging, and it counts against no API rate limit. A remote that cannot be read
        throws, because an empty list would pass for "no orphan tags".
    #>
    [CmdletBinding()]
    [OutputType([string[]])]
    param(
        [Parameter(Mandatory)]
        [string]
        $Remote
    )

    $lines = & git ls-remote --tags $Remote 'refs/tags/dms-pre-*' 'refs/tags/cs-pre-*' 2>&1
    if ($LASTEXITCODE -ne 0) {
        throw "Could not list the dms-pre- and cs-pre- tags on '$Remote' (git ls-remote exited $LASTEXITCODE): $($lines -join ' ')"
    }

    return [string[]]@(
        $lines |
            ForEach-Object { ([string]$_).Split("`t")[-1] } |
            Where-Object { $_.StartsWith('refs/tags/', [StringComparison]::Ordinal) } |
            ForEach-Object { $_.Substring('refs/tags/'.Length) -replace '\^\{\}$', '' } |
            Where-Object { Get-PrereleaseVersion -ReleaseRef $_ } |
            Sort-Object -Unique
    )
}

function Remove-GitHubRelease {
    <#
    .SYNOPSIS
        Deletes one GitHub release by its API URL. The release's git tag is left in place.
    #>
    [CmdletBinding(SupportsShouldProcess)]
    param(
        [Parameter(Mandatory)]
        [string]
        $Url
    )

    if ($PSCmdlet.ShouldProcess($Url, 'Delete release')) {
        Invoke-RestMethod -Uri $Url -Headers (Get-GitHubApiHeader) -Method Delete | Out-Null
    }
}

function Remove-GitHubTag {
    <#
    .SYNOPSIS
        Deletes one git tag from a repository through the GitHub API.
    #>
    [CmdletBinding(SupportsShouldProcess)]
    param(
        [Parameter(Mandatory)]
        [string]
        $Repository,

        [Parameter(Mandatory)]
        [string]
        $Name
    )

    if ($PSCmdlet.ShouldProcess($Name, 'Delete tag')) {
        Invoke-RestMethod -Uri "https://api.github.com/repos/$Repository/git/refs/tags/$([uri]::EscapeDataString($Name))" -Headers (Get-GitHubApiHeader) -Method Delete | Out-Null
    }
}

function Test-GitHubAlreadyDeleted {
    <#
    .SYNOPSIS
        Returns whether an error from deleting a release or tag means the item is already gone.
    .DESCRIPTION
        A 404 means gone. Deleting a tag ref that no longer exists is normally answered with a 422
        whose message is "Reference does not exist", and GitHub also answers 422 for rule violations
        that leave the tag in place, so a 422 counts only with that exact message. The message is in
        the response body, which Invoke-RestMethod puts in ErrorDetails.Message of the error record
        and not in the exception, so the whole error record is needed. The status code is read from
        the response, never from the exception text.
    .PARAMETER ErrorRecord
        The error caught from Invoke-RestMethod.
    #>
    [CmdletBinding()]
    [OutputType([bool])]
    param(
        [Parameter(Mandatory)]
        [System.Management.Automation.ErrorRecord]
        $ErrorRecord
    )

    $response = $ErrorRecord.Exception.PSObject.Properties['Response']?.Value
    if ($null -eq $response) {
        return $false
    }

    $status = [int]$response.StatusCode
    if ($status -eq 404) {
        return $true
    }
    if ($status -ne 422) {
        return $false
    }

    try {
        $body = $ErrorRecord.ErrorDetails.Message | ConvertFrom-Json -ErrorAction Stop
    }
    catch {
        return $false
    }

    return $body.message -ceq 'Reference does not exist'
}

function Get-PrereleaseCleanupPlan {
    <#
    .SYNOPSIS
        Reads every release and every dms-pre- and cs-pre- tag, then returns what the cleanup deletes.
    .DESCRIPTION
        Everything is read before the caller deletes anything, because deleting while paging moves
        later releases onto pages already passed. Each release and each tag is classified by
        Test-DeletablePrerelease. A tag with no release is classified as a prerelease of the same
        name, so a tag left behind by an earlier cleanup is deleted too. A tagged release build's
        release and tag are kept. An empty TaggedVersion throws, so nothing is planned on a failed
        tag read.
    .PARAMETER Repository
        The owner/name of the repository.
    .PARAMETER Remote
        The git remote the dms-pre- and cs-pre- tags are listed from.
    .PARAMETER TaggedVersion
        The versions Get-ReleaseTagVersion returned.
    .PARAMETER ListReleases
        Returns one page of releases; called with the repository and the 1-based page number, until a
        page is empty. The default reads the GitHub API.
    .PARAMETER ListTags
        Returns the dms-pre- and cs-pre- tag names; called with the remote. The default is
        Get-PrereleaseTagName.
    .OUTPUTS
        An object with Release, the deletable releases as Tag and Url, and OrphanTag, the deletable
        tag names that have no release.
    #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)]
        [string]
        $Repository,

        [Parameter(Mandatory)]
        [string]
        $Remote,

        [Parameter(Mandatory)]
        [AllowEmptyCollection()]
        [string[]]
        $TaggedVersion,

        [scriptblock]
        $ListReleases = { param($Repository, $Page) Get-GitHubReleasePage -Repository $Repository -Page $Page },

        [scriptblock]
        $ListTags = { param($Remote) Get-PrereleaseTagName -Remote $Remote }
    )

    if ($TaggedVersion.Count -eq 0) {
        throw "No v tags were read, so no prerelease can be told apart from a tagged release build. Nothing is deleted."
    }

    # Read the tags first: a merge creates a pre-release and its tag in one call, so a release made
    # after this read is never taken for an orphan.
    $tags = [string[]]@(& $ListTags $Remote)

    $releases = [System.Collections.Generic.List[object]]::new()
    $page = 1
    do {
        $items = @(& $ListReleases $Repository $page)
        $releases.AddRange($items)
        $page += 1
    } while ($items.Count -gt 0)

    $releaseTags = [System.Collections.Generic.HashSet[string]]::new([string[]]@($releases | ForEach-Object { $_.tag_name }), [StringComparer]::Ordinal)
    $deletable = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    $planned = foreach ($release in $releases) {
        if ((Test-DeletablePrerelease -ReleaseRef $release.tag_name -Prerelease $release.prerelease -TaggedVersion $TaggedVersion) -and $deletable.Add($release.tag_name)) {
            [pscustomobject]@{ Tag = [string]$release.tag_name; Url = [string]$release.url }
        }
    }

    $orphans = foreach ($tag in ($tags | Sort-Object -Unique)) {
        if (-not $releaseTags.Contains($tag) -and (Test-DeletablePrerelease -ReleaseRef $tag -Prerelease $true -TaggedVersion $TaggedVersion)) {
            $tag
        }
    }

    return [pscustomobject]@{
        Release = [object[]]@($planned)
        OrphanTag = [string[]]@($orphans)
    }
}

function Invoke-PrereleaseCleanup {
    <#
    .SYNOPSIS
        Deletes every deletable pre-release, its tag, and every deletable tag that has no release.
    .DESCRIPTION
        Plans first with Get-PrereleaseCleanupPlan, then deletes each planned release followed by its
        tag, then each orphan tag. An item that is already gone (see Test-GitHubAlreadyDeleted) counts as done. Any other
        failure stops the run and names the item; a rerun plans again and finishes what is left.
        Each deletion is written to the information stream.
    .PARAMETER Repository
        The owner/name of the repository.
    .PARAMETER Remote
        The git remote the dms-pre- and cs-pre- tags are listed from.
    .PARAMETER TaggedVersion
        The versions Get-ReleaseTagVersion returned.
    .PARAMETER ListReleases
        See Get-PrereleaseCleanupPlan.
    .PARAMETER ListTags
        See Get-PrereleaseCleanupPlan.
    .PARAMETER DeleteRelease
        Deletes one release; called with the release's API URL. The default calls
        the GitHub API.
    .PARAMETER DeleteTag
        Deletes one tag; called with the repository and the tag name. The default calls the GitHub API.
    #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)]
        [string]
        $Repository,

        [Parameter(Mandatory)]
        [string]
        $Remote,

        [Parameter(Mandatory)]
        [AllowEmptyCollection()]
        [string[]]
        $TaggedVersion,

        [scriptblock]
        $ListReleases = { param($Repository, $Page) Get-GitHubReleasePage -Repository $Repository -Page $Page },

        [scriptblock]
        $ListTags = { param($Remote) Get-PrereleaseTagName -Remote $Remote },

        [scriptblock]
        $DeleteRelease = { param($Url) Remove-GitHubRelease -Url $Url },

        [scriptblock]
        $DeleteTag = { param($Repository, $Name) Remove-GitHubTag -Repository $Repository -Name $Name }
    )

    $plan = Get-PrereleaseCleanupPlan -Repository $Repository -Remote $Remote -TaggedVersion $TaggedVersion -ListReleases $ListReleases -ListTags $ListTags

    $remove = {
        param([string]$Description, [scriptblock]$Delete, [object[]]$Argument)

        Write-Information "Deleting $Description"
        try {
            & $Delete @Argument
        }
        catch {
            if (Test-GitHubAlreadyDeleted -ErrorRecord $_) {
                Write-Information "Already deleted $Description"
                return
            }
            throw "Could not delete $Description. A rerun resumes from here: $($_.Exception.Message)"
        }
    }

    foreach ($release in $plan.Release) {
        & $remove "pre-release $($release.Tag)" $DeleteRelease @($release.Url)
        & $remove "pre-release tag $($release.Tag)" $DeleteTag @($Repository, $release.Tag)
    }

    foreach ($tag in $plan.OrphanTag) {
        & $remove "orphan tag $tag" $DeleteTag @($Repository, $tag)
    }
}

Export-ModuleMember -Function Get-PrereleaseVersion, Get-ReleaseTagVersion, Test-TaggedReleaseBuild, Test-DeletablePrerelease, Assert-ReleaseRef, Get-PrereleaseCleanupPlan, Invoke-PrereleaseCleanup
