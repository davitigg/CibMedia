<#
.SYNOPSIS
Cut a signed release: bump the version, build, publish the apk and point manifest.json at it.

.DESCRIPTION
Every box compares the versionCode in manifest.json against its own, so a release is only an
update once this has run and manifest.json is on main. The apk is uploaded to a GitHub release
and manifest.json stays in the repo, which is why changing playback config later is a commit
rather than another release.

.PARAMETER VersionName
What the update prompt shows, for example 2.1. The versionCode beside it is bumped by one.

.PARAMETER Notes
The line the update prompt shows under the title.

.PARAMETER WhatIf
Build and write manifest.json, but publish nothing.

.EXAMPLE
./release.ps1 -VersionName 2.1 -Notes 'Playback config now travels without an update.'
#>

#Requires -Version 5.1

[CmdletBinding(SupportsShouldProcess)]
param(
    [Parameter(Mandatory)]
    [string] $VersionName,

    [Parameter(Mandatory)]
    [string] $Notes
)

$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot

$project = 'src/CibMedia.AndroidTv/CibMedia.AndroidTv.csproj'
$manifestPath = 'manifest.json'
$repository = 'davitigg/CibMedia'

# Without the signing key every box refuses the update, and the build would quietly use the
# machine's debug key instead.
if (-not (Test-Path 'keystore/signing.props')) {
    throw 'keystore/signing.props is missing: a release built without it cannot install over an installed app.'
}

if (-not (Get-Command gh -ErrorAction SilentlyContinue)) {
    throw 'The GitHub CLI (gh) is required to publish a release.'
}

$tag = "v$VersionName"

# Everything a publish needs is checked before the version is bumped, so one that cannot finish
# stops while there is nothing to undo. Boxes read manifest.json off main, so main is what moves,
# and it has to move forward.
if (-not $WhatIfPreference) {
    gh auth status --active --hostname github.com
    if ($LASTEXITCODE -ne 0) { throw 'gh is not signed in to github.com: run gh auth login first.' }

    if ((git rev-parse --abbrev-ref HEAD) -ne 'main') { throw 'A release is cut from main: check it out first.' }

    git fetch origin main
    if ($LASTEXITCODE -ne 0) { throw 'Fetching origin/main failed.' }

    git merge-base --is-ancestor origin/main HEAD
    if ($LASTEXITCODE -ne 0) { throw 'main is behind origin/main: pull first.' }

    git rev-parse -q --verify "refs/tags/$tag" | Out-Null
    if ($LASTEXITCODE -eq 0) { throw "$tag already exists: release under another -VersionName." }

    git ls-remote --exit-code --tags origin "refs/tags/$tag" | Out-Null
    if ($LASTEXITCODE -eq 0) { throw "$tag already exists on origin: release under another -VersionName." }
}

$xml = [xml](Get-Content $project)
$properties = $xml.Project.PropertyGroup | Where-Object { $_.ApplicationVersion } | Select-Object -First 1
$versionCode = [int] $properties.ApplicationVersion + 1

Write-Host "=== $tag, versionCode $versionCode"

$properties.ApplicationVersion = "$versionCode"
$properties.ApplicationDisplayVersion = $VersionName
$xml.Save((Resolve-Path $project))

dotnet build $project -c Release -t:SignAndroidPackage
if ($LASTEXITCODE -ne 0) { throw 'The release build failed.' }

$built = 'src/CibMedia.AndroidTv/bin/Release/net10.0-android/com.davitigg.cibmedia-Signed.apk'
$apk = "artifacts/cibmedia-$VersionName.apk"

# -WhatIf:$false on both: the apk is what the hash and the size below describe, so a dry run that
# skipped the copy could not write the manifest it exists to show.
New-Item -ItemType Directory -Force artifacts -WhatIf:$false | Out-Null
Copy-Item $built $apk -Force -WhatIf:$false

# Not Get-FileHash: it ships in Microsoft.PowerShell.Utility and is missing on at least one box
# this is cut from, which failed the release after the build with the version already bumped.
$sha = [System.Security.Cryptography.SHA256]::Create()
try { $digest = $sha.ComputeHash([System.IO.File]::ReadAllBytes((Resolve-Path $apk))) }
finally { $sha.Dispose() }

$sha256 = [BitConverter]::ToString($digest).Replace('-', '').ToLowerInvariant()
$apkUrl = "https://github.com/$repository/releases/download/$tag/$(Split-Path $apk -Leaf)"

# Only the six fields a release decides are rewritten, and everything from the playback block on
# is carried across as the characters it already is. Reading the document in and writing it back
# out reformats the whole of it — ConvertTo-Json indents nothing like the file is kept in — and
# playback is what a release must not touch at all: it carries the config already on main, and
# never reverts it to whatever this working tree happens to hold.
$raw = Get-Content $manifestPath -Raw
$playback = $raw.IndexOf('"playback"')
if ($playback -lt 0) { throw "$manifestPath names no playback block, so it is not a manifest." }

$newline = if ($raw.Contains("`r`n")) { "`r`n" } else { "`n" }

# ConvertTo-Json on a lone string is what quotes and escapes it; notes is free text and the url
# carries slashes.
$fields = @(
    "    ""versionCode"": $versionCode,"
    "    ""versionName"": $(ConvertTo-Json $VersionName),"
    "    ""apkUrl"": $(ConvertTo-Json $apkUrl),"
    "    ""sha256"": $(ConvertTo-Json $sha256),"
    "    ""sizeBytes"": $((Get-Item $apk).Length),"
    "    ""notes"": $(ConvertTo-Json $Notes),"
)

$manifest = "{$newline" + ($fields -join $newline) + "$newline    " + $raw.Substring($playback)

Set-Content $manifestPath $manifest -Encoding utf8 -NoNewline -WhatIf:$false

Write-Host "=== $apk"
Write-Host "=== sha256 $sha256"

if ($PSCmdlet.ShouldProcess($tag, 'publish the release and push manifest.json')) {
    git add $project $manifestPath
    git commit -m "Release $VersionName"
    if ($LASTEXITCODE -ne 0) { throw 'Committing the release failed.' }

    # The apk is up before main names it: a box offered an apk that is not there yet fails the
    # download, and a "Not now" then keeps the launch prompt from offering that version again.
    # --verify-tag holds gh to the tag pushed here, so the release is cut from the commit that was
    # built rather than the remote head.
    git tag $tag
    if ($LASTEXITCODE -ne 0) { throw "Tagging $tag failed. The release commit is local only." }

    $publish = "gh release create $tag $apk --repo $repository --title $tag --notes-file <the notes> --verify-tag"

    git push origin "refs/tags/$tag"
    if ($LASTEXITCODE -ne 0) {
        throw "Pushing $tag failed, so nothing is published. The release commit and $tag are local; finish with git push origin refs/tags/$tag, then $publish, then git push origin main."
    }

    # From a file rather than an argument: Windows PowerShell 5.1 hands gh a double quote inside an
    # argument unescaped, which splits the notes into a stray asset name and fails the publish.
    $notesFile = [System.IO.Path]::GetTempFileName()
    try {
        [System.IO.File]::WriteAllText($notesFile, $Notes)
        gh release create $tag $apk --repo $repository --title $tag --notes-file $notesFile --verify-tag
        $published = $LASTEXITCODE -eq 0
    }
    finally {
        Remove-Item $notesFile
    }

    if (-not $published) {
        throw "Publishing the release failed, so main is not pushed and no box is offered it. $tag is on origin; finish with $publish, then git push origin main."
    }

    git push origin main
    if ($LASTEXITCODE -ne 0) { throw 'The release is published, but no box is offered it until main is pushed: git push origin main.' }

    Write-Host "=== Published $apkUrl. Boxes are offered it on their next launch."
}
else {
    Write-Host '=== Nothing published. manifest.json and the csproj were still updated.'
}
