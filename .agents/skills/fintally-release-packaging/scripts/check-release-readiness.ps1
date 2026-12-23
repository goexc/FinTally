param(
    [string]$ExpectedVersion = "",
    [string]$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..\..\..\..")).Path
)

$ErrorActionPreference = "Stop"
$errors = New-Object System.Collections.Generic.List[string]
$warnings = New-Object System.Collections.Generic.List[string]

Write-Host "=== FinTally 发布就绪度预检 ===" -ForegroundColor Cyan

# 1. 提取三处版本号（剥离注释避免误匹配）
$propsPath     = Join-Path $RepoRoot "Directory.Build.props"
$issPath       = Join-Path $RepoRoot "installer\FinTally.iss"
$vmPath        = Join-Path $RepoRoot "src\FinTally.App\ViewModels\MainWindowViewModel.cs"
$icoPath       = Join-Path $RepoRoot "src\FinTally.App\Assets\FinTally.ico"
$gitignorePath = Join-Path $RepoRoot ".gitignore"

$verProps = $null
$verIss   = $null
$verVm    = $null

if (Test-Path $propsPath) {
    $propsNoComment = [regex]::Replace((Get-Content $propsPath -Raw -Encoding UTF8), '(?s)<!--.*?-->', '')
    $m = [regex]::Match($propsNoComment, '<Version>([^<]+)</Version>')
    if ($m.Success) { $verProps = $m.Groups[1].Value.Trim() }
}
if (Test-Path $issPath) {
    $issBytes = [System.IO.File]::ReadAllBytes($issPath)
    $hasUtf8Bom = ($issBytes.Length -ge 3 -and $issBytes[0] -eq 0xEF -and $issBytes[1] -eq 0xBB -and $issBytes[2] -eq 0xBF)
    if (-not $hasUtf8Bom) {
        $warnings.Add("installer/FinTally.iss 缺少 UTF-8 BOM：在旧版 Inno Setup (<6.3.0) 下可能出现中文乱码。")
    }

    $issRaw = Get-Content $issPath -Raw -Encoding UTF8
    $issActiveLines = ($issRaw -split "`r?`n") | Where-Object { $_.TrimStart() -notmatch '^;' }
    $issNoComment = $issActiveLines -join "`n"

    $m = [regex]::Match($issNoComment, '#define\s+MyAppVersion\s+"([^"]+)"')
    if ($m.Success) { $verIss = $m.Groups[1].Value.Trim() }

    # 2. 检查 AppId 不可漂移
    if ($issNoComment -notmatch 'AppId=\{\{D9C83B4A-7F1B-4C72-9B2D-F1A7A88E1001\}') {
        $errors.Add("installer/FinTally.iss 中的 AppId 发生变更或缺失，将破坏覆盖升级兼容性。")
    }

    # 3. 检查未在卸载阶段删除用户账套目录（支持多行 section 与 [Code] DelTree 检查）
    if ($issNoComment -match '(?ims)^\[UninstallDelete\](.*?)(?=^\[|\z)') {
        $uninstallSection = $Matches[1]
        if ($uninstallSection -match '(?i)LocalAppData|FinTally') {
            $errors.Add("installer/FinTally.iss 检测到可疑的卸载清理规则，严禁删除 %LocalAppData%\FinTally 账套数据。")
        }
    }
    if ($issNoComment -match '(?i)DelTree\s*\([^)]*(?:localappdata|FinTally)') {
        $errors.Add("installer/FinTally.iss [Code] 段检测到可疑的 DelTree 账套目录清理逻辑。")
    }
}
else {
    $errors.Add("缺少打包脚本: $issPath")
}

if (Test-Path $vmPath) {
    $m = [regex]::Match((Get-Content $vmPath -Raw -Encoding UTF8), '_appVersionText\s*=\s*"FinTally\s+v([0-9]+\.[0-9]+\.[0-9]+(?:-[0-9A-Za-z.-]+)?)')
    if ($m.Success) { $verVm = $m.Groups[1].Value.Trim() }
}

Write-Host "  Directory.Build.props : $verProps"
Write-Host "  installer/FinTally.iss: $verIss"
Write-Host "  MainWindowViewModel.cs: $verVm"

if (-not $verProps -or -not $verIss -or -not $verVm) {
    $errors.Add("未能从全部 3 处位置解析到版本号，请检查版本定义格式。")
}
elseif (($verProps -ne $verIss) -or ($verProps -ne $verVm)) {
    $errors.Add("三处版本号不一致！Directory.Build.props=$verProps, FinTally.iss=$verIss, MainWindowViewModel.cs=$verVm")
}
elseif (-not [string]::IsNullOrWhiteSpace($ExpectedVersion) -and $verProps -ne $ExpectedVersion) {
    $errors.Add("当前版本 ($verProps) 与期望发布版本 ($ExpectedVersion) 不一致。")
}

# 4. 检查 .gitignore 是否包含 publish/ 与 test-data/
if (Test-Path $gitignorePath) {
    $giLines = (Get-Content $gitignorePath -Encoding UTF8) | ForEach-Object { $_.Trim() }
    if ($giLines -notcontains "publish/") {
        $errors.Add(".gitignore 缺少 publish/ 忽略规则。")
    }
    if ($giLines -notcontains "test-data/") {
        $warnings.Add(".gitignore 缺少 test-data/ 忽略规则，谨防真实测试 Excel 误提交至仓库。")
    }
}

# 5. 检查图标与工具链
if (-not (Test-Path $icoPath)) {
    $errors.Add("缺少应用图标文件: $icoPath")
}

$dotnetCmd = Get-Command "dotnet" -ErrorAction SilentlyContinue
if (-not $dotnetCmd) {
    $errors.Add("未在 PATH 中检测到 dotnet CLI。")
}

$iscc = Get-Command "ISCC.exe" -ErrorAction SilentlyContinue
if (-not $iscc) {
    $candidates = @(
        "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe",
        "${env:LOCALAPPDATA}\Programs\Inno Setup 6\ISCC.exe"
    )
    foreach ($cand in $candidates) {
        if (Test-Path $cand) { $iscc = $cand; break }
    }
}
if (-not $iscc) {
    $warnings.Add("未检测到 Inno Setup 6 (ISCC.exe)：publish.ps1 将仅输出 publish\win-x64 自包含目录而跳过 .exe 安装包。")
}
else {
    $isccExePath = if ($iscc -is [System.Management.Automation.CommandInfo]) { $iscc.Source } else { [string]$iscc }
    Write-Host "  Inno Setup 编译器     : $isccExePath"
    $isccDir = (Split-Path -Parent $isccExePath).TrimEnd('\')
    $verObj = $null
    $isccVerText = (Get-Item $isccExePath).VersionInfo.FileVersion
    if ($isccVerText -match '^(\d+)\.(\d+)\.(\d+)') {
        $parsed = [version]"$($Matches[1]).$($Matches[2]).$($Matches[3])"
        if ($parsed -gt [version]"0.0.0") { $verObj = $parsed }
    }
    if (-not $verObj) {
        $regPaths = @(
            "HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\*",
            "HKLM:\Software\Microsoft\Windows\CurrentVersion\Uninstall\*",
            "HKLM:\Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\*"
        )
        $regEntry = Get-ItemProperty $regPaths -ErrorAction SilentlyContinue |
            Where-Object {
                $_.DisplayName -like "*Inno Setup*" -and
                $_.InstallLocation -and
                ($_.InstallLocation.TrimEnd('\') -ieq $isccDir)
            } | Select-Object -First 1
        if ($regEntry -and $regEntry.DisplayVersion -match '^(\d+)\.(\d+)\.(\d+)') {
            $verObj = [version]"$($Matches[1]).$($Matches[2]).$($Matches[3])"
        }
    }
    if ($verObj) {
        Write-Host "  Inno Setup 版本       : $verObj"
        if ($verObj -lt [version]"6.3.0") {
            $errors.Add("Inno Setup 版本 ($verObj) 过低，脚本使用 x64compatible 需 >= 6.3.0。")
        }
    }
    else {
        $warnings.Add("未能读取 Inno Setup 版本号（ISCC.exe FileVersion 为 0.0.0.0），请确认版本 >= 6.3.0。")
    }
}

foreach ($w in $warnings) {
    Write-Host "WARN: $w" -ForegroundColor Yellow
}

if ($errors.Count -eq 0) {
    Write-Host "PASS: 发布前就绪度预检通过（版本 v$verProps）。" -ForegroundColor Green
    exit 0
}
else {
    Write-Host "FAIL: 发现 $($errors.Count) 项阻断问题：" -ForegroundColor Red
    foreach ($e in $errors) {
        Write-Host "  - $e" -ForegroundColor Red
    }
    exit 1
}
