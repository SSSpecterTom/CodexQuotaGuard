#Requires -Version 7.2
[CmdletBinding()]
param([switch] $NoRestore)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if (-not $IsWindows -or [Runtime.InteropServices.RuntimeInformation]::ProcessArchitecture -ne 'X64') {
    throw 'Use x64 PowerShell on Windows with the .NET 10 x64 SDK.'
}
$repo = Split-Path -Parent $PSScriptRoot
$project = Join-Path $repo 'src/CodexQuotaGuard/CodexQuotaGuard.csproj'
$solution = Join-Path $repo 'CodexQuotaGuard.slnx'
$version = ([xml](Get-Content -LiteralPath $project -Raw -Encoding utf8)).Project.PropertyGroup.Version
if ($version -notmatch '^\d+\.\d+\.\d+$') { throw 'Invalid package version.' }
$out = Join-Path $repo 'artifacts'
$stage = Join-Path $out ([guid]::NewGuid().ToString('N'))
$app = Join-Path $stage 'app'
New-Item -ItemType Directory -Path $app -Force | Out-Null

function Invoke-DotNetCommand {
    & dotnet @args
    if ($LASTEXITCODE -ne 0) { throw "dotnet failed with code $LASTEXITCODE" }
}

if (-not $NoRestore) {
    Invoke-DotNetCommand restore $solution --configfile (Join-Path $repo 'NuGet.Config')
}
Invoke-DotNetCommand build $solution -c Release --no-restore '-p:ContinuousIntegrationBuild=true'
Invoke-DotNetCommand (Join-Path $repo 'tests/CodexQuotaGuard.Tests/bin/Release/net10.0-windows/CodexQuotaGuard.Tests.dll')
Invoke-DotNetCommand publish $project -c Release --no-restore --no-build --output $app
$exe = Join-Path $app 'CodexQuotaGuard.exe'
& $exe --test | Out-String | Write-Output
if ($LASTEXITCODE -ne 0) { throw 'Process suspend/resume self-test failed.' }
$binaryVersion = (& $exe --version | Out-String).Trim()
if ($LASTEXITCODE -ne 0 -or $binaryVersion -ne $version) { throw 'Incorrect binary version.' }

foreach ($script in @('Install.ps1','Uninstall.ps1')) {
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot $script) -Destination $stage
}
foreach ($file in @('README.md','LICENSE','NOTICE','CHANGELOG.md')) {
    Copy-Item -LiteralPath (Join-Path $repo $file) -Destination $stage
}
$docs = Join-Path $stage 'docs'
New-Item -ItemType Directory -Path $docs | Out-Null
foreach ($file in @('architecture.md','troubleshooting.md')) {
    Copy-Item -LiteralPath (Join-Path $repo "docs/$file") -Destination $docs
}
& (Join-Path $stage 'Install.ps1') -WhatIf
& (Join-Path $stage 'Install.ps1') -Update -WhatIf
& (Join-Path $stage 'Uninstall.ps1') -WhatIf
& (Join-Path $stage 'Uninstall.ps1') -Purge -WhatIf

$expected = 'CodexQuotaGuard.exe','CodexQuotaGuard.dll','CodexQuotaGuard.deps.json','CodexQuotaGuard.runtimeconfig.json'
if (Compare-Object $expected (Get-ChildItem -LiteralPath $app -Force -Name)) { throw 'Unexpected publish output.' }
$name = "CodexQuotaGuard-v$version-win-x64.zip"
$archive = Join-Path $out $name
$temp = Join-Path $out ((Split-Path -Leaf $stage) + '.zip')
[IO.Compression.ZipFile]::CreateFromDirectory($stage, $temp)
[IO.File]::Move($temp, $archive, $true)
$digest = (Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash.ToLowerInvariant()
Set-Content -LiteralPath "$archive.sha256" -Value "$digest  $name" -Encoding ascii
Write-Output "Created $archive"
Write-Output "SHA256 $digest"
