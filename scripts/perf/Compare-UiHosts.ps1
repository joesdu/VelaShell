#requires -Version 7.4
<#
.SYNOPSIS
    Compare two unpackaged Windows VelaShell desktop builds, one process at a time.
.DESCRIPTION
    Use trusted, dedicated build directories on an idle, unlocked, disposable Windows
    account (preferably offline). Both hosts must implement VelaShell's --data-root,
    settings.json import, migration marker and integration switches. Not a sandbox.
    The whole build is staged once per side under artifacts\perf, not timed. Every
    launch gets a new profile. Warm-up pairs are discarded; measured order is AB, BA,
    AB, ... . This is fresh-profile startup, NOT a cold disk/cache benchmark.

    startupMs runs from immediately before Process.Start to the first poll with a
    FirstFrame diagnostic AND a visible, non-minimized, enabled VelaShell main window
    answering WM_NULL. This is a readiness proxy, not a GPU presentation timestamp.
    -WindowOnly drops the diagnostic requirement for BOTH sides for uninstrumented
    hosts; a responsive window alone does not establish that content was rendered.
    Leave windows untouched. CPU and end-of-idle memory are for the UI PID only.
    idleCpuPercent divides CPU time by elapsed time and logical processor count;
    idleCpuPercentOneCore uses just elapsed time (can exceed 100). Median deltas
    are medians of paired differences, not differences of medians. Failures abort
    the comparison. JSON goes to stdout and optionally a NEW .json file in an existing directory.
.EXAMPLE
    pwsh -NoProfile -File .\scripts\perf\Compare-UiHosts.ps1 -BaselineExe .\A\VelaShell.exe -CandidateExe .\B\VelaShell.exe -Repetitions 6 -OutputPath .\comparison.json
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$BaselineExe,
    [Parameter(Mandatory)][string]$CandidateExe,
    [ValidateRange(1, 100)][int]$Repetitions = 6,
    [ValidateRange(0, 10)][int]$WarmupPairs = 1,
    [ValidateRange(0, 300)][int]$SettleSeconds = 5,
    [ValidateRange(1, 600)][int]$IdleSeconds = 10,
    [ValidateRange(1, 600)][int]$StartupTimeoutSeconds = 60,
    [switch]$WindowOnly,
    [string]$OutputPath
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if (-not $IsWindows -or -not [Environment]::UserInteractive) {
    throw 'An interactive Windows desktop is required.'
}

function Assert-IsolatedAccount {
    # --data-root and environment variables do not virtualize Windows known folders
    # (StagedRelaySource.SweepStale) or HKCU (StartupRegistration/UrlProtocolRegistration
    # can REMOVE registrations even with both options off). Never back up/restore these.
    foreach ($folder in 'UserProfile', 'LocalApplicationData') {
        $base = [Environment]::GetFolderPath($folder)
        if (-not $base) { throw "Cannot check Windows known folder: $folder" }
        $leaf = $folder -eq 'UserProfile' ? '.velashell' : 'VelaShell'
        try { $null = [IO.File]::GetAttributes([IO.Path]::Combine($base, $leaf)) }
        catch [IO.FileNotFoundException], [IO.DirectoryNotFoundException] { continue }
        throw 'Existing VelaShell profile detected. Use a clean disposable Windows account instead.'
    }
    foreach ($entry in @{
        'Software\Microsoft\Windows\CurrentVersion\Run' = 'VelaShell'
        'Software\Classes\ssh' = 'VelaShellManaged'
        'Software\Classes\sftp' = 'VelaShellManaged'
    }.GetEnumerator()) {
        $key = [Microsoft.Win32.Registry]::CurrentUser.OpenSubKey($entry.Key)
        if ($null -eq $key) { continue }
        try {
            if ($key.GetValueNames() -contains $entry.Value) {
                throw 'Existing VelaShell registration detected. Use a clean disposable Windows account instead.'
            }
        } finally { $key.Dispose() }
    }
}

function Resolve-DesktopExe([string]$Path) {
    $file = Get-Item -LiteralPath $Path
    if ($file -isnot [IO.FileInfo] -or $file.Name -notmatch '^VelaShell([.-].+)?\.exe$' -or
        $file.BaseName -in 'VelaShell.PluginHost', 'VelaShell.ElevatedPty' -or
        $file.VersionInfo.ProductName -notlike 'VelaShell*' -or $null -eq $file.Directory.Parent) {
        throw "Expected an unpackaged VelaShell desktop executable: $Path"
    }
    if (Test-Path -LiteralPath (Join-Path $file.DirectoryName 'data')) {
        throw 'Use a clean build directory, not a portable installation with a data directory.'
    }
    return $file
}

function Copy-Build([IO.DirectoryInfo]$Source, [string]$Destination) {
    # UpdateApplier takes a lease and sweeps files beside the exe, even without update checks.
    if ($Source.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Linked directory: $Source" }
    $null = [IO.Directory]::CreateDirectory($Destination)
    foreach ($item in $Source.EnumerateFileSystemInfos()) {
        if (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -or $item.Name -like '.velashell*') {
            throw "Refusing links, profiles or update state in a build: $item"
        }
        $target = [IO.Path]::Combine($Destination, $item.Name)
        if ($item -is [IO.DirectoryInfo]) { Copy-Build $item $target }
        else { [IO.File]::Copy($item.FullName, $target) }
    }
}

$settings = [ordered]@{
    general = @{
        launchAtStartup = $false; restoreSessionsOnStartup = $false; restoreLayoutOnStartup = $false
        checkUpdatesOnStartup = $false; autoDownloadUpdates = $false
        confirmBeforeClose = $false; minimizeToTray = $false
    }
    notifications = @{ feedUrl = ''; notifyUpdates = $false; allowPromotions = $false }
    security = @{ registerUrlProtocols = $false; allowExternalLaunch = $false }
    xServer = @{ startOnLaunch = $false; autoStartForX11Forwarding = $false; showTrayIcon = $false }
}
$settingsJson = ConvertTo-Json -InputObject $settings -Depth 4
$switches = [ordered]@{
    VELASHELL_NO_KEYCHAIN = '1'; VELASHELL_DISABLE_PLUGINS = '1'; VELASHELL_DISABLE_PLUGIN_PREWARM = '1'
    VELASHELL_NO_SPLASH = '1'; VELASHELL_LOG_LEVEL = 'Information'
}

function New-LaunchInfo([string]$Exe, [string]$Root) {
    $info = [Diagnostics.ProcessStartInfo]::new($Exe)
    $info.UseShellExecute = $false
    $info.WorkingDirectory = [IO.Path]::GetDirectoryName($Exe)
    $info.ArgumentList.Add('--newwin')
    $info.ArgumentList.Add('--data-root')
    $info.ArgumentList.Add($Root)
    $info.RedirectStandardOutput = $true
    $info.RedirectStandardError = $true

    # Do not inherit credentials, agents, startup hooks, debug or rendering overrides.
    $envMap = $info.Environment
    $envMap.Clear()
    foreach ($name in 'SystemRoot','windir','SystemDrive','ComSpec','OS','PROCESSOR_ARCHITECTURE',
        'NUMBER_OF_PROCESSORS','ProgramData','ProgramFiles','ProgramFiles(x86)','ProgramW6432',
        'DOTNET_ROOT','DOTNET_ROOT_X64','DOTNET_ROOT_ARM64','DOTNET_ROOT_X86') {
        $value = [Environment]::GetEnvironmentVariable($name)
        if ($value) { $envMap[$name] = $value }
    }
    $envMap['PATH'] = "$env:SystemRoot\System32;$env:SystemRoot"
    foreach ($key in $switches.Keys) { $envMap[$key] = $switches[$key] }
    foreach ($name in 'USERPROFILE','APPDATA','LOCALAPPDATA','TEMP') {
        $envMap[$name] = [IO.Directory]::CreateDirectory([IO.Path]::Combine($Root, $name)).FullName
    }
    $envMap['TMP'] = $envMap['TEMP']
    $envMap['HOME'] = $envMap['USERPROFILE']
    $envMap['HOMEDRIVE'] = $envMap['HOME'].Substring(0, 2)
    $envMap['HOMEPATH'] = $envMap['HOME'].Substring(2)

    # VelaShellDataMigration otherwise copies AND deletes legacy LocalAppData before DB open.
    [IO.File]::WriteAllText([IO.Path]::Combine($Root, '.localappdata-migration-complete'), 'perf')
    [IO.File]::WriteAllText([IO.Path]::Combine($Root, 'settings.json'), $settingsJson)
    return $info
}

if (-not ('VelaPerf.WindowProbe' -as [type])) {
    Add-Type -Namespace VelaPerf -Name WindowProbe -MemberDefinition @'
    // PowerShell Add-Type does not run the LibraryImport source generator. Win32 BOOL is 32 bits.
    [DllImport("user32.dll", EntryPoint="IsWindowVisible", ExactSpelling=true, SetLastError=false)]
    private static extern int IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll", EntryPoint="IsIconic", ExactSpelling=true, SetLastError=false)]
    private static extern int IsIconic(IntPtr hwnd);
    [DllImport("user32.dll", EntryPoint="IsWindowEnabled", ExactSpelling=true, SetLastError=false)]
    private static extern int IsWindowEnabled(IntPtr hwnd);
    [DllImport("user32.dll", EntryPoint="SendMessageTimeoutW", ExactSpelling=true, SetLastError=true)]
    private static extern IntPtr SendMessageTimeout(IntPtr hwnd, uint msg, UIntPtr wp, IntPtr lp,
        uint flags, uint timeout, IntPtr result);
    public static bool Ready(IntPtr hwnd) => hwnd != IntPtr.Zero && IsWindowVisible(hwnd) != 0 &&
        IsIconic(hwnd) == 0 && IsWindowEnabled(hwnd) != 0 &&
        // WM_NULL; SMTO_BLOCK | SMTO_ABORTIFHUNG | SMTO_ERRORONEXIT. No input or focus change.
        SendMessageTimeout(hwnd, 0, UIntPtr.Zero, IntPtr.Zero, 0x23, 100, IntPtr.Zero) != IntPtr.Zero;
'@
}

function Test-ReadyWindow([Diagnostics.Process]$Process) {
    $Process.Refresh()
    if ($Process.HasExited) { throw "Desktop exited unexpectedly (code $($Process.ExitCode))." }
    return $Process.MainWindowTitle -like '*VelaShell*' -and [VelaPerf.WindowProbe]::Ready($Process.MainWindowHandle)
}

function Get-FirstFrameMs([string]$Root) {
    # StartupTrace.WriteSummaryOnce writes after Render; read only this launch's own logs.
    $logs = [IO.Path]::Combine($Root, 'logs')
    if (-not [IO.Directory]::Exists($logs)) { return }
    foreach ($file in [IO.Directory]::EnumerateFiles($logs, 'velashell-*.log')) {
        $text = Get-Content -LiteralPath $file -Raw
        if ($text -match '\[Startup\] timeline \(origin=process start\):' -and
            $text -match '(?m)^\s*(\d+\.\d+) ms +\(\+[^)]+\) +FirstFrame\s*$') {
            return [double]::Parse($Matches[1], [cultureinfo]::InvariantCulture)
        }
    }
}

function Measure-Launch([string]$Exe) {
    Assert-IsolatedAccount
    $root = [IO.Path]::Combine($workspace, [guid]::NewGuid().ToString('N'))
    $process = [Diagnostics.Process]::new()
    $started = $false
    try {
        $process.StartInfo = New-LaunchInfo $Exe $root
        $timer = [Diagnostics.Stopwatch]::StartNew()
        $started = $process.Start()
        if (-not $started) { throw 'Could not start a desktop process.' }
        $process.BeginOutputReadLine()
        $process.BeginErrorReadLine()
        $traceMs = $null
        while ($true) {
            if (Test-ReadyWindow $process) {
                if (-not $WindowOnly) { $traceMs = Get-FirstFrameMs $root }
                if ($WindowOnly -or $null -ne $traceMs) { break }
            }
            if ($timer.Elapsed.TotalSeconds -ge $StartupTimeoutSeconds) {
                throw 'Timed out waiting for a visible responsive VelaShell window and the requested frame signal.'
            }
            [Threading.Thread]::Sleep($pollMs)
        }
        $startupMs = $timer.Elapsed.TotalMilliseconds
        if ($startupMs -gt 1000 * $StartupTimeoutSeconds) { throw 'Startup deadline exceeded.' }
        $window = $process.MainWindowHandle
        Start-Sleep -Seconds $SettleSeconds
        if (-not (Test-ReadyWindow $process) -or $window -ne $process.MainWindowHandle) { throw 'Window changed during settling.' }

        $cpuStart = $process.TotalProcessorTime
        $timer.Restart()
        Start-Sleep -Seconds $IdleSeconds
        $process.Refresh()
        $cpuMs = ($process.TotalProcessorTime - $cpuStart).TotalMilliseconds
        $wallMs = $timer.Elapsed.TotalMilliseconds
        $privateBytes = $process.PrivateMemorySize64
        $workingSetBytes = $process.WorkingSet64
        if (-not (Test-ReadyWindow $process) -or $window -ne $process.MainWindowHandle) { throw 'Window changed during idle.' }
        return [ordered]@{
            pid = $process.Id; startupMs = [math]::Round($startupMs, 3); traceFirstFrameMs = $traceMs
            idleWallMs = [math]::Round($wallMs, 3); idleCpuMs = $cpuMs
            idleCpuPercentOneCore = [math]::Round(100 * $cpuMs / $wallMs, 5)
            idleCpuPercent = [math]::Round(100 * $cpuMs / $wallMs / [Environment]::ProcessorCount, 5)
            privateBytes = $privateBytes; workingSetBytes = $workingSetBytes
        }
    } finally {
        try {
            if ($started -and -not $process.HasExited) {
                try { $null = $process.CloseMainWindow() } finally {
                    if (-not $process.WaitForExit(5000)) {
                        Stop-Process -Id $process.Id -Force
                        if (-not $process.WaitForExit(5000)) { throw "Could not stop benchmark PID $($process.Id)." }
                    }
                }
            }
        } finally { $process.Dispose() }
    }
}

function Get-Median([double[]]$Values) {
    [array]::Sort($Values)
    $middle = $Values.Length -shr 1
    if ($Values.Length % 2) { return $Values[$middle] }
    return ($Values[$middle - 1] + $Values[$middle]) / 2
}

$builds = [ordered]@{ baseline = Resolve-DesktopExe $BaselineExe; candidate = Resolve-DesktopExe $CandidateExe }
if ($OutputPath) {
    $OutputPath = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputPath)
    if ([IO.Path]::GetExtension($OutputPath) -ne '.json' -or (Test-Path -LiteralPath $OutputPath) -or
        -not [IO.Directory]::Exists([IO.Path]::GetDirectoryName($OutputPath))) {
        throw 'OutputPath must name a new .json file in an existing directory.'
    }
}
Assert-IsolatedAccount
$pollMs = 20
$workspace = [IO.Path]::GetFullPath("$PSScriptRoot\..\..\artifacts\perf\ui-$([guid]::NewGuid().ToString('N'))")
if ($workspace -notmatch '^[A-Za-z]:\\' -or $workspace.Contains('%')) {
    throw 'Use a local checkout without % in its path: the host expands environment variables in --data-root.'
}
$report = [ordered]@{
    schemaVersion = 1; startedUtc = [datetime]::UtcNow.ToString('o'); os = [Environment]::OSVersion.VersionString
    powershell = $PSVersionTable.PSVersion.ToString(); processorCount = [Environment]::ProcessorCount
    builds = [ordered]@{}; warmupPairs = $WarmupPairs; repetitions = $Repetitions
    settleSeconds = $SettleSeconds; idleSeconds = $IdleSeconds; startupTimeoutSeconds = $StartupTimeoutSeconds
    pollMs = $pollMs; readiness = $WindowOnly ? 'visibleResponsiveWindow' : 'visibleResponsiveWindowAndFirstFrame'
    profile = 'fresh per launch'; settings = $settings; switches = $switches
    pairs = [Collections.Generic.List[object]]::new(); medians = [ordered]@{}
}
$staged = @{}
$metrics = 'startupMs','idleCpuMs','idleCpuPercentOneCore','idleCpuPercent','privateBytes','workingSetBytes'
if (-not $WindowOnly) { $metrics += 'traceFirstFrameMs' }
$null = New-Item -ItemType Directory -Path $workspace
try {
    foreach ($side in $builds.Keys) {
        $exe = $builds[$side]
        if ($workspace.StartsWith($exe.DirectoryName + '\', [StringComparison]::OrdinalIgnoreCase)) {
            throw 'The build directory must not contain the benchmark workspace.'
        }
        $dir = [IO.Path]::Combine($workspace, $side)
        Copy-Build $exe.Directory $dir
        $staged[$side] = [IO.Path]::Combine($dir, $exe.Name)
        $report.builds[$side] = [ordered]@{
            path = $exe.FullName; version = $exe.VersionInfo.ProductVersion
            exeSha256 = (Get-FileHash -LiteralPath $staged[$side] -Algorithm SHA256).Hash
        }
        # A .NET apphost exe can remain identical while its managed entry point changes.
        $assembly = [IO.Path]::ChangeExtension($staged[$side], '.dll')
        if ([IO.File]::Exists($assembly)) {
            $report.builds[$side].entryDllSha256 = (Get-FileHash -LiteralPath $assembly -Algorithm SHA256).Hash
        }
    }
    for ($i = 1 - $WarmupPairs; $i -le $Repetitions; $i++) {
        $order = $i % 2 ? @('baseline','candidate') : @('candidate','baseline')
        $pair = [ordered]@{ repetition = $i; order = $order }
        foreach ($side in $order) {
            Write-Verbose "Pair $i (<=0 warm-up): $side"
            try { $pair[$side] = Measure-Launch $staged[$side] }
            catch { throw "Pair $i, ${side}: $($_.Exception.Message)" }
        }
        if ($i -le 0) { continue }
        $pair.candidateMinusBaseline = [ordered]@{}
        foreach ($metric in $metrics) {
            $pair.candidateMinusBaseline[$metric] = $pair.candidate[$metric] - $pair.baseline[$metric]
        }
        $report.pairs.Add($pair)
    }
    foreach ($side in 'baseline','candidate','candidateMinusBaseline') {
        $report.medians[$side] = [ordered]@{}
        foreach ($metric in $metrics) {
            $report.medians[$side][$metric] = Get-Median ($report.pairs | ForEach-Object { $_[$side][$metric] })
        }
    }
} finally {
    Remove-Item -LiteralPath $workspace -Recurse -Force
}

$json = ConvertTo-Json -InputObject $report -Depth 8
if ($OutputPath) {
    $bytes = [Text.Encoding]::UTF8.GetBytes($json)
    $stream = [IO.File]::Open($OutputPath, 'CreateNew', 'Write', 'None')
    try { $stream.Write($bytes, 0, $bytes.Length) } finally { $stream.Dispose() }
}
$json
