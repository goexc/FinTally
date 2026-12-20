param(
    [string]$ExpectedVersion = "",
    [string]$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..\..\..\..")).Path
)

$ErrorActionPreference = "Stop"
$errors = New-Object System.Collections.Generic.List[string]
$warnings = New-Object System.Collections.Generic.List[string]

Write-Host "=== FinTally 发布就绪度预检 ===" -ForegroundColor Cyan

# 1. 提取三处版本号
$propsPath = Join-Path $RepoRoot "Directory.Build.props"
$issPath   = Join-Path $RepoRoot "installer\FinTally.iss"
$vmPath    = Join-Path $RepoRoot "src\FinTally.App\ViewModels\ShellViewModels.cs"
$icoPath   = Join-Path $RepoRoot "src\FinTally.App\Assets\FinTally.ico"

$verProps = $null
$verIss   = $null
$verVm    = $null

if (Test-Path $propsPath) {
    $m = [regex]::Match((Get-Content $propsPath -Raw -Encoding UTF8), '<Version>([^<]+)</Version>')
    if ($m.Success) { $verProps = $m.Groups[1].Value.Trim() }
}
if (Test-Path $issPath) {
    $issRaw = Get-Content $issPath -Raw -Encoding UTF8
    $m = [regex]::Match($issRaw, '#define\s+MyAppVersion\s+"([^"]+)"')
    if ($m.Success) { $verIss = $m.Groups[1].Value.Trim() }

    # 2. 检查 AppId 不可漂移
    if ($issRaw -notmatch 'AppId=\{\{D9C83B4A-7F1B-4C72-9B2D-F1A7A88E1001\}') {
        $errors.Add("installer/FinTally.iss 中的 AppId 发生变更或缺失，将破坏覆盖升级兼容性。")
    }

    # 3. 检查未在卸载阶段删除用户账套目录
    if ($issRaw -match '(?i)UninstallDelete.*LocalAppData|UninstallDelete.*FinTally') {
        $errors.Add("installer/FinTally.iss 检测到可疑的卸载清理规则，严禁删除 %LocalAppData%\FinTally 账套数据。")
    }
}
else {
    $errors.Add("缺少打包脚本: $issPath")
}

if (Test-Path $vmPath) {
    $m = [regex]::Match((Get-Content $vmPath -Raw -Encoding UTF8), '_appVersionText\s*=\s*"FinTally\s+v([0-9]+\.[0-9]+\.[0-9]+)')
    if ($m.Success) { $verVm = $m.Groups[1].Value.Trim() }
}

Write-Host "  Directory.Build.props : $verProps"
Write-Host "  installer/FinTally.iss: $verIss"
Write-Host "  ShellViewModels.cs    : $verVm"

if (-not $verProps -or -not $verIss -or -not $verVm) {
    $errors.Add("未能从全部 3 处位置解析到版本号，请检查版本定义格式。")
}
elseif (($verProps -ne $verIss) -or ($verProps -ne $verVm)) {
    $errors.Add("三处版本号不一致！Directory.Build.props=$verProps, FinTally.iss=$verIss, ShellViewModels.cs=$verVm")
}
elseif (-not [string]::IsNullOrWhiteSpace($ExpectedVersion) -and $verProps -ne $ExpectedVersion) {
    $errors.Add("当前版本 ($verProps) 与期望发布版本 ($ExpectedVersion) 不一致。")
}

# 4. 检查图标与工具链
if (-not (Test-Path $icoPath)) {
    $errors.Add("缺少应用图标文件: $icoPath")
}

$dotnetCmd = Get-Command "dotnet" -ErrorAction SilentlyContinue
if (-not $dotnetCmd) {
    $errors.Add("未在 PATH 中检测到 dotnet CLI。")
}

$iscc = Get-Command "ISCC.exe" -ErrorAction SilentlyContinue
if (-not $iscc) {
    $defaultIscc = "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe"
    if (Test-Path $defaultIscc) { $iscc = $defaultIscc }
}
if (-not $iscc) {
    $warnings.Add("未检测到 Inno Setup 6 (ISCC.exe)：publish.ps1 将仅输出 publish\win-x64 自包含目录而跳过 .exe 安装包。")
}
else {
    Write-Host "  Inno Setup 编译器     : $iscc"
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
