using SmsNudge;
using Xunit;

public class NudgeLoggerTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "sms-nudge-tests", Guid.NewGuid().ToString("N"));
    private readonly string _originalPath;

    public NudgeLoggerTests()
    {
        Directory.CreateDirectory(_dir);
        _originalPath = NudgeLogger.LogPath;
        NudgeLogger.LogPath = Path.Combine(_dir, "nudge.log");
    }

    public void Dispose()
    {
        NudgeLogger.LogPath = _originalPath;
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    [Fact]
    public void Log_RollsToBackupFile_PastTwoMegabytes()
    {
        NudgeLogger.Info(new string('x', 2_100_000));

        Assert.True(File.Exists(NudgeLogger.LogPath + ".1"));
        Assert.True(new FileInfo(NudgeLogger.LogPath + ".1").Length > 2_000_000);
        Assert.True(new FileInfo(NudgeLogger.LogPath).Length < 2_000_000);
    }

    [Fact]
    public void Log_RollsRepeatedly_KeepingOneBackup()
    {
        NudgeLogger.Info(new string('a', 2_100_000));
        NudgeLogger.Info("second generation");
        NudgeLogger.Info(new string('b', 2_100_000));

        Assert.True(File.Exists(NudgeLogger.LogPath + ".1"));
        Assert.False(File.Exists(NudgeLogger.LogPath + ".2"));
        Assert.Contains("second generation", File.ReadAllText(NudgeLogger.LogPath + ".1"));
    }
}
