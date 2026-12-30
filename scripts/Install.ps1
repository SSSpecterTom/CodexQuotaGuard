#Requires -Version 5.1
<#
.SYNOPSIS
    从已解压的发布包安装或更新当前用户的 Codex 额度保护。
.EXAMPLE
    .\Install.ps1 -WhatIf
.EXAMPLE
    .\Install.ps1 -Update
#>
[CmdletBinding(SupportsShouldProcess = $true)]
param([switch] $Update)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if ($env:OS -ne 'Windows_NT' -or [Environment]::OSVersion.Version.Build -lt 22000 -or
    -not [Environment]::Is64BitOperatingSystem -or $env:PROCESSOR_ARCHITECTURE -ne 'AMD64') {
    throw '需要 Windows 11 x64。'
}

$root = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'CodexQuotaGuard'
$source = Join-Path $PSScriptRoot 'app'
$exe = Join-Path $root 'CodexQuotaGuard.exe'
$state = Join-Path $root 'quota.json'
$startup = Join-Path ([Environment]::GetFolderPath('Startup')) 'Codex 额度保护.lnk'
$menu = Join-Path ([Environment]::GetFolderPath('Programs')) 'Codex 额度保护.lnk'
$payload = @('CodexQuotaGuard.dll', 'CodexQuotaGuard.deps.json',
             'CodexQuotaGuard.runtimeconfig.json', 'CodexQuotaGuard.exe')
$dataFiles = @('quota.json', 'quota.json.new', 'status.txt', 'status.txt.new',
               'events.log', 'events.log.old')
$action = if ($Update) { '更新程序并保留用户数据' } else { '安装程序并启用登录自启' }
if (-not $PSCmdlet.ShouldProcess($root, "$action，检查额度并启动托盘保护")) { return }

function Assert-GuardPath {
    param([string] $Path, [bool] $Directory = $false)
    $item = Get-Item -LiteralPath $Path -Force
    if ($item.PSIsContainer -ne $Directory -or
        ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw "意外的文件类型或重解析点，已停止操作。$Path"
    }
}

if (Get-Process -Name CodexQuotaGuard -ErrorAction SilentlyContinue |
        Where-Object { $_.Path -eq $exe }) {
    throw '请先从系统托盘退出额度保护。退出将解除挂起，请先确认继续运行不会消耗积分。'
}
if (-not (Test-Path -LiteralPath $source -PathType Container)) {
    throw '未找到 app 目录。请下载并完整解压 Releases 中的 Windows 发布包。'
}
Assert-GuardPath $source $true
foreach ($name in $payload) { Assert-GuardPath (Join-Path $source $name) }
if (Test-Path -LiteralPath $root) {
    Assert-GuardPath $root $true
    foreach ($file in Get-ChildItem -LiteralPath $root -Force) {
        if ($file.Name -notin ($payload + $dataFiles)) {
            throw "安装目录中有未知文件，请先检查。$($file.FullName)"
        }
        Assert-GuardPath $file.FullName
    }
}

$installed = Test-Path -LiteralPath $exe -PathType Leaf
if ($installed -and -not $Update) { throw '已安装。请退出托盘程序后使用 -Update 更新。' }
if ($Update -and -not $installed) { throw '未找到原安装。全新安装请省略 -Update。' }
foreach ($name in $payload) {
    $existing = Join-Path $root $name
    if ((Test-Path -LiteralPath $existing) -ne $installed) {
        throw "安装文件不完整，请先检查。$existing"
    }
    if ($installed -and $name -match '\.(dll|exe)$' -and
        [Diagnostics.FileVersionInfo]::GetVersionInfo($existing).OriginalFilename -ne 'CodexQuotaGuard.dll') {
        throw "无法确认原文件属于本程序。$existing"
    }
}

$shell = New-Object -ComObject WScript.Shell
$missingLinks = @()
foreach ($path in @($menu, $startup)) {
    if (Test-Path -LiteralPath $path) {
        Assert-GuardPath $path
        $link = $shell.CreateShortcut($path)
        if ($link.TargetPath -ne $exe -or $link.Arguments) {
            throw "存在其他快捷方式，拒绝覆盖。$path"
        }
    } elseif (-not ($Update -and $path -eq $startup)) {
        # Preserve an explicit opt-out of login startup during upgrades.
        $missingLinks += $path
    }
}

# Verify the incoming version before replacing an existing executable. --probe
# never overwrites the locally saved account binding or pending quota lock.
$mode = if (Test-Path -LiteralPath $state) { '--probe' } else { '--enroll' }
$check = Start-Process -FilePath (Join-Path $source 'CodexQuotaGuard.exe') -ArgumentList $mode -WorkingDirectory $source -PassThru -WindowStyle Hidden -Wait
if ($check.ExitCode -ne 0 -or -not (Test-Path -LiteralPath $state -PathType Leaf)) {
    throw "预检失败（$($check.ExitCode)）。请确认已安装 .NET 10 桌面运行时和 Codex CLI，已打开桌面端并登录支持的 Pro 账户。"
}
Assert-GuardPath $root $true
Assert-GuardPath $state

# Stage each verified file on the same volume. File.Replace keeps a backup
# until every binary and shortcut is in place. Never remove an entire tree.
$nonce = [Guid]::NewGuid().ToString('N')
$staged = @()
$changed = @()
$newLinks = @()
try {
    foreach ($name in $payload) {
        $from = Join-Path $source $name
        $to = Join-Path $root $name
        $temp = "$to.$nonce.tmp"
        [IO.File]::Copy($from, $temp, $false)
        $staged += $temp
        if ((Get-FileHash -LiteralPath $from).Hash -ne (Get-FileHash -LiteralPath $temp).Hash) {
            throw "复制校验失败。$name"
        }
    }
    foreach ($name in $payload) {
        $to = Join-Path $root $name
        if ($installed) { [IO.File]::Replace("$to.$nonce.tmp", $to, "$to.$nonce.bak") }
        else { [IO.File]::Move("$to.$nonce.tmp", $to) }
        $changed += $to
    }
    foreach ($path in $missingLinks) {
        if (Test-Path -LiteralPath $path) { throw "快捷方式已存在。$path" }
        $link = $shell.CreateShortcut($path)
        $link.TargetPath = $exe
        $link.WorkingDirectory = $root
        $link.Description = 'Codex 额度保护'
        $link.Save()
        $newLinks += $path
        if ($shell.CreateShortcut($path).TargetPath -ne $exe) { throw "快捷方式验证失败。$path" }
    }
} catch {
    foreach ($path in $newLinks) { Remove-Item -LiteralPath $path -ErrorAction Continue }
    foreach ($to in $changed) {
        if ($installed) { [IO.File]::Replace("$to.$nonce.bak", $to, [System.Management.Automation.Language.NullString]::Value) }
        else { Remove-Item -LiteralPath $to -ErrorAction Continue }
    }
    throw
} finally {
    foreach ($temp in $staged) {
        if (Test-Path -LiteralPath $temp) { Remove-Item -LiteralPath $temp }
    }
}
if ($installed) {
    foreach ($to in $changed) { Remove-Item -LiteralPath "$to.$nonce.bak" }
}
$guard = Start-Process -FilePath $exe -WorkingDirectory $root -WindowStyle Hidden -PassThru
if ($guard.WaitForExit(2000)) { throw "程序已安装但未持续运行，请检查托盘及 $root 下的日志。" }
Write-Output "已启动。请在系统托盘或开始菜单中打开「Codex 额度保护」。安装目录为 $root"
