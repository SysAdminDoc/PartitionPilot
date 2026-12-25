# Build-CiRelease.ps1
# Runner half of a signed release, called by .github/workflows/release-signed.yml in three stages.
#   App      publishes the GUI and pp.exe and stages the two exes SignPath signs first.
#   Pack     puts the (signed) exes into the GUI publish folder and runs vpk, so the update packages
#            and releases.win.json are built from signed files. Stages Setup and the per-machine MSI
#            for the second request.
#   Collect  gathers the release files under the names the Release Procedure publishes and, when the
#            run signed, checks every signature.
# The same commands as a local release build (publish, notices, vpk download, vpk pack).
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('App', 'Pack', 'Collect')][string]$Stage,
    [string]$AppDir,
    [string]$SetupDir,
    [switch]$RequireSignature,
    # SignPath's test certificate is self-signed, so Windows can't chain it to a trusted root.
    [switch]$TestSigned
)

$ErrorActionPreference = 'Stop'
$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$work = Join-Path $repoRoot 'artifacts\ci'
$guiPublish = Join-Path $work 'publish\gui'
$cliPublish = Join-Path $work 'publish\cli'
$packDir = Join-Path $work 'velopack'
$productName = 'PartitionPilot'
$repoUrl = 'https://github.com/SysAdminDoc/PartitionPilot'

function Invoke-Checked([string]$File, [string[]]$Arguments) {
    & $File @Arguments
    if ($LASTEXITCODE -ne 0) { throw "$File $($Arguments -join ' ') exited with $LASTEXITCODE" }
}

function Get-ReleaseVersion {
    $csproj = [xml](Get-Content -LiteralPath (Join-Path $repoRoot 'src\PartitionPilot\PartitionPilot.csproj') -Raw)
    $version = @($csproj.Project.PropertyGroup | ForEach-Object { $_.Version } | Where-Object { $_ })[0]
    if (-not $version) { throw 'No <Version> in src/PartitionPilot/PartitionPilot.csproj' }
    return $version
}

function Set-StepOutput([string]$Name, [string]$Value) {
    if ($env:GITHUB_OUTPUT) { "$Name=$Value" | Out-File -FilePath $env:GITHUB_OUTPUT -Append -Encoding utf8 }
}

function Find-One([string]$Root, [string]$Name) {
    $found = @(Get-ChildItem -LiteralPath $Root -Recurse -File -Filter $Name)
    if ($found.Count -ne 1) { throw "Expected one $Name under $Root, found $($found.Count)" }
    return $found[0].FullName
}

function Assert-Signed([string[]]$Paths) {
    foreach ($path in $Paths) {
        $sig = Get-AuthenticodeSignature -LiteralPath $path
        $name = Split-Path $path -Leaf
        if ($TestSigned) {
            if (-not $sig.SignerCertificate) { throw "${name}: not signed ($($sig.Status))" }
        } elseif ($sig.Status -ne 'Valid' -or $sig.SignerCertificate.Subject -notmatch 'SignPath Foundation') {
            throw "${name}: $($sig.Status) $($sig.SignerCertificate.Subject)"
        }
        Write-Host "${name}: $($sig.Status), signed by $($sig.SignerCertificate.Subject)"
    }
}

$version = Get-ReleaseVersion

switch ($Stage) {
    'App' {
        Write-Host "Building $productName $version"
        Invoke-Checked 'dotnet' @('--version')
        if (Test-Path -LiteralPath $work) { Remove-Item -LiteralPath $work -Recurse -Force }

        # Locked restore, so a runner SDK that disagrees with packages.lock.json fails here (NU1004)
        # instead of shipping different packages. Both csproj files already set win-x64 and
        # self-contained; passing -r here would push the RID onto Core's restore and break its lock file.
        foreach ($project in 'src\PartitionPilot\PartitionPilot.csproj', 'src\PartitionPilot.Cli\PartitionPilot.Cli.csproj') {
            Invoke-Checked 'dotnet' @('restore', (Join-Path $repoRoot $project), '--locked-mode')
        }
        Invoke-Checked 'dotnet' @('publish', (Join-Path $repoRoot 'src\PartitionPilot\PartitionPilot.csproj'),
            '-c', 'Release', '--no-restore', '-o', $guiPublish)
        Invoke-Checked 'dotnet' @('publish', (Join-Path $repoRoot 'src\PartitionPilot.Cli\PartitionPilot.Cli.csproj'),
            '-c', 'Release', '--no-restore', '-o', $cliPublish)

        $appOut = Join-Path $work 'sign-app'
        New-Item -ItemType Directory -Path $appOut -Force | Out-Null
        Copy-Item -LiteralPath (Join-Path $guiPublish 'PartitionPilot.exe') -Destination $appOut
        Copy-Item -LiteralPath (Join-Path $cliPublish 'pp.exe') -Destination $appOut

        # SignPath refuses files whose product name or version differ, so catch that before the request.
        $bad = @()
        foreach ($exe in Get-ChildItem -LiteralPath $appOut -Filter *.exe) {
            $info = $exe.VersionInfo
            Write-Host ("{0,-22} {1,14:N0} bytes  product '{2}' {3}" -f $exe.Name, $exe.Length, $info.ProductName, $info.ProductVersion)
            if ($info.ProductName -ne $productName -or $info.ProductVersion -ne $version) {
                $bad += "$($exe.Name): '$($info.ProductName)' '$($info.ProductVersion)'"
            }
        }
        if ($bad) { throw "Product metadata SignPath would reject:`n$($bad -join "`n")" }

        Set-StepOutput 'version' $version
        Set-StepOutput 'dir' $appOut
    }

    'Pack' {
        if (-not $AppDir) { throw '-AppDir is required for -Stage Pack' }
        # The installed layout ships pp.exe beside the GUI, plus the license notices.
        Copy-Item -LiteralPath (Find-One $AppDir 'PartitionPilot.exe') -Destination $guiPublish -Force
        Copy-Item -LiteralPath (Find-One $AppDir 'pp.exe') -Destination $guiPublish -Force
        Copy-Item -LiteralPath (Join-Path $cliPublish 'pp.pdb') -Destination $guiPublish -Force
        foreach ($notice in 'LICENSE', 'THIRD_PARTY_NOTICES.md') {
            Copy-Item -LiteralPath (Join-Path $repoRoot $notice) -Destination $guiPublish -Force
        }
        Copy-Item -LiteralPath (Join-Path $repoRoot 'licenses') -Destination $guiPublish -Recurse -Force

        $vpk = (Get-Command vpk -ErrorAction SilentlyContinue).Source
        if (-not $vpk) { $vpk = Join-Path $env:USERPROFILE '.dotnet\tools\vpk.exe' }
        New-Item -ItemType Directory -Path $packDir -Force | Out-Null
        # The previous full package lets vpk build a delta. A repo with no release yet has none to fetch.
        $feedDir = Join-Path $work 'feed'
        & $vpk download github --repoUrl $repoUrl -o $feedDir
        if ($LASTEXITCODE -ne 0) { Write-Warning "vpk download exited with $LASTEXITCODE; packing without a delta." }
        # vpk refuses to pack a version the feed already has. A run before the version bump is a rehearsal
        # of the pipeline, so it packs without the feed (and without a delta) instead of failing.
        # vpk download writes only the package files, so their names carry the published versions.
        $published = @()
        if (Test-Path -LiteralPath $feedDir) {
            $published += @(Get-ChildItem -LiteralPath $feedDir -File -Filter "$productName-*.nupkg" | ForEach-Object {
                if ($_.Name -match "^$productName-(?<v>.+)-(full|delta)\.nupkg$") { $Matches['v'] }
            })
        }
        $feedJson = Join-Path $feedDir 'releases.win.json'
        if (Test-Path -LiteralPath $feedJson) {
            $published += @((Get-Content -LiteralPath $feedJson -Raw | ConvertFrom-Json).Assets | ForEach-Object { [string]$_.Version })
        }
        $notOlder = @($published | Where-Object {
            $parsed = $null
            -not [version]::TryParse($_, [ref]$parsed) -or $parsed -ge [version]$version
        })
        if ($notOlder.Count -gt 0) {
            Write-Warning "The feed already has $($notOlder[0]), so $version is a rehearsal build: packing without a delta. Bump the version before a real release."
        } elseif (Test-Path -LiteralPath $feedDir) {
            Copy-Item -Path (Join-Path $feedDir '*') -Destination $packDir -Recurse -Force
        }
        # packId and channel are load-bearing: installed copies look for PartitionPilot on the win channel.
        # --msi also builds a per-machine installer: Setup installs per user under %LocalAppData%, which the
        # unelevated user can write, while the MSI installs under Program Files. Both update the same way.
        Invoke-Checked $vpk @('pack', '-u', $productName, '-v', $version, '-p', $guiPublish, '-e', 'PartitionPilot.exe',
            '--packTitle', $productName, '--packAuthors', 'SysAdminDoc',
            '--icon', (Join-Path $repoRoot 'src\PartitionPilot\Assets\AppIcon.ico'), '-o', $packDir,
            '--msi', '--instLocation', 'PerMachine')

        $setupOut = Join-Path $work 'sign-setup'
        New-Item -ItemType Directory -Path $setupOut -Force | Out-Null
        $setup = Join-Path $setupOut "$productName-$version-Setup.exe"
        Copy-Item -LiteralPath (Join-Path $packDir "$productName-win-Setup.exe") -Destination $setup
        $info = (Get-Item -LiteralPath $setup).VersionInfo
        Write-Host "Setup product '$($info.ProductName)' $($info.ProductVersion), file '$($info.FileDescription)'"
        Copy-Item -LiteralPath (Find-One $packDir '*.msi') -Destination (Join-Path $setupOut "$productName-$version-AllUsers.msi")

        Set-StepOutput 'setup-dir' $setupOut
    }

    'Collect' {
        if (-not $SetupDir) { throw '-SetupDir is required for -Stage Collect' }
        $releaseOut = Join-Path $work 'release'
        New-Item -ItemType Directory -Path $releaseOut -Force | Out-Null

        $setup = Find-One $SetupDir "$productName-$version-Setup.exe"
        Copy-Item -LiteralPath $setup -Destination $releaseOut
        $msi = Find-One $SetupDir "$productName-$version-AllUsers.msi"
        Copy-Item -LiteralPath $msi -Destination $releaseOut
        Copy-Item -LiteralPath (Join-Path $packDir "$productName-win-Portable.zip") `
            -Destination (Join-Path $releaseOut "$productName-$version-Portable.zip")
        # Exact vpk names: releases.win.json points at the packages by file name.
        $packaged = @("$productName-$version-full.nupkg", 'releases.win.json', 'RELEASES')
        foreach ($name in $packaged) {
            Copy-Item -LiteralPath (Join-Path $packDir $name) -Destination $releaseOut
        }
        $delta = Join-Path $packDir "$productName-$version-delta.nupkg"
        if (Test-Path -LiteralPath $delta) { Copy-Item -LiteralPath $delta -Destination $releaseOut }

        if ($RequireSignature) {
            Assert-Signed @((Join-Path $guiPublish 'PartitionPilot.exe'), (Join-Path $guiPublish 'pp.exe'),
                (Join-Path $releaseOut "$productName-$version-Setup.exe"),
                (Join-Path $releaseOut "$productName-$version-AllUsers.msi"))
        }

        Get-ChildItem -LiteralPath $releaseOut -File | ForEach-Object {
            Write-Host ("{0,-40} {1,14:N0} bytes  {2}" -f $_.Name, $_.Length, (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash)
        }
        Set-StepOutput 'dir' $releaseOut
    }
}
