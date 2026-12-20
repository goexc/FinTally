param(
    [string]$Configuration = "Release",
    [string]$Runtime = "win-x64",
    [switch]$SkipTests,
    [switch]$SkipInstaller
)

$ErrorActionPreference = "Stop"
$RepoRoot = Split-Path -Parent $PSScriptRoot
$PublishDir = Join-Path $RepoRoot "publish\$Runtime"

Write-Host "=== [1/4] 清理旧发布目录 ===" -ForegroundColor Cyan
if (Test-Path $PublishDir) {
    Remove-Item -Recurse -Force $PublishDir
}

if (-not $SkipTests) {
    Write-Host "=== [2/4] 执行全量单元与集成回归测试 ===" -ForegroundColor Cyan
    dotnet test (Join-Path $RepoRoot "FinTally.sln") --configuration $Configuration --verbosity minimal
    if ($LASTEXITCODE -ne 0) {
        throw "自动化测试失败，已中止打包发布。"
    }
}

Write-Host "=== [3/4] 发布 Windows 64位自包含 ReadyToRun 原生程序 ===" -ForegroundColor Cyan
dotnet publish (Join-Path $RepoRoot "src\FinTally.App\FinTally.App.csproj") `
    --configuration $Configuration `
    --runtime $Runtime `
    --self-contained true `
    -p:PublishReadyToRun=true `
    -p:PublishSingleFile=false `
    -p:DebugType=None `
    -p:DebugSymbols=false `
    --output $PublishDir

if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish 失败。"
}

Write-Host "自包含发布目录已就绪：$PublishDir" -ForegroundColor Green

if (-not $SkipInstaller) {
    Write-Host "=== [4/4] 检查并调用 Inno Setup 打包离线安装程序 ===" -ForegroundColor Cyan
    $iscc = Get-Command "ISCC.exe" -ErrorAction SilentlyContinue
    if (-not $iscc) {
        $defaultPath = "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe"
        if (Test-Path $defaultPath) { $iscc = $defaultPath }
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
}
