# Preview obsolete build outputs. Pass -Apply to remove the listed directories.
[CmdletBinding()]
param([switch]$Apply)

$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
$build = Join-Path $root 'build'
if (!(Test-Path -LiteralPath $build)) { Write-Output '没有构建输出。'; return }

function Assert-RegularPath([IO.DirectoryInfo]$path) {
    for ($parent = $path; $parent; $parent = $parent.Parent) {
        if ($parent.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "构建路径含联接点：$($parent.FullName)" }
    }
}
Assert-RegularPath (Get-Item -LiteralPath $build)

$stageRoot = Join-Path $build 'ninja3-net11'
$cutoff = [DateTime]::UtcNow.AddHours(-2)
$keep = @('dotnet11', 'ninja-touch', 'core-worker', 'ninja3-net11', 'candidate', 'worker', 'winui')
$outputFolders = @('artifacts', 'bin', 'obj', 'objtmp', 'worker', 'final-worker')
$binary = @('.dll', '.exe', '.pdb', '.winmd', '.pri', '.lib', '.exp', '.obj', '.xbf', '.cache', '.resources')
$metadata = @('appxmanifest.xml', 'package.appxmanifest', 'priconfig.xml', 'pri.resfiles', 'project.assets.json',
    'appxblockmap.xml', 'appxsignature.p7x', '[content_types].xml', 'runtimeconfig.template.json')

function Test-GeneratedFile([IO.FileInfo]$file, [string]$output) {
    $name = $file.Name
    $path = $file.FullName.Substring($build.Length + 1).Replace('\', '/')
    if ([IO.Path]::GetExtension($name) -in $binary -or $name -in $metadata) { return $true }
    if ($name -match '\.(deps\.json|runtimeconfig(\.dev)?\.json|nuget\.dgspec\.json|nuget\.g\.(props|targets))$' -or
        $name -match '^workloads(\.[a-z0-9]+)?\.json$') { return $true }
    if ($path -match '(^|/)obj/' -and $name -match '\.(g(\.i)?\.cs|assemblyinfo\.cs|assemblyattributes\.cs|filelistabsolute\.txt|generatedmsbuildeditorconfig\.editorconfig|up2date|rsp|def|sourcelink)$|^publishoutputs\.[a-f0-9]+\.txt$|^findvcvarsall\.x64\.txt$') {
        return $true
    }
    $relative = $file.FullName.Substring($output.Length + 1).Replace('\', '/')
    if ($relative -match '^(?:AppX/)?(?:worker/)?(assets/.+)$') {
        $asset = $Matches[1]
        foreach ($base in @('winui', '.', 'dist/Ninja3Assistant', 'dist/Ninja3Assistant/worker')) {
            $original = Join-Path (Join-Path $root $base) $asset
            if ((Test-Path -LiteralPath $original -PathType Leaf) -and
                (Get-Item -LiteralPath $original).Length -eq $file.Length -and
                (Get-FileHash -LiteralPath $original).Hash -eq (Get-FileHash -LiteralPath $file.FullName).Hash) {
                return $true
            }
        }
    }
    return $false
}

function Get-OldFiles([IO.DirectoryInfo]$directory) {
    $folders = [Collections.Generic.Stack[IO.DirectoryInfo]]::new()
    $files = [Collections.Generic.List[IO.FileInfo]]::new()
    $folders.Push($directory)
    while ($folders.Count) {
        $current = $folders.Pop()
        if (($current.Attributes -band [IO.FileAttributes]::ReparsePoint) -or $current.LastWriteTimeUtc -ge $cutoff) { return }
        foreach ($item in $current.EnumerateFileSystemInfos()) {
            if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { return }
            if ($item -is [IO.DirectoryInfo]) { $folders.Push($item); continue }
            if ($item.LastWriteTimeUtc -ge $cutoff) { return }
            $files.Add($item)
        }
    }
    return ,$files
}

function Test-ReleasePackage([IO.DirectoryInfo]$directory, $files) {
    $manifest = $files | Where-Object FullName -eq (Join-Path $directory.FullName 'build-manifest.json')
    if (!$manifest) { return $false }
    try { $package = Get-Content -LiteralPath $manifest.FullName -Raw | ConvertFrom-Json }
    catch { return $false }
    if ($package.release -ne 'dist/Ninja3Assistant' -or $package.compilation -notin ('native-aot','native-aot-ui-managed-worker')) { return $false }
    $expected = $package.components.PSObject.Properties.Name
    if ('Ninja3Assistant.exe' -notin $expected -or 'worker/Ninja3Worker.exe' -notin $expected) { return $false }
    $actual = @($files | Where-Object FullName -ne $manifest.FullName | ForEach-Object {
        $_.FullName.Substring($directory.FullName.Length + 1).Replace('\', '/')
    })
    return $actual.Count -eq $expected.Count -and !(Compare-Object $expected $actual)
}

function Find-Output([IO.DirectoryInfo]$directory, [bool]$allowChildren) {
    if ($directory.Attributes -band [IO.FileAttributes]::ReparsePoint) { return }
    try { $files = Get-OldFiles $directory }
    catch {
        Write-Warning "无法检查 $($directory.FullName)：$($_.Exception.Message)"
        return
    }
    if ($files.Count) {
        $compiled = $files.Name -match '^(Ninja3Worker|Ninja3Assistant|NinjaTouch)\.(exe|dll)$'
        if ($directory.Name -match '^release-[a-f0-9]{32}$') {
            $generated = Test-ReleasePackage $directory $files
        } else {
            $generated = $compiled -and !($files | Where-Object {
                !(Test-GeneratedFile $_ $directory.FullName)
            } | Select-Object -First 1)
        }
        if ($generated) {
            [pscustomobject]@{ Path = $directory.FullName; Bytes = ($files | Measure-Object Length -Sum).Sum }
            return
        }
    }
    if ($allowChildren -and $directory.Name -notmatch '^(release|identity|previous)-[a-f0-9]{32}$') {
        foreach ($child in $directory.EnumerateDirectories()) {
            if ($child.Name -in $outputFolders) { Find-Output $child $false }
        }
    }
}

$stages = @()
if (Test-Path -LiteralPath $stageRoot) {
    $stage = Get-Item -LiteralPath $stageRoot
    if ($stage.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "构建路径含联接点：$stageRoot" }
    $stages = @($stage.EnumerateDirectories())
}
$recent = @($stages | Where-Object Name -match '^release-[a-f0-9]{32}$' |
    Sort-Object LastWriteTimeUtc -Descending | Select-Object -First 7 -ExpandProperty FullName)
$candidates = @(
    foreach ($directory in ((Get-Item -LiteralPath $build).GetDirectories() + $stages)) {
        if ($directory.Name -notin $keep -and $directory.Name -notlike 'previous-*' -and $directory.FullName -notin $recent) {
            Find-Output $directory $true
        }
    }
)
if (!$candidates.Count) { Write-Output '没有符合清理条件的旧构建输出。'; return }

$inUse = @(Get-CimInstance Win32_Process | Where-Object ProcessId -ne $PID |
    ForEach-Object { ($_.ExecutablePath + ' ' + $_.CommandLine).Replace('/', '\') })
$inUse += @(Get-AppxPackage | Select-Object -ExpandProperty InstallLocation)
$bytes = 0L
$count = 0
$failures = 0
foreach ($candidate in $candidates) {
    $relative = $candidate.Path.Substring($root.Length + 1)
    $pattern = [regex]::Escape($relative) + '(\\|(?=["''\s]|$))'
    if ($inUse -match $pattern) { Write-Output "保留在用目录 $relative"; continue }
    if ($Apply) {
        try {
            $resolved = (Resolve-Path -LiteralPath $candidate.Path).ProviderPath
            if ($resolved -ine $candidate.Path -or !$resolved.StartsWith("$build\", [StringComparison]::OrdinalIgnoreCase)) {
                throw "清理路径发生变化"
            }
            $target = Get-Item -LiteralPath $resolved
            Assert-RegularPath $target
            $current = Get-OldFiles $target
            if (!$current -or ($current | Measure-Object Length -Sum).Sum -ne $candidate.Bytes) { throw "目录内容发生变化" }
            Remove-Item -LiteralPath $resolved -Recurse -Force
        } catch {
            Write-Warning "跳过 $($relative)：$($_.Exception.Message)"
            $failures++
            continue
        }
    }
    $bytes += $candidate.Bytes
    $count++
    Write-Output ('{0,7:N2} GiB  {1}' -f ($candidate.Bytes / 1GB), $relative)
}
$result = if ($Apply) { '已清理' } else { '可清理，传入 -Apply 执行' }
Write-Output ('{0} {1} 个目录，文件合计 {2:N2} GiB。' -f $result, $count, ($bytes / 1GB))
if ($failures) { throw "$failures 个目录未完成清理。" }
