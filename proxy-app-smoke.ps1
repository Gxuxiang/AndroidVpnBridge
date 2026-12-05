param([string]$AssemblyPath, [int]$Port)
$ErrorActionPreference = 'Stop'
$dir=[IO.Path]::Combine([IO.Path]::GetTempPath(), 'AndroidVpnBridgeTest-'+[guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path "$dir\AndroidVpnBridge-data\sdk\emulator" -Force | Out-Null
[IO.File]::WriteAllBytes("$dir\AndroidVpnBridge-data\sdk\emulator\emulator.exe",[byte[]]::new(0))
[AppContext]::SetData('APP_CONTEXT_BASE_DIRECTORY',$dir)
$assembly=[Reflection.Assembly]::LoadFrom($AssemblyPath)
$t=$assembly.GetType('AndroidVpnBridge.ProxyApplication',$true)
$constructor=$t.GetConstructors([Reflection.BindingFlags]"Instance,Public,NonPublic") | Where-Object {$_.GetParameters().Length -eq 1 -and $_.GetParameters()[0].ParameterType -eq [string]} | Select-Object -First 1
$build=$t.GetMethod('CreateStartInfo',[Reflection.BindingFlags]'Instance,NonPublic')

$before=Get-ItemProperty -LiteralPath 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Internet Settings' |
    Select-Object ProxyEnable,ProxyServer,ProxyOverride,AutoConfigURL | ConvertTo-Json -Compress
function Make-App([string] $name) {
    $exe=Join-Path $dir $name
    [IO.File]::WriteAllBytes($exe,[byte[]]::new(0))
    $constructor.Invoke([object[]]@([string]$exe))
}
foreach($exe in 'chrome.exe','msedge.exe') {
    $app=Make-App $exe
    $start=$build.Invoke($app,[object[]]@($port))
    if($start.ArgumentList -notcontains "--proxy-server=http://127.0.0.1:$port"){throw 'Missing browser proxy flag'}
    $profileFlag=$start.ArgumentList | Where-Object {$_ -like '--user-data-dir=*'}
    if(!$profileFlag -or !$profileFlag.StartsWith("--user-data-dir=$dir")){throw 'Browser profile is not separated'}
    if([string]::IsNullOrEmpty($app.Label)){throw 'Missing picker label'}
}
$desktop=$build.Invoke((Make-App 'ChatGPT.exe'),[object[]]@($port))
if ($desktop.ArgumentList -notcontains "--proxy-server=http://127.0.0.1:$port" -or
    $desktop.Environment['HTTPS_PROXY'] -ne "http://127.0.0.1:$port" -or
    ($desktop.ArgumentList -like '--user-data-dir=*')) {
    throw 'ChatGPT desktop proxy or profile configuration is incorrect'
}
$firefox=$build.Invoke((Make-App 'firefox.exe'),[object[]]@($port))
if($firefox.ArgumentList -notcontains '-no-remote' -or $firefox.ArgumentList -notcontains '-profile'){throw 'Firefox is not isolated'}
$p=$firefox.ArgumentList[$firefox.ArgumentList.IndexOf('-profile')+1]
$config=Get-Content -LiteralPath "$p\user.js" -Raw
if($config -notmatch "network\.proxy\.http_port`".*$port" -or $config -notmatch "network\.proxy\.ssl_port`".*$port"){throw 'Firefox proxy was not set'}
$curl=(Get-Command curl.exe).Source
$app=$constructor.Invoke([object[]]@([string]$curl))
$child=$build.Invoke($app,[object[]]@($port))
if($child.Environment['HTTPS_PROXY'] -ne "http://127.0.0.1:$port" -or $child.Environment['HTTP_PROXY'] -ne "http://127.0.0.1:$port"){throw 'Child-process HTTP proxy is missing'}
foreach($arg in @('-fsS','--max-time','18','-o','NUL','-w','%{http_code}','http://fixture.androidvpnbridge.invalid/')){ $child.ArgumentList.Add($arg) }
$child.RedirectStandardOutput=$true
$child.RedirectStandardError=$true
$p=[Diagnostics.Process]::Start($child)
$output=$p.StandardOutput.ReadToEnd()
$errorOutput=$p.StandardError.ReadToEnd()
$p.WaitForExit()
"Child process received local test proxy response: $output"
if($p.ExitCode -ne 0 -or $output -ne '200'){throw "$output $errorOutput"}
$after=Get-ItemProperty -LiteralPath 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Internet Settings' |
    Select-Object ProxyEnable,ProxyServer,ProxyOverride,AutoConfigURL | ConvertTo-Json -Compress
if($before -cne $after){throw 'Windows proxy changed'}
'Chrome, Edge, Firefox launch configurations, scoped proxy subprocess, unchanged Windows proxy: PASS'
