@echo off
rem Сборка APK приложения «Задачи» без gradle: aapt2 -> javac -> d8 -> aapt add -> zipalign -> apksigner
setlocal
set PROJECT=%~dp0
set SDK=%LOCALAPPDATA%\Android\Sdk
set BT=%SDK%\build-tools\35.0.0
set AJAR=%SDK%\platforms\android-35\android.jar
set JAVA=%ProgramFiles%\Android\Android Studio\jbr\bin
rem d8/apksigner требуют Java 11+: jbr из PATH может не найтись
set "JAVA_HOME=%ProgramFiles%\Android\Android Studio\jbr"
set "PATH=%JAVA%;%PATH%"
set OUT=%PROJECT%out

rem чистая сборка (1.17.0): устаревшие классы (ConfirmReceiver и пр.) и R-файлы прошлых сборок не должны попадать в dex
if exist "%OUT%" (
  if exist "%OUT%\classes" rmdir /s /q "%OUT%\classes"
  if exist "%OUT%\r" rmdir /s /q "%OUT%\r"
  if exist "%OUT%\classes.jar" del /q "%OUT%\classes.jar"
  if exist "%OUT%\classes.dex" del /q "%OUT%\classes.dex"
)

if not exist "%OUT%" mkdir "%OUT%"

echo [1/7] aapt2 compile (res)...
"%BT%\aapt2.exe" compile --dir "%PROJECT%res" -o "%OUT%\res.zip" || exit /b 1

echo [2/7] aapt2 link (manifest + res + assets)...
if not exist "%OUT%\r" mkdir "%OUT%\r"
"%BT%\aapt2.exe" link -o "%OUT%\base.apk" -I "%AJAR%" --manifest "%PROJECT%AndroidManifest.xml" -A "%PROJECT%assets" "%OUT%\res.zip" --java "%OUT%\r" --auto-add-overlay || exit /b 1

echo [3/7] javac...
if not exist "%OUT%\classes" mkdir "%OUT%\classes"
"%JAVA%\javac.exe" -classpath "%AJAR%" --release 8 -d "%OUT%\classes" "%PROJECT%src\com\ruz\taskapp\MainActivity.java" "%PROJECT%src\com\ruz\taskapp\NativeBridge.java" "%PROJECT%src\com\ruz\taskapp\Reminders.java" "%PROJECT%src\com\ruz\taskapp\ReminderReceiver.java" "%PROJECT%src\com\ruz\taskapp\BootReceiver.java" "%PROJECT%src\com\ruz\taskapp\TaskWidgetProvider.java" "%OUT%\r\com\ruz\taskapp\R.java" || exit /b 1

echo [4/7] d8 (dex)...
"%JAVA%\jar.exe" cf "%OUT%\classes.jar" -C "%OUT%\classes" .
call "%BT%\d8.bat" --release --lib "%AJAR%" --output "%OUT%" "%OUT%\classes.jar" || exit /b 1

echo [5/7] add classes.dex...
cd /d "%OUT%"
"%BT%\aapt.exe" add base.apk classes.dex || exit /b 1

echo [6/7] zipalign...
"%BT%\zipalign.exe" -f 4 base.apk aligned.apk || exit /b 1

echo [7/7] apksigner...
if not exist "%PROJECT%debug.keystore" (
  "%JAVA%\keytool.exe" -genkeypair -keystore "%PROJECT%debug.keystore" -alias androiddebugkey -storepass android -keypass android -dname "CN=Android Debug,O=Android,C=US" -keyalg RSA -keysize 2048 -validity 10000
)
rem версия из манифеста — в имя результата (Tasks-1.9.7.apk)
set APPVER=
for /f tokens^=2^ delims^=^" %%a in ('findstr /C:"android:versionName" "%PROJECT%AndroidManifest.xml"') do set APPVER=%%a
if "%APPVER%"=="" set APPVER=unknown
rem --v4-signing-enabled false (1.17.0): подпись v4 (файл .apk.idsig рядом) нужна только для adb incremental install — при установке с файла не используется, а 94 файла .idsig копились в папке проекта
call "%BT%\apksigner.bat" sign --v4-signing-enabled false --ks "%PROJECT%debug.keystore" --ks-pass pass:android --key-pass pass:android --out "%PROJECT%Tasks-%APPVER%.apk" aligned.apk || exit /b 1
call "%BT%\apksigner.bat" verify "%PROJECT%Tasks-%APPVER%.apk" || exit /b 1

echo DONE: %PROJECT%Tasks-%APPVER%.apk
endlocal
