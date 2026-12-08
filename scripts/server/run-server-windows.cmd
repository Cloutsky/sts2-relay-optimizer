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
echo   首次运行会询问 HTTP 控制端口并保存到 relay-config.json。
echo   请放行 HTTP 端口 TCP，以及 ListenPort 和 RelayPortStart-End 的 UDP。
echo   此窗口必须保持打开。
echo ============================================================
echo.

"%~dp0Sts2RelayServer.exe" --config "%~dp0relay-config.json"
echo.
echo 服务器已停止。
pause

