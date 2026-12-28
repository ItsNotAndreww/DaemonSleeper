using DaemonSleeper.Core.Models;
using DaemonSleeper.Core.Native;
using DaemonSleeper.Core.Safety;
using DaemonSleeper.Core.State;
using DaemonSleeper.Service;
using DaemonSleeper.Service.Ipc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.WindowsServices;
using Microsoft.Extensions.Logging;

bool consoleMode = false;
bool dryRun = false;
bool restoreMode = false;
bool helpMode = false;
List<string> hostArgs = [];

foreach (string arg in args)
{
    if (arg.Equals("--console", StringComparison.OrdinalIgnoreCase))
    {
        consoleMode = true;
    }
    else if (arg.Equals("--dry-run", StringComparison.OrdinalIgnoreCase))
    {
        dryRun = true;
    }
    else if (arg.Equals("--restore", StringComparison.OrdinalIgnoreCase))
    {
        restoreMode = true;
    }
    else if (arg.Equals("--help", StringComparison.OrdinalIgnoreCase) ||
             arg.Equals("-h", StringComparison.OrdinalIgnoreCase) ||
             arg.Equals("-?", StringComparison.OrdinalIgnoreCase))
    {
        helpMode = true;
    }
    else
    {
        hostArgs.Add(arg);
    }
}

if (helpMode)
{
    PrintHelp();
    return 0;
}

if (restoreMode && dryRun)
{
    Console.Error.WriteLine("[ERROR] --restore cannot be combined with --dry-run.");
    return 2;
}

if (restoreMode)
{
    return await RunRestoreAsync().ConfigureAwait(false);
}

HostApplicationBuilder builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings
{
    Args = [.. hostArgs],
    ApplicationName = "DaemonSleeper",
    ContentRootPath = AppContext.BaseDirectory
});

if (consoleMode || !WindowsServiceHelpers.IsWindowsService())
{
    builder.Logging.AddSimpleConsole();
}

if (!consoleMode)
{
    builder.Services.AddWindowsService(options =>
    {
        options.ServiceName = "DaemonSleeper";
    });
}

builder.Logging.SetMinimumLevel(LogLevel.Information);
builder.Services.AddSingleton(new SleeperOptions(DryRun: dryRun, ConsoleMode: consoleMode));
builder.Services.AddSingleton(_ => new BaselineStore(enforcePrivilegedSecurity: true));
builder.Services.AddSingleton(_ => new SettingsStore(enforcePrivilegedSecurity: true));
builder.Services.AddSingleton<IServiceControlManager, ServiceControlManager>();
builder.Services.AddSingleton(_ => new IoGuard());
builder.Services.AddSingleton<EtwProcessWatcher>();
builder.Services.AddSingleton<SleeperWorker>();
builder.Services.AddSingleton<ISleeperController>(sp => sp.GetRequiredService<SleeperWorker>());
builder.Services.AddHostedService(sp => sp.GetRequiredService<SleeperWorker>());
builder.Services.AddHostedService<IpcPipeServer>();

using IHost host = builder.Build();
await host.RunAsync().ConfigureAwait(false);
return 0;

static void PrintHelp()
{
    Console.WriteLine(
        """
        DaemonSleeper Service

        Usage:
          DaemonSleeper.Service.exe [options]

        Options:
          --console    Run interactively in the console instead of Windows Service mode
          --dry-run    Simulate actions without modifying services, processes, or state files
          --restore    Stop DaemonSleeper if running and restore baseline service startup modes
          --help, -h   Show this help text and exit
        """);
}

static async Task<int> RunRestoreAsync()
{
    var scm = new ServiceControlManager();
    var baselineStore = new BaselineStore(enforcePrivilegedSecurity: true);

    Console.WriteLine("DaemonSleeper 1-Click Restore");
    Console.WriteLine($"Baseline path: {baselineStore.FilePath}");

    // Stop DaemonSleeper Windows Service itself first (if installed and running)
    // so it cannot race and re-sleep services mid-restore.
    ServiceOperationResult selfStop = await scm.StopServiceAsync("DaemonSleeper").ConfigureAwait(false);
    switch (selfStop.Status)
    {
        case ServiceOperationStatus.NotFound:
            Console.WriteLine("[INFO] Windows Service 'DaemonSleeper' is not installed; continuing restore.");
            break;
        case ServiceOperationStatus.AlreadyInDesiredState:
            Console.WriteLine("[INFO] Windows Service 'DaemonSleeper' is already stopped.");
            break;
        case ServiceOperationStatus.Success:
            Console.WriteLine("[OK] Stopped Windows Service 'DaemonSleeper' before restoring baseline.");
            break;
        default:
            Console.Error.WriteLine(
                $"[ERROR] Failed to stop Windows Service 'DaemonSleeper' ({selfStop.Status}, Win32={selfStop.Win32Error}). Aborting restore to avoid races.");
            return 1;
    }

    if (!baselineStore.Exists)
    {
        Console.WriteLine("[INFO] No baseline.json found; nothing to restore.");
        return 0;
    }

    BaselineSnapshot snapshot;
    try
    {
        snapshot = baselineStore.Load();
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"[ERROR] Failed to read baseline store: {ex.Message}");
        return 1;
    }

    if (snapshot.Services.Count == 0)
    {
        Console.WriteLine("[INFO] Baseline store contains no service entries.");
        return 0;
    }

    bool anyFailures = false;
    foreach (ServiceBaselineEntry entry in snapshot.Services.Values)
    {
        if (ImmutableDenyList.IsDenied(entry.ServiceName))
        {
            Console.WriteLine($"[SKIP] '{entry.ServiceName}' is on the immutable deny list.");
            continue;
        }

        if (entry.OriginalStartType == ServiceStartMode.Unknown)
        {
            Console.WriteLine($"[SKIP] '{entry.ServiceName}' has unknown original start type.");
            continue;
        }

        if (entry.OriginalStartType == ServiceStartMode.Disabled)
        {
            Console.WriteLine($"[SKIP] '{entry.ServiceName}' was already Disabled in baseline; leaving untouched.");
            continue;
        }

        ServiceOperationResult configResult = scm.SetStartMode(
            entry.ServiceName,
            entry.OriginalStartType,
            entry.OriginalDelayedAutostart);

        if (configResult.Status == ServiceOperationStatus.NotFound)
        {
            Console.WriteLine($"[SKIP] '{entry.ServiceName}' no longer exists on this system.");
            continue;
        }

        if (configResult.Status != ServiceOperationStatus.Success)
        {
            Console.Error.WriteLine(
                $"[FAIL] Could not restore StartType for '{entry.ServiceName}' -> {entry.OriginalStartType} ({configResult.Status}, Win32={configResult.Win32Error}).");
            anyFailures = true;
            continue;
        }

        Console.WriteLine(
            $"[OK] Restored '{entry.ServiceName}' StartType -> {entry.OriginalStartType} (Delayed={entry.OriginalDelayedAutostart}).");

        if (entry.OriginalStartType is ServiceStartMode.Automatic or ServiceStartMode.AutomaticDelayedStart)
        {
            ServiceOperationResult startResult = await scm.StartServiceAsync(entry.ServiceName).ConfigureAwait(false);
            if (startResult.Status is ServiceOperationStatus.Success or ServiceOperationStatus.AlreadyInDesiredState)
            {
                Console.WriteLine($"[OK] Service '{entry.ServiceName}' is running ({startResult.Status}).");
            }
            else
            {
                Console.Error.WriteLine(
                    $"[WARN] Restored StartType for '{entry.ServiceName}', but failed to start service ({startResult.Status}, Win32={startResult.Win32Error}).");
                anyFailures = true;
            }
        }
    }

    return anyFailures ? 1 : 0;
}
