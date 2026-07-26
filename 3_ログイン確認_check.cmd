@echo off
chcp 65001 >nul
cd /d "%~dp0"
title PurchaseBB - check
PurchaseBB.exe check
pause
