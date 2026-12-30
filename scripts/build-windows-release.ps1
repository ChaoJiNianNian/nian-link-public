#requires -Version 7.0
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$InputDirectory,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [Parameter(Mandatory)][string]$Compiler,
    [string]$Dotnet = 'dotnet',
    [string]$Version = '0.3.3'
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$root = Split-Path -Parent $PSScriptRoot
Import-Module "$PSScriptRoot/SdkBaseline.psm1"
Import-Module "$PSScriptRoot/FilelessBuildMetadata.psm1"
Import-Module "$PSScriptRoot/WindowsTestKeyboardPayload.psm1"
Assert-NianSdk -Dotnet $Dotnet -ProjectRoot $root
if ($Version -cnotmatch '^\d+\.\d+\.\d+$') { throw 'Invalid version.' }
$Compiler = (Resolve-Path -LiteralPath $Compiler).Path
$signature = Get-AuthenticodeSignature -LiteralPath $Compiler
if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Subject -notlike '*Pyrsys B.V.*') { throw 'Unverified installer compiler.' }
$inputRoot = (Resolve-Path -LiteralPath $InputDirectory).Path
$out = [IO.Path]::GetFullPath($OutputDirectory)
if (Test-Path -LiteralPath $out) { throw 'Use a new output directory.' }
$buildId = [Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(32))
$engineSource = "$inputRoot/Keyboard"
Assert-WindowsTestEngineInputs -Directory $engineSource
$macZip = "$inputRoot/NianLink-Mac-0.3.2-arm64.zip"
$macHash = '1437661A6D09B66D2322352F94EF0BD75B33667A287B7709EAC79870EA487E1D'
if ((Get-FileHash -LiteralPath $macZip).Hash -ne $macHash) { throw 'Unexpected v0.3.2 dependency.' }
[void][IO.Directory]::CreateDirectory("$out/release")
$cache = if ($env:NUGET_PACKAGES) { $env:NUGET_PACKAGES } else { Join-Path $HOME '.nuget/packages' }
$common = @('-c','Release','-r','win-x64','--self-contained','true','--nologo',"-p:Version=$Version",
    '-p:PublishSingleFile=false','-p:PublishTrimmed=false','-p:DebugType=None','-p:DebugSymbols=false',
    '-p:UseArtifactsOutput=true','-p:ContinuousIntegrationBuild=true')
& $Dotnet publish "$root/src/DesktopToolbox.DisplayBridge/DesktopToolbox.DisplayBridge.csproj" @common "-p:ArtifactsPath=$out/artifacts-bridge" -o "$out/bridge"
if ($LASTEXITCODE -ne 0) { throw 'Display bridge build failed.' }

function Publish-NianProduct([string]$Role, [string]$PeerHash) {
    $bundle = "$out/$Role"
    $app = "$bundle/App"
    $props = @('-p:NianProductBuild=true','-p:NianFilelessPairingCandidate=true','-p:NianProductFilelessPairing=true',
        "-p:ArtifactsPath=$out/artifacts-$Role","-p:NianDisplayBridgeOutputDirectory=$out/bridge",
        "-p:NianDevicePackageRole=$Role","-p:NianDevicePackageBuildId=$buildId")
    if ($Role -eq 'Host') {
        $props += @("-p:NianDevicePackageWindowsSha256=$PeerHash","-p:NianDevicePackageMacSha256=$macHash")
    }
    & $Dotnet publish "$root/src/NianLink.DiscoveryPortable/NianLink.DiscoveryPortable.csproj" @common @props -o $app
    if ($LASTEXITCODE -ne 0) { throw "$Role publish failed." }
    $assembly = "$app/NianLink.DiscoveryPortable.dll"
    Assert-NianConsumerBuildIdentity -Assembly $assembly -BuildId $buildId -Role $Role
    foreach ($dll in @($assembly, "$app/DesktopToolbox.DeskLink.dll")) {
        Assert-NianBuildMetadata -Assembly $dll -Key NianProductFilelessPairing -Value true
        foreach ($key in 'NianFilelessPairingCandidate','NianFilelessPairingIsolatedTest','NianPairingDiagnostics','NianPeerRevocationResearchRoot') {
            if ([NianBuildMetadata]::HasKey($dll,$key)) { throw "Unexpected test setting: $key" }
        }
    }
    foreach ($ext in 'exe','dll','deps.json','runtimeconfig.json') {
        Copy-Item -LiteralPath "$out/bridge/DisplayBridge.$ext" -Destination $app -Force
    }
    $keyboard = "$bundle/Keyboard"
    [void][IO.Directory]::CreateDirectory("$keyboard/settings")
    Copy-WindowsTestEngineInputs -Source $engineSource -Destination $keyboard
    # The Windows engine expects a one-space marker and refuses a missing file.
    [IO.File]::WriteAllBytes("$keyboard/settings/Deskflow.conf",[byte[]]@(32))
    if ((Get-FileHash -LiteralPath "$keyboard/settings/Deskflow.conf").Hash -ne '36A9E7F1C95B82FFB99743E0C5C4CE95D83C9A430AAC59F84EF3CBFAB6145068') {
        throw 'Invalid isolated Deskflow settings marker.'
    }
    foreach ($part in 'LICENSE','LICENSE-NOTICE.md','THIRD-PARTY-NOTICES.md','THIRD-PARTY-NOTICES') {
        Copy-Item -LiteralPath "$root/$part" -Destination $bundle -Recurse
    }
    $notice = "$bundle/THIRD-PARTY-NOTICES"
    Copy-Item -LiteralPath "$root/vendor/deskflow/metadata/licenses" -Destination "$notice/Deskflow" -Recurse
    Copy-Item -LiteralPath "$root/vendor/notices" -Destination "$notice/vendor" -Recurse
    Copy-Item -LiteralPath "$(Split-Path -Parent $Compiler)/license.txt" -Destination "$notice/InnoSetup.txt"
    foreach ($package in 'microsoft.netcore.app.runtime.win-x64/10.0.15','microsoft.windowsdesktop.app.runtime.win-x64/10.0.15','microsoft.web.webview2/1.0.4258.31') {
        $dst = "$notice/$package"
        [void][IO.Directory]::CreateDirectory($dst)
        $files = @(Get-ChildItem -LiteralPath "$cache/$package" -File | Where-Object Name -Match 'LICENSE|NOTICE')
        if (!$files.Count) { throw "Missing notices for $package" }
        $files | Copy-Item -Destination $dst
    }
    foreach ($file in 'NianLink.DiscoveryPortable.exe','DisplayBridge.exe','WebView2Loader.dll','coreclr.dll','CollaborationUi','NianLink.DiscoveryPortable.runtimeconfig.json') {
        if (!(Test-Path -LiteralPath "$app/$file")) { throw "Missing application file: $file" }
    }
}

function Add-NianDevicePackage([string]$Platform,[string]$Path,[string]$Name,[string]$Digest,[string]$Channel) {
    $dir = "$out/Host/App/DevicePackages/$Platform"
    [void][IO.Directory]::CreateDirectory($dir)
    Assert-NianBuildMetadata -Assembly "$out/Host/App/NianLink.DiscoveryPortable.dll" -Key "NianDevicePackage$($Platform)Sha256" -Value $Digest
    Copy-Item -LiteralPath $Path -Destination "$dir/$Name"
    if ((Get-FileHash -LiteralPath "$dir/$Name").Hash -cne $Digest) { throw 'Device package copy mismatch.' }
    $metadata = [ordered]@{file=$Name;platform=$Platform;buildId=$buildId;channel=$Channel;bytes=(Get-Item -LiteralPath $Path).Length;sha256=$Digest;includesDeskflow=$true}
    $metadata | ConvertTo-Json | Set-Content -LiteralPath "$dir/manifest.json" -Encoding utf8
}

function Build-NianSetup([string]$Role) {
    $bundle = "$out/$Role"
    $unexpected = Get-ChildItem -LiteralPath $bundle -Recurse -Force | Where-Object {
        $_.Attributes -band [IO.FileAttributes]::ReparsePoint -or $_.Name -match '(^__MACOSX$|^\._|^\.env|^profiles?$|\.(pdb|log|db|pem|key|pfx|p12)$|^(identity|trust|paired-control|connection)\.json$)'
    }
    if ($unexpected) { throw 'Unreviewed payload.' }
    & $Compiler /Q "/DAppVersion=$Version" "/DBundleDir=$bundle" "/DReleaseDir=$out/release" "/DRole=$Role" "$root/installer/NianLinkConsumer.iss"
    if ($LASTEXITCODE -ne 0) { throw "$Role installer compilation failed." }
}

Publish-NianProduct Peer ''
Build-NianSetup Peer
$peer = "$out/release/NianLink-Peer-$Version-Setup.exe"
$peerHash = (Get-FileHash -LiteralPath $peer).Hash
Publish-NianProduct Host $peerHash
Add-NianDevicePackage Windows $peer 'NianLink-Windows-Device-Setup.exe' $peerHash product
Add-NianDevicePackage Mac $macZip 'NianLink-Mac-Device-TEST.zip' $macHash internal-test
Build-NianSetup Host
Get-ChildItem -LiteralPath "$out/release" -Filter '*.exe' | Sort-Object Name | ForEach-Object {
    (Get-FileHash -LiteralPath $_.FullName).Hash.ToLowerInvariant() + '  ' + $_.Name
} | Set-Content -LiteralPath "$out/release/SHA256SUMS.txt" -Encoding ascii
