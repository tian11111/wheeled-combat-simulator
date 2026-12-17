<#
.SYNOPSIS
    一键启动或自检 2026 武术擂台模拟器的 Godot 4 .NET 桌面端。

.DESCRIPTION
    自动完成以下环境探测与规避：
    1. 定位包含 .NET 8 SDK 的 dotnet（优先现有 DOTNET_ROOT / 便携 SDK / PATH），
       注入 DOTNET_ROOT 与 PATH，避免本机仅装 Runtime 时 Godot 编译失败；
    2. 优先查找真实 Godot 4 Mono 安装目录（显式参数 → 环境变量 GODOT_MONO_EXE →
       WinGet Packages 实际解压目录 → PATH），规避 WinGet Links\godot.exe 软链
       找不到同目录 GodotSharp 程序集的常见陷阱；
    3. 检查 Python 3（UTF-8 模式）与仓库关键目录，并在 -Check 模式下仅输出体检报告。

.EXAMPLE
    .\scripts\run-desktop.ps1 -Check
    .\scripts\run-desktop.ps1 -Build
    .\scripts\run-desktop.ps1 -UserArgs "--debug-overlay", "--auto-arm"
    .\scripts\run-desktop.ps1 -Headless -UserArgs "--parity-check", "../replays/seed-42.json"
#>
param(
    [switch]$Check,
    [switch]$Build,
    [switch]$Headless,
    [switch]$Console,
    [string]$GodotPath = "",
    [string]$DotnetRoot = "",
    [string[]]$GodotArgs = @(),
    [string[]]$UserArgs = @()
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
$GodotProjectDir = Join-Path $RepoRoot "godot"
$GodotCsproj = Join-Path $GodotProjectDir "GodotSim.csproj"

function Test-DotnetHasSdk8 {
    param([string]$DotnetExe)
    if (-not $DotnetExe -or -not (Test-Path $DotnetExe)) { return $false }
    try {
        $sdks = & $DotnetExe --list-sdks 2>$null
        return [bool]($sdks | Where-Object { $_ -match '^8\.' })
    } catch {
        return $false
    }
}

function Find-DotnetSdk8Root {
    param([string]$ExplicitRoot)
    $candidates = @()
    if ($ExplicitRoot) { $candidates += $ExplicitRoot }
    if ($env:DOTNET_ROOT) { $candidates += $env:DOTNET_ROOT }
    $portable = Join-Path $env:LOCALAPPDATA "Programs\robot-simulator-dotnet"
    if (Test-Path $portable) { $candidates += $portable }
    $cmd = Get-Command dotnet -ErrorAction SilentlyContinue
    if ($cmd) { $candidates += (Split-Path $cmd.Source -Parent) }
    $programFiles = Join-Path $env:ProgramFiles "dotnet"
    if (Test-Path $programFiles) { $candidates += $programFiles }

    foreach ($dir in ($candidates | Select-Object -Unique)) {
        $exe = Join-Path $dir "dotnet.exe"
        if (Test-DotnetHasSdk8 $exe) {
            return (Resolve-Path $dir).Path
        }
    }
    return $null
}

function Find-GodotMonoExe {
    param([string]$ExplicitPath, [bool]$PreferConsole)
    if ($ExplicitPath) {
        if (Test-Path $ExplicitPath) { return (Resolve-Path $ExplicitPath).Path }
        throw "指定的 -GodotPath 不存在: $ExplicitPath"
    }
    if ($env:GODOT_MONO_EXE -and (Test-Path $env:GODOT_MONO_EXE)) {
        return (Resolve-Path $env:GODOT_MONO_EXE).Path
    }

    $wingetPkgs = Join-Path $env:LOCALAPPDATA "Microsoft\WinGet\Packages"
    if (Test-Path $wingetPkgs) {
        $exes = @(Get-ChildItem $wingetPkgs -Recurse -Filter "Godot*_mono_win64*.exe" -ErrorAction SilentlyContinue |
            Sort-Object FullName -Descending)
        if ($exes.Count -gt 0) {
            if ($PreferConsole) {
                $consoleHit = $exes | Where-Object { $_.Name -like "*_console.exe" } | Select-Object -First 1
                if ($consoleHit) { return $consoleHit.FullName }
            }
            $guiHit = $exes | Where-Object { $_.Name -notlike "*_console.exe" } | Select-Object -First 1
            if ($guiHit) { return $guiHit.FullName }
            return $exes[0].FullName
        }
    }

    $cmd = Get-Command godot -ErrorAction SilentlyContinue
    if ($cmd) {
        $source = $cmd.Source
        if ($source -notlike "*\WinGet\Links\*") {
            return $source
        }
    }
    return $null
}

function Find-PythonInfo {
    foreach ($candidate in @("python", "py")) {
        $cmd = Get-Command $candidate -ErrorAction SilentlyContinue
        if (-not $cmd) { continue }
        try {
            $ver = if ($candidate -eq "py") {
                & $cmd.Source -3 -X utf8 --version 2>&1
            } else {
                & $cmd.Source -X utf8 --version 2>&1
            }
            if ($LASTEXITCODE -eq 0) {
                return [PSCustomObject]@{
                    Ok      = $true
                    Command = $cmd.Source
                    Version = ($ver | Out-String).Trim()
                }
            }
        } catch {
            # try next
        }
    }
    return [PSCustomObject]@{ Ok = $false; Command = ""; Version = "" }
}

$resolvedDotnetRoot = Find-DotnetSdk8Root -ExplicitRoot $DotnetRoot
$resolvedGodot = Find-GodotMonoExe -ExplicitPath $GodotPath -PreferConsole:($Headless -or $Console)
$pythonInfo = Find-PythonInfo

Write-Host "[run-desktop] 仓库根目录: $RepoRoot" -ForegroundColor Cyan

$failed = $false
if ($resolvedDotnetRoot) {
    $dotnetExe = Join-Path $resolvedDotnetRoot "dotnet.exe"
    $sdkList = (& $dotnetExe --list-sdks | Where-Object { $_ -match '^8\.' }) -join ", "
    Write-Host "[OK]   .NET 8 SDK : $resolvedDotnetRoot ($sdkList)" -ForegroundColor Green
    $env:DOTNET_ROOT = $resolvedDotnetRoot
    $env:PATH = "$resolvedDotnetRoot;$env:PATH"
} else {
    Write-Host "[FAIL] .NET 8 SDK : 未找到 .NET 8 SDK（已检查 DOTNET_ROOT / 便携目录 / PATH）" -ForegroundColor Red
    $failed = $true
}

if ($resolvedGodot) {
    Write-Host "[OK]   Godot Mono : $resolvedGodot" -ForegroundColor Green
    if ($resolvedGodot -like "*\WinGet\Links\*") {
        Write-Host "[WARN] 当前 Godot 路径位于 WinGet\Links 软链，可能导致 Mono 程序集解析失败" -ForegroundColor Yellow
    }
} else {
    Write-Host "[FAIL] Godot Mono : 未找到 Godot 4 .NET 可执行文件（可用 -GodotPath 或 GODOT_MONO_EXE 指定）" -ForegroundColor Red
    $failed = $true
}

if ($pythonInfo.Ok) {
    Write-Host "[OK]   Python UTF8: $($pythonInfo.Version) ($($pythonInfo.Command))" -ForegroundColor Green
} else {
    Write-Host "[WARN] Python UTF8: 未检测到 Python 3（仅影响 Python 外部策略脚本）" -ForegroundColor Yellow
}

if (-not (Test-Path $GodotCsproj)) {
    Write-Host "[FAIL] Godot 工程 : 缺少 $GodotCsproj" -ForegroundColor Red
    $failed = $true
} else {
    Write-Host "[OK]   Godot 工程 : $GodotCsproj" -ForegroundColor Green
}

if ($Check) {
    if ($failed) {
        Write-Host "[run-desktop] 环境自检未通过，请先修复上方 [FAIL] 项。" -ForegroundColor Red
        exit 1
    }
    Write-Host "[run-desktop] 环境自检全部通过。" -ForegroundColor Green
    exit 0
}

if ($failed) {
    exit 1
}

if ($Build) {
    Write-Host "[run-desktop] 正在构建 godot/GodotSim.csproj ..." -ForegroundColor Cyan
    & (Join-Path $resolvedDotnetRoot "dotnet.exe") build $GodotCsproj -m:1
    if ($LASTEXITCODE -ne 0) {
        exit $LASTEXITCODE
    }
}

$launchArgs = @()
if ($Headless) {
    $launchArgs += "--headless"
}
if ($GodotArgs.Count -gt 0) {
    $launchArgs += $GodotArgs
}
$launchArgs += @("--path", $GodotProjectDir)
if ($UserArgs.Count -gt 0) {
    $launchArgs += "--"
    $launchArgs += $UserArgs
}

Write-Host "[run-desktop] 启动 Godot: $resolvedGodot $($launchArgs -join ' ')" -ForegroundColor Cyan
Push-Location $RepoRoot
try {
    & $resolvedGodot @launchArgs
    exit $LASTEXITCODE
} finally {
    Pop-Location
}
