#Requires -RunAsAdministrator

[CmdletBinding()]
param(
    [string]$SourceDir,
    [string]$InstallDir = (Join-Path -Path $env:ProgramFiles -ChildPath 'DaemonSleeper')
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$ServiceName = 'DaemonSleeper'
$ServiceDisplayName = 'DaemonSleeper'
$ServiceDescription = 'Sleeps idle background services and helper processes for desktop suites and game launchers on demand.'
$RunRegistryPath = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Run'
$RunValueName = 'DaemonSleeper'
$StartMenuShortcutPath = Join-Path -Path $env:ProgramData -ChildPath 'Microsoft\Windows\Start Menu\Programs\DaemonSleeper.lnk'

function Invoke-NativeCommand {
    param(
        [Parameter(Mandatory = $true)][string]$FilePath,
        [Parameter(Mandatory = $true)][string]$Arguments
    )

    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $FilePath
    $psi.Arguments = $Arguments
    $psi.UseShellExecute = $false
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.CreateNoWindow = $true

    $proc = New-Object System.Diagnostics.Process
    $proc.StartInfo = $psi
    try {
        $null = $proc.Start()
        $stdoutTask = $proc.StandardOutput.ReadToEndAsync()
        $stderrTask = $proc.StandardError.ReadToEndAsync()
        $proc.WaitForExit()

        return [PSCustomObject]@{
            ExitCode = $proc.ExitCode
            StdOut   = $stdoutTask.GetAwaiter().GetResult().Trim()
            StdErr   = $stderrTask.GetAwaiter().GetResult().Trim()
        }
    }
    finally {
        $proc.Dispose()
    }
}

function Resolve-ReleaseSources {
    param([string]$ExplicitSourceDir)

    if (-not [string]::IsNullOrWhiteSpace($ExplicitSourceDir)) {
        $baseDir = [System.IO.Path]::GetFullPath($ExplicitSourceDir)
        $svc = Join-Path -Path $baseDir -ChildPath 'DaemonSleeper.Service.exe'
        $tray = Join-Path -Path $baseDir -ChildPath 'DaemonSleeper.Tray.exe'
        $ui = Join-Path -Path $baseDir -ChildPath 'DaemonSleeper.UI.exe'
        $profiles = Join-Path -Path $baseDir -ChildPath 'profiles'

        $missing = @()
        if (-not (Test-Path -LiteralPath $svc -PathType Leaf)) { $missing += $svc }
        if (-not (Test-Path -LiteralPath $tray -PathType Leaf)) { $missing += $tray }
        if (-not (Test-Path -LiteralPath $ui -PathType Leaf)) { $missing += $ui }
        if (-not (Test-Path -LiteralPath $profiles -PathType Container)) { $missing += $profiles }
        if ($missing.Count -gt 0) {
            throw ("Required release files not found under -SourceDir '{0}': {1}" -f $baseDir, ($missing -join ', '))
        }

        return [PSCustomObject]@{
            ServiceExe  = $svc
            TrayExe     = $tray
            UiExe       = $ui
            ProfilesDir = $profiles
        }
    }

    # 1. Flat release zip layout: binaries and profiles\ sit beside install.ps1
    $flatSvc = Join-Path -Path $PSScriptRoot -ChildPath 'DaemonSleeper.Service.exe'
    $flatTray = Join-Path -Path $PSScriptRoot -ChildPath 'DaemonSleeper.Tray.exe'
    $flatUi = Join-Path -Path $PSScriptRoot -ChildPath 'DaemonSleeper.UI.exe'
    $flatProfiles = Join-Path -Path $PSScriptRoot -ChildPath 'profiles'
    if ((Test-Path -LiteralPath $flatSvc -PathType Leaf) -and
        (Test-Path -LiteralPath $flatTray -PathType Leaf) -and
        (Test-Path -LiteralPath $flatUi -PathType Leaf) -and
        (Test-Path -LiteralPath $flatProfiles -PathType Container)) {
        return [PSCustomObject]@{
            ServiceExe  = $flatSvc
            TrayExe     = $flatTray
            UiExe       = $flatUi
            ProfilesDir = $flatProfiles
        }
    }

    # 2. Repo publish output fallback (when running directly from scripts\ in a source checkout)
    $repoRoot = Split-Path -Path $PSScriptRoot -Parent
    if (-not [string]::IsNullOrWhiteSpace($repoRoot)) {
        $repoSvcDir = Join-Path -Path $repoRoot -ChildPath 'src\DaemonSleeper.Service\bin\Release\net10.0-windows\win-x64\publish'
        $repoTrayDir = Join-Path -Path $repoRoot -ChildPath 'src\DaemonSleeper.Tray\bin\Release\net10.0-windows\win-x64\publish'
        $repoUiDir = Join-Path -Path $repoRoot -ChildPath 'src\DaemonSleeper.UI\bin\Release\net10.0-windows\win-x64\publish'
        $repoSvc = Join-Path -Path $repoSvcDir -ChildPath 'DaemonSleeper.Service.exe'
        $repoTray = Join-Path -Path $repoTrayDir -ChildPath 'DaemonSleeper.Tray.exe'
        $repoUi = Join-Path -Path $repoUiDir -ChildPath 'DaemonSleeper.UI.exe'
        $repoProfiles = Join-Path -Path $repoSvcDir -ChildPath 'profiles'
        if (-not (Test-Path -LiteralPath $repoProfiles -PathType Container)) {
            $repoProfiles = Join-Path -Path $repoRoot -ChildPath 'src\DaemonSleeper.Service\profiles'
        }

        if ((Test-Path -LiteralPath $repoSvc -PathType Leaf) -and
            (Test-Path -LiteralPath $repoTray -PathType Leaf) -and
            (Test-Path -LiteralPath $repoUi -PathType Leaf) -and
            (Test-Path -LiteralPath $repoProfiles -PathType Container)) {
            return [PSCustomObject]@{
                ServiceExe  = $repoSvc
                TrayExe     = $repoTray
                UiExe       = $repoUi
                ProfilesDir = $repoProfiles
            }
        }
    }

    throw ("Could not locate DaemonSleeper.Service.exe, DaemonSleeper.Tray.exe, DaemonSleeper.UI.exe, and profiles\ in '{0}' or repository publish folders. Extract the release zip or run Release win-x64 publish for all three projects first, or pass -SourceDir." -f $PSScriptRoot)
}

function Stop-ProcessAndWait {
    param(
        [Parameter(Mandatory = $true)][string]$ProcessName,
        [int]$TimeoutSeconds = 15
    )

    $procs = @(Get-Process -Name $ProcessName -ErrorAction SilentlyContinue)
    if ($procs.Count -eq 0) {
        return
    }

    Write-Host ("Stopping running '{0}' process(es)..." -f $ProcessName)
    foreach ($p in $procs) {
        try {
            if ($p.MainWindowHandle -ne [IntPtr]::Zero) {
                $null = $p.CloseMainWindow()
            }
        }
        catch {
            # Process may have already exited.
        }
    }

    $graceDeadline = [DateTime]::UtcNow.AddSeconds(2)
    while ([DateTime]::UtcNow -lt $graceDeadline) {
        if (@(Get-Process -Name $ProcessName -ErrorAction SilentlyContinue).Count -eq 0) {
            return
        }
        Start-Sleep -Milliseconds 200
    }

    foreach ($p in @(Get-Process -Name $ProcessName -ErrorAction SilentlyContinue)) {
        try {
            Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue
        }
        catch {
            # Ignore races with already-exited processes.
        }
    }

    $deadline = [DateTime]::UtcNow.AddSeconds($TimeoutSeconds)
    while ([DateTime]::UtcNow -lt $deadline) {
        if (@(Get-Process -Name $ProcessName -ErrorAction SilentlyContinue).Count -eq 0) {
            return
        }
        Start-Sleep -Milliseconds 250
    }

    throw ("Timed out waiting for '{0}' process(es) to exit." -f $ProcessName)
}

function Stop-ExistingServiceAndWait {
    param(
        [Parameter(Mandatory = $true)][string]$Name,
        [int]$TimeoutSeconds = 20
    )

    $existing = Get-Service -Name $Name -ErrorAction SilentlyContinue
    if ($null -eq $existing) {
        return $false
    }

    if ($existing.Status -ne [System.ServiceProcess.ServiceControllerStatus]::Stopped) {
        Write-Host ("Stopping existing '{0}' Windows service..." -f $Name)
        Stop-Service -Name $Name -Force -ErrorAction Stop

        $deadline = [DateTime]::UtcNow.AddSeconds($TimeoutSeconds)
        while ([DateTime]::UtcNow -lt $deadline) {
            $svc = Get-Service -Name $Name -ErrorAction SilentlyContinue
            if ($null -eq $svc -or $svc.Status -eq [System.ServiceProcess.ServiceControllerStatus]::Stopped) {
                break
            }
            Start-Sleep -Milliseconds 250
        }

        $final = Get-Service -Name $Name -ErrorAction SilentlyContinue
        if ($null -ne $final -and $final.Status -ne [System.ServiceProcess.ServiceControllerStatus]::Stopped) {
            throw ("Timed out waiting for service '{0}' to stop (current state: {1})." -f $Name, $final.Status)
        }
    }

    return $true
}

function Resolve-SafeInstallDir {
    param([Parameter(Mandatory = $true)][string]$PathValue)

    if ([string]::IsNullOrWhiteSpace($PathValue)) {
        throw 'InstallDir cannot be empty.'
    }

    if ($PathValue.Trim() -match '^[A-Za-z]:$') {
        throw ("Refusing unsafe InstallDir '{0}' (drive root)." -f $PathValue)
    }

    $full = [System.IO.Path]::GetFullPath($PathValue)
    $trimmed = $full.TrimEnd('\')
    $root = ([System.IO.Path]::GetPathRoot($full)).TrimEnd('\')
    if ([string]::IsNullOrWhiteSpace($trimmed) -or $trimmed -ieq $root) {
        throw ("Refusing unsafe InstallDir '{0}' (drive root)." -f $PathValue)
    }

    $protectedRoots = @(
        $env:ProgramFiles,
        ${env:ProgramFiles(x86)},
        $env:SystemRoot,
        $env:ProgramData,
        $env:USERPROFILE
    ) | Where-Object { -not [string]::IsNullOrWhiteSpace($_) } |
        ForEach-Object { [System.IO.Path]::GetFullPath($_).TrimEnd('\') }

    foreach ($protected in $protectedRoots) {
        if ($trimmed -ieq $protected) {
            throw ("Refusing unsafe InstallDir '{0}' (protected system directory)." -f $trimmed)
        }
    }

    return $trimmed
}

$sources = Resolve-ReleaseSources -ExplicitSourceDir $SourceDir
$profileFiles = @(Get-ChildItem -LiteralPath $sources.ProfilesDir -Filter '*.json' -File)
if ($profileFiles.Count -eq 0) {
    throw ("No JSON profile files found in '{0}'." -f $sources.ProfilesDir)
}

$targetDir = Resolve-SafeInstallDir -PathValue $InstallDir
$targetProfilesDir = Join-Path -Path $targetDir -ChildPath 'profiles'
$targetServiceExe = Join-Path -Path $targetDir -ChildPath 'DaemonSleeper.Service.exe'
$targetTrayExe = Join-Path -Path $targetDir -ChildPath 'DaemonSleeper.Tray.exe'
$targetUiExe = Join-Path -Path $targetDir -ChildPath 'DaemonSleeper.UI.exe'
$scExe = Join-Path -Path $env:SystemRoot -ChildPath 'System32\sc.exe'

# 1. Idempotent upgrade: stop running tray, UI, and service and wait until binaries unlock.
Stop-ProcessAndWait -ProcessName 'DaemonSleeper.Tray' -TimeoutSeconds 15
Stop-ProcessAndWait -ProcessName 'DaemonSleeper.UI' -TimeoutSeconds 15
$serviceExists = Stop-ExistingServiceAndWait -Name $ServiceName -TimeoutSeconds 20
Stop-ProcessAndWait -ProcessName 'DaemonSleeper.Service' -TimeoutSeconds 15

# 2. Copy binaries and profiles to Program Files.
Write-Host ("Installing DaemonSleeper to '{0}'..." -f $targetDir)
New-Item -Path $targetDir -ItemType Directory -Force | Out-Null
New-Item -Path $targetProfilesDir -ItemType Directory -Force | Out-Null

if ([System.IO.Path]::GetFullPath($sources.ServiceExe) -ine $targetServiceExe) {
    Copy-Item -LiteralPath $sources.ServiceExe -Destination $targetServiceExe -Force
}
if ([System.IO.Path]::GetFullPath($sources.TrayExe) -ine $targetTrayExe) {
    Copy-Item -LiteralPath $sources.TrayExe -Destination $targetTrayExe -Force
}
if ([System.IO.Path]::GetFullPath($sources.UiExe) -ine $targetUiExe) {
    Copy-Item -LiteralPath $sources.UiExe -Destination $targetUiExe -Force
}

foreach ($profileFile in $profileFiles) {
    $destProfile = Join-Path -Path $targetProfilesDir -ChildPath $profileFile.Name
    if ([System.IO.Path]::GetFullPath($profileFile.FullName) -ine $destProfile) {
        Copy-Item -LiteralPath $profileFile.FullName -Destination $destProfile -Force
    }
}
Write-Host ("Copied {0} profile(s) to '{1}'." -f $profileFiles.Count, $targetProfilesDir)

$legacyCurseForgeProfile = Join-Path -Path $targetProfilesDir -ChildPath 'curseforge-overwolf.json'
if (Test-Path -LiteralPath $legacyCurseForgeProfile -PathType Leaf) {
    Remove-Item -LiteralPath $legacyCurseForgeProfile -Force
    Write-Host ("Removed legacy profile '{0}'." -f $legacyCurseForgeProfile)
}

# 3. Create or update Windows service with quoted binPath and auto startup.
$quotedBinPath = '\"' + $targetServiceExe + '\"'
if ($serviceExists) {
    Write-Host ("Updating Windows service '{0}'..." -f $ServiceName)
    $svcArgs = ('config {0} binPath= "{1}" start= auto DisplayName= "{2}"' -f $ServiceName, $quotedBinPath, $ServiceDisplayName)
}
else {
    Write-Host ("Creating Windows service '{0}'..." -f $ServiceName)
    $svcArgs = ('create {0} binPath= "{1}" start= auto DisplayName= "{2}"' -f $ServiceName, $quotedBinPath, $ServiceDisplayName)
}

$svcResult = Invoke-NativeCommand -FilePath $scExe -Arguments $svcArgs
if ($svcResult.ExitCode -eq 1072) {
    throw "Windows service 'DaemonSleeper' is marked for deletion. Close Services MMC (services.msc) or reboot, then re-run install.ps1."
}
if ($svcResult.ExitCode -ne 0) {
    throw ("sc.exe failed (exit {0}): {1} {2}" -f $svcResult.ExitCode, $svcResult.StdOut, $svcResult.StdErr)
}

# Explicitly clear DelayedAutostart on in-place upgrades from v1.0.0 (delayed-auto -> auto).
$serviceRegPath = "HKLM:\SYSTEM\CurrentControlSet\Services\$ServiceName"
if (Test-Path -LiteralPath $serviceRegPath) {
    $delayedProp = Get-ItemProperty -LiteralPath $serviceRegPath -Name 'DelayedAutostart' -ErrorAction SilentlyContinue
    if ($null -ne $delayedProp -and [int]$delayedProp.DelayedAutostart -ne 0) {
        Set-ItemProperty -LiteralPath $serviceRegPath -Name 'DelayedAutostart' -Value 0 -Type DWord -ErrorAction Stop
    }
}

$descResult = Invoke-NativeCommand -FilePath $scExe -Arguments ('description {0} "{1}"' -f $ServiceName, $ServiceDescription)
if ($descResult.ExitCode -ne 0) {
    Write-Warning ("Could not set service description (exit {0}): {1}" -f $descResult.ExitCode, $descResult.StdOut)
}

# Bounded failure recovery: restart after 10s, restart after 30s, then take no action (reset counter after 24h).
$failureResult = Invoke-NativeCommand -FilePath $scExe -Arguments ('failure {0} reset= 86400 actions= restart/10000/restart/30000//' -f $ServiceName)
if ($failureResult.ExitCode -ne 0) {
    throw ("Failed to configure service recovery policy (exit {0}): {1} {2}" -f $failureResult.ExitCode, $failureResult.StdOut, $failureResult.StdErr)
}

$failureFlagResult = Invoke-NativeCommand -FilePath $scExe -Arguments ('failureflag {0} 1' -f $ServiceName)
if ($failureFlagResult.ExitCode -ne 0) {
    Write-Warning ("Could not enable failure actions on non-crash exits (exit {0}): {1}" -f $failureFlagResult.ExitCode, $failureFlagResult.StdOut)
}

# 4. Register tray auto-start under HKLM\...\Run (launches at Medium IL on user sign-in).
Write-Host ("Registering tray startup under '{0}'..." -f $RunRegistryPath)
$quotedTrayCommand = '"{0}"' -f $targetTrayExe
New-ItemProperty -Path $RunRegistryPath -Name $RunValueName -Value $quotedTrayCommand -PropertyType String -Force | Out-Null

# 4b. Create All Users Start Menu shortcut pointing to DaemonSleeper.UI.exe.
Write-Host ("Creating Start Menu shortcut at '{0}'..." -f $StartMenuShortcutPath)
$wshShell = New-Object -ComObject WScript.Shell
try {
    $shortcut = $wshShell.CreateShortcut($StartMenuShortcutPath)
    try {
        $shortcut.TargetPath = $targetUiExe
        $shortcut.WorkingDirectory = $targetDir
        $shortcut.IconLocation = ('{0},0' -f $targetUiExe)
        $shortcut.Description = 'DaemonSleeper Status Window'
        $shortcut.Save()
    }
    finally {
        $null = [System.Runtime.InteropServices.Marshal]::FinalReleaseComObject($shortcut)
    }
}
finally {
    $null = [System.Runtime.InteropServices.Marshal]::FinalReleaseComObject($wshShell)
}

# 5. Start service and verify it reaches Running state.
Write-Host ("Starting Windows service '{0}'..." -f $ServiceName)
Start-Service -Name $ServiceName -ErrorAction Stop

$startDeadline = [DateTime]::UtcNow.AddSeconds(20)
$isRunning = $false
while ([DateTime]::UtcNow -lt $startDeadline) {
    $currentSvc = Get-Service -Name $ServiceName -ErrorAction Stop
    if ($currentSvc.Status -eq [System.ServiceProcess.ServiceControllerStatus]::Running) {
        $isRunning = $true
        break
    }
    Start-Sleep -Milliseconds 250
}

if (-not $isRunning) {
    $finalStatus = (Get-Service -Name $ServiceName -ErrorAction SilentlyContinue).Status
    throw ("Service '{0}' failed to reach Running state within 20s (current state: {1}). Check Windows Event Viewer (Application log)." -f $ServiceName, $finalStatus)
}
Write-Host ("Service '{0}' is Running." -f $ServiceName)

# 6. Launch Tray de-elevated via explorer.exe only in an interactive desktop session
# that already has an explorer.exe shell running in the same session ID.
# Never launch DaemonSleeper.Tray.exe directly with Start-Process from an elevated installer.
$currentSessionId = [System.Diagnostics.Process]::GetCurrentProcess().SessionId
$explorerProcs = @(Get-Process -Name 'explorer' -ErrorAction SilentlyContinue | Where-Object { $_.SessionId -eq $currentSessionId })
if ([Environment]::UserInteractive -and $explorerProcs.Count -gt 0) {
    $explorerExe = Join-Path -Path $env:SystemRoot -ChildPath 'explorer.exe'
    Write-Host 'Launching DaemonSleeper.Tray.exe de-elevated via explorer.exe...'
    Start-Process -FilePath $explorerExe -ArgumentList ('"{0}"' -f $targetTrayExe) | Out-Null
}
else {
    Write-Host 'Non-interactive session detected; DaemonSleeper.Tray.exe is registered in HKLM\...\Run for next user sign-in.'
}

Write-Host 'DaemonSleeper installation completed successfully.'
