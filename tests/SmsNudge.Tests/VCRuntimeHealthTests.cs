using SmsNudge;
using Xunit;

public class VCRuntimeHealthTests
{
    private static readonly Version Floor = Version.Parse("14.40.0.0");
    private static readonly Version Old = Version.Parse("14.29.30133.0");
    private static readonly Version Current = Version.Parse("14.50.35719.0");

    private static RuntimeArchState Arch(string arch, Version? registry, Version? msvcp, Version? vcruntime) =>
        new(arch, registry, msvcp, vcruntime);

    private static RuntimeArchState Healthy(string arch) =>
        Arch(arch, Current, Current, Current);

    [Fact]
    public void NeedsRepair_WhenX64DllBelowFloor()
    {
        var arch = Arch("x64", Old, Old, Old);
        Assert.Equal(RuntimeSeverity.NeedsRepair, VCRuntimeHealth.Evaluate(arch));
    }

    [Fact]
    public void Healthy_WhenExactlyAtFloor()
    {
        var arch = Arch("x64", Floor, Floor, Floor);
        Assert.Equal(RuntimeSeverity.Healthy, VCRuntimeHealth.Evaluate(arch));
    }

    [Fact]
    public void NeedsRepair_WhenX64MissingFromRegistryAndDisk()
    {
        var arch = Arch("x64", null, null, null);
        Assert.Equal(RuntimeSeverity.NeedsRepair, VCRuntimeHealth.Evaluate(arch));
    }

    [Fact]
    public void Warning_WhenRegistryNewerThanDisk()
    {
        // The KB's stale-file case: registry says 14.50, files are 14.44.
        var arch = Arch("x64", Current, Version.Parse("14.44.35207.0"), Version.Parse("14.44.35207.0"));
        Assert.Equal(RuntimeSeverity.Warning, VCRuntimeHealth.Evaluate(arch));
    }

    [Fact]
    public void Healthy_WhenDiskNewerThanRegistry()
    {
        // Another installer refreshed the DLLs; the registry simply lags.
        // Found on a real workstation: x86 registry 14.44, x86 files 14.51.
        var arch = Arch("x86", Version.Parse("14.44.35211.0"),
            Version.Parse("14.51.36247.0"), Version.Parse("14.51.36247.0"));
        Assert.Equal(RuntimeSeverity.Healthy, VCRuntimeHealth.Evaluate(arch));
    }

    [Fact]
    public void Unknown_WhenRegistryPresentButDllsUnreadable()
    {
        var arch = Arch("x64", Current, null, null);
        Assert.Equal(RuntimeSeverity.Unknown, VCRuntimeHealth.Evaluate(arch));
    }

    [Fact]
    public void UsesLowestOfTheTwoDlls()
    {
        // A mismatched pair is broken even though one DLL is current.
        var arch = Arch("x64", Current, Current, Old);
        Assert.Equal(Old, arch.DiskVersion);
        Assert.Equal(RuntimeSeverity.NeedsRepair, VCRuntimeHealth.Evaluate(arch));
    }

    [Fact]
    public void DoesNotNag_WhenX86AbsentButX64Healthy()
    {
        var report = new RuntimeHealthReport(
            VCRuntimeHealth.Evaluate(new[] { Healthy("x64"), Arch("x86", null, null, null) }),
            new[] { Healthy("x64"), Arch("x86", null, null, null) });

        Assert.Equal(RuntimeSeverity.Healthy, report.Severity);
        Assert.False(report.NeedsAttention);
    }

    [Fact]
    public void FlagsX86_WhenX86DllBelowFloor()
    {
        // The script repairs both architectures, so a stale x86 surfaces too.
        var report = new RuntimeHealthReport(
            VCRuntimeHealth.Evaluate(new[] { Healthy("x64"), Arch("x86", Old, Old, Old) }),
            new[] { Healthy("x64"), Arch("x86", Old, Old, Old) });

        Assert.Equal(RuntimeSeverity.NeedsRepair, report.Severity);
        Assert.True(report.NeedsAttention);
    }

    [Theory]
    [InlineData("14.40.33810.0", "14.40.33810.0")]
    [InlineData("14.40.33810.0 (Visual Studio 2022)", "14.40.33810.0")]
    [InlineData("v14.50.35719.00", "14.50.35719.0")]
    [InlineData(" 14.29.30133.0 ", "14.29.30133.0")]
    public void ParsesProductVersionVariants(string raw, string expected)
    {
        Assert.Equal(Version.Parse(expected), VCRuntimeHealth.ParseProductVersion(raw));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not a version")]
    public void ReturnsNull_WhenVersionUnparseable(string? raw)
    {
        Assert.Null(VCRuntimeHealth.ParseProductVersion(raw));
    }

    [Fact]
    public void CheckerReadsBothArchitectures()
    {
        var checker = new VCRuntimeHealthChecker(
            diskVersion: _ => Current,
            registryVersion: _ => Current,
            system32: @"C:\Windows\System32",
            sysWow64: @"C:\Windows\SysWOW64");

        var report = checker.Read();

        Assert.Equal(RuntimeSeverity.Healthy, report.Severity);
        Assert.Equal(2, report.Arches.Count);
        Assert.Equal(new[] { "x64", "x86" }, report.Arches.Select(a => a.Arch));
    }

    [Fact]
    public void CheckerSurvivesUnreadablePaths()
    {
        var checker = new VCRuntimeHealthChecker(
            diskVersion: _ => throw new IOException("locked"),
            registryVersion: _ => throw new UnauthorizedAccessException("denied"),
            system32: @"C:\Windows\System32",
            sysWow64: @"C:\Windows\SysWOW64");

        var report = checker.Read();

        // x64 with nothing readable in registry or disk is the repair case;
        // what matters is that the checker never throws.
        Assert.Equal(RuntimeSeverity.NeedsRepair, report.Severity);
    }

    [Fact]
    public void DedupeKeyChangesWithObservedVersions()
    {
        var broken = new RuntimeHealthReport(RuntimeSeverity.NeedsRepair, new[] { Arch("x64", Old, Old, Old) });
        var other = new RuntimeHealthReport(RuntimeSeverity.NeedsRepair,
            new[] { Arch("x64", Version.Parse("14.29.30135.0"), Version.Parse("14.29.30135.0"), Version.Parse("14.29.30135.0")) });

        Assert.NotEqual(broken.DedupeKey, other.DedupeKey);
    }
}
