@echo off
setlocal
REM 凝光 OCR v5.5.8 编译脚本：优先 VS MSBuild，未安装时回退 dotnet build
set "VSWHERE=%ProgramFiles(x86)%\Microsoft Visual Studio\Installer\vswhere.exe"
if not exist "%VSWHERE%" set "VSWHERE=%ProgramFiles%\Microsoft Visual Studio\Installer\vswhere.exe"
set "MSBUILD="
set "RC=1"

if not exist "%VSWHERE%" goto :no_vs
"%VSWHERE%" -latest -products * -requires Microsoft.Component.MSBuild -find "MSBuild\**\Bin\MSBuild.exe" > "%TEMP%\ocr_msbuild.txt" 2>nul
set /p MSBUILD=<"%TEMP%\ocr_msbuild.txt"
del "%TEMP%\ocr_msbuild.txt" >nul 2>nul
if not defined MSBUILD goto :no_vs

echo [v5.5.8 编译] 使用 VS MSBuild:
echo   %MSBUILD%
echo.
"%MSBUILD%" "%~dp0OcrTranslator.csproj" -p:Configuration=Debug -p:Platform=x64 -clp:ErrorsOnly
set "RC=%ERRORLEVEL%"
goto :done

:no_vs
where dotnet >nul 2>nul
if errorlevel 1 goto :no_toolchain
echo [v5.5.8 编译] 未找到 VS MSBuild，回退到 dotnet build
echo   注意：dotnet 的 XamlCompiler 遇 XAML 语义错误会静默崩溃（MSB3073 无输出），
echo         出现该现象时请安装 VS Build Tools 以查看真实 WMCxxxx 错误。
echo.
dotnet build "%~dp0OcrTranslator.csproj" -c Debug -p:Platform=x64
set "RC=%ERRORLEVEL%"
goto :done

:no_toolchain
echo [ERROR] 未找到 VS MSBuild，也未找到 dotnet SDK。请安装其一。
echo         推荐 Visual Studio Build Tools（.NET 桌面开发 + C++ 生成工具）。
set "RC=1"

:done
echo.
if "%RC%"=="0" goto :ok
echo [FAILED] 编译有错误，见上方输出
goto :end
:ok
echo [OK] 编译成功
echo exe 路径: %~dp0bin\x64\Debug\net10.0-windows10.0.19041.0\OcrTranslator.exe

:end
if /i "%~1"=="nopause" exit /b %RC%
pause
exit /b %RC%
