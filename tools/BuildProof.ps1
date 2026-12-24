# Local build evidence only; no game or mod-workspace dependency is introduced.
function Initialize-ApiBuildEnvironment([string]$Root) {
    # Reuse local machine paths, not the old build's integrity decision. The build
    # still validates references and creates fresh evidence for its current inputs.
    $proofPath = Join-Path $Root '.local/build-proof.json'
    $proof = $null
    if (-not $env:SHCDE_GAME_DIR -and (Test-Path -LiteralPath $proofPath)) {
        try { $proof = [IO.File]::ReadAllText($proofPath) | ConvertFrom-Json }
        catch { throw 'Local build paths are unreadable. Set SHCDE_GAME_DIR explicitly or correct .local/build-proof.json.' }
        if ($proof.SchemaVersion -notin @(1,2)) { throw 'Unsupported local build paths. Set SHCDE_GAME_DIR explicitly.' }
    }
    $game = if ($env:SHCDE_GAME_DIR) { $env:SHCDE_GAME_DIR }
        elseif ($proof -and $proof.PSObject.Properties['GameDir']) { [string]$proof.GameDir }
        else { '' }
    if (-not $game) { throw 'Set SHCDE_GAME_DIR to your Stronghold Crusader Definitive Edition installation before the first build.' }
    $game = [IO.Path]::GetFullPath($game)
    if (-not (Test-Path -LiteralPath (Join-Path $game 'Stronghold Crusader Definitive Edition_Data/Managed/Assembly-CSharp.dll') -PathType Leaf)) {
        throw "The real installed Assembly-CSharp.dll was not found in SHCDE_GAME_DIR: $game"
    }
    $extender = if ($env:SHCDESE_EXTENDER_DIR) { $env:SHCDESE_EXTENDER_DIR }
        elseif ($proof -and $proof.PSObject.Properties['ExtenderDir'] -and $proof.ExtenderDir) { [string]$proof.ExtenderDir }
        else { Join-Path $game 'BepInEx/plugins/000shcdese' }
    $extender = [IO.Path]::GetFullPath($extender)
    if (-not (Test-Path -LiteralPath (Join-Path $extender 'SHCDESE.dll') -PathType Leaf)) {
        throw "Install Script Extender or set SHCDESE_EXTENDER_DIR. Missing SHCDESE.dll in: $extender"
    }
    # Process-local only: children inherit this without requiring Windows-wide settings.
    $env:SHCDE_GAME_DIR = $game
    $env:SHCDESE_EXTENDER_DIR = $extender
    if (-not $env:SHCDE_MSBUILD -and $proof -and $proof.PSObject.Properties['MSBuild'] -and $proof.MSBuild -and (Test-Path -LiteralPath $proof.MSBuild -PathType Leaf)) {
        $env:SHCDE_MSBUILD = [string]$proof.MSBuild
    }
}
function Get-ApiFileHash([string]$Path) {
    $stream=[IO.File]::OpenRead($Path); $sha=[Security.Cryptography.SHA256]::Create()
    try { return ([BitConverter]::ToString($sha.ComputeHash($stream))).Replace('-','').ToLowerInvariant() }
    finally { $sha.Dispose(); $stream.Dispose() }
}
function Get-ApiInputState([string]$Root, [string]$GameDir, [string]$ExtenderDir, [string]$MSBuild) {
    $Root=[IO.Path]::GetFullPath($Root).TrimEnd('\','/')
    $rows = [Collections.Generic.List[string]]::new()
    $files = @(Get-ChildItem -LiteralPath (Join-Path $Root 'src'),(Join-Path $Root 'Properties'),(Join-Path $Root 'Patches') -Recurse -File |
        Where-Object { $_.Extension -in @('.cs','.xaml') })
    $files += @(Get-ChildItem -LiteralPath $Root -File | Where-Object { $_.Name -match '^Directory\..*\.(props|targets)$|^APIShared\.csproj$|^info\.json$' })
    $contentRoot = Join-Path $Root 'Content'
    if ([IO.Directory]::Exists($contentRoot)) {
        $files += @(Get-ChildItem -LiteralPath $contentRoot -Recurse -File | Where-Object {
            $_.FullName -notmatch '[\\/](bin|obj)[\\/]' -and $_.Extension -in @('.cs','.csproj','.props','.targets')
        })
    }
    $files += @(Get-Item -LiteralPath (Join-Path $Root 'tools/Build.ps1'),(Join-Path $Root 'tools/BuildProof.ps1'),(Join-Path $Root 'tools/WorkshopPackage.ps1'))
    $files += @(Get-ChildItem -LiteralPath (Join-Path $Root 'Workshop') -Recurse -File)
    $files += @(Get-ChildItem -LiteralPath (Join-Path $Root 'Locales') -File -Filter '*.txt')
    if ([IO.Directory]::Exists((Join-Path $Root 'Override'))) { $files += @(Get-ChildItem -LiteralPath (Join-Path $Root 'Override') -Recurse -File) }
    $files += @(Get-Item -LiteralPath (Join-Path $Root 'tools/Prepare-WorkshopPackage.ps1'),(Join-Path $Root 'tools/New-WorkshopBootstrap.ps1'))
    $files += @(Get-ChildItem -LiteralPath (Join-Path $Root 'tools/WorkshopUploader') -File | Where-Object { $_.Extension -in @('.cs','.csproj','.ps1','.bat','.sh','.config','.manifest') })
    $files += @(Get-Item -LiteralPath (Join-Path $Root 'tools/PublisherPackage.ps1'))
    $files += @(Get-ChildItem -LiteralPath (Join-Path $Root 'bootstrap/src') -Recurse -File -Filter '*.cs')
    $files += Get-Item -LiteralPath (Join-Path $Root 'bootstrap/APIShared.DependencyBootstrap.csproj')
    $files += Get-Item -LiteralPath (Join-Path $Root 'build.bat')
    $files += @(Get-Item -LiteralPath (Join-Path $Root 'tools/DependencyBootstrapPackage.ps1'),(Join-Path $Root 'tools/Remove-DependencyBootstrap.ps1'))
    # A successful build also attests that its checks ran. Changes to their
    # maintained inputs invalidate that evidence even when plugin bytes match.
    foreach ($directory in @('tests','tools')) {
        $inputRoot = Join-Path $Root $directory
        if (-not [IO.Directory]::Exists($inputRoot)) { continue }
        $files += @(Get-ChildItem -LiteralPath $inputRoot -Recurse -File | Where-Object {
            $relative = $_.FullName.Substring($Root.Length + 1)
            $relative -notmatch '[\\/](bin|obj|BepInEx|\.git|\.local|\.work|\.release-output)[\\/]' -and
                $_.Extension -in @('.cs','.csproj','.ps1','.bat','.sh','.props','.targets','.runsettings','.txt','.json')
        })
    }
    foreach ($file in $files | Sort-Object FullName -Unique) {
        $relative = $file.FullName.Substring($Root.Length + 1).Replace('\','/')
        $rows.Add($relative + ':' + (Get-ApiFileHash $file.FullName))
    }
    if ([IO.File]::Exists((Join-Path $Root 'tools/WorkshopUploader/WorkshopUploader.csproj'))) {
        . (Join-Path $Root 'tools/WorkshopUploader/PublisherBuildProof.ps1')
        foreach ($inputFile in Get-WorkshopPublisherInputs $Root $GameDir) { $rows.Add('publisher/' + $inputFile.Path + ':' + $inputFile.Sha256) }
    }
    [xml]$project = [IO.File]::ReadAllText((Join-Path $Root 'APIShared.csproj'))
    foreach ($node in $project.SelectNodes('//*[local-name()="HintPath"]')) {
        # Content is built from attested repository sources, not an external SDK input.
        # Its output is covered by the package hashes and bootstrap ContentSHA256.
        if ($node.ParentNode.Include -ceq 'APIShared.Content') { continue }
        $path = $node.InnerText.Replace('$(GameDir)',$GameDir).Replace('$(ExtenderDir)',$ExtenderDir)
        if ($path.Contains('$(')) { throw "Unresolved build reference: $path" }
        if (-not [IO.Path]::IsPathRooted($path)) { $path = Join-Path $Root $path }
        $name = $node.ParentNode.Include
        $rows.Add('reference/' + $name + ':' + (Get-ApiFileHash $path))
    }
    $rows.Add('MSBuild:' + (Get-ApiFileHash $MSBuild))
    # Ordinal order is stable across Windows PowerShell 5 and PowerShell 7 cultures.
    $rows.Sort([StringComparer]::Ordinal)
    $bytes = [Text.Encoding]::UTF8.GetBytes($rows -join "`n")
    $sha = [Security.Cryptography.SHA256]::Create()
    try { $fingerprint = ([BitConverter]::ToString($sha.ComputeHash($bytes))).Replace('-','').ToLowerInvariant() } finally { $sha.Dispose() }
    return [pscustomobject]@{ Fingerprint=$fingerprint; Inputs=$rows.ToArray() }
}
function Get-ApiPackageFiles([string]$Root) {
    $package = [IO.Path]::GetFullPath((Join-Path $Root 'BepInEx/plugins/APIShared_Serp'))
    return @(Get-ChildItem -LiteralPath $package -Recurse -File | Sort-Object FullName | ForEach-Object {
        [pscustomobject]@{ Path=$_.FullName.Substring($package.Length+1).Replace('\','/'); Sha256=(Get-ApiFileHash $_.FullName) }
    })
}
function Get-ApiCheckInputFingerprint([string]$Root,[string]$GameDir,[string]$ExtenderDir,[string]$MSBuild,[string]$Tools) {
    $rows=[Collections.Generic.List[string]]::new()
    $rows.Add((Get-ApiInputState $Root $GameDir $ExtenderDir $MSBuild).Fingerprint)
    $rows.Add([IO.Path]::GetFullPath($Root));$rows.Add($Tools)
    foreach($file in Get-ApiMaintainedFiles $Root|Where-Object {$_.Extension-in@('.md','.yml','.yaml')-or$_.Name-in@('.gitignore','.gitattributes','global.json')}){$rows.Add($file.FullName+':'+(Get-ApiFileHash $file.FullName))}
    $native=Join-Path $GameDir 'Stronghold Crusader Definitive Edition_Data/Plugins/x86_64/CrusaderDE.dll'
    $rows.Add('native:'+(Get-ApiFileHash $native));$rows.Sort([StringComparer]::Ordinal)
    $sha=[Security.Cryptography.SHA256]::Create();try{return ([BitConverter]::ToString($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($rows-join"`n")))).Replace('-','').ToLowerInvariant()}finally{$sha.Dispose()}
}
function Invoke-ApiValidatedReleaseBuild([string]$Root,[scriptblock]$Build) {
    try{$proof=Assert-ApiBuildProof $Root -Release;Write-Host 'Reusing the matching full APIShared build and verified package.';return $proof}
    catch{Write-Host ('A fresh APIShared release build is required: '+$_.Exception.Message)}
    & $Build | Out-Host
    return (Assert-ApiBuildProof $Root -Release)
}
function Write-ApiBuildProof([string]$Root, [string]$GameDir, [string]$ExtenderDir, [string]$MSBuild, $InitialState, [ValidateSet('full','quick','none')][string]$TestMode = 'full') {
    $final = Get-ApiInputState $Root $GameDir $ExtenderDir $MSBuild
    if ($InitialState.Fingerprint -ne $final.Fingerprint) { throw 'APIShared inputs changed during the build. Build again.' }
    # A source archive has no commit. Never attribute a parent checkout to it.
    $commit = $null
    if (Test-Path -LiteralPath (Join-Path $Root '.git')) {
        $commit = (& git -C $Root rev-parse --verify --quiet HEAD)
        if ($LASTEXITCODE -ne 0) { $commit = $null }
    }
    . (Join-Path $Root 'tools/WorkshopPackage.ps1')
    . (Join-Path $Root 'tools/DependencyBootstrapPackage.ps1')
    Assert-ApiBootstrapPair $Root
    $proof = [ordered]@{ SchemaVersion=2; TestMode=$TestMode; BootstrapFiles=@(Get-ApiBootstrapRecords $Root); Commit=$commit; CreatedUtc=[DateTime]::UtcNow.ToString('o'); GameDir=$GameDir; ExtenderDir=$ExtenderDir; MSBuild=$MSBuild; Fingerprint=$final.Fingerprint; Inputs=$final.Inputs; Files=(Get-ApiPackageFiles $Root); PublisherFiles=(Get-ApiPublisherProofFiles $Root) }
    $directory = Join-Path $Root '.local'
    [IO.Directory]::CreateDirectory($directory) | Out-Null
    [IO.File]::WriteAllText((Join-Path $directory 'build-proof.json'),(($proof | ConvertTo-Json -Depth 6).Replace("`r`n","`n").Replace("`n","`r`n") + "`r`n"),[Text.UTF8Encoding]::new($false))
}
function Assert-ApiBuildProof([string]$Root, [switch]$Release) {
    $path = Join-Path $Root '.local/build-proof.json'
    if (-not (Test-Path -LiteralPath $path)) { throw 'APIShared build evidence is missing. Run APIShared/build.bat /nopause first.' }
    $proof = [IO.File]::ReadAllText($path) | ConvertFrom-Json
    if ($proof.SchemaVersion -ne 2) { throw 'Unsupported APIShared build evidence. Build APIShared again.' }
    if (-not $proof.PSObject.Properties['TestMode'] -or $proof.TestMode -cne 'full') {
        throw 'APIShared SDK evidence requires /tests:full. The last build used reduced or unknown checks; run a full build first.'
    }
    . (Join-Path $Root 'tools/WorkshopPackage.ps1')
    . (Join-Path $Root 'tools/DependencyBootstrapPackage.ps1')
    Assert-ApiBootstrapPair $Root
    $bootstrap = @(Get-ApiBootstrapRecords $Root)
    if (-not $proof.PSObject.Properties['BootstrapFiles'] -or @($proof.BootstrapFiles).Count -ne 1 -or $proof.BootstrapFiles[0].Path -cne $bootstrap[0].Path -or $proof.BootstrapFiles[0].Sha256 -cne $bootstrap[0].Sha256) { throw 'Bootstrap build evidence missing or stale.' }
    $state = Get-ApiInputState $Root $proof.GameDir $proof.ExtenderDir $proof.MSBuild
    if ($state.Fingerprint -ne $proof.Fingerprint) { throw 'APIShared package is stale. Run APIShared/build.bat /nopause first.' }
    Assert-ApiPublisherEvidence $Root $proof
    $actual = @(Get-ApiPackageFiles $Root)
    $expected = @($proof.Files)
    if ($actual.Count -ne $expected.Count) { throw 'APIShared package contents changed after the build. Build APIShared again.' }
    foreach ($file in $expected) {
        $match = @($actual | Where-Object { $_.Path -ceq $file.Path -and $_.Sha256 -ceq $file.Sha256 })
        if ($match.Count -ne 1) { throw "APIShared package hash mismatch: $($file.Path). Build APIShared again." }
    }
    if ($Release) {
        if (-not (Test-Path -LiteralPath (Join-Path $Root '.git'))) { throw 'APIShared release requires a Git checkout.' }
        $commit = (& git -C $Root rev-parse HEAD).Trim()
        if ($LASTEXITCODE -ne 0 -or -not $commit) { throw 'Cannot determine the reviewed APIShared source commit.' }
        $status = @(& git -C $Root status --porcelain --untracked-files=normal)
        if ($LASTEXITCODE -ne 0 -or $status.Count) { throw 'APIShared release requires a clean checkout.' }
        # A commit made after a tested build does not change its bytes. The input
        # fingerprint and complete package hashes were checked above; retain the
        # original provenance instead of demanding an identical commit identifier.
        if ($commit -cne $proof.Commit) {
            Write-Verbose "APIShared build inputs and package hashes match the clean checkout; build commit $($proof.Commit), current commit $commit."
        }
    }
    return $proof
}
function Get-ApiPublisherProofFiles([string]$Root) {
    $directory = [IO.Path]::GetFullPath((Join-Path $Root 'BepInEx/tools/APISharedWorkshopPublisher'))
    return @(Get-ChildItem -LiteralPath $directory -Recurse -File | Sort-Object FullName | ForEach-Object {
        [pscustomobject]@{ Path=$_.FullName.Substring($directory.Length+1).Replace('\','/'); Sha256=(Get-ApiFileHash $_.FullName) }
    })
}
function Assert-ApiPublisherEvidence([string]$Root,$Proof) {
    $actual = @(Get-ApiPublisherProofFiles $Root)
    if (@($Proof.PublisherFiles).Count -ne $actual.Count -or $actual.Count -eq 0) { throw 'Missing or changed publisher build evidence.' }
    foreach ($file in $actual) {
        if (@($Proof.PublisherFiles | Where-Object { $_.Path -ceq $file.Path -and $_.Sha256 -ceq $file.Sha256 }).Count -ne 1) { throw "Publisher build hash mismatch: $($file.Path)" }
    }
}
