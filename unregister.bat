@echo off
:: ============================================================
:: unregister.bat — 以管理员身份运行
:: ============================================================
setlocal

set PLUGIN_DLL=%~dp0SWAIPlugin\bin\Release\net48\SWAIPlugin.dll
set PLUGIN_GUID={3D9CE4F1-7A2B-48C6-A0D5-B1E843947561}
set REGASM="%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\RegAsm.exe"

echo ============================================
echo  SWAIPlugin 注销脚本
echo ============================================
echo.

echo [1/2] 注销 COM 组件...
if exist "%PLUGIN_DLL%" (
    %REGASM% "%PLUGIN_DLL%" /unregister >nul 2>&1
    echo       OK
) else (
    echo       DLL 不存在，跳过 RegAsm 注销。
)
echo.

echo [2/2] 删除 SolidWorks 注册表项...
reg delete "HKEY_LOCAL_MACHINE\SOFTWARE\SolidWorks\Addins\%PLUGIN_GUID%" /f >nul 2>&1
reg delete "HKEY_CURRENT_USER\Software\SolidWorks\Addins\%PLUGIN_GUID%"   /f >nul 2>&1
echo       OK
echo.

echo 注销完成！请重启 SolidWorks。
echo.
pause
endlocal
