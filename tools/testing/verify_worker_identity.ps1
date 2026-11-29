param([Parameter(Mandatory)][string]$Release, [Parameter(Mandatory)][string]$Image)
$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
$package = (Get-Item -LiteralPath $Release).FullName
$frame = (Get-Item -LiteralPath $Image).FullName
$worker = Join-Path $package 'worker'
$layout = Join-Path $root "build/ninja3-net11/identity-$([guid]::NewGuid().ToString('N'))"
$null = [IO.Directory]::CreateDirectory($layout)
# An OCR probe needs the published binaries, the reference image and package logos.
foreach ($file in [IO.Directory]::EnumerateFiles($worker)) {
    [IO.File]::Copy($file, (Join-Path $layout ([IO.Path]::GetFileName($file))))
}
Copy-Item -LiteralPath (Join-Path $root 'winui/Assets') -Destination (Join-Path $layout 'Assets') -Recurse
$manifest = Join-Path $layout 'appxmanifest.xml'
@"
<Package xmlns="http://schemas.microsoft.com/appx/manifest/foundation/windows10"
         xmlns:uap="http://schemas.microsoft.com/appx/manifest/uap/windows10"
         xmlns:rescap="http://schemas.microsoft.com/appx/manifest/foundation/windows10/restrictedcapabilities"
         IgnorableNamespaces="uap rescap">
  <Identity Name="Ninja3Worker.OcrVerification" Publisher="CN=AppPublisher" Version="1.0.0.0" ProcessorArchitecture="x64"/>
  <Properties><DisplayName>Ninja3 OCR</DisplayName><PublisherDisplayName>Ninja3</PublisherDisplayName><Logo>Assets\StoreLogo.png</Logo></Properties>
  <Resources><Resource Language="zh-CN"/></Resources>
  <Dependencies><TargetDeviceFamily Name="Windows.Desktop" MinVersion="10.0.19041.0" MaxVersionTested="10.0.26100.0"/></Dependencies>
  <Applications><Application Id="App" Executable="Ninja3Worker.exe" EntryPoint="Windows.FullTrustApplication">
    <uap:VisualElements DisplayName="Ninja3 OCR" Description="Ninja3 OCR" BackgroundColor="transparent"
      Square150x150Logo="Assets\Square150x150Logo.png" Square44x44Logo="Assets\Square44x44Logo.png"/>
  </Application></Applications>
  <Capabilities><rescap:Capability Name="runFullTrust"/></Capabilities>
</Package>
"@ | Set-Content -LiteralPath $manifest -Encoding utf8
try {
    $lines = & winapp run $layout --unique-identity --with-alias -- --mode ocr-probe --require-package-identity --image $frame --assets (Join-Path $worker 'assets')
    if ($LASTEXITCODE) { throw 'Registered Worker OCR failed.' }
    $event = $lines | Where-Object { $_ -match '^\{"event":"probe"' } | ConvertFrom-Json
    if (!$event.value.package -or !$event.value.text.Trim()) { throw 'Expected a package identity and recognized text.' }
    [ordered]@{
        package = $event.value.package
        text = $event.value.text
        executableSha256 = (Get-FileHash -LiteralPath (Join-Path $layout 'Ninja3Worker.exe')).Hash
    } | ConvertTo-Json -Compress
} finally {
    & winapp unregister $layout | Out-Null
}
