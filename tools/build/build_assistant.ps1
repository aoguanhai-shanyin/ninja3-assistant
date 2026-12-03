param([string]$Python = 'python', [string]$DotNet = 'dotnet', [switch]$StageOnly, [string]$Promote, [switch]$ReuseWorker)
$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
$build = Join-Path $root 'build/ninja3-net11'
$release = Join-Path $root 'dist/Ninja3Assistant'
$run = [guid]::NewGuid().ToString('N')
$stage = Join-Path $build "release-$run"
$previous = Join-Path $build "previous-$run"
$null = [IO.Directory]::CreateDirectory($build)
Push-Location $root
try {
    if ($Promote) {
        $stage = (Get-Item -LiteralPath $Promote).FullName
        if ([IO.Path]::GetDirectoryName($stage) -ne $build -or
            [IO.Path]::GetFileName($stage) -notmatch '^release-[0-9a-f]{32}$' -or
            ((Get-Item -LiteralPath $stage).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw 'Expected a staged release in build/ninja3-net11.'
        }
        & $Python -m tools.build.frame_release_manifest $stage --check
    } else {
        $sourceId = & $Python -m tools.build.frame_release_manifest --source-id
        if ($LASTEXITCODE -or $sourceId -notmatch '^[a-f0-9]{64}$') { throw 'Could not identify the build inputs.' }
        & "$PSScriptRoot/build_frame_candidate.ps1" -Python $Python -DotNet $DotNet -Destination $stage -UiOnly:$ReuseWorker
        if ($ReuseWorker) {
            & $Python -m tools.build.frame_release_manifest --stage-existing-worker $release $stage
            if ($LASTEXITCODE) { throw 'Installed Worker validation failed.' }
        } else {
            & cmd /c native_touch\build.cmd
            if ($LASTEXITCODE) { throw 'Native diagnostic build failed.' }
            [IO.File]::Copy((Join-Path $root 'build/ninja-touch/NinjaTouch.exe'), (Join-Path $stage 'NinjaTouch.exe'))
        }
        $workerDll = Join-Path $stage 'worker/Ninja3Worker.dll'
        $workerHash = (Get-FileHash -LiteralPath $workerDll -Algorithm SHA256).Hash.ToLowerInvariant()
        $tests = Join-Path $build "replay/$workerHash"
        & $DotNet publish tests/Ninja3Worker.Tests/Ninja3Worker.Tests.csproj -c Release -o $tests
        if ($LASTEXITCODE) { throw 'Worker test runner publish failed.' }
        # UI-only builds can reuse a Worker built by a different SDK. Run the tests against those exact bytes.
        if ($ReuseWorker) {
            [IO.File]::Copy($workerDll, (Join-Path $tests 'Ninja3Worker.dll'), $true)
        }
        foreach ($mode in 'verify','verify-output') {
            & $Python -m tools.testing.worker_replay --worker (Join-Path $stage 'worker/Ninja3Worker.exe') --runner (Join-Path $tests 'Ninja3Worker.Tests.exe') --mode $mode
            if ($LASTEXITCODE) { throw "Published Worker $mode failed." }
        }
        & $Python -m tools.build.frame_release_manifest $stage --built-from $sourceId
    }
    if ($LASTEXITCODE) { throw 'Release manifest verification failed.' }
    if ($StageOnly) { Write-Output $stage; return }

    $releaseParent = [IO.Path]::GetDirectoryName($release)
    $null = [IO.Directory]::CreateDirectory($releaseParent)
    if ([IO.Path]::GetDirectoryName($stage) -ne $build -or [IO.Path]::GetDirectoryName($previous) -ne $build -or
        $release -ne (Join-Path $root 'dist/Ninja3Assistant')) { throw 'Invalid release paths.' }
    if ((Test-Path -LiteralPath $release) -and ((Get-Item -LiteralPath $release).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw 'The current release is a link. Refusing to replace its target.'
    }
    if (Get-Process Ninja3AssistantHost,Ninja3Assistant,Ninja3Worker,NinjaTouch -ErrorAction SilentlyContinue | Where-Object {
        $_.Path -and $_.Path.StartsWith(($release + '\'), [StringComparison]::OrdinalIgnoreCase)
    }) { throw 'Exit the installed assistant before switching the release.' }

    $old = [IO.Directory]::Exists($release)
    $fixedRoot = $false
    if ($old) {
        try { [IO.Directory]::Move($release, $previous) }
        catch [IO.IOException] {
            # MuMu can retain the old directory as its working directory after the assistant exits.
            if (($_.Exception.GetBaseException().HResult -band 0xffff) -ne 32) { throw }
            $fixedRoot = $true
            $null = [IO.Directory]::CreateDirectory($previous)
        }
    }
    $moves = [Collections.Generic.Stack[object]]::new()
    function Move-ReleaseEntries([string]$from, [string]$to, [bool]$install) {
        $entries = ([IO.DirectoryInfo]$from).GetFileSystemInfos() | Sort-Object {
            if ($_.Name -in ('Ninja3Assistant.exe','Ninja3AssistantHost.exe')) { if ($install) { 3 } else { -1 } }
            elseif ($_.Name -eq 'build-manifest.json') { 2 }
            else { 1 }
        }
        foreach ($item in $entries) {
            $original = $item.FullName
            $item.MoveTo((Join-Path $to $item.Name))
            $moves.Push(@{ Item = $item; Original = $original })
        }
    }
    try {
        if ($fixedRoot) {
            Move-ReleaseEntries $release $previous $false
            Move-ReleaseEntries $stage $release $true
        } else {
            [IO.Directory]::Move($stage, $release)
        }
        & (Join-Path $release 'worker/Ninja3Worker.exe') --help
        if ($LASTEXITCODE) { throw 'Installed Worker startup failed.' }
    } catch {
        if ($fixedRoot) {
            while ($moves.Count) { $move = $moves.Pop(); $move.Item.MoveTo($move.Original) }
            [IO.Directory]::Delete($previous)
        } else {
            if ([IO.Directory]::Exists($release)) { [IO.Directory]::Move($release, $stage) }
            if ($old) { [IO.Directory]::Move($previous, $release) }
        }
        throw
    }
    if ($fixedRoot) { [IO.Directory]::Delete($stage) }
    if ($old) {
        # Never recurse through junctions in old installations.
        function Remove-ReleaseDirectory([IO.DirectoryInfo]$dir) {
            if (!$dir.FullName.StartsWith(($previous + '\'), [StringComparison]::OrdinalIgnoreCase) -and
                $dir.FullName -ne $previous) { throw 'Invalid cleanup path.' }
            if (!($dir.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
                foreach ($item in $dir.EnumerateFileSystemInfos()) {
                    if ($item -is [IO.DirectoryInfo]) { Remove-ReleaseDirectory $item } else { $item.Delete() }
                }
            }
            $dir.Delete()
        }
        Remove-ReleaseDirectory ([IO.DirectoryInfo]$previous)
    }
    Write-Output $release
} finally { Pop-Location }
