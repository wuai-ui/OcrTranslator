@echo off
setlocal
REM 自动定位 Visual Studio / Build Tools 自带的 MSBuild；找不到则回退 dotnet build
set "VSWHERE=%ProgramFiles(x86)%\Microsoft Visual Studio\Installer\vswhere.exe"
set "MSBUILD="
if exist "%VSWHERE%" (
    for /f "usebackq delims=" %%i in (`"%VSWHERE%" -latest -products * -requires Microsoft.Component.MSBuild -find "MSBuild\**\Bin\MSBuild.exe"`) do set "MSBUILD=%%i"
)

if defined MSBUILD (
    echo [v4.0 编译] 使用 VS MSBuild:
    echo   %MSBUILD%
    echo.
    "%MSBUILD%" "%~dp0OcrTranslator.csproj" -p:Configuration=Debug -p:Platform=x64 -clp:ErrorsOnly
) else (
    where dotnet >nul 2>nul
    if errorlevel 1 (
        echo [ERROR] 未找到 VS MSBuild，也未找到 dotnet SDK。请安装其一。
        echo         推荐 Visual Studio 2022+/Build Tools（勾选「.NET 桌面开发」+「C++ 生成工具」）
        pause & exit /b 1
    )
    echo [v4.0 编译] 未找到 VS MSBuild，回退到 dotnet build
    echo   注意：dotnet 的 XamlCompiler 遇 XAML 语义错误会静默崩溃（MSB3073 无输出），
    echo         出现该现象时请安装 VS Build Tools 以查看真实 WMCxxxx 错误。
    echo.
    dotnet build "%~dp0OcrTranslator.csproj" -c Debug -p:Platform=x64
)
echo.
if %errorlevel%==0 (
    echo [OK] 编译成功
    echo exe 路径: %~dp0bin\x64\Debug\net10.0-windows10.0.19041.0\OcrTranslator.exe
) else (
    echo [FAILED] 编译有错误，见上方输出
)
pause
