#Requires -RunAsAdministrator

[CmdletBinding()]
param(
    [switch]$KeepConfig,
    [string]$InstallDir = (Join-Path -Path $env:ProgramFiles -ChildPath 'DaemonSleeper')
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$ServiceName = 'DaemonSleeper'
$EtwSessionName = 'DaemonSleeper-ProcMon'
$RunRegistryPath = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Run'
$RunValueName = 'DaemonSleeper'
$StartMenuShortcutPath = Join-Path -Path $env:ProgramData -ChildPath 'Microsoft\Windows\Start Menu\Programs\DaemonSleeper.lnk'
$ProgramDataDir = Join-Path -Path $env:ProgramData -ChildPath 'DaemonSleeper'
$BaselinePath = Join-Path -Path $ProgramDataDir -ChildPath 'baseline.json'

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

$targetDir = Resolve-SafeInstallDir -PathValue $InstallDir
$serviceExe = Join-Path -Path $targetDir -ChildPath 'DaemonSleeper.Service.exe'
$scExe = Join-Path -Path $env:SystemRoot -ChildPath 'System32\sc.exe'
$logmanExe = Join-Path -Path $env:SystemRoot -ChildPath 'System32\logman.exe'

# 1. Stop Tray first (so clicks cannot re-launch UI), then UI, so executables unlock cleanly.
Stop-ProcessAndWait -ProcessName 'DaemonSleeper.Tray' -TimeoutSeconds 15
Stop-ProcessAndWait -ProcessName 'DaemonSleeper.UI' -TimeoutSeconds 15

# 2. Stop DaemonSleeper Windows service and wait for full process exit.
$existingService = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
if ($null -ne $existingService) {
    if ($existingService.Status -ne [System.ServiceProcess.ServiceControllerStatus]::Stopped) {
        Write-Host ("Stopping Windows service '{0}'..." -f $ServiceName)
        Stop-Service -Name $ServiceName -Force -ErrorAction Stop

        $stopDeadline = [DateTime]::UtcNow.AddSeconds(20)
        while ([DateTime]::UtcNow -lt $stopDeadline) {
            $svc = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
            if ($null -eq $svc -or $svc.Status -eq [System.ServiceProcess.ServiceControllerStatus]::Stopped) {
                break
            }
            Start-Sleep -Milliseconds 250
        }

        $finalSvc = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
        if ($null -ne $finalSvc -and $finalSvc.Status -ne [System.ServiceProcess.ServiceControllerStatus]::Stopped) {
            throw ("Timed out waiting for service '{0}' to stop (current state: {1})." -f $ServiceName, $finalSvc.Status)
        }
    }
}

# Ensure the service process itself has fully exited before running --restore.
Stop-ProcessAndWait -ProcessName 'DaemonSleeper.Service' -TimeoutSeconds 15

# 3. Restore all baseline Windows service startup modes BEFORE deleting service or files.
$restoreFailed = $false
if (Test-Path -LiteralPath $serviceExe -PathType Leaf) {
    Write-Host ("Running baseline restore via '{0} --restore'..." -f $serviceExe)
    $restoreExitCode = -1
    try {
        $restoreResult = Invoke-NativeCommand -FilePath $serviceExe -Arguments '--restore'
        if (-not [string]::IsNullOrWhiteSpace($restoreResult.StdOut)) {
            Write-Host $restoreResult.StdOut
        }
        if (-not [string]::IsNullOrWhiteSpace($restoreResult.StdErr)) {
            Write-Warning $restoreResult.StdErr
        }
        $restoreExitCode = $restoreResult.ExitCode
    }
    catch {
        Write-Warning ("Failed to execute '{0} --restore': {1}" -f $serviceExe, $_.Exception.Message)
    }

    if ($restoreExitCode -ne 0) {
        $restoreFailed = $true
        Write-Warning '========================================================================='
        Write-Warning ("BASELINE RESTORE FAILED (exit code {0})." -f $restoreExitCode)
        Write-Warning ("Preserving '{0}' so you can recover original service startup modes." -f $ProgramDataDir)
        Write-Warning 'Manual recovery options:'
        Write-Warning ("  1. Inspect '{0}' and restore listed services in services.msc or with: sc.exe config <ServiceName> start= auto" -f $BaselinePath)
        Write-Warning '  2. Or run from an extracted release zip: .\DaemonSleeper.Service.exe --restore'
        Write-Warning '========================================================================='
    }
    else {
        Write-Host 'Baseline service restore succeeded (exit code 0).'
    }
}
elseif (Test-Path -LiteralPath $BaselinePath -PathType Leaf) {
    $restoreFailed = $true
    Write-Warning '========================================================================='
    Write-Warning ("DaemonSleeper.Service.exe was not found at '{0}', so --restore could not run." -f $serviceExe)
    Write-Warning ("Preserving '{0}' so you can manually restore services listed in '{1}'." -f $ProgramDataDir, $BaselinePath)
    Write-Warning 'Manual recovery command (using DaemonSleeper.Service.exe from a release zip):'
    Write-Warning '  .\DaemonSleeper.Service.exe --restore'
    Write-Warning '========================================================================='
}
else {
    Write-Host 'DaemonSleeper.Service.exe and baseline.json not found; skipping --restore.'
}

# 4. Delete Windows service.
if ($null -ne (Get-Service -Name $ServiceName -ErrorAction SilentlyContinue)) {
    Write-Host ("Deleting Windows service '{0}'..." -f $ServiceName)
    $delResult = Invoke-NativeCommand -FilePath $scExe -Arguments ('delete {0}' -f $ServiceName)
    if ($delResult.ExitCode -eq 1072) {
        Write-Warning "Service 'DaemonSleeper' is marked for deletion and will be removed once all SCM handles close or on next reboot."
    }
    elseif ($delResult.ExitCode -ne 0 -and $delResult.ExitCode -ne 1060) {
        throw ("Failed to delete service '{0}' (exit {1}): {2} {3}" -f $ServiceName, $delResult.ExitCode, $delResult.StdOut, $delResult.StdErr)
    }
}

# 5. Remove HKLM\...\Run startup entry and Start Menu shortcut.
if (Test-Path -LiteralPath $RunRegistryPath) {
    $existingRun = Get-ItemProperty -LiteralPath $RunRegistryPath -Name $RunValueName -ErrorAction SilentlyContinue
    if ($null -ne $existingRun) {
        Write-Host ("Removing '{0}' from '{1}'..." -f $RunValueName, $RunRegistryPath)
        Remove-ItemProperty -LiteralPath $RunRegistryPath -Name $RunValueName -ErrorAction Stop
    }
}

if (Test-Path -LiteralPath $StartMenuShortcutPath -PathType Leaf) {
    Write-Host ("Removing Start Menu shortcut '{0}'..." -f $StartMenuShortcutPath)
    Remove-Item -LiteralPath $StartMenuShortcutPath -Force
}

# 6. Verify no lingering DaemonSleeper-ProcMon ETW session remains.
$etwCheck = Invoke-NativeCommand -FilePath $logmanExe -Arguments ('query "{0}" -ets' -f $EtwSessionName)
if ($etwCheck.ExitCode -eq 0) {
    Write-Warning ("Lingering ETW session '{0}' is still active. Stop it manually with: logman.exe stop `"{0}`" -ets" -f $EtwSessionName)
}
else {
    Write-Host ("Confirmed no lingering '{0}' ETW session is active." -f $EtwSessionName)
}

# 7. Delete installation directory under Program Files.
if (Test-Path -LiteralPath $targetDir -PathType Container) {
    Write-Host ("Removing installation directory '{0}'..." -f $targetDir)
    Remove-Item -LiteralPath $targetDir -Recurse -Force
}

# 8. Delete ProgramData\DaemonSleeper unless -KeepConfig was passed or restore failed.
if (Test-Path -LiteralPath $ProgramDataDir -PathType Container) {
    if ($KeepConfig) {
        Write-Host ("Keeping config and baseline data in '{0}' (-KeepConfig specified)." -f $ProgramDataDir)
    }
    elseif ($restoreFailed) {
        Write-Warning ("Keeping '{0}' because baseline restore did not complete cleanly." -f $ProgramDataDir)
    }
    else {
        Write-Host ("Removing '{0}'..." -f $ProgramDataDir)
        Remove-Item -LiteralPath $ProgramDataDir -Recurse -Force
    }
}

Write-Host 'DaemonSleeper uninstall completed.'
