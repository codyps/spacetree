param(
    [switch]$Test, [string]$OutputDirectory = "$PSScriptRoot\..\dist",
    [ValidateSet('stable','development')] [string]$Channel = 'development',
    [ValidateRange(0,2147483647)] [int]$BuildNumber = 0,
    [string]$PublicKey = '',
    [ValidatePattern('^[a-zA-Z0-9_.-]+/[a-zA-Z0-9_.-]+$')] [string]$Repository = 'codyps/spacetree'
)
$ErrorActionPreference = 'Stop'
$compiler = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
$out = $OutputDirectory
New-Item -ItemType Directory -Path $out -Force | Out-Null
$sources = (Get-ChildItem -Path "$PSScriptRoot\*.cs").FullName
$version = (Get-Content "$PSScriptRoot\..\version.txt" -Raw).Trim()
if ($version -cnotmatch '^\d+\.\d+\.\d+$') { throw 'Invalid version.txt' }
if ($PublicKey -and ($PublicKey -cnotmatch '^[A-Za-z0-9+/]{43}=$' -or [Convert]::FromBase64String($PublicKey).Length -ne 32)) {
    throw 'Invalid Ed25519 public key'
}
$cache = "$PSScriptRoot\..\.build\windows"
New-Item -ItemType Directory -Path $cache -Force | Out-Null
$pkg = "$cache\bc-2.6.2.nupkg"
if (!(Test-Path -LiteralPath $pkg)) {
    Invoke-WebRequest 'https://api.nuget.org/v3-flatcontainer/bouncycastle.cryptography/2.6.2/bouncycastle.cryptography.2.6.2.nupkg' -OutFile $pkg -UseBasicParsing
}
if ((Get-FileHash -LiteralPath $pkg -Algorithm SHA256).Hash -ne '623936FB1FD171579C706390390711282898CF2C759A5167852E5AB82208F8CB') {
    throw 'Unexpected Bouncy Castle package digest'
}
Add-Type -AssemblyName System.IO.Compression.FileSystem
$archive = [IO.Compression.ZipFile]::OpenRead($pkg)
try {
    $dll = "$cache\BouncyCastle.Cryptography.dll"
    [IO.Compression.ZipFileExtensions]::ExtractToFile($archive.GetEntry('lib/net461/BouncyCastle.Cryptography.dll'), $dll, $true)
    [IO.Compression.ZipFileExtensions]::ExtractToFile($archive.GetEntry('LICENSE.md'), "$cache\LICENSE.md", $true)
} finally { $archive.Dispose() }
$config = "$cache\BuildInfo.cs"
@"
[assembly: System.Reflection.AssemblyInformationalVersion("$version-$Channel.$BuildNumber")]
namespace SpaceTree {
    internal static class BuildInfo {
        public const string Version = "$version", Channel = "$Channel", PublicKey = "$PublicKey", Repository = "$Repository";
        public const int Number = $BuildNumber;
    }
}
"@ | Set-Content -Encoding UTF8 $config
$options = @('/codepage:65001', "/reference:$dll", "/resource:$dll,BouncyCastle.Cryptography.dll",
    "/resource:$cache\LICENSE.md,BouncyCastle.LICENSE.md", '/reference:System.Net.Http.dll', $config)
& $compiler /nologo /optimize+ /platform:x64 /target:winexe "/out:$out\SpaceTree.exe" $options $sources
if ($LASTEXITCODE) { throw 'SpaceTree build failed' }
if ($Test) {
    $tests = (Get-ChildItem -Path "$PSScriptRoot\Tests\*.cs").FullName
    & $compiler /nologo /platform:x64 /main:Tests "/out:$out\SpaceTree.Tests.exe" $options $sources $tests
    if ($LASTEXITCODE) { throw 'Test build failed' }
    & "$out\SpaceTree.Tests.exe"
    if ($LASTEXITCODE) { throw 'Tests failed' }
}
