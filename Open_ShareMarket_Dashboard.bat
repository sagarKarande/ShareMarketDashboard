@echo off
title ShareMarketApp - Sync GitHub & Open IIS Dashboard
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0sync_and_open_iis.ps1"
