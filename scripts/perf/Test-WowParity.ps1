#requires -Version 7.4
<#
.SYNOPSIS
    Compare VelaShell 2.0.7 and the current WowUI tree in separate test processes.
.DESCRIPTION
    Run on Windows with Vulkan and git tag 2.0.7 available. -Headless skips GPU
    presentation and PNG comparison. A fresh folder in artifacts is used for each
    run. No branch switch, connections, desktop registration or real credentials.
    Timings are headless UI work, not end-to-end FPS. Avalonia renders Skia frames;
    WowUI builds draw commands. The PNG check separately verifies GPU presentation
    and replays only the application's own DisplayList on an offscreen surface.
#>
[CmdletBinding()]
param([ValidateRange(1, 20)][int]$Pairs = 3, [switch]$Headless)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if (!$Headless -and (!$IsWindows -or ![Environment]::UserInteractive)) {
    throw 'Run on an interactive Windows desktop, or pass -Headless.'
}
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$run = [IO.Directory]::CreateDirectory((Join-Path $repo "artifacts\wow-parity-$([guid]::NewGuid().ToString('N'))")).FullName
$source = [IO.Directory]::CreateDirectory((Join-Path $run 'source')).FullName
$archive = Join-Path $run 'source.tar'
$tests = 'tests\VelaShell.Tests\VelaShell.Tests.csproj'
$projects = @{ native = (Join-Path $repo $tests); reference = (Join-Path $source $tests) }
$keys = 'VELASHELL_PARITY_DIR','VELASHELL_PARITY_PERF','VELASHELL_PARITY_REFERENCE','VELASHELL_DEV_APP_DIR'
$prior = @{}
foreach ($key in $keys) {
    $prior[$key] = [Environment]::GetEnvironmentVariable($key)
    [Environment]::SetEnvironmentVariable($key, $null)
}
function Run-Test([string]$Project, [string]$Method) {
    dotnet test $Project -c Debug --no-build --nologo --filter "FullyQualifiedName~$Method" --verbosity quiet
}
Push-Location $repo
try {
    Write-Host "Artifacts: $run"
    git --no-pager archive --format=tar "--output=$archive" 2.0.7 -- src plugins tests Directory.Build.props Directory.Build.targets .editorconfig nuget.config VelaShell.slnx mascot
    tar -xf $archive -C $source
    Copy-Item (Join-Path $PSScriptRoot 'reference\WowParityReferenceTests.cs') (Join-Path $source 'tests\VelaShell.Tests\Views')
    foreach ($side in 'reference','native') {
        dotnet build $projects[$side] -c Debug --nologo -v:q -warnaserror
    }
    if (!$Headless) {
        $env:VELASHELL_PARITY_DIR = Join-Path $run 'reference'
        Run-Test $projects.reference 'WowParityReferenceTests.CaptureReferenceFrames'
        $env:VELASHELL_PARITY_REFERENCE = $env:VELASHELL_PARITY_DIR
        $env:VELASHELL_PARITY_DIR = Join-Path $run 'native'
        Run-Test $projects.native 'WowParityCaptureTests.CaptureNativeFrames'
        $diffs = Get-ChildItem $env:VELASHELL_PARITY_DIR -Filter '*.diff.json'
        if (@($diffs).Count -ne 6) { throw 'Expected six image pairs.' }
        $diffs | ForEach-Object { Get-Content $_.FullName -Raw | ConvertFrom-Json } |
            Format-Table scene,changed,changedPercent,over16,meanAbsoluteChannelError
    }
    $rows = [Collections.Generic.List[object]]::new()
    foreach ($i in 1..$Pairs) {
        $order = if ($i % 2) { 'reference','native' } else { 'native','reference' }
        foreach ($side in $order) {
            $env:VELASHELL_PARITY_PERF = Join-Path $run "$side-$i.json"
            Run-Test $projects[$side] 'MeasureHeadlessParity'
            $r = Get-Content -LiteralPath $env:VELASHELL_PARITY_PERF -Raw | ConvertFrom-Json
            $t = $r.terminalFrames
            $rows.Add([pscustomobject]@{
                Host=$r.host; Run=$i; Grid="$($r.columns)x$($r.rows)"; MountMs=$r.firstMount.wallMs.p50
                MainP50Ms=$r.mainFrames.wallMs.p50; TerminalP50Ms=$t.wallMs.p50; TerminalP95Ms=$t.wallMs.p95
                WorkingSetMiB=$t.memoryAfter.workingSetBytes/1MB; PrivateMiB=$t.memoryAfter.privateBytes/1MB
                ManagedMiB=$t.memoryAfter.managedHeapBytes/1MB; UiKiBPerFrame=$t.uiBytesPerFrame/1KB
            })
        }
    }
    $rows | ConvertTo-Json | Set-Content (Join-Path $run 'benchmark.json') -Encoding utf8
    $rows | Format-Table -AutoSize
    if (@($rows.Grid | Sort-Object -Unique).Count -ne 1) { throw 'Terminal dimensions differ; timings cannot be compared.' }
}
finally {
    Pop-Location
    foreach ($key in $keys) { [Environment]::SetEnvironmentVariable($key, $prior[$key]) }
    if (Test-Path -LiteralPath $archive) { Remove-Item -LiteralPath $archive }
    Remove-Item -LiteralPath $source -Recurse -Force
}
