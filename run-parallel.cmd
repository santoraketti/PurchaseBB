@echo off
chcp 65001 >nul
rem [Advanced] Run 3 separate processes with separate profiles.
rem Each process uses its own profile, so you must run setup 3 times first.
rem Normally, listing 3 products in appsettings.json and using "PurchaseBB run"
rem is better (single login / same cart / one checkout).

cd /d "%~dp0"
set EXE=PurchaseBB.exe
set AT=2026-07-08 12:00:00

rem First-time login (run once each, log in manually):
rem   PurchaseBB.exe setup --UserDataDir "%LOCALAPPDATA%\PurchaseBB\ux"
rem   PurchaseBB.exe setup --UserDataDir "%LOCALAPPDATA%\PurchaseBB\bx00"
rem   PurchaseBB.exe setup --UserDataDir "%LOCALAPPDATA%\PurchaseBB\bx50"

start "UX-20"  cmd /k %EXE% run --UserDataDir "%LOCALAPPDATA%\PurchaseBB\ux"   --ProductUrl https://www.shop-shimamura.com/item/0363100014177/?cl=211 --at "%AT%"
start "BX-00"  cmd /k %EXE% run --UserDataDir "%LOCALAPPDATA%\PurchaseBB\bx00" --ProductUrl https://www.shop-shimamura.com/item/0363100014179/?cl=207 --at "%AT%"
start "BX-50"  cmd /k %EXE% run --UserDataDir "%LOCALAPPDATA%\PurchaseBB\bx50" --ProductUrl https://www.shop-shimamura.com/item/0363100014178/?cl=217 --at "%AT%"
