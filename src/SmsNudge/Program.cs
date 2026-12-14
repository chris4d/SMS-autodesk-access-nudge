using System.Text.Json;

namespace SmsNudge;

internal static class Program
{
    private const string ShutdownEventName = "SMS-autodesk-access-nudge-shutdown";
    private const string SingleInstanceMutexName = "SMS-autodesk-access-nudge-single-instance";

    [STAThread]
    private static int Main(string[] args)
    {
        var config = LoadConfig();

        if (args.Any(a => a.Equals("--once", StringComparison.OrdinalIgnoreCase)))
            return RunOnce(config);
        if (args.Any(a => a.Equals("--dump-bundles", StringComparison.OrdinalIgnoreCase)))
        {
            Console.WriteLine(new AccessStateReader().DumpRaw());
            return 0;
        }
        if (args.Any(a => a.Equals("--notify-now", StringComparison.OrdinalIgnoreCase)))
        {
            new DedupeStore(Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "SMS-autodesk-access-nudge", "notified-state.json")).Clear();
            var snapshot = new AccessStateReader().ReadSnapshot();
            if (snapshot.Updates.Count == 0)
            {
                ToastNotifier.ShowRunningTest();
                return 0;
            }
            ToastNotifier.ShowUpdatesAvailable(snapshot.Updates);
            return 0;
        }
        if (args.Any(a => a.Equals("--test-toast", StringComparison.OrdinalIgnoreCase)))
        {
            ApplicationConfiguration.Initialize();
            ToastNotifier.ShowRunningTest();
            return 0;
        }
        if (args.Any(a => a.Equals("--digest-test", StringComparison.OrdinalIgnoreCase)))
        {
            var cfg = LoadConfig();
            var snapshot = new AccessStateReader().ReadSnapshot();
            var updates = snapshot.Updates.Where(u => cfg.MatchesPlc(u.Plc)).ToList();
            if (updates.Count == 0)
                ToastNotifier.ShowRunningTest();
            else
                ToastNotifier.ShowDigest(updates);
            return 0;
        }
        if (args.Any(a => a.Equals("--runtime-check", StringComparison.OrdinalIgnoreCase)))
            return RunRuntimeCheck();
        if (args.Any(a => a.Equals("--repair-runtime", StringComparison.OrdinalIgnoreCase)))
            return LaunchRuntimeRepair(config);
        if (args.Any(a => a.Equals("--remove-autostart", StringComparison.OrdinalIgnoreCase)))
        {
            AutoStart.Disable();
            return 0;
        }
        if (args.Any(a => a.Equals("--shutdown", StringComparison.OrdinalIgnoreCase)))
        {
            if (EventWaitHandle.TryOpenExisting(ShutdownEventName, out var existing))
            {
                existing.Set();
                existing.Dispose();
            }
            return 0;
        }
        if (args.Any(a => a.Equals("--autostart", StringComparison.OrdinalIgnoreCase)))
        {
            // Register-and-exit: --autostart must NOT fall through into the tray
            // message loop. A blocking installer [Run] entry would otherwise wait
            // forever for a tray app that only exits on shutdown.
            AutoStart.Enable(Environment.ProcessPath ?? throw new InvalidOperationException("No executable path"));
            return 0;
        }

        using var shutdown = new EventWaitHandle(false, EventResetMode.AutoReset, ShutdownEventName);
        using (new Mutex(true, SingleInstanceMutexName, out var first))
        {
            if (!first) return 0;

            ApplicationConfiguration.Initialize();
            using var icon = new AccessTrayIcon(config, shutdown);
            icon.Start();
            Application.Run(new TrayApplicationContext(icon));
            return 0;
        }
    }

    private static AppConfig LoadConfig()
    {
        var path = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SMS-autodesk-access-nudge", "config.json");
        AppConfig.SaveIfMissing(path);
        return AppConfig.Load(path);
    }

    private static int RunRuntimeCheck()
    {
        var report = new VCRuntimeHealthChecker().Read();
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            severity = report.Severity.ToString(),
            needsAttention = report.NeedsAttention,
            arches = report.Arches.Select(a => new
            {
                arch = a.Arch,
                registry = a.RegistryVersion?.ToString(),
                msvcp140 = a.MsvcpVersion?.ToString(),
                vcruntime140 = a.VcruntimeVersion?.ToString(),
                lowestOnDisk = a.DiskVersion?.ToString()
            })
        }, new JsonSerializerOptions { WriteIndented = true }));

        // 0 healthy, 1 needs attention, 2 unknown - usable from a monitoring script.
        return report.Severity switch
        {
            RuntimeSeverity.Healthy => 0,
            RuntimeSeverity.Unknown => 2,
            _ => 1
        };
    }

    private static int LaunchRuntimeRepair(AppConfig config)
    {
        var script = RuntimeRepairLauncher.FindScript(config.RepairScriptPath);
        if (script is null)
        {
            Console.Error.WriteLine($"Could not find {RuntimeRepairLauncher.ScriptFileName}");
            return 2;
        }
        var result = RuntimeRepairLauncher.Launch(script);
        Console.WriteLine(result);
        return result == RepairLaunchResult.Started ? 0 : 1;
    }

    private static int RunOnce(AppConfig config)
    {
        var reader = new AccessStateReader();
        try
        {
            var snapshot = reader.ReadSnapshot();
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                @checked = snapshot.CapturedUtc,
                updatesAvailable = snapshot.Updates.Count,
                updates = snapshot.Updates.Select(u => new
                {
                    product = u.Name,
                    plc = u.Plc,
                    release = u.Release,
                    installed = u.InstalledVersion,
                    available = u.AvailableVersion
                })
            }, new JsonSerializerOptions { WriteIndented = true }));
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Failed to read Autodesk Access state: {ex.Message}");
            return 2;
        }
    }
}
