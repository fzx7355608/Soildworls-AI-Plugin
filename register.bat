@echo off
chcp 65001 >nul
:: ============================================================
:: register.bat — 以管理员身份运行
:: 将 SWAIPlugin 注册到 COM 并写入 SolidWorks 插件注册表项
:: ============================================================
setlocal

set PLUGIN_DLL=%~dp0SWAIPlugin\bin\Release\net48\SWAIPlugin.dll
set PLUGIN_DIR=%~dp0SWAIPlugin\bin\Release\net48
set PLUGIN_GUID={3D9CE4F1-7A2B-48C6-A0D5-B1E843947561}
set REGASM="%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\RegAsm.exe"

echo ============================================
echo  SWAIPlugin 注册脚本
echo ============================================
echo.

:: 检查 SolidWorks 是否正在运行（运行中会锁定 DLL，导致注册旧版本）
tasklist /FI "IMAGENAME eq SLDWORKS.exe" | find /I "SLDWORKS.exe" >nul
if not errorlevel 1 (
    echo [错误] 检测到 SolidWorks 正在运行，已锁定插件 DLL。
    echo.
    echo 请先关闭 SolidWorks 后再运行本脚本。
    echo.
    pause
    exit /b 1
)

:: 检查 DLL 是否存在
if not exist "%PLUGIN_DLL%" (
    echo [错误] 未找到插件 DLL:
    echo   %PLUGIN_DLL%
    echo.
    echo 请先执行编译：
    echo   dotnet build SWAIPlugin\SWAIPlugin.csproj -c Release
    echo.
    pause
    exit /b 1
)

:: 注册 COM 组件
echo [1/3] 注册 COM 组件...
pushd "%PLUGIN_DIR%"
%REGASM% "SWAIPlugin.dll" /codebase
popd
if errorlevel 1 (
    echo [错误] RegAsm 执行失败，请以管理员身份重新运行此脚本。
    pause
    exit /b 1
)
echo       OK
echo.

:: 写入 SolidWorks 插件注册表项
echo [2/3] 写入 SolidWorks 插件注册表...

:: HKLM 路径（主注册表项，值=1 表示加载）
reg add "HKEY_LOCAL_MACHINE\SOFTWARE\SolidWorks\Addins\%PLUGIN_GUID%" /v "" /t REG_DWORD /d 1 /f >nul
reg add "HKEY_LOCAL_MACHINE\SOFTWARE\SolidWorks\Addins\%PLUGIN_GUID%" /v "Description" /t REG_SZ /d "SolidWorks AI 建模助手" /f >nul
reg add "HKEY_LOCAL_MACHINE\SOFTWARE\SolidWorks\Addins\%PLUGIN_GUID%" /v "Title" /t REG_SZ /d "AI 建模助手" /f >nul

:: HKCU 路径（控制插件是否在启动时加载）
reg add "HKEY_CURRENT_USER\Software\SolidWorks\Addins\%PLUGIN_GUID%" /v "" /t REG_DWORD /d 1 /f >nul

echo       OK
echo.

echo [3/3] 注册完成！
echo.
echo 请重启 SolidWorks，然后在「工具 › 插件」中勾选「AI 建模助手」。
echo.
pause
endlocal
