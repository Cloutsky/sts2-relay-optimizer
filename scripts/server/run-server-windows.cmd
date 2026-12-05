@echo off
chcp 65001 >nul
setlocal
cd /d "%~dp0"

if not exist "%~dp0Sts2RelayServer.exe" (
  echo 未找到 Sts2RelayServer.exe。
  pause
  exit /b 1
)

echo ============================================================
echo   杀戮尖塔 2 联机优化服务器
echo.
echo   首次运行会询问端口并保存到 relay-config.json。
echo   请在云服务器安全组中同时放行该端口的 TCP 和 UDP。
echo   此窗口必须保持打开。
echo ============================================================
echo.

"%~dp0Sts2RelayServer.exe" --config "%~dp0relay-config.json"
echo.
echo 服务器已停止。
pause

