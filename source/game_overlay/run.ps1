param(
    [ValidateSet('Plan', 'Build', 'Verify', 'Launch')]
    [string]$Action = 'Plan',
    [string]$OutputPath = 'work/game-overlay',
    [ValidateRange(0, 2147483647)]
    [int]$RenderProcessId = 0
)

$ErrorActionPreference = 'Stop'
$project = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
if ([IO.Path]::IsPathRooted($OutputPath)) { throw 'OutputPath must be project-relative.' }
$work = [IO.Path]::GetFullPath((Join-Path $project $OutputPath))
$prefix = (Join-Path $project 'work') + [IO.Path]::DirectorySeparatorChar
if (-not $work.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)) {
    throw 'OutputPath must stay inside project work/.'
}

$compiler = Join-Path $env:WINDIR 'Microsoft.NET/Framework64/v4.0.30319/csc.exe'
$app = Join-Path $work 'GamePerformanceOverlay.exe'
$presentMon = Join-Path $work 'PresentMon-2.6.0-x64.exe'
$presentMonHash = 'B2A706BC6AD475749E3B7E3409263AA1E6906D45BDCF993F6DBC0F660188F1AF'
$presentMonUrl = 'https://github.com/GameTechDev/PresentMon/releases/download/v2.6.0/PresentMon-2.6.0-x64.exe'
$license = Join-Path $work 'PresentMon-LICENSE.txt'
$licenseUrl = 'https://raw.githubusercontent.com/GameTechDev/PresentMon/v2.6.0/LICENSE.txt'
$log = Join-Path $work ("{0}-{1}.log" -f $Action.ToLowerInvariant(), (Get-Date -Format 'yyyyMMdd-HHmmss-fff'))
$build = @('/nologo', '/target:winexe', '/platform:x64', '/optimize+', '/warnaserror+',
    '/r:System.Windows.Forms.dll', '/r:System.Drawing.dll', "/out:$app",
    ('/win32icon:' + (Join-Path $PSScriptRoot 'overlay.ico')),
    (Join-Path $PSScriptRoot 'Overlay.cs'),
    (Join-Path $PSScriptRoot 'Metrics.cs'),
    (Join-Path $PSScriptRoot 'DesktopFrames.cs'),
    (Join-Path $PSScriptRoot 'Frames.cs'))

Write-Output "Working directory: $project"
Write-Output "Output: $work"
Write-Output "Log: $log"
if ($Action -in 'Build', 'Plan') {
    Write-Output "Dependency: $presentMonUrl -> $presentMon (SHA-256 $presentMonHash)"
    Write-Output "License: $licenseUrl -> $license"
    Write-Output "Build: $compiler $($build -join ' ')"
}
if ($Action -in 'Verify', 'Plan') { Write-Output "Verify: $app --verify `"$log`" $RenderProcessId" }
if ($Action -in 'Launch', 'Plan') { Write-Output "Launch: $app" }
if ($Action -eq 'Plan') { exit 0 }

$temp = Join-Path $work 'tmp'
New-Item -ItemType Directory -Path $work, $temp -Force | Out-Null
$previousTemp, $previousTmp = $env:TEMP, $env:TMP
$env:TEMP = $env:TMP = $temp
Push-Location -LiteralPath $project
try {
    $before = @(git status --porcelain --untracked-files=all -- . ':(exclude)work')
    if ($Action -eq 'Build') {
        if (-not (Test-Path -LiteralPath $presentMon)) {
            Invoke-WebRequest -Uri $presentMonUrl -OutFile $presentMon
        }
        if ((Get-FileHash -LiteralPath $presentMon -Algorithm SHA256).Hash -ne $presentMonHash) {
            throw "PresentMon SHA-256 mismatch at $presentMon."
        }
        if (-not (Test-Path -LiteralPath $license)) {
            Invoke-WebRequest -Uri $licenseUrl -OutFile $license
        }
        & $compiler @build *> $log
        $result = $LASTEXITCODE
    } else {
        $arguments = if ($Action -eq 'Verify') { @('--verify', ('"' + $log + '"'), "$RenderProcessId") } else { @() }
        $start = @{ FilePath = $app; WorkingDirectory = $work; PassThru = $true }
        if ($arguments.Count) { $start.ArgumentList = $arguments }
        if ($Action -eq 'Verify') { $start.WindowStyle = 'Hidden' }
        $process = Start-Process @start
        if ($Action -eq 'Launch') { Write-Output "Process ID: $($process.Id)" }
        $process.WaitForExit()
        $result = $process.ExitCode
        if ($Action -eq 'Launch') { Set-Content -LiteralPath $log -Value "Exit status: $result" }
    }
    if (Test-Path -LiteralPath $log) { Get-Content -LiteralPath $log -Encoding utf8 }
    Write-Output "Exit status: $result"
    $after = @(git status --porcelain --untracked-files=all -- . ':(exclude)work')
    $unexpected = @($after | Where-Object { $_ -notin $before })
    if ($unexpected.Count) {
        Write-Warning "New Git status entries outside work/: $($unexpected -join ', ')"
    }
} finally {
    Pop-Location
    $env:TEMP, $env:TMP = $previousTemp, $previousTmp
}
exit $result
