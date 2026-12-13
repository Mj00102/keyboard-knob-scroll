@echo off
REM ====================================================================
REM  build.bat  ??  ???? KnobRemap.exe
REM  ???.NET Framework 4.8?Windows 10/11 ????????
REM ====================================================================
setlocal

set CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe
if not exist "%CSC%" set CSC=%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe
if not exist "%CSC%" (
    echo [ERROR] csc.exe not found. .NET Framework 4.x is required.
    exit /b 1
)

echo [1/2] Compiling KnobRemap.exe ...
"%CSC%" /nologo /optimize+ /target:winexe /out:KnobRemap.exe ^
    /r:System.Windows.Forms.dll /r:System.Drawing.dll ^
    src\KnobRemap.cs

if errorlevel 1 (
    echo [ERROR] Build failed.
    exit /b 1
)

echo [2/2] Done. Output: KnobRemap.exe
echo.
echo Run:      KnobRemap.exe
echo Probe:    KnobRemap.exe --probe
echo Selftest: KnobRemap.exe --selftest
endlocal
