param([Parameter(Mandatory)][string]$AssemblyPath)
$ErrorActionPreference='Stop'
$fixture=Join-Path $env:TEMP ('AndroidVpnBridgeTerminalTest-'+[guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $fixture | Out-Null
$target=Join-Path $fixture 'codex.exe'
Copy-Item -LiteralPath "$env:SystemRoot\System32\where.exe" -Destination $target
$library=[Reflection.Assembly]::LoadFrom($AssemblyPath)
$type=$library.GetType('AndroidVpnBridge.ProxyApplication',$true)
$ctor=$type.GetConstructors([Reflection.BindingFlags]'Instance,Public,NonPublic') |
    Where-Object { $_.GetParameters().Length -eq 1 -and $_.GetParameters()[0].ParameterType -eq [string] } |
    Select-Object -First 1
$app=$ctor.Invoke([object[]]@([string]$target))
$method=$type.GetMethod('CreateStartInfo',[Reflection.BindingFlags]'Instance,NonPublic')
$env:TERM='dumb'
$profiles=$library.GetType('AndroidVpnBridge.BridgeProfile',$true)
$profile=$profiles.GetProperty('Default',[Reflection.BindingFlags]'Static,NonPublic').GetValue($null)
$info=$method.Invoke($app,[object[]]@([int]52438,$profile))
$command=[Text.Encoding]::Unicode.GetString([Convert]::FromBase64String($info.ArgumentList[$info.ArgumentList.Count-1]))
if($info.Environment.ContainsKey("TERM") -or $command -notmatch "CODEX_EXE --no-daemon"){throw "Incorrect Codex terminal mode or daemon flag"}
if($info.Environment['HTTPS_PROXY'] -ne 'http://127.0.0.1:52438' -or
   $info.Environment['ANDROIDVPNBRIDGE_CODEX_EXE'] -ne $target -or
   $info.ArgumentList -notcontains '-NoExit'){throw 'Incorrect CLI proxy startup parameters'}
$info.RedirectStandardInput=$true
$info.RedirectStandardOutput=$true
$info.RedirectStandardError=$true
$info.CreateNoWindow=$true
$process=[Diagnostics.Process]::Start($info)
$stdout=$process.StandardOutput.ReadToEndAsync()
$stderr=$process.StandardError.ReadToEndAsync()
$process.StandardInput.WriteLine("Write-Output 'terminal-still-available'; exit")
$process.StandardInput.Close()
if(!$process.WaitForExit(8000)){throw 'Fixture terminal did not accept input'}
$report=$stdout.GetAwaiter().GetResult()
if($report -notmatch 'Android VPN proxy: http://127\.0\.0\.1:52438' -or
   $report -notmatch 'Codex exited with code [1-9]' -or
   $report -notmatch 'terminal-still-available'){
    throw ($report + $stderr.GetAwaiter().GetResult())
}
'PASS: proxy environment reached the isolated terminal, it reported the child exit code, and it accepted another command.'
Remove-Item -LiteralPath $target
Remove-Item -LiteralPath $fixture
