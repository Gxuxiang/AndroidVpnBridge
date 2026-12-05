param (
    [Parameter(Mandatory)][string]$Jdk,
    [Parameter(Mandatory)][string]$PlatformJar,
    [Parameter(Mandatory)][string]$BuildTools,
    [Parameter(Mandatory)][string]$SigningKey
)
$ErrorActionPreference = 'Stop'
$env:JAVA_HOME = $Jdk
$android = Join-Path $PSScriptRoot android
$stage = Join-Path ([IO.Path]::GetTempPath()) ('AndroidVpnBridgeApk-' + [guid]::NewGuid())
New-Item -ItemType Directory -Path "$stage\classes", "$stage\dex" | Out-Null
function Invoke-Tool($binary, $parameters) {
    & $binary @parameters
    if ($LASTEXITCODE -ne 0) { throw "$binary failed with exit code $LASTEXITCODE" }
}
try {
    if (!(Test-Path -LiteralPath $SigningKey)) {
        Invoke-Tool "$Jdk\bin\keytool.exe" @(
            '-genkeypair', '-keystore', $SigningKey, '-storepass', 'android', '-keypass', 'android',
            '-alias', 'AndroidVpnBridge', '-dname', 'CN=Android VPN Bridge', '-keyalg', 'RSA',
            '-keysize', '2048', '-validity', '10000')
    }
    $sources = @(Get-ChildItem -LiteralPath $android -Filter '*.java' -File | ForEach-Object FullName)
    Invoke-Tool "$Jdk\bin\javac.exe" (@('-encoding', 'UTF-8', '--release', '8', '-cp', $PlatformJar,
        '-d', "$stage\classes") + $sources)
    $classes = @(Get-ChildItem -LiteralPath "$stage\classes" -Filter '*.class' -File -Recurse | ForEach-Object FullName)
    Invoke-Tool "$Jdk\bin\java.exe" (@('-cp', "$BuildTools\lib\d8.jar", 'com.android.tools.r8.D8',
        '--min-api', '29', '--lib', $PlatformJar, '--output', "$stage\dex") + $classes)
    Invoke-Tool "$BuildTools\aapt2.exe" @('link', '-I', $PlatformJar, '--manifest',
        "$android\AndroidManifest.xml", '-o', "$stage\unsigned.apk")
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $zip = [IO.Compression.ZipFile]::Open("$stage\unsigned.apk", 'Update')
    try {
        [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, "$stage\dex\classes.dex", 'classes.dex') | Out-Null
    } finally { $zip.Dispose() }
    Invoke-Tool "$BuildTools\zipalign.exe" @('-f', '4', "$stage\unsigned.apk", "$stage\aligned.apk")
    Invoke-Tool "$Jdk\bin\java.exe" @('-jar', "$BuildTools\lib\apksigner.jar", 'sign', '--ks', $SigningKey,
        '--ks-key-alias', 'AndroidVpnBridge', '--ks-pass', 'pass:android', '--key-pass', 'pass:android',
        '--v4-signing-enabled', 'false', '--out', "$android\agent.apk", "$stage\aligned.apk")
    Invoke-Tool "$Jdk\bin\java.exe" @('-jar', "$BuildTools\lib\apksigner.jar", 'verify', '--verbose', "$android\agent.apk")
} finally {
    $fullStage = [IO.Path]::GetFullPath($stage)
    if ($fullStage.StartsWith([IO.Path]::GetFullPath([IO.Path]::GetTempPath()), [StringComparison]::OrdinalIgnoreCase) -and
        [IO.Path]::GetFileName($fullStage) -match '^AndroidVpnBridgeApk-[a-f0-9-]{36}$') {
        Remove-Item -LiteralPath $fullStage -Recurse -Force
    }
}
