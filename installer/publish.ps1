param(
    [string]$Configuration = "Release",
    [string]$Runtime = "win-x64",
    [switch]$TestLite,
    [switch]$SkipTests,
    [switch]$SkipInstaller
)

$ErrorActionPreference = "Stop"
$RepoRoot = Split-Path -Parent $PSScriptRoot
$PublishDir = if ($TestLite) {
    Join-Path $RepoRoot "publish\$Runtime-test"
} else {
    Join-Path $RepoRoot "publish\$Runtime"
}

Write-Host "=== [1/4] 执行发布前就绪度与静态不变量预检 ===" -ForegroundColor Cyan
$readinessScript = Join-Path $RepoRoot ".agents\skills\fintally-release-packaging\scripts\check-release-readiness.ps1"
if (Test-Path $readinessScript) {
    & powershell -NoProfile -ExecutionPolicy Bypass -File $readinessScript
    if ($LASTEXITCODE -ne 0) {
        throw "发布前就绪度预检失败，已中止打包发布。"
    }
}

$auditScript = Join-Path $RepoRoot ".agents\skills\fintally-audit-and-testing\scripts\check-invariants.ps1"
if (Test-Path $auditScript) {
    & powershell -NoProfile -ExecutionPolicy Bypass -File $auditScript
    if ($LASTEXITCODE -ne 0) {
        throw "静态不变量审计失败，已中止打包发布。"
    }
}

if (-not $SkipTests) {
    Write-Host "=== [2/4] 执行全量单元与集成回归测试 ===" -ForegroundColor Cyan
    dotnet test (Join-Path $RepoRoot "FinTally.sln") --configuration $Configuration --verbosity minimal
    if ($LASTEXITCODE -ne 0) {
        throw "自动化测试失败，已中止打包发布。"
    }
}

Write-Host "=== [2.5/4] 清理旧发布目录 ===" -ForegroundColor Cyan
if (Test-Path $PublishDir) {
    Remove-Item -Recurse -Force $PublishDir
}

$editionLabel = if ($TestLite) { "TestLite（仅展示概览看板/采购开单/物料与价格 + 独立便携账套）" } else { "完整版" }
Write-Host "=== [3/4] 发布 Windows 64位自包含 ReadyToRun 原生程序 [$editionLabel] ===" -ForegroundColor Cyan

# 清理 App 的中间构建配置目录，避免完整版与 TestLite 切换编译符号时残留增量缓存
$appConfigObjDir = Join-Path $RepoRoot "src\FinTally.App\obj\$Configuration"
if (Test-Path $appConfigObjDir) {
    Remove-Item -Recurse -Force $appConfigObjDir
}

$publishArgs = @(
    "publish",
    (Join-Path $RepoRoot "src\FinTally.App\FinTally.App.csproj"),
    "--configuration", $Configuration,
    "--runtime", $Runtime,
    "--self-contained", "true",
    "-p:PublishReadyToRun=true",
    "-p:PublishSingleFile=false",
    "-p:DebugType=None",
    "-p:DebugSymbols=false",
    "--output", $PublishDir
)

if ($TestLite) {
    $publishArgs += "-p:FinTallyEdition=TestLite"
}

& dotnet @publishArgs

if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish 失败。"
}

if ($TestLite) {
    $portableModePath = Join-Path $PublishDir "portable.mode"
    $portableModeContent = @(
        "# FinTally 便携模式标记文件：账套数据、备份与日志独立存放于同级 FinTallyData 目录，不影响本机已有数据。",
        "FinTallyData"
    ) -join "`r`n"
    [System.IO.File]::WriteAllText($portableModePath, $portableModeContent, (New-Object System.Text.UTF8Encoding($false)))
    Write-Host "已写入独立便携账套标记文件：$portableModePath" -ForegroundColor Green
}

Write-Host "自包含发布目录已就绪：$PublishDir" -ForegroundColor Green

if (-not $SkipInstaller -and -not $TestLite) {
    Write-Host "=== [4/4] 检查并调用 Inno Setup 打包离线安装程序 ===" -ForegroundColor Cyan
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

    if ($iscc) {
        $issPath = Join-Path $PSScriptRoot "FinTally.iss"
        & $iscc $issPath
        if ($LASTEXITCODE -ne 0) { throw "Inno Setup 打包失败。" }
        Write-Host "离线安装包生成成功：$(Join-Path $RepoRoot 'publish\installer')" -ForegroundColor Green
    }
    else {
        Write-Warning "未在本机检测到 Inno Setup 6 (ISCC.exe)，已跳过 .exe 安装包生成。可直接运行或分发 $PublishDir 目录。"
    }
} elseif ($TestLite) {
    Write-Host "=== [4/4] TestLite 绿色测试包模式，已跳过 Inno Setup 安装包生成 ===" -ForegroundColor Cyan
}
