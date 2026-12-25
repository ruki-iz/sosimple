@echo off
rem Sosimple.exe: Windows-обёртка страницы index.html (окно + трей).
rem Без gradle/MSBuild/dotnet: встроенный csc (.NET Framework 4.8, язык строго C# 5)
rem плюс пакет WebView2 (скачивается с nuget.org один раз).
rem Страница встраивается в exe ресурсом из ..\index.html — отдельно копировать не нужно.
setlocal
set PROJECT=%~dp0
set ROOT=%PROJECT%..
set CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe
set WVVER=1.0.4402.50
set PKG=%PROJECT%packages\microsoft.web.webview2\%WVVER%
set PKGCORE=%PKG%\lib\net462\Microsoft.Web.WebView2.Core.dll
set PKGWINFORMS=%PKG%\lib\net462\Microsoft.Web.WebView2.WinForms.dll
set PKGLOADER=%PKG%\runtimes\win-x64\native\WebView2Loader.dll
set OBJ=%PROJECT%obj
set OUT=%PROJECT%dist

if not exist "%CSC%" ( echo ERROR: csc.exe not found & exit /b 1 )

rem [1/6] пакет WebView2 (во временную папку, потом на место: половина скачанного не считается готовой)
if not exist "%PKGLOADER%" (
  if not exist "%PROJECT%packages" mkdir "%PROJECT%packages"
  echo [1/6] WebView2 %WVVER%: downloading...
  curl.exe -fsSL -o "%PROJECT%packages\wv2.download" "https://api.nuget.org/v3-flatcontainer/microsoft.web.webview2/%WVVER%/microsoft.web.webview2.%WVVER%.nupkg" || exit /b 1
  rmdir /s /q "%PKG%" 2>nul
  mkdir "%PKG%" || exit /b 1
  tar -xf "%PROJECT%packages\wv2.download" -C "%PKG%" || exit /b 1
  del /q "%PROJECT%packages\wv2.download"
) else (
  echo [1/6] WebView2 %WVVER%: cached
)

rem [2/6] подписи библиотек — только Microsoft
for %%D in ("%PKGCORE%" "%PKGWINFORMS%" "%PKGLOADER%") do (
  powershell -NoProfile -Command "$s = (Get-AuthenticodeSignature '%%~D').Status; if ($s -ne 'Valid') { exit 1 }" || ( echo ERROR: bad signature: %%~nxD & exit /b 1 )
)
echo [2/6] signatures: OK

rem [3/6] иконка
if not exist "%OBJ%" mkdir "%OBJ%"
powershell -NoProfile -ExecutionPolicy Bypass -File "%PROJECT%make-ico.ps1" "%ROOT%\icon-512.png" "%OBJ%\app.ico" || exit /b 1
echo [3/6] icon: OK

rem [4/6] версия — из манифеста Android (страница у обёрток общая)
set APPVER=
for /f tokens^=2^ delims^=^" %%a in ('findstr /C:"android:versionName" "%ROOT%\taskapp-apk\AndroidManifest.xml"') do set APPVER=%%a
if "%APPVER%"=="" set APPVER=0.0.0
> "%OBJ%\AssemblyInfo.cs" echo using System.Reflection;
>> "%OBJ%\AssemblyInfo.cs" echo [assembly: AssemblyTitle("Sosimple")]
>> "%OBJ%\AssemblyInfo.cs" echo [assembly: AssemblyDescription("Sosimple - Windows host for the task app page")]
>> "%OBJ%\AssemblyInfo.cs" echo [assembly: AssemblyProduct("Sosimple")]
>> "%OBJ%\AssemblyInfo.cs" echo [assembly: AssemblyVersion("%APPVER%.0")]
>> "%OBJ%\AssemblyInfo.cs" echo [assembly: AssemblyFileVersion("%APPVER%.0")]
>> "%OBJ%\AssemblyInfo.cs" echo [assembly: AssemblyInformationalVersion("%APPVER%-win")]
echo [4/6] version: %APPVER%-win

rem [5/6] компиляция
"%CSC%" /nologo /target:winexe /platform:anycpu /optimize+ /codepage:65001 /warn:4 /warnaserror- ^
  /out:"%OBJ%\Sosimple.exe" /win32icon:"%OBJ%\app.ico" /win32manifest:"%PROJECT%app.manifest" ^
  /resource:"%ROOT%\index.html",Sosimple.index ^
  /resource:"%ROOT%\manifest.webmanifest",Sosimple.manifest ^
  /resource:"%ROOT%\icon-192.png",Sosimple.icon192 ^
  /resource:"%ROOT%\icon-512.png",Sosimple.icon512 ^
  /resource:"%OBJ%\app.ico",Sosimple.app ^
  /r:System.dll /r:System.Core.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll ^
  /r:"%PKGCORE%" /r:"%PKGWINFORMS%" ^
  "%PROJECT%src\Program.cs" "%PROJECT%src\MainForm.cs" "%PROJECT%src\SettingsForm.cs" "%PROJECT%src\Tray.cs" "%PROJECT%src\Proxy.cs" "%PROJECT%src\Config.cs" "%PROJECT%src\Trace.cs" "%OBJ%\AssemblyInfo.cs" || exit /b 1
echo [5/6] compiled: OK

rem [6/6] dist + сверка встроенной страницы с index.html
tasklist /fi "imagename eq Sosimple.exe" 2>nul | find /i "Sosimple.exe" >nul && ( echo ERROR: Sosimple.exe is running - quit it from the tray icon first & exit /b 1 )
if exist "%OUT%" rmdir /s /q "%OUT%"
mkdir "%OUT%" || exit /b 1
copy /y "%OBJ%\Sosimple.exe" "%OUT%\" >nul || exit /b 1
copy /y "%PROJECT%Sosimple.exe.config" "%OUT%\" >nul || exit /b 1
copy /y "%PKGCORE%" "%OUT%\" >nul || exit /b 1
copy /y "%PKGWINFORMS%" "%OUT%\" >nul || exit /b 1
copy /y "%PKGLOADER%" "%OUT%\" >nul || exit /b 1
powershell -NoProfile -Command "$a = [Reflection.Assembly]::LoadFile('%OBJ%\Sosimple.exe'); $s = $a.GetManifestResourceStream('Sosimple.index'); $h1 = [BitConverter]::ToString([Security.Cryptography.SHA1]::Create().ComputeHash($s)).Replace('-',''); $s.Close(); $h2 = (Get-FileHash '%ROOT%\index.html' -Algorithm SHA1).Hash; if ($h1 -ne $h2) { Write-Host 'ERROR: embedded page differs from index.html'; exit 1 }; Write-Host ('[6/6] embedded page = index.html, exe version ' + $a.GetName().Version)" || exit /b 1

echo DONE: %OUT%
dir /b "%OUT%"
endlocal
