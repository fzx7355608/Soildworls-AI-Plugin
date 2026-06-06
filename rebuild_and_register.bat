@echo off
chcp 65001 >nul
setlocal

echo ============================================
echo  SWAIPlugin 一键重建 + 注册
echo ============================================
echo.

:: 必须在 e:\1\sw 根目录运行
set ROOT=%~dp0
set PROJ=%ROOT%SWAIPlugin\SWAIPlugin.csproj
set DLL=%ROOT%SWAIPlugin\bin\Release\net48\SWAIPlugin.dll
set REG_BAT=%ROOT%register.bat

if not exist "%PROJ%" (
    echo [错误] 找不到项目文件：
    echo   %PROJ%
    pause
    exit /b 1
)

:: 检测 SolidWorks 占用
tasklist /FI "IMAGENAME eq SLDWORKS.exe" | find /I "SLDWORKS.exe" >nul
if not errorlevel 1 (
    echo [提示] 检测到 SolidWorks 正在运行。
    echo 将尝试自动关闭 SolidWorks 以释放 DLL 锁...
    taskkill /F /IM SLDWORKS.exe >nul 2>&1
    timeout /t 2 /nobreak >nul
)

:: 编译
echo [1/3] 编译插件...
pushd "%ROOT%"
dotnet build SWAIPlugin\SWAIPlugin.csproj -c Release
if errorlevel 1 (
    popd
    echo.
    echo [错误] 编译失败，请先修复编译错误后重试。
    pause
    exit /b 1
)
popd
echo       OK
echo.

if not exist "%DLL%" (
    echo [错误] 编译后未找到 DLL：
    echo   %DLL%
    pause
    exit /b 1
)

:: 注册（需要管理员）
echo [2/3] 注册插件...
call "%REG_BAT%"
if errorlevel 1 (
    echo.
    echo [错误] 注册失败。请右键本脚本「以管理员身份运行」。
    pause
    exit /b 1
)

echo [3/3] 完成。
echo.
echo 现在可以启动 SolidWorks，在 工具 > 插件 中勾选 AI 建模助手。
echo.
pause
endlocal
