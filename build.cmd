@echo off
rem Builds the icon, the Android pad APK, then InkTether.exe (adb + APK + icon embedded) into build\.
rem Needs: .NET Framework 4 csc, a JDK 17 (JAVA_HOME), Gradle 8.9 (GRADLE), Android SDK platform-tools (adb).
setlocal
set ROOT=%~dp0
set OUT=%ROOT%build
set PT=%LOCALAPPDATA%\Android\Sdk\platform-tools
set CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe
if not exist "%OUT%" mkdir "%OUT%"

"%CSC%" /nologo /out:"%OUT%\MakeIcon.exe" /r:System.Drawing.dll "%ROOT%tools\MakeIcon.cs" || exit /b 1
"%OUT%\MakeIcon.exe" "%OUT%\InkTether.ico" "%OUT%\icon-preview.png" || exit /b 1

pushd "%ROOT%android"
if not defined JAVA_HOME set JAVA_HOME=%USERPROFILE%\jdk-17
if not defined GRADLE set GRADLE=%USERPROFILE%\gradle-8.9\bin\gradle.bat
call "%GRADLE%" assembleDebug --no-daemon --no-parallel --offline -q || exit /b 1
popd
copy /y "%ROOT%android\build\outputs\apk\debug\InkTether-debug.apk" "%ROOT%InkTether.apk" >nul

"%CSC%" /nologo /codepage:65001 /target:winexe /platform:x64 /optimize ^
  /out:"%OUT%\InkTether.exe" /win32icon:"%OUT%\InkTether.ico" ^
  /r:System.Windows.Forms.dll /r:System.Drawing.dll ^
  /resource:"%OUT%\InkTether.ico",InkTether.ico ^
  /resource:"%PT%\adb.exe",adb.exe ^
  /resource:"%PT%\AdbWinApi.dll",AdbWinApi.dll ^
  /resource:"%PT%\AdbWinUsbApi.dll",AdbWinUsbApi.dll ^
  /resource:"%ROOT%InkTether.apk",InkTether.apk ^
  "%ROOT%windows\InkTether.cs" || exit /b 1
echo Built %OUT%\InkTether.exe
