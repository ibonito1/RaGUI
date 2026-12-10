# Records the robocopy logs the parser tests read, in whatever display language this Windows uses.
# Robocopy's output is translated by Windows, so each language needs its own recording.
#
#   powershell -NoProfile -ExecutionPolicy Bypass -File tools\make-fixtures.ps1
#
# Writes dryrun-mir.log, real-error.log and real-mt.log to tests\RaGUI.Core.Tests\Fixtures\<language>\
# (for example "en" or "de"). The copies run in a throwaway folder, C:\T\fx by default; the tests expect
# that path inside the logs, so only change -Root to try the script out.
param(
    [string]$Root = 'C:\T\fx',
    [string]$Out = "$PSScriptRoot\..\tests\RaGUI.Core.Tests\Fixtures\$((Get-UICulture).TwoLetterISOLanguageName)"
)
$ErrorActionPreference = 'Stop'

$src = Join-Path $Root 'src'
$dst = Join-Path $Root 'dst with space'
if (Test-Path $Root) { Remove-Item $Root -Recurse -Force }

function New-TestFile([string]$path, [int]$size, [datetime]$time) {
    New-Item -ItemType Directory -Force (Split-Path $path) | Out-Null
    [IO.File]::WriteAllText($path, ('x' * $size), [Text.Encoding]::ASCII)
    (Get-Item -LiteralPath $path).LastWriteTime = $time
}

$now = (Get-Date).Date.AddHours(12)
# Built from character codes so the name survives any script encoding: "Ümlaut ñ 日本.txt"
$unicodeName = "$([char]0xDC)mlaut $([char]0xF1) $([char]0x65E5)$([char]0x672C).txt"

# Source: three files in the root, two in sub, one each in a nested and a new folder.
New-TestFile "$src\locked.txt"            8    $now
New-TestFile "$src\new.txt"               5    $now
New-TestFile "$src\same.txt"              6    $now.AddDays(-1)
New-TestFile "$src\sub\older.txt"         13   $now.AddDays(-10)
New-TestFile "$src\sub\updated.txt"       11   $now
New-TestFile "$src\sub\deep\$unicodeName" 9    $now
New-TestFile "$src\newdir\in-new-dir.bin" 5002 $now

# Target: one identical file, one newer, one older, and extras that a mirror would delete.
New-TestFile "$dst\same.txt"              6    $now.AddDays(-1)
New-TestFile "$dst\sub\older.txt"         15   $now
New-TestFile "$dst\sub\updated.txt"       2    $now.AddDays(-3)
New-TestFile "$dst\extra.txt"             7    $now
New-TestFile "$dst\extradir\inner\gone.txt" 6  $now

New-Item -ItemType Directory -Force $Out | Out-Null
$Out = (Resolve-Path $Out).Path
# The switches RaGUI itself adds to every run (see RoboRun.BuildRunArgs).
$engine = '/BYTES', '/FP', '/NP', '/NJH'

# 1. What a mirror would do, without doing it.
robocopy $src $dst /MIR /L @engine "/UNILOG:$Out\dryrun-mir.log" | Out-Null

# 2. A real copy while one file is held open, so robocopy reports error 32 for it.
$lock = [IO.File]::Open("$src\locked.txt", 'Open', 'Read', 'None')
try { robocopy $src $dst /E /R:0 /W:0 @engine /NDL "/UNILOG:$Out\real-error.log" | Out-Null }
finally { $lock.Close() }

# 3. The same copy again, multi-threaded: only the file that failed is left.
robocopy $src $dst /E /R:0 /W:0 /MT:8 @engine /NDL "/UNILOG:$Out\real-mt.log" | Out-Null

Remove-Item $Root -Recurse -Force
"Recorded $((Get-UICulture).Name) robocopy logs in $Out"
Get-ChildItem $Out -Filter *.log | ForEach-Object { "  $($_.Name)  $($_.Length) bytes" }
# Robocopy's exit codes are a bitmask (8 and up mean failures, which run 2 causes on purpose).
exit 0
