param()
$ErrorActionPreference = 'Stop'
$debuggerRepo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
$debuggerDotnet = Join-Path $debuggerRepo 'build/dotnet11/dotnet.exe'
if (-not (Test-Path -LiteralPath $debuggerDotnet)) { $debuggerDotnet = 'dotnet' }
$debuggerOutput = Join-Path $debuggerRepo 'build/Ninja3AttackDebugger'
$debuggerIntermediateOutput = (Join-Path $debuggerRepo 'build/attack-debugger-identity-compile/')
Push-Location $debuggerRepo
try {
    & $debuggerDotnet publish 'worker/Ninja3Worker.csproj' -c Release -p:PublishAot=false -o 'build/boss-profile-worker'
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    & $debuggerDotnet publish 'winui/Ninja3Assistant.csproj' -c Release -p:Platform=x64 -r win-x64 `
        -p:PublishAot=false -p:PublishReadyToRun=false -p:AttackDebuggerBuild=true "-p:BaseOutputPath=$debuggerIntermediateOutput" -o $debuggerOutput
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
} finally { Pop-Location }
