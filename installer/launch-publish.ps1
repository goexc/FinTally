$ErrorActionPreference = "Stop"

try {
    $Host.UI.RawUI.WindowTitle = "FinTally 一键构建与发布工具"
}
catch {
    # 非交互控制台忽略标题设置
}

try {
    [Console]::InputEncoding = [System.Text.Encoding]::UTF8
    [Console]::OutputEncoding = [System.Text.Encoding]::UTF8
}
catch {
    # 重定向流下忽略编码设置
}

$RepoRoot = Split-Path -Parent $PSScriptRoot
$PublishScript = Join-Path $PSScriptRoot "publish.ps1"
$AuditScript = Join-Path $RepoRoot ".agents\skills\fintally-audit-and-testing\scripts\check-invariants.ps1"
$PublishWinDir = Join-Path $RepoRoot "publish\win-x64"
$InstallerDir = Join-Path $RepoRoot "publish\installer"

function Wait-ExitKey {
    Write-Host ""
    try {
        if (-not [Console]::IsInputRedirected) {
            Write-Host "按任意键关闭窗口..." -ForegroundColor DarkGray
            $null = $Host.UI.RawUI.ReadKey("NoEcho,IncludeKeyDown")
            return
        }
    }
    catch {
        # 回退至 Read-Host
    }

    $null = Read-Host "按回车键关闭窗口"
}

function Read-ChoiceLine {
    param([string]$Prompt)
    Write-Host -NoNewline $Prompt -ForegroundColor Cyan
    $line = [Console]::ReadLine()
    if ($null -eq $line) { return "" }
    return $line.Trim().ToUpperInvariant()
}

function Get-NormalizedDirPrefix {
    param([string]$DirPath)
    return ([System.IO.Path]::GetFullPath($DirPath).TrimEnd('\', '/') + '\')
}

function Ensure-NoRunningApp {
    $publishPrefix = Get-NormalizedDirPrefix $PublishWinDir
    $isRetry = $false

    while ($true) {
        $procs = @(Get-Process -Name "FinTally.App" -ErrorAction SilentlyContinue)
        if ($procs.Count -eq 0) {
            if ($isRetry) {
                Write-Host "[检测通过] 目标应用已完全退出，即将继续执行构建..." -ForegroundColor Green
            }
            return $true
        }

        $lockingProcs = @()
        $otherProcs = @()
        foreach ($p in $procs) {
            $pPath = ""
            try { $pPath = $p.Path } catch { }

            if ([string]::IsNullOrWhiteSpace($pPath)) {
                # 无法读取进程路径时按保守策略视为可能占用发布目录
                $lockingProcs += [PSCustomObject]@{ Id = $p.Id; Path = "(路径受系统保护，可能占用当前发布目录)" }
            }
            else {
                $fullExe = [System.IO.Path]::GetFullPath($pPath)
                if ($fullExe.StartsWith($publishPrefix, [System.StringComparison]::OrdinalIgnoreCase)) {
                    $lockingProcs += [PSCustomObject]@{ Id = $p.Id; Path = $fullExe }
                }
                else {
                    $otherProcs += [PSCustomObject]@{ Id = $p.Id; Path = $fullExe }
                }
            }
        }

        if ($lockingProcs.Count -eq 0) {
            if ($otherProcs.Count -gt 0) {
                Write-Host ""
                Write-Host "[提示] 检测到其他目录正在运行 FinTally.App.exe（不占用当前 publish\win-x64，不影响本次构建）：" -ForegroundColor DarkCyan
                foreach ($op in $otherProcs) {
                    Write-Host "  - PID $($op.Id)  $($op.Path)" -ForegroundColor DarkCyan
                }
            }

            if ($isRetry) {
                Write-Host "[检测通过] 当前发布目录的占用已解除，即将继续执行构建..." -ForegroundColor Green
            }
            return $true
        }

        Write-Host ""
        if ($isRetry) {
            Write-Host "[仍被占用] 检测到目标目录下的 FinTally.App.exe 仍在运行，尚未完全退出！" -ForegroundColor Red
        }
        else {
            Write-Host "============================================================" -ForegroundColor Yellow
            Write-Host "[安全提醒] 检测到当前发布目录中的 FinTally 正在运行！" -ForegroundColor Yellow
            Write-Host "============================================================" -ForegroundColor Yellow
        }

        foreach ($lp in $lockingProcs) {
            Write-Host "  - PID $($lp.Id)  $($lp.Path)" -ForegroundColor Yellow
        }

        Write-Host ""
        Write-Host "  为避免覆盖文件失败并保护未保存的财务数据，请先手动执行以下操作：" -ForegroundColor White
        Write-Host "    1. 在 FinTally 中确认当前数据已保存，且无导入/核算/备份任务正在执行；" -ForegroundColor Gray
        Write-Host "    2. 右键任务栏右下角 FinTally 托盘图标，选择「退出 FinTally」" -ForegroundColor Gray
        Write-Host "       （注意：仅点击窗口右上角关闭按钮可能会最小化至托盘，进程不会退出）。" -ForegroundColor DarkGray
        Write-Host ""
        Write-Host "    [1] 已退出，继续构建（将重新检测进程状态）" -ForegroundColor Green
        Write-Host "    [2] 未退出，取消构建（返回主菜单）" -ForegroundColor Yellow
        Write-Host ""

        $ans = Read-ChoiceLine "请输入选项 [1 / 2] 并按回车: "
        if ($ans -eq "1") {
            $isRetry = $true
            continue
        }
        elseif ($ans -eq "2" -or $ans -eq "0") {
            Write-Host ""
            Write-Host "[已取消] 本次构建已取消，正在返回主菜单..." -ForegroundColor Yellow
            Start-Sleep -Milliseconds 900
            return $false
        }
        else {
            Write-Host "[提示] 无效输入「$ans」，请输入 1 或 2。" -ForegroundColor Yellow
            $isRetry = $true
        }
    }
}

$exitCode = 0

while ($true) {
    try {
        if (-not [Console]::IsOutputRedirected) { Clear-Host }
    }
    catch { }

    Write-Host "============================================================" -ForegroundColor Cyan
    Write-Host "             FinTally 一键构建与发布工具" -ForegroundColor White
    Write-Host "============================================================" -ForegroundColor Cyan
    Write-Host ""
    Write-Host "  工作目录: $RepoRoot" -ForegroundColor Gray
    Write-Host "  发布脚本: installer\publish.ps1" -ForegroundColor Gray
    Write-Host ""
    Write-Host "  请选择构建模式：" -ForegroundColor White
    Write-Host "    [1] 完整构建含测试" -ForegroundColor Green -NoNewline
    Write-Host "  — 静态不变量审计 + 全量单元/集成测试 + win-x64 自包含发布" -ForegroundColor Gray
    Write-Host "    [2] 快速构建跳过测试" -ForegroundColor Yellow -NoNewline
    Write-Host " — 跳过耗时测试，直接生成 win-x64 自包含程序（适合快速出包）" -ForegroundColor Gray
    Write-Host "    [0] 退出" -ForegroundColor DarkGray
    Write-Host ""
    Write-Host "============================================================" -ForegroundColor Cyan

    $choice = Read-ChoiceLine "请输入选项编号 [1 / 2 / 0] 并按回车: "
    if ($choice -eq "0" -or $choice -eq "") {
        exit 0
    }

    $isFull = $false
    if ($choice -eq "1") {
        $isFull = $true
        $modeLabel = "完整构建含测试"
    }
    elseif ($choice -eq "2") {
        $isFull = $false
        $modeLabel = "快速构建跳过测试"
    }
    else {
        Write-Host ""
        Write-Host "[提示] 无效选项「$choice」，请输入 1、2 或 0。" -ForegroundColor Yellow
        Start-Sleep -Seconds 1
        continue
    }

    if (-not (Ensure-NoRunningApp)) {
        continue
    }

    Write-Host ""
    Write-Host "------------------------------------------------------------" -ForegroundColor Cyan
    Write-Host "当前模式：$modeLabel" -ForegroundColor White
    Write-Host "------------------------------------------------------------" -ForegroundColor Cyan
    Write-Host ""

    try {
        if ($isFull -and (Test-Path $AuditScript)) {
            Write-Host "=== [前置检查] 执行静态不变量审计 ===" -ForegroundColor Cyan
            & $AuditScript
            if ($LASTEXITCODE -ne 0) {
                throw "静态不变量审计未通过（退出码 $LASTEXITCODE），已中止构建发布。"
            }
            Write-Host ""
        }

        if ($isFull) {
            & $PublishScript
        }
        else {
            & $PublishScript -SkipTests
        }

        if ($LASTEXITCODE -ne 0) {
            throw "publish.ps1 返回非零退出码：$LASTEXITCODE"
        }

        Write-Host ""
        Write-Host "============================================================" -ForegroundColor Green
        Write-Host "[构建成功] 最新应用已发布至：" -ForegroundColor Green
        Write-Host "  $(Join-Path $PublishWinDir 'FinTally.App.exe')" -ForegroundColor White
        if ((Test-Path $InstallerDir) -and @(Get-ChildItem $InstallerDir -Filter *.exe -ErrorAction SilentlyContinue).Count -gt 0) {
            Write-Host "  离线安装包目录：$InstallerDir" -ForegroundColor White
        }
        Write-Host "============================================================" -ForegroundColor Green
        Write-Host ""

        $openChoice = Read-ChoiceLine "是否立即打开发布目录 publish\win-x64？[Y/N] (默认 Y): "
        if ($openChoice -ne "N") {
            Start-Process explorer.exe -ArgumentList $PublishWinDir
        }

        $exitCode = 0
    }
    catch {
        $exitCode = 1
        Write-Host ""
        Write-Host "============================================================" -ForegroundColor Red
        Write-Host "[构建失败] $($_.Exception.Message)" -ForegroundColor Red
        Write-Host "============================================================" -ForegroundColor Red
    }

    Wait-ExitKey
    exit $exitCode
}
