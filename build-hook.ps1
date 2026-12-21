# Copyright (c) Thanh Duy-Steve Author (@thanhduykx) - original contributions. https://github.com/thanhduykx
# Builds native\timehook.c -> build\timehook.dll using zig cc (mingw-w64 target).
$ErrorActionPreference = "Stop"

$zig = (Get-Command zig -ErrorAction SilentlyContinue).Source
if (-not $zig) {
    $zig = Get-ChildItem "$env:LOCALAPPDATA\Microsoft\WinGet\Packages\zig*" -Recurse -Filter zig.exe |
        Select-Object -First 1 -ExpandProperty FullName
}
if (-not $zig) { throw "zig.exe not found (install via: winget install zig.zig)" }

New-Item -ItemType Directory -Force -Path "$PSScriptRoot\build" | Out-Null
& $zig cc -shared -O2 -o "$PSScriptRoot\build\timehook.dll" "$PSScriptRoot\native\timehook.c" -lkernel32
if ($LASTEXITCODE -ne 0) { throw "zig cc failed" }
Write-Host "built: $PSScriptRoot\build\timehook.dll"
