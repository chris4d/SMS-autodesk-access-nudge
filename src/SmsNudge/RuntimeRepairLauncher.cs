using System.ComponentModel;
using System.Diagnostics;

namespace SmsNudge;

public enum RepairLaunchResult
{
    Started,
    ScriptNotFound,
    Cancelled,
    Failed
}

// The repair itself lives in Fix-RevitVCRuntime.ps1 and stays the single
// source of truth: elevated, auditable, reusable outside this app. The nudge
// app only locates it and hands it to Windows with a UAC prompt.
public static class RuntimeRepairLauncher
{
    public const string ScriptFileName = "Fix-RevitVCRuntime.ps1";

    // ERROR_CANCELLED - the user dismissed the UAC prompt.
    private const int ErrorCancelled = 1223;

    public static string? FindScript(string? configuredPath)
    {
        if (!string.IsNullOrWhiteSpace(configuredPath) && File.Exists(configuredPath))
            return configuredPath;

        foreach (var candidate in Candidates())
        {
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }

    private static IEnumerable<string> Candidates()
    {
        var baseDirectory = AppContext.BaseDirectory;
        yield return Path.Combine(baseDirectory, ScriptFileName);
        yield return Path.Combine(baseDirectory, "scripts", ScriptFileName);
    }

    public static RepairLaunchResult Launch(string scriptPath)
    {
        try
        {
            var process = Process.Start(new ProcessStartInfo
            {
                // -NoPause keeps the console from blocking on an invisible
                // Read-Host once the script finishes.
                FileName = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.System),
                    "WindowsPowerShell", "v1.0", "powershell.exe"),
                Arguments = $"-NoProfile -ExecutionPolicy Bypass -File \"{scriptPath}\" -NoPause",
                WorkingDirectory = Path.GetDirectoryName(scriptPath) ?? AppContext.BaseDirectory,
                UseShellExecute = true,
                Verb = "runas"
            });
            process?.Dispose();
            NudgeLogger.Info($"Launched runtime repair: {scriptPath}");
            return RepairLaunchResult.Started;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorCancelled)
        {
            // Declining UAC is a normal outcome, not a failure.
            NudgeLogger.Info("Runtime repair launch cancelled at the UAC prompt");
            return RepairLaunchResult.Cancelled;
        }
        catch (Exception ex)
        {
            NudgeLogger.Error("Could not launch the VC++ runtime repair script", ex);
            return RepairLaunchResult.Failed;
        }
    }
}
