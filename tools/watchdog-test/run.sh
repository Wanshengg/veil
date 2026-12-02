#!/usr/bin/env bash
# TDD-тест watchdog-фикса: Stop() не оставляет сироту + AdoptRunning().
# Изолирован от пользовательского veil (state.ini во временной папке, seam WinwsProcs).
# Запуск: bash tools/watchdog-test/run.sh   (exit 0 = ALL PASS)
set -euo pipefail
cd "$(dirname "$0")/../.."

BASE="$LOCALAPPDATA/Temp"
BASEN=$(cygpath -w "$BASE")
mkdir -p "$BASE/veil-wdtest"
cp /c/Windows/System32/PING.EXE "$BASE/veil-wdtest/winws.exe"
export TMP="$BASEN" TEMP="$BASEN"   # .NET Path.GetTempPath() -> BASEN

CSC=/c/Windows/Microsoft.NET/Framework64/v4.0.30319/csc.exe
F='C:/Windows/Microsoft.NET/Framework64/v4.0.30319'
# погасить leftover fake-winws от прошлых прогонов (НЕ трогаем реальный winws)
powershell -NoProfile -Command "Get-Process winws -ErrorAction SilentlyContinue | Where-Object { \$_.Path -like '*veil-wdtest*' } | Stop-Process -Force" || true

"$CSC" /nologo /target:exe /platform:x64 /codepage:65001 /out:"$BASEN\\veil-wdtest\\WdTest.exe" \
  /r:"$F/System.Net.Http.dll" /r:"$F/System.IO.Compression.dll" /r:"$F/System.IO.Compression.FileSystem.dll" \
  'client\win\Zapret.cs' 'tools\watchdog-test\stubs.cs' 'tools\watchdog-test\WdTest.cs'

"$BASE/veil-wdtest/WdTest.exe"
