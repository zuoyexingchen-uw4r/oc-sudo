@echo off
setlocal EnableExtensions
echo SELFTEST_BEGIN
echo whoami:
%SystemRoot%\System32\whoami.exe
echo user sid:
%SystemRoot%\System32\whoami.exe /user
echo groups:
%SystemRoot%\System32\whoami.exe /groups | %SystemRoot%\System32\findstr.exe /i /c:"S-1-5-18" /c:"S-1-5-32-544" /c:"S-1-5-80-956008885"
set "TESTLINE="
set /p TESTLINE=
echo INPUT=%TESTLINE%
echo SELFTEST_END
exit /b 0
