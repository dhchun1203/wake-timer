$ErrorActionPreference = 'Stop'
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$dist = Join-Path $here 'dist'
[void][IO.Directory]::CreateDirectory($dist)
& $csc /nologo /utf8output /optimize+ /target:winexe /r:Microsoft.CSharp.dll /r:System.Core.dll /r:System.Windows.Forms.dll /r:System.Drawing.dll "/win32manifest:$here\app.manifest" "/win32icon:$here\app.ico" "/out:$dist\WakeTimer.exe" "$here\WakeTimer.cs"
if ($LASTEXITCODE -ne 0) { throw "build failed: $LASTEXITCODE" }
Get-FileHash (Join-Path $dist 'WakeTimer.exe') -Algorithm SHA256
