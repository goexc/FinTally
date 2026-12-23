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

# 1. Domain & Application 零二进制浮点算术检查（含 Convert.ToDouble/ToSingle）
foreach ($dir in @("src\FinTally.Domain", "src\FinTally.Application")) {
    foreach ($file in (Get-SourceCsFiles $dir)) {
        $lines = Get-Content -Path $file.FullName -Encoding UTF8
        for ($i = 0; $i -lt $lines.Count; $i++) {
            $line = $lines[$i]
            $trimmed = $line.Trim()
            if ($trimmed.StartsWith("//") -or $trimmed.StartsWith("///")) { continue }

            if ($line -cmatch '\b(double|float)\b|\bSystem\.(Double|Single)\b|Convert\.To(Double|Single)\b') {
                if ($file.Name -eq "FinanceMath.cs" -and ($line -cmatch 'NormalizeExcelDouble|double\.IsNaN|double\.IsInfinity|double\.IsFinite')) {
                    continue
                }
                Add-Violation "FloatLeak" "$($file.FullName):$($i + 1) 检测到二进制浮点类型: $trimmed"
            }
        }
    }
}

# 2. Math.Round / decimal.Round 必须显式使用 MidpointRounding.AwayFromZero（支持嵌套括号）
$roundRegex = [regex]'(?:Math|decimal|Decimal)\.Round\s*\((?>[^()]+|\((?<d>)|\)(?<-d>))*(?(d)(?!))\)'
foreach ($file in (Get-SourceCsFiles "src")) {
    $content = Get-Content -Path $file.FullName -Raw -Encoding UTF8
    foreach ($m in $roundRegex.Matches($content)) {
        if ($m.Value -notmatch 'MidpointRounding\.AwayFromZero') {
            $lineNo = ($content.Substring(0, $m.Index) -split "`n").Count
            Add-Violation "Rounding" "$($file.FullName):$lineNo Round 调用未显式指定 MidpointRounding.AwayFromZero"
        }
    }
}

# 3. WPF 层禁止裸 fire-and-forget (_ = ...Async)
foreach ($file in (Get-SourceCsFiles "src\FinTally.App")) {
    $lines = Get-Content -Path $file.FullName -Encoding UTF8
    for ($i = 0; $i -lt $lines.Count; $i++) {
        $trimmed = $lines[$i].Trim()
        if ($trimmed.StartsWith("//")) { continue }
        if ($trimmed -match '^_\s*=\s*.*(?:Async\s*\(|Task\.Run\s*\()') {
            Add-Violation "FireAndForget" "$($file.FullName):$($i + 1) 禁止裸 fire-and-forget，请改用 TaskSafeRunner.FireAndForget: $trimmed"
        }
    }
}

# 4. 架构分层依赖检查（Domain / Application / App csproj + App 源码引用）
$domainCsproj = Join-Path $RepoRoot "src\FinTally.Domain\FinTally.Domain.csproj"
if (Test-Path $domainCsproj) {
    $domainXml = Get-Content -Path $domainCsproj -Raw -Encoding UTF8
    if ($domainXml -match '<PackageReference|<ProjectReference') {
        Add-Violation "Layering" "FinTally.Domain.csproj 必须保持零外部包与零项目引用"
    }
}

$appLayerCsproj = Join-Path $RepoRoot "src\FinTally.Application\FinTally.Application.csproj"
if (Test-Path $appLayerCsproj) {
    $appLayerXml = Get-Content -Path $appLayerCsproj -Raw -Encoding UTF8
    if ($appLayerXml -match 'FinTally\.Infrastructure|FinTally\.App|Microsoft\.Data\.Sqlite|Dapper|ClosedXML|MiniExcel') {
        Add-Violation "Layering" "FinTally.Application.csproj 禁止依赖 Infrastructure/App 或数据库/Excel 包"
    }
}

$wpfCsproj = Join-Path $RepoRoot "src\FinTally.App\FinTally.App.csproj"
if (Test-Path $wpfCsproj) {
    $wpfXml = Get-Content -Path $wpfCsproj -Raw -Encoding UTF8
    if ($wpfXml -match 'Microsoft\.Data\.Sqlite|Dapper|ClosedXML|MiniExcel') {
        Add-Violation "Layering" "FinTally.App.csproj 禁止直接引用 SQLite/Dapper/ClosedXML/MiniExcel 包"
    }
}

$forbiddenAppUsings = @("Microsoft.Data.Sqlite", "Dapper", "ClosedXML", "MiniExcelLibs", "DocumentFormat.OpenXml")
foreach ($file in (Get-SourceCsFiles "src\FinTally.App")) {
    $lines = Get-Content -Path $file.FullName -Encoding UTF8
    for ($i = 0; $i -lt $lines.Count; $i++) {
        $trimmed = $lines[$i].Trim()
        foreach ($ns in $forbiddenAppUsings) {
            if ($trimmed -match "^(?:global\s+)?using\s+(?:\w+\s*=\s*)?$([regex]::Escape($ns))\b") {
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
    else {
        Add-Violation "SingleInstanceTitle" "未能同时解析 App.xaml.cs MainWindowTitle 与 MainWindow.xaml Title，请检查窗口标题定义"
    }
}

# 7. 集成测试类 Dispose 连接池释放检查（支持多接口与 IAsyncDisposable）
foreach ($file in (Get-SourceCsFiles "tests\FinTally.Integration.Tests")) {
    $content = Get-Content -Path $file.FullName -Raw -Encoding UTF8
    if ($content -match ':\s*[^{]*\bI(?:Async)?Disposable\b' -and $content -notmatch 'SqliteConnection\.ClearAllPools\s*\(\s*\)') {
        Add-Violation "TestCleanup" "$($file.FullName) 实现 IDisposable/IAsyncDisposable 但未调用 SqliteConnection.ClearAllPools()"
    }
}

# 8. 隐私脱敏禁用词检查（严禁在源码与测试中出现真实客户/供应商与个人姓名）
$bannedTerms = @("日照兴伟", "诸城市盛祥", "诸城市吉昶", "盛祥机械", "吉昶机械", "兴伟橡塑", "曾莉雯", "徐杨")
foreach ($scanDir in @("src", "tests")) {
    foreach ($file in (Get-SourceCsFiles $scanDir)) {
        $lines = Get-Content -Path $file.FullName -Encoding UTF8
        for ($i = 0; $i -lt $lines.Count; $i++) {
            $line = $lines[$i]
            foreach ($term in $bannedTerms) {
                if ($line.Contains($term)) {
                    Add-Violation "Privacy" "$($file.FullName):$($i + 1) 检测到未脱敏真实名称「$term」"
                }
            }
        }
    }
}

# 9. 单例业务 ViewModel 须实现 IRecipient<DatabaseRestoredMessage>
$vmDir = Join-Path $RepoRoot "src\FinTally.App\ViewModels"
$requiredRestoredVms = @(
    "DashboardViewModel",
    "PurchaseManagementViewModel",
    "MaterialManagementViewModel",
    "AccountingCenterViewModel",
    "ReconciliationWorkbenchViewModel",
    "SystemManagementViewModel",
    "MaterialPriceTrendViewModel"
)
foreach ($file in (Get-SourceCsFiles "src\FinTally.App\ViewModels")) {
    $content = Get-Content -Path $file.FullName -Raw -Encoding UTF8
    foreach ($vmName in $requiredRestoredVms) {
        if ($content -match "class\s+$vmName\b(?<base>[^{]*)") {
            if ($Matches['base'] -notmatch 'IRecipient<\s*DatabaseRestoredMessage\s*>') {
                Add-Violation "RestoreSync" "$($file.FullName) 中的 $vmName 未实现 IRecipient<DatabaseRestoredMessage>"
            }
        }
    }
}

if ($violations.Count -eq 0) {
    Write-Host "PASS: 全部 9 项静态不变量检查通过，未发现违规项。" -ForegroundColor Green
    exit 0
}
else {
    Write-Host "FAIL: 发现 $($violations.Count) 项违规：" -ForegroundColor Red
    foreach ($v in $violations) {
        Write-Host "  - $v" -ForegroundColor Yellow
    }
    exit 1
}
