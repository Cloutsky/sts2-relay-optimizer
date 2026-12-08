@echo off
chcp 65001 >nul
setlocal

net session >nul 2>&1
if not "%errorlevel%"=="0" (
  echo 请右键此文件并选择“以管理员身份运行”。
  pause
  exit /b 1
)

cd /d "%~dp0"
for /f "usebackq delims=" %%P in (`powershell -NoProfile -Command "$p='relay-config.json'; if(Test-Path $p){(Get-Content $p -Raw | ConvertFrom-Json).ListenPort}else{39000}"`) do set "PORT=%%P"
for /f "usebackq delims=" %%P in (`powershell -NoProfile -Command "$p='relay-config.json'; if(Test-Path $p){$c=Get-Content $p -Raw | ConvertFrom-Json; \"$($c.RelayPortStart)-$($c.RelayPortEnd)\"}else{'39001-39149'}"`) do set "RELAYRANGE=%%P"

if "%PORT%"=="" set "PORT=39000"
if "%RELAYRANGE%"=="" set "RELAYRANGE=39001-39149"

netsh advfirewall firewall delete rule name="STS2 Relay Optimizer TCP" >nul 2>&1
netsh advfirewall firewall delete rule name="STS2 Relay Optimizer UDP" >nul 2>&1
netsh advfirewall firewall add rule name="STS2 Relay Optimizer TCP" dir=in action=allow protocol=TCP localport=%PORT%
netsh advfirewall firewall add rule name="STS2 Relay Optimizer UDP" dir=in action=allow protocol=UDP localport=%PORT%,%RELAYRANGE%

echo.
echo 已放行 TCP 控制端口 %PORT% 和 UDP 中继端口 %PORT%,%RELAYRANGE%。
echo 如使用云服务器，还必须在云服务商控制台安全组中放行相同端口。
pause

