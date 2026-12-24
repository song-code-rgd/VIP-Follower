param([switch]$Test)
$ErrorActionPreference='Stop'
Set-Location -LiteralPath $PSScriptRoot
$compiler=Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$src=@('Engine.cs','Gateway.cs','Service.cs','Panel.cs','Switching.cs','Relay.cs','Health.cs','ProxyService.cs','Dialogs.cs','InstallFiles.cs','ServiceImage.cs')
$opts=@('/nologo','/optimize+','/platform:x64','/r:System.ServiceProcess.dll','/r:System.Drawing.dll','/r:System.Windows.Forms.dll')
& $compiler @opts /target:winexe /win32manifest:app.manifest /out:VipFollower.exe @src
if($LASTEXITCODE){throw "编译失败"}
if($Test){
 & $compiler @opts /main:Vip.Tests /out:Tests.exe @src Tests.cs SwitchTests.cs OutboundTests.cs InstallTests.cs
 if($LASTEXITCODE){throw "测试编译失败"}
 & .\Tests.exe
 if($LASTEXITCODE){throw "测试失败"}
}
& $compiler @opts /target:winexe /out:VipWebCheck.exe WebCheck.cs Stress.cs Report.cs Monitor.cs
if($LASTEXITCODE){throw "网页检测器编译失败"}
if($Test){
 & $compiler @opts /main:LocalCheck.Test /out:WebTests.exe WebCheck.cs Stress.cs Report.cs Monitor.cs WebTests.cs
 if($LASTEXITCODE){throw "网页测试编译失败"}
 & .\WebTests.exe
 if($LASTEXITCODE){throw "网页检测测试失败"}
}
