@echo off
title ShareMarketApp - Intraday Paper Trading Arena
cd /d "%~dp0"
echo ===============================================================
echo   ShareMarketApp - Multi-Strategy NSE Paper Trading Studio
echo   URL: http://localhost:5055
echo   DB : E:\ShareMarketApp\data\sharemarket.db (SQLite)
echo ===============================================================
echo.
start "" http://localhost:5055
dotnet run --no-launch-profile
pause
