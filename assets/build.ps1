param()
$ErrorActionPreference = "Stop"
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$src = Join-Path $here "server"
$dist = Join-Path $here "dist"
New-Item -ItemType Directory -Force -Path $dist | Out-Null

$csc = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if (-not (Test-Path $csc)) { throw "csc.exe not found: $csc" }

$sources = @("Native.cs", "Exec.cs", "Server.cs", "UI.cs", "Program.cs") | ForEach-Object { Join-Path $src $_ }
$out = Join-Path $dist "sudo-server.exe"
$tmpOut = Join-Path $dist "sudo-server.build.exe"
$argsList = @(
    "/nologo", "/target:winexe", "/platform:x64", "/optimize+", "/debug-", "/noconfig", "/nostdlib-",
    "/codepage:65001", "/main:OpenCodeSudo.Program", "/out:$tmpOut",
    ("/win32manifest:" + (Join-Path $src "app.manifest")),
    "/r:System.dll", "/r:System.Core.dll", "/r:System.Drawing.dll", "/r:System.Windows.Forms.dll", "/r:System.Web.Extensions.dll"
)
$argsList += $sources
Write-Host "Compiling sudo-server.exe..."
& $csc @argsList
if ($LASTEXITCODE -ne 0) { throw "csc failed for sudo-server.exe (exit $LASTEXITCODE)" }

# If the old exe is running it cannot be overwritten, but it can be renamed (the running process keeps
# using the renamed image). The new build then takes its place; the old server still has to be exited
# from the tray before the client will start the new image.
try {
    Move-Item -Force -LiteralPath $tmpOut -Destination $out
} catch {
    $old = Join-Path $dist "sudo-server.old.exe"
    try { if (Test-Path -LiteralPath $old) { Remove-Item -Force -LiteralPath $old } } catch { }
    try {
        Move-Item -Force -LiteralPath $out -Destination $old
        Move-Item -Force -LiteralPath $tmpOut -Destination $out
        Write-Host "Note: the previous sudo-server.exe was running and has been renamed to sudo-server.old.exe."
        Write-Host "      Exit the old server from the tray so the next call starts the new build."
    } catch {
        Remove-Item -Force -LiteralPath $tmpOut -ErrorAction SilentlyContinue
        throw "Could not replace $out (is sudo-server.exe running and locked?). $_"
    }
}
$selftest = Join-Path $here "selftest"
if (Test-Path -LiteralPath $selftest) { Copy-Item -Path (Join-Path $selftest "*.cmd") -Destination $dist -Force }
Write-Host "Built $out"
