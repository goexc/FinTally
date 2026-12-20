param(
    [string]$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..\..\..\..")).Path
)

$ErrorActionPreference = "Stop"
$violations = New-Object System.Collections.Generic.List[string]

function Add-Violation {
    param([string]$Category, [string]$Message)
    $violations.Add("[$Category] $Message")
}

function Get-SourceCsFiles {
    param([string]$RelativePath)
    $full = Join-Path $RepoRoot $RelativePath
    if (-not (Test-Path $full)) { return @() }
    return Get-ChildItem -Path $full -Recurse -Filter *.cs -File |
        Where-Object { $_.FullName -notmatch '\\(bin|obj)\\' }
}

Write-Host "=== FinTally 静态不变量审计 ===" -ForegroundColor Cyan
Write-Host "仓库路径: $RepoRoot"

# 1. Domain & Application 零二进制浮点算术检查
foreach ($dir in @("src\FinTally.Domain", "src\FinTally.Application")) {
    foreach ($file in (Get-SourceCsFiles $dir)) {
        $lines = Get-Content -Path $file.FullName -Encoding UTF8
        for ($i = 0; $i -lt $lines.Count; $i++) {
            $line = $lines[$i]
            $trimmed = $line.Trim()
            if ($trimmed.StartsWith("//") -or $trimmed.StartsWith("///") -or $trimmed.StartsWith("*")) { continue }

            if ($line -cmatch '\b(double|float)\b|\bSystem\.(Double|Single)\b') {
                # 仅允许 FinanceMath.NormalizeExcelDouble 入口签名与 NaN/Infinity 边界检查
                if ($file.Name -eq "FinanceMath.cs" -and ($line -cmatch 'NormalizeExcelDouble|double\.IsNaN|double\.IsInfinity')) {
                    continue
                }
                Add-Violation "FloatLeak" "$($file.FullName):$($i + 1) 检测到二进制浮点类型: $trimmed"
            }
        }
    }
}

# 2. Math.Round 必须显式使用 MidpointRounding.AwayFromZero
foreach ($file in (Get-SourceCsFiles "src")) {
    $content = Get-Content -Path $file.FullName -Raw -Encoding UTF8
    $matches = [regex]::Matches($content, 'Math\.Round\s*\([^;]*?\)', [System.Text.RegularExpressions.RegexOptions]::Singleline)
    foreach ($m in $matches) {
        if ($m.Value -notmatch 'MidpointRounding\.AwayFromZero') {
            $lineNo = ($content.Substring(0, $m.Index) -split "`n").Count
            Add-Violation "Rounding" "$($file.FullName):$lineNo Math.Round 未显式指定 MidpointRounding.AwayFromZero"
        }
    }
}

# 3. WPF 层禁止裸 fire-and-forget (_ = ...Async)
foreach ($file in (Get-SourceCsFiles "src\FinTally.App")) {
    $lines = Get-Content -Path $file.FullName -Encoding UTF8
    for ($i = 0; $i -lt $lines.Count; $i++) {
        $trimmed = $lines[$i].Trim()
        if ($trimmed.StartsWith("//")) { continue }
        if ($trimmed -match '^_\s*=\s*.*Async\s*\(') {
            Add-Violation "FireAndForget" "$($file.FullName):$($i + 1) 禁止裸 fire-and-forget，请改用 TaskSafeRunner.FireAndForget: $trimmed"
        }
    }
}

# 4. 架构分层依赖检查
$domainCsproj = Join-Path $RepoRoot "src\FinTally.Domain\FinTally.Domain.csproj"
if (Test-Path $domainCsproj) {
    $domainXml = Get-Content -Path $domainCsproj -Raw -Encoding UTF8
    if ($domainXml -match '<PackageReference|<ProjectReference') {
        Add-Violation "Layering" "FinTally.Domain.csproj 必须保持零外部包与零项目引用"
    }
}

$forbiddenAppUsings = @("Microsoft.Data.Sqlite", "Dapper", "ClosedXML", "MiniExcelLibs")
foreach ($file in (Get-SourceCsFiles "src\FinTally.App")) {
    $lines = Get-Content -Path $file.FullName -Encoding UTF8
    for ($i = 0; $i -lt $lines.Count; $i++) {
        $trimmed = $lines[$i].Trim()
        foreach ($ns in $forbiddenAppUsings) {
            if ($trimmed -match "^using\s+$([regex]::Escape($ns))\b") {
                Add-Violation "Layering" "$($file.FullName):$($i + 1) UI 层禁止直接依赖基础设施命名空间 $ns"
            }
        }
    }
}

# 5. PRAGMA journal_mode 仅允许在 SqliteDatabaseInitializer 与 SqliteBackupService 中调用
foreach ($file in (Get-SourceCsFiles "src\FinTally.Infrastructure\Persistence")) {
    if ($file.Name -in @("SqliteDatabaseInitializer.cs", "SqliteBackupService.cs")) { continue }
    $lines = Get-Content -Path $file.FullName -Encoding UTF8
    for ($i = 0; $i -lt $lines.Count; $i++) {
        $trimmed = $lines[$i].Trim()
        if ($trimmed.StartsWith("//")) { continue }
        if ($trimmed -match 'PRAGMA\s+journal_mode') {
            Add-Violation "SqliteWal" "$($file.FullName):$($i + 1) 不应在每次建连时执行 PRAGMA journal_mode"
        }
    }
}

# 6. 单实例唤醒标题同步检查 (MainWindow.xaml vs App.xaml.cs)
$appCsPath = Join-Path $RepoRoot "src\FinTally.App\App.xaml.cs"
$mainXamlPath = Join-Path $RepoRoot "src\FinTally.App\MainWindow.xaml"
if ((Test-Path $appCsPath) -and (Test-Path $mainXamlPath)) {
    $appCs = Get-Content -Path $appCsPath -Raw -Encoding UTF8
    $mainXaml = Get-Content -Path $mainXamlPath -Raw -Encoding UTF8
    $mApp = [regex]::Match($appCs, 'MainWindowTitle\s*=\s*"([^"]+)"')
    $mXaml = [regex]::Match($mainXaml, '<ui:FluentWindow[^>]*\bTitle="([^"]+)"', [System.Text.RegularExpressions.RegexOptions]::Singleline)
    if ($mApp.Success -and $mXaml.Success) {
        if ($mApp.Groups[1].Value -ne $mXaml.Groups[1].Value) {
            Add-Violation "SingleInstanceTitle" "App.xaml.cs MainWindowTitle ('$($mApp.Groups[1].Value)') 与 MainWindow.xaml Title ('$($mXaml.Groups[1].Value)') 不一致，将导致双开唤醒失败"
        }
    }
}

# 7. 集成测试类 Dispose 连接池释放检查
foreach ($file in (Get-SourceCsFiles "tests\FinTally.Integration.Tests")) {
    $content = Get-Content -Path $file.FullName -Raw -Encoding UTF8
    if ($content -match ':\s*IDisposable' -and $content -notmatch 'SqliteConnection\.ClearAllPools\s*\(\s*\)') {
        Add-Violation "TestCleanup" "$($file.FullName) 实现 IDisposable 但未调用 SqliteConnection.ClearAllPools()"
    }
}

if ($violations.Count -eq 0) {
    Write-Host "PASS: 全部 7 项静态不变量检查通过，未发现违规项。" -ForegroundColor Green
    exit 0
}
else {
    Write-Host "FAIL: 发现 $($violations.Count) 项违规：" -ForegroundColor Red
    foreach ($v in $violations) {
        Write-Host "  - $v" -ForegroundColor Yellow
    }
    exit 1
}
