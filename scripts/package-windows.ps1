<#
.SYNOPSIS
    打包 Windows 可执行分发目录（Godot 桌面端便携版 + 独立 Sim.Cli.exe）。

.DESCRIPTION
    默认仅打包白名单中的 3 套公开参考碰撞包（v2-real / wedge-low / scoop-wide）、
    scenarios/*.json 与 scenarios/sparring/*.json（显式跳过 scenarios/tmp/）、
    rigs/*.json、fidelity.json 以及 MuJoCo 3.14.0 原生库与许可文件。
    不会打包任何本地私密车型目录（如 vehicles/2027-v3/）、robot-models.json 或 .sim_runs/。

.EXAMPLE
    .\scripts\package-windows.ps1 -Check
    .\scripts\package-windows.ps1 -Target Cli -Zip
    .\scripts\package-windows.ps1 -DownloadTemplates -Target Desktop -Zip
    .\scripts\package-windows.ps1 -Target All -Zip
#>
param(
    [ValidateSet("All", "Desktop", "Cli")]
    [string]$Target = "All",
    [ValidateSet("Release", "Debug")]
    [string]$Configuration = "Release",
    [string]$OutputDir = "",
    [string[]]$IncludePacks = @("v2-real", "wedge-low", "scoop-wide"),
    [switch]$Check,
    [switch]$DownloadTemplates,
    [switch]$Zip,
    [bool]$SelfContained = $true,
    [string]$GodotPath = "",
    [string]$DotnetRoot = ""
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
$GodotProjectDir = Join-Path $RepoRoot "godot"
$ExportPresetsPath = Join-Path $GodotProjectDir "export_presets.cfg"
$CliCsproj = Join-Path $RepoRoot "src\Sim.Cli\Sim.Cli.csproj"
$MujocoNativeDir = Join-Path $RepoRoot "src\Sim.Mujoco\runtimes\win-x64\native"
$ResolvedOutputDir = if ([string]::IsNullOrWhiteSpace($OutputDir)) {
    Join-Path $RepoRoot "dist"
} else {
    [System.IO.Path]::GetFullPath($OutputDir)
}

function Test-DotnetHasSdk8 {
    param([string]$DotnetExe)
    if (-not $DotnetExe -or -not (Test-Path $DotnetExe)) { return $false }
    try {
        $sdks = @(& $DotnetExe --list-sdks 2>$null)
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
    param([string]$ExplicitPath)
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
            $consoleHit = $exes | Where-Object { $_.Name -like "*_console.exe" } | Select-Object -First 1
            if ($consoleHit) { return $consoleHit.FullName }
            return $exes[0].FullName
        }
    }

    $cmd = Get-Command godot -ErrorAction SilentlyContinue
    if ($cmd -and $cmd.Source -notlike "*\WinGet\Links\*") {
        return $cmd.Source
    }
    return $null
}

function Get-GodotTemplateInfo {
    param([string]$GodotExe, [string]$Config)
    $rawVersion = ((& $GodotExe --version 2>&1) | Select-Object -First 1 | Out-String).Trim()
    if ($rawVersion -notmatch '^(\d+\.\d+\.\d+)\.(stable|rc\d+|beta\d+|alpha\d+|dev\d+)\.mono') {
        throw "无法从 Godot 版本输出解析模板目录名: '$rawVersion'"
    }
    $ver = $Matches[1]
    $status = $Matches[2]
    $templateFolderName = "$ver.$status.mono"
    $templateDir = Join-Path $env:APPDATA "Godot\export_templates\$templateFolderName"
    $exeName = if ($Config -eq "Debug") { "windows_debug_x86_64.exe" } else { "windows_release_x86_64.exe" }
    $templateExe = Join-Path $templateDir $exeName
    $releaseTag = "$ver-$status"
    $downloadUrl = "https://github.com/godotengine/godot-builds/releases/download/$releaseTag/Godot_v${releaseTag}_mono_export_templates.tpz"
    return [PSCustomObject]@{
        RawVersion         = $rawVersion
        TemplateFolderName = $templateFolderName
        TemplateDir        = $templateDir
        TemplateExeName    = $exeName
        TemplateExePath    = $templateExe
        DownloadUrl        = $downloadUrl
    }
}

function Install-GodotExportTemplates {
    param([Parameter(Mandatory)]$Info)
    Write-Host "[package] 正在下载 Godot Export Templates: $($Info.DownloadUrl)" -ForegroundColor Cyan
    $tempTpz = Join-Path ([System.IO.Path]::GetTempPath()) "godot-templates-$($Info.TemplateFolderName)-$([guid]::NewGuid().ToString('N')).zip"
    try {
        $curl = Get-Command curl.exe -ErrorAction SilentlyContinue
        if ($curl) {
            & $curl.Source -L --fail --progress-bar -o $tempTpz $Info.DownloadUrl
            if ($LASTEXITCODE -ne 0) {
                throw "curl 下载 Export Templates 失败（退出码 $LASTEXITCODE）"
            }
        } else {
            Invoke-WebRequest -Uri $Info.DownloadUrl -OutFile $tempTpz -UseBasicParsing
        }

        New-Item -ItemType Directory -Force -Path $Info.TemplateDir | Out-Null
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        $zip = [System.IO.Compression.ZipFile]::OpenRead($tempTpz)
        try {
            $count = 0
            foreach ($entry in $zip.Entries) {
                if (-not $entry.FullName.StartsWith("templates/", [System.StringComparison]::OrdinalIgnoreCase)) {
                    continue
                }
                $rel = $entry.FullName.Substring("templates/".Length)
                if ([string]::IsNullOrEmpty($rel) -or $rel.EndsWith("/")) {
                    continue
                }
                $dest = Join-Path $Info.TemplateDir $rel
                $destParent = Split-Path $dest -Parent
                if ($destParent -and -not (Test-Path $destParent)) {
                    New-Item -ItemType Directory -Force -Path $destParent | Out-Null
                }
                [System.IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $dest, $true)
                $count++
            }
            Write-Host "[package] 已解压 $count 个模板文件到 $($Info.TemplateDir)" -ForegroundColor Green
        } finally {
            $zip.Dispose()
        }
    } finally {
        if (Test-Path $tempTpz) {
            Remove-Item -Force $tempTpz -ErrorAction SilentlyContinue
        }
    }

    if (-not (Test-Path $Info.TemplateExePath)) {
        throw "解压完成但仍缺少模板可执行文件: $($Info.TemplateExePath)"
    }
}

function Test-SafePackId {
    param([string]$PackId)
    return ($PackId -match '^[A-Za-z0-9][A-Za-z0-9._-]*$')
}

function Copy-MujocoNative {
    param([string]$DestNativeDir)
    New-Item -ItemType Directory -Force -Path $DestNativeDir | Out-Null
    foreach ($name in @("mujoco.dll", "LICENSE", "THIRD_PARTY_NOTICES.txt")) {
        $src = Join-Path $MujocoNativeDir $name
        if (Test-Path $src) {
            Copy-Item -Force -Path $src -Destination (Join-Path $DestNativeDir $name)
        } elseif ($name -eq "mujoco.dll") {
            throw "缺少原生 MuJoCo 库: $src"
        }
    }
}

function Copy-RuntimeAssets {
    param([string]$DestDir, [string[]]$Packs)
    New-Item -ItemType Directory -Force -Path $DestDir | Out-Null

    # 1. scenarios/*.json + scenarios/sparring/*.json（显式跳过 scenarios/tmp/）
    $destScenarios = Join-Path $DestDir "scenarios"
    $destSparring = Join-Path $destScenarios "sparring"
    New-Item -ItemType Directory -Force -Path $destScenarios | Out-Null
    foreach ($file in @(Get-ChildItem (Join-Path $RepoRoot "scenarios") -File -Filter "*.json" -ErrorAction SilentlyContinue)) {
        Copy-Item -Force -Path $file.FullName -Destination (Join-Path $destScenarios $file.Name)
    }
    $srcSparring = Join-Path $RepoRoot "scenarios\sparring"
    if (Test-Path $srcSparring) {
        New-Item -ItemType Directory -Force -Path $destSparring | Out-Null
        foreach ($file in @(Get-ChildItem $srcSparring -File -Filter "*.json" -ErrorAction SilentlyContinue)) {
            Copy-Item -Force -Path $file.FullName -Destination (Join-Path $destSparring $file.Name)
        }
    }

    # 2. 仅复制白名单指定的 vehicles/<id>/（不扫描整个 vehicles/，避免误带私密模型）
    $destVehicles = Join-Path $DestDir "vehicles"
    New-Item -ItemType Directory -Force -Path $destVehicles | Out-Null
    foreach ($packId in $Packs) {
        if ([string]::IsNullOrWhiteSpace($packId)) { continue }
        if (-not (Test-SafePackId $packId)) {
            throw "非法碰撞包 ID: '$packId'"
        }
        $srcPack = Join-Path $RepoRoot "vehicles\$packId"
        if (-not (Test-Path $srcPack)) {
            throw "白名单碰撞包目录不存在: $srcPack"
        }
        $dstPack = Join-Path $destVehicles $packId
        if (Test-Path $dstPack) {
            Remove-Item -Recurse -Force -Path $dstPack
        }
        Copy-Item -Recurse -Force -Path $srcPack -Destination $dstPack
    }

    # 3. rigs/*.json
    $srcRigs = Join-Path $RepoRoot "rigs"
    $destRigs = Join-Path $DestDir "rigs"
    if (Test-Path $srcRigs) {
        New-Item -ItemType Directory -Force -Path $destRigs | Out-Null
        foreach ($file in @(Get-ChildItem $srcRigs -File -Filter "*.json" -ErrorAction SilentlyContinue)) {
            Copy-Item -Force -Path $file.FullName -Destination (Join-Path $destRigs $file.Name)
        }
    }

    # 4. fidelity.json
    $fidelity = Join-Path $RepoRoot "fidelity.json"
    if (Test-Path $fidelity) {
        Copy-Item -Force -Path $fidelity -Destination (Join-Path $DestDir "fidelity.json")
    }
}

$wantDesktop = $Target -in @("All", "Desktop")
$wantCli = $Target -in @("All", "Cli")

$resolvedDotnetRoot = Find-DotnetSdk8Root -ExplicitRoot $DotnetRoot
$resolvedGodot = if ($wantDesktop -or $Check) { Find-GodotMonoExe -ExplicitPath $GodotPath } else { $null }
$templateInfo = if ($resolvedGodot) { Get-GodotTemplateInfo -GodotExe $resolvedGodot -Config $Configuration } else { $null }

Write-Host "[package] 仓库根目录: $RepoRoot" -ForegroundColor Cyan
Write-Host "[package] 目标: $Target | 配置: $Configuration | 输出: $ResolvedOutputDir" -ForegroundColor Cyan
Write-Host "[package] 碰撞包白名单: $($IncludePacks -join ', ')" -ForegroundColor Cyan

$failed = $false
if ($resolvedDotnetRoot) {
    $dotnetExe = Join-Path $resolvedDotnetRoot "dotnet.exe"
    $sdkList = (@(& $dotnetExe --list-sdks | Where-Object { $_ -match '^8\.' })) -join ", "
    Write-Host "[OK]   .NET 8 SDK      : $resolvedDotnetRoot ($sdkList)" -ForegroundColor Green
    $env:DOTNET_ROOT = $resolvedDotnetRoot
    $env:PATH = "$resolvedDotnetRoot;$env:PATH"
} else {
    Write-Host "[FAIL] .NET 8 SDK      : 未找到 .NET 8 SDK" -ForegroundColor Red
    $failed = $true
}

if ($wantDesktop -or $Check) {
    if ($resolvedGodot) {
        Write-Host "[OK]   Godot Mono      : $resolvedGodot ($($templateInfo.RawVersion))" -ForegroundColor Green
    } else {
        if ($wantDesktop) {
            Write-Host "[FAIL] Godot Mono      : 未找到 Godot 4 .NET 可执行文件" -ForegroundColor Red
            $failed = $true
        } else {
            Write-Host "[WARN] Godot Mono      : 未找到（仅影响 Desktop 导出）" -ForegroundColor Yellow
        }
    }

    if (Test-Path $ExportPresetsPath) {
        Write-Host "[OK]   export_presets  : $ExportPresetsPath" -ForegroundColor Green
    } else {
        if ($wantDesktop) {
            Write-Host "[FAIL] export_presets  : 缺少 $ExportPresetsPath" -ForegroundColor Red
            $failed = $true
        } else {
            Write-Host "[WARN] export_presets  : 缺少（仅影响 Desktop 导出）" -ForegroundColor Yellow
        }
    }

    if ($templateInfo) {
        if (Test-Path $templateInfo.TemplateExePath) {
            Write-Host "[OK]   Export Template : $($templateInfo.TemplateExePath)" -ForegroundColor Green
        } elseif ($wantDesktop) {
            Write-Host "[FAIL] Export Template : 缺少 $($templateInfo.TemplateExePath)" -ForegroundColor Red
            Write-Host "       可运行 .\scripts\package-windows.ps1 -DownloadTemplates -Target Desktop 自动下载安装" -ForegroundColor Yellow
            if (-not $DownloadTemplates -or $Check) {
                $failed = $true
            }
        } else {
            Write-Host "[WARN] Export Template : 缺少 $($templateInfo.TemplateExePath)（仅影响 Desktop 导出）" -ForegroundColor Yellow
        }
    }
}

$mujocoDll = Join-Path $MujocoNativeDir "mujoco.dll"
if (Test-Path $mujocoDll) {
    Write-Host "[OK]   MuJoCo DLL      : $mujocoDll" -ForegroundColor Green
} else {
    Write-Host "[FAIL] MuJoCo DLL      : 缺少 $mujocoDll" -ForegroundColor Red
    $failed = $true
}

foreach ($packId in $IncludePacks) {
    if (-not (Test-SafePackId $packId)) {
        Write-Host "[FAIL] 碰撞包白名单    : 非法 ID '$packId'" -ForegroundColor Red
        $failed = $true
        continue
    }
    $packDir = Join-Path $RepoRoot "vehicles\$packId"
    if (Test-Path (Join-Path $packDir "vehicle-pack.json")) {
        Write-Host "[OK]   碰撞包白名单    : vehicles/$packId" -ForegroundColor Green
    } else {
        Write-Host "[FAIL] 碰撞包白名单    : 缺少 vehicles/$packId/vehicle-pack.json" -ForegroundColor Red
        $failed = $true
    }
}

$scenariosOk = Test-Path (Join-Path $RepoRoot "scenarios\wushu-ring-2026-mujoco-v2.json")
$rigsOk = Test-Path (Join-Path $RepoRoot "rigs\wheeled-combat-11.json")
$fidelityOk = Test-Path (Join-Path $RepoRoot "fidelity.json")
if ($scenariosOk -and $rigsOk -and $fidelityOk) {
    Write-Host "[OK]   运行时数据资产  : scenarios/ + rigs/ + fidelity.json" -ForegroundColor Green
} else {
    Write-Host "[FAIL] 运行时数据资产  : scenarios=$scenariosOk rigs=$rigsOk fidelity=$fidelityOk" -ForegroundColor Red
    $failed = $true
}

if ($Check) {
    if ($failed) {
        Write-Host "[package] 打包环境体检未全部通过（Target=$Target）。" -ForegroundColor Red
        exit 1
    }
    Write-Host "[package] 打包环境体检全部通过（Target=$Target）。" -ForegroundColor Green
    exit 0
}

if ($failed) {
    exit 1
}

New-Item -ItemType Directory -Force -Path $ResolvedOutputDir | Out-Null

if ($wantDesktop) {
    if (-not (Test-Path $templateInfo.TemplateExePath)) {
        if ($DownloadTemplates) {
            Install-GodotExportTemplates -Info $templateInfo
        } else {
            throw "缺少 Godot Export Templates: $($templateInfo.TemplateExePath)`n请运行 .\scripts\package-windows.ps1 -DownloadTemplates -Target Desktop"
        }
    }

    $desktopOut = Join-Path $ResolvedOutputDir "WushuRingSim"
    if (Test-Path $desktopOut) {
        Remove-Item -Recurse -Force -Path $desktopOut
    }
    New-Item -ItemType Directory -Force -Path $desktopOut | Out-Null
    $exePath = Join-Path $desktopOut "WushuRingSim.exe"
    $exportFlag = if ($Configuration -eq "Debug") { "--export-debug" } else { "--export-release" }

    Write-Host "[package] 正在导出 Godot 桌面端 ($Configuration) -> $exePath ..." -ForegroundColor Cyan
    & $resolvedGodot --headless --path $GodotProjectDir $exportFlag "Windows Desktop" $exePath
    if ($LASTEXITCODE -ne 0) {
        throw "Godot 导出失败（退出码 $LASTEXITCODE）"
    }

    $pckPath = Join-Path $desktopOut "WushuRingSim.pck"
    if (-not (Test-Path $exePath) -or -not (Test-Path $pckPath)) {
        throw "Godot 导出产物不完整: exe=$(Test-Path $exePath), pck=$(Test-Path $pckPath)"
    }

    $dataDir = Join-Path $desktopOut "data_GodotSim_windows_x86_64"
    $nativeDest = Join-Path $dataDir "runtimes\win-x64\native"
    Copy-MujocoNative -DestNativeDir $nativeDest
    Copy-RuntimeAssets -DestDir $desktopOut -Packs $IncludePacks

    $readmeText = @(
        "WushuRingSim — 2026 RoboCup 武术擂台轮式对抗模拟器 (Windows x64 便携版)"
        "=================================================================="
        ""
        "启动方式："
        "  双击 WushuRingSim.exe 即可运行（请保持整个目录结构完整）。"
        ""
        "目录说明："
        "  WushuRingSim.exe                 桌面端启动程序"
        "  WushuRingSim.pck                 Godot 资源包"
        "  data_GodotSim_windows_x86_64/    .NET 程序集与 MuJoCo 3.14.0 原生 DLL"
        "  scenarios/                       场景 JSON（含 sparring/ 陪练场景）"
        "  vehicles/                        默认参考碰撞包（$($IncludePacks -join ', ')）"
        "  rigs/                            传感器装配模板"
        "  fidelity.json                    保真度声明"
        ""
        "配置与外部策略："
        "  - 系统设置、外观模型偏好（robot-models.json）与自定义装配/碰撞包保存在用户目录 (%APPDATA%\Godot\app_userdata\WushuRingSim\)。"
        "  - 外部 Python 策略与 RL 推理脚本需本机自备 Python 3 环境；内置 FSM / 陪练 / MuJoCo 物理 / 回放 / 3D 工作台无需额外依赖。"
        ""
    ) -join "`r`n"
    [System.IO.File]::WriteAllText((Join-Path $desktopOut "README.txt"), $readmeText, [System.Text.UTF8Encoding]::new($false))

    Write-Host "[OK]   Desktop 分发目录: $desktopOut" -ForegroundColor Green
    if ($Zip) {
        $zipPath = Join-Path $ResolvedOutputDir "WushuRingSim-win64.zip"
        if (Test-Path $zipPath) { Remove-Item -Force -Path $zipPath }
        Compress-Archive -Path $desktopOut -DestinationPath $zipPath -Force
        Write-Host "[OK]   Desktop 压缩包  : $zipPath" -ForegroundColor Green
    }
}

if ($wantCli) {
    $dotnetExe = Join-Path $resolvedDotnetRoot "dotnet.exe"
    $cliOut = Join-Path $ResolvedOutputDir "Sim.Cli"
    if (Test-Path $cliOut) {
        Remove-Item -Recurse -Force -Path $cliOut
    }
    New-Item -ItemType Directory -Force -Path $cliOut | Out-Null
    $scArg = if ($SelfContained) { "true" } else { "false" }

    Write-Host "[package] 正在发布 Sim.Cli ($Configuration, self-contained=$scArg) -> $cliOut ..." -ForegroundColor Cyan
    & $dotnetExe publish $CliCsproj -c $Configuration -r win-x64 "--self-contained:$scArg" -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o $cliOut
    if ($LASTEXITCODE -ne 0) {
        throw "Sim.Cli 发布失败（退出码 $LASTEXITCODE）"
    }

    # MujocoNative.EnsureAvailable() 会对磁盘上的 mujoco.dll 做 SHA-256 校验，因此必须随目录显式携带。
    Copy-MujocoNative -DestNativeDir (Join-Path $cliOut "runtimes\win-x64\native")
    Copy-RuntimeAssets -DestDir $cliOut -Packs $IncludePacks

    $cliExe = Join-Path $cliOut "Sim.Cli.exe"
    if (-not (Test-Path $cliExe)) {
        throw "缺少发布产物: $cliExe"
    }
    Write-Host "[OK]   Sim.Cli 分发目录: $cliOut" -ForegroundColor Green
    if ($Zip) {
        $zipPath = Join-Path $ResolvedOutputDir "Sim.Cli-win64.zip"
        if (Test-Path $zipPath) { Remove-Item -Force -Path $zipPath }
        Compress-Archive -Path $cliOut -DestinationPath $zipPath -Force
        Write-Host "[OK]   Sim.Cli 压缩包  : $zipPath" -ForegroundColor Green
    }
}

Write-Host "[package] 完成。" -ForegroundColor Green
