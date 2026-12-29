param()
# Test-only build: enables SUDO_TEST compile flag (auto-approval via env) used by etc/integration-test.mjs.
# Never ship or configure this binary for real use.
$ErrorActionPreference = "Stop"
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$src = Join-Path $here "server"
$dist = Join-Path $here "..\etc\dist"
New-Item -ItemType Directory -Force -Path $dist | Out-Null
$csc = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
$sources = @("Native.cs", "Exec.cs", "Server.cs", "UI.cs", "Program.cs") | ForEach-Object { Join-Path $src $_ }
$out = Join-Path $dist "sudo-server-test.exe"
$tmpOut = Join-Path $dist "sudo-server-test.build.exe"
$argsList = @(
    "/nologo", "/target:winexe", "/platform:x64", "/optimize+", "/debug-", "/noconfig", "/nostdlib-",
    "/codepage:65001", "/main:OpenCodeSudo.Program", "/out:$tmpOut", "/define:SUDO_TEST",
    ("/win32manifest:" + (Join-Path $src "app.manifest")),
    "/r:System.dll", "/r:System.Core.dll", "/r:System.Drawing.dll", "/r:System.Windows.Forms.dll", "/r:System.Web.Extensions.dll"
)
$argsList += $sources
& $csc @argsList
if ($LASTEXITCODE -ne 0) { throw "csc failed (exit $LASTEXITCODE)" }
try {
    Move-Item -Force -LiteralPath $tmpOut -Destination $out
} catch {
    $old = Join-Path $dist "sudo-server-test.old.exe"
    try { if (Test-Path -LiteralPath $old) { Remove-Item -Force -LiteralPath $old } } catch { }
    Move-Item -Force -LiteralPath $out -Destination $old
    Move-Item -Force -LiteralPath $tmpOut -Destination $out
    Write-Host "Note: the previous test exe was running and has been renamed to sudo-server-test.old.exe."
}
$selftest = Join-Path $here "selftest"
if (Test-Path -LiteralPath $selftest) { Copy-Item -Path (Join-Path $selftest "*.cmd") -Destination $dist -Force }
Write-Host "Built $out"
