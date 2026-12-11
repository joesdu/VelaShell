#requires -Version 7.0
<#
.SYNOPSIS
    Builds and tests unreleased plugin-worker SDK contracts from source, without publishing an SDK.
.DESCRIPTION
    Copies the host and SDK checkouts into artifacts/worker-source-tests/<random>/ and, only in those copies,
    replaces VelaShell.PluginSdk / .Testing package references with project references. Nothing is packed,
    no NuGet source is added and the real checkouts are untouched. Use -PrepareOnly to open the copied
    VelaShell.slnx in an IDE (F5) instead of running tests. The copies are not release artifacts.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$SdkSourceRoot,
    [string]$Filter = 'FullyQualifiedName~PluginWorker|FullyQualifiedName~AiMcpWorker|FullyQualifiedName~McpEndpointTests',
    [switch]$PrepareOnly
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$hostRoot = Split-Path $PSScriptRoot -Parent
$sdkRoot = (Resolve-Path $SdkSourceRoot).Path
if (-not (Test-Path (Join-Path $sdkRoot 'src/VelaShell.PluginSdk/VelaShell.PluginSdk.csproj'))) {
    throw 'SdkSourceRoot must be a velashell-plugin-sdk source checkout.'
}
$workspace = Join-Path $hostRoot ('artifacts/worker-source-tests/' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $workspace -Force | Out-Null

function Copy-SourceTree([string]$Source, [string]$Destination) {
    $paths = & git -C $Source -c core.quotepath=false ls-files --cached --others --exclude-standard
    if ($LASTEXITCODE -ne 0) { throw "Cannot enumerate source checkout: $Source" }
    foreach ($relative in $paths) {
        $file = Join-Path $Source $relative
        if (-not (Test-Path -LiteralPath $file -PathType Leaf)) { continue }
        if ((Get-Item -LiteralPath $file).Attributes -band [IO.FileAttributes]::ReparsePoint) {
            throw "Source links are not supported: $relative"
        }
        $target = Join-Path $Destination $relative
        New-Item -ItemType Directory -Path (Split-Path $target -Parent) -Force | Out-Null
        Copy-Item -LiteralPath $file -Destination $target
    }
}

$testHost = Join-Path $workspace 'VelaShell'
$testSdk = Join-Path $workspace 'velashell-plugin-sdk'
Copy-SourceTree $hostRoot $testHost
Copy-SourceTree $sdkRoot $testSdk
$references = @{
    'VelaShell.PluginSdk' = Join-Path $testSdk 'src/VelaShell.PluginSdk/VelaShell.PluginSdk.csproj'
    'VelaShell.PluginSdk.Testing' = Join-Path $testSdk 'src/VelaShell.PluginSdk.Testing/VelaShell.PluginSdk.Testing.csproj'
}
foreach ($project in Get-ChildItem $testHost -Filter '*.csproj' -Recurse) {
    $xml = [xml]::new()
    $xml.PreserveWhitespace = $true
    $xml.Load($project.FullName)
    $changed = $false
    foreach ($package in @($xml.SelectNodes('//PackageReference'))) {
        $name = $package.GetAttribute('Include')
        if (-not $references.ContainsKey($name)) { continue }
        $replacement = $xml.CreateElement('ProjectReference')
        $replacement.SetAttribute('Include', [IO.Path]::GetRelativePath($project.DirectoryName, $references[$name]))
        # Plugins compile against the SDK but must not ship it (the host owns the shared contract assembly).
        $excluded = $package.GetAttribute('ExcludeAssets')
        if ($excluded -match '(^|;)\s*(runtime|all)\s*(;|$)') { $replacement.SetAttribute('Private', 'false') }
        $package.ParentNode.ReplaceChild($replacement, $package) | Out-Null
        $changed = $true
    }
    if ($changed) { $xml.Save($project.FullName) }
}
Write-Host "Isolated source-test workspace: $workspace"
Write-Host 'Only copied projects use SDK source references. No packages are packed or installed.'
if ($PrepareOnly) { return }
foreach ($project in @(
    'tests/VelaShell.Infrastructure.Tests/VelaShell.Infrastructure.Tests.csproj',
    'tests/VelaShell.Plugin.Ai.Tests/VelaShell.Plugin.Ai.Tests.csproj'
)) {
    $results = Join-Path $workspace ('TestResults/' + [IO.Path]::GetFileNameWithoutExtension($project))
    & dotnet test (Join-Path $testHost $project) -c Debug --filter $Filter --logger 'trx;LogFileName=worker-source-tests.trx' --results-directory $results
    if ($LASTEXITCODE -ne 0) { throw "Worker source tests failed: $project. Workspace retained at $workspace" }
    $report = [xml]::new()
    $report.Load((Join-Path $results 'worker-source-tests.trx'))
    $counts = $report.SelectSingleNode("//*[local-name()='Counters']")
    if ($null -eq $counts -or [int]$counts.executed -eq 0) {
        throw "No tests executed for $project. Check -Filter; workspace retained at $workspace"
    }
}
Write-Host "Worker source tests passed. Results and build outputs retained at $workspace"
