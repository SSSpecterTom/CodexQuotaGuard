#Requires -Version 5.1
<#
.SYNOPSIS
    卸载当前用户的 Codex 额度保护。默认保留账号绑定、额度状态及日志。
.EXAMPLE
    .\Uninstall.ps1 -WhatIf
.EXAMPLE
    .\Uninstall.ps1 -Purge
#>
[CmdletBinding(SupportsShouldProcess = $true)]
param([switch] $Purge)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if ($env:OS -ne 'Windows_NT') { throw '仅支持 Windows。' }

$root = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'CodexQuotaGuard'
$exe = Join-Path $root 'CodexQuotaGuard.exe'
$startup = Join-Path ([Environment]::GetFolderPath('Startup')) 'Codex 额度保护.lnk'
$menu = Join-Path ([Environment]::GetFolderPath('Programs')) 'Codex 额度保护.lnk'
$files = @('CodexQuotaGuard.exe', 'CodexQuotaGuard.dll',
           'CodexQuotaGuard.deps.json', 'CodexQuotaGuard.runtimeconfig.json')
$action = '卸载程序和快捷方式，保留本地数据'
if ($Purge) {
    $files += @('quota.json', 'quota.json.new', 'status.txt', 'status.txt.new',
                'events.log', 'events.log.old')
    $action = '卸载程序和快捷方式，删除本程序的本地状态和日志'
}
if (-not $PSCmdlet.ShouldProcess($root, $action)) { return }
if (Get-Process -Name CodexQuotaGuard -ErrorAction SilentlyContinue |
        Where-Object { $_.Path -eq $exe }) {
    throw '请先从系统托盘退出额度保护。退出将解除挂起，请先确认继续运行不会消耗积分。'
}

# Validate the entire removal list first. Never follow a link, enumerate other
# shortcut locations or recursively remove a user directory.
$targets = @()
$shell = New-Object -ComObject WScript.Shell
foreach ($path in @($menu, $startup)) {
    if (-not (Test-Path -LiteralPath $path)) { continue }
    $file = Get-Item -LiteralPath $path -Force
    if ($file.PSIsContainer -or ($file.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw "拒绝操作目录或重解析点。$path"
    }
    $link = $shell.CreateShortcut($path)
    if ($link.TargetPath -eq $exe -and -not $link.Arguments) {
        $targets += $path
    } else {
        Write-Warning "保留不属于本程序的快捷方式。$path"
    }
}
if (Test-Path -LiteralPath $root) {
    $folder = Get-Item -LiteralPath $root -Force
    if (-not $folder.PSIsContainer -or ($folder.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw "安装目录异常，已停止操作。$root"
    }
    foreach ($name in $files) {
        $path = Join-Path $root $name
        if (-not (Test-Path -LiteralPath $path)) { continue }
        $file = Get-Item -LiteralPath $path -Force
        if ($file.PSIsContainer -or ($file.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw "拒绝操作目录或重解析点。$path"
        }
        if ($name -match '\.(dll|exe)$' -and
            [Diagnostics.FileVersionInfo]::GetVersionInfo($path).OriginalFilename -ne 'CodexQuotaGuard.dll') {
            throw "无法确认文件属于本程序。$path"
        }
        $targets += $path
    }
}
foreach ($path in $targets) { Remove-Item -LiteralPath $path }
if (Test-Path -LiteralPath $root -PathType Container) {
    if (Get-ChildItem -LiteralPath $root -Force) {
        Write-Output "已保留本地数据或其他文件。$root"
    } else {
        [IO.Directory]::Delete($root, $false)
    }
}
Write-Output '卸载完成。'
