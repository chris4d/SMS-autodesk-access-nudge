using Microsoft.Win32;
using System.Diagnostics;

namespace SmsNudge;

// Severity ordering is deliberate: Evaluate() takes the max over architectures,
// so a healthy x64 outranks an unreadable x86 and we never nag on an arch we
// simply could not inspect.
public enum RuntimeSeverity
{
    Unknown = 0,
    Healthy = 1,
    Warning = 2,
    NeedsRepair = 3
}

public sealed record RuntimeArchState(
    string Arch,
    Version? RegistryVersion,
    Version? MsvcpVersion,
    Version? VcruntimeVersion)
{
    // The binding constraint is the OLDEST of the two DLLs: msvcp140 at 14.50
    // next to vcruntime140 at 14.29 is a broken pair.
    public Version? DiskVersion => VCRuntimeHealth.LowestOf(MsvcpVersion, VcruntimeVersion);

    public string DiskDisplay => DiskVersion?.ToString() ?? "missing";
}

public sealed record RuntimeHealthReport(RuntimeSeverity Severity, IReadOnlyList<RuntimeArchState> Arches)
{
    public static RuntimeHealthReport Unknown { get; } = new(RuntimeSeverity.Unknown, Array.Empty<RuntimeArchState>());

    public bool NeedsAttention => Severity is RuntimeSeverity.NeedsRepair or RuntimeSeverity.Warning;

    // Keyed on the observed versions so a repair that changes them re-notifies,
    // while an unchanged broken state notifies once.
    public string DedupeKey => $"{Severity}|" + string.Join(";",
        Arches.Select(a => $"{a.Arch}@{a.DiskVersion}/{a.RegistryVersion}"));

    public string Detail => string.Join(", ", Arches.Select(a => $"{a.Arch} {a.DiskDisplay}"));
}

public static class VCRuntimeHealth
{
    // Autodesk KB requires msvcp140.dll / vcruntime140.dll >= 14.40.
    public const int MinimumMajor = 14;
    public const int MinimumMinor = 40;

    public static readonly Version MinimumVersion = new(MinimumMajor, MinimumMinor);

    public static bool IsBelowFloor(Version version) =>
        version.Major < MinimumMajor || (version.Major == MinimumMajor && version.Minor < MinimumMinor);

    public static Version? LowestOf(params Version?[] versions)
    {
        Version? lowest = null;
        foreach (var version in versions)
        {
            if (version is null) continue;
            if (lowest is null || version < lowest) lowest = version;
        }
        return lowest;
    }

    private static bool IsMajorMinorAhead(Version candidate, Version reference) =>
        candidate.Major > reference.Major
        || (candidate.Major == reference.Major && candidate.Minor > reference.Minor);

    public static RuntimeSeverity Evaluate(RuntimeArchState arch)
    {
        var disk = arch.DiskVersion;

        // A DLL older than the floor is the failure the KB describes.
        if (disk is not null && IsBelowFloor(disk)) return RuntimeSeverity.NeedsRepair;

        if (disk is null)
        {
            // x64 absent from both registry and disk means Autodesk Identity
            // Manager cannot initialise at all - that is the repair case.
            // The same condition on x86 is a normal, healthy configuration
            // (plenty of machines have no 32-bit VC++ dependency), so it stays
            // quiet. x86 is still repaired when the script runs.
            return string.Equals(arch.Arch, "x64", StringComparison.OrdinalIgnoreCase) && arch.RegistryVersion is null
                ? RuntimeSeverity.NeedsRepair
                : RuntimeSeverity.Unknown;
        }

        // Files are new enough but the registered package is AHEAD of them:
        // the stale-file case where an upgrade alone will not help. The reverse
        // (files newer than the registered package) is benign - another
        // installer simply refreshed the DLLs - and must not trigger a nudge.
        if (arch.RegistryVersion is { } registered && IsMajorMinorAhead(registered, disk))
            return RuntimeSeverity.Warning;

        return RuntimeSeverity.Healthy;
    }

    public static RuntimeSeverity Evaluate(IEnumerable<RuntimeArchState> arches)
    {
        var worst = RuntimeSeverity.Unknown;
        foreach (var arch in arches)
        {
            var severity = Evaluate(arch);
            if (severity > worst) worst = severity;
        }
        return worst;
    }

    // FileVersionInfo returns e.g. "14.40.33810.0", sometimes with a suffix
    // such as " (Visual Studio 2022)"; the registry stores "v14.40.33810.00".
    public static Version? ParseProductVersion(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var text = raw.Trim().TrimStart('v', 'V', ' ');
        var end = 0;
        while (end < text.Length && (char.IsDigit(text[end]) || text[end] == '.')) end++;
        if (end == 0) return null;
        return Version.TryParse(text[..end].TrimEnd('.'), out var version) ? version : null;
    }
}

public sealed class VCRuntimeHealthChecker
{
    private readonly Func<string, Version?> _diskVersion;
    private readonly Func<string, Version?> _registryVersion;
    private readonly string _system32;
    private readonly string _sysWow64;

    public VCRuntimeHealthChecker()
        : this(ReadFileVersion, ReadRegistryVersion, System32Directory(), SysWow64Directory())
    {
    }

    public VCRuntimeHealthChecker(Func<string, Version?> diskVersion, Func<string, Version?> registryVersion,
        string system32, string sysWow64)
    {
        _diskVersion = diskVersion;
        _registryVersion = registryVersion;
        _system32 = system32;
        _sysWow64 = sysWow64;
    }

    public RuntimeHealthReport Read()
    {
        var arches = new[]
        {
            ReadArch("x64", _system32),
            ReadArch("x86", _sysWow64)
        };
        return new RuntimeHealthReport(VCRuntimeHealth.Evaluate(arches), arches);
    }

    private RuntimeArchState ReadArch(string arch, string directory) =>
        new(arch,
            RegistryVersion: SafeRegistryVersion(arch),
            MsvcpVersion: SafeDiskVersion(Path.Combine(directory, "msvcp140.dll")),
            VcruntimeVersion: SafeDiskVersion(Path.Combine(directory, "vcruntime140.dll")));

    // Never throw: an unreadable value means "unknown", not "broken".
    private Version? SafeDiskVersion(string path)
    {
        try { return _diskVersion(path); }
        catch (Exception ex)
        {
            NudgeLogger.Error($"Could not read version of {path}", ex);
            return null;
        }
    }

    private Version? SafeRegistryVersion(string arch)
    {
        try { return _registryVersion(arch); }
        catch (Exception ex)
        {
            NudgeLogger.Error($"Could not read VC++ runtime registry key for {arch}", ex);
            return null;
        }
    }

    private static string System32Directory() =>
        Environment.GetFolderPath(Environment.SpecialFolder.System);

    private static string SysWow64Directory() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "SysWOW64");

    private static Version? ReadFileVersion(string path)
    {
        if (!File.Exists(path)) return null;
        var info = FileVersionInfo.GetVersionInfo(path);
        return VCRuntimeHealth.ParseProductVersion(info.ProductVersion)
            ?? VCRuntimeHealth.ParseProductVersion(info.FileVersion);
    }

    private const string RegistryRoot = @"SOFTWARE\Microsoft\VisualStudio\14.0\VC\Runtimes";

    // The x86 redistributable is a 32-bit MSI and writes under WOW6432Node,
    // while x64 writes to the native view. Probe both views so the answer does
    // not depend on this process's bitness.
    private static Version? ReadRegistryVersion(string arch)
    {
        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            try
            {
                using var hive = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
                using var key = hive.OpenSubKey($@"{RegistryRoot}\{arch}");
                if (key is null) continue;
                if (key.GetValue("Installed") is int installed && installed == 0) continue;
                if (ReadKeyVersion(key) is { } version) return version;
            }
            catch (Exception)
            {
                // Fall through to the other view.
            }
        }
        return null;
    }

    private static Version? ReadKeyVersion(RegistryKey key)
    {
        if (key.GetValue("Version") is string raw && VCRuntimeHealth.ParseProductVersion(raw) is { } parsed)
            return parsed;

        if (key.GetValue("Major") is int major && key.GetValue("Minor") is int minor && major >= 0 && minor >= 0)
        {
            var build = key.GetValue("Bld") is int bld && bld >= 0 ? bld : 0;
            return new Version(major, minor, build);
        }
        return null;
    }
}
