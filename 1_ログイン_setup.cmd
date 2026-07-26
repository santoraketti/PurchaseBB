@echo off
chcp 65001 >nul
cd /d "%~dp0"
title PurchaseBB - login(setup)
PurchaseBB.exe setup
pause
