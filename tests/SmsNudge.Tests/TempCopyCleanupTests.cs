using Microsoft.Data.Sqlite;
using SmsNudge;
using Xunit;

public class TempCopyCleanupTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "sms-nudge-tests", Guid.NewGuid().ToString("N"));

    public TempCopyCleanupTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private string CreateInstallDb()
    {
        var path = Path.Combine(_dir, "Install.db");
        using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE Bundle (
                UPI2 TEXT, version TEXT, updateversion TEXT, upgradecode TEXT, name TEXT,
                state TEXT, type TEXT, plc TEXT, release TEXT, constantid TEXT);
            INSERT INTO Bundle VALUES
                ('{A}', '25.0.171.0', NULL, '{U}', 'AutoCAD', 'INSTALLED', 'PRD', 'ACD', '2025', '{C}');
            """;
        command.ExecuteNonQuery();
        return path;
    }

    private string CreateLocalCacheDb()
    {
        var path = Path.Combine(_dir, "LocalCache.db");
        using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE AssetList (
                upi2 TEXT, user_id TEXT, state TEXT, build_number TEXT, upgrade_code TEXT,
                display_name TEXT, type TEXT, plc TEXT, plc_version TEXT);
            INSERT INTO AssetList VALUES
                ('{B}', 'USER', 'None', '25.0.189.0', '{U}', 'AutoCAD Update', 'UP', 'ACD', '2025');
            """;
        command.ExecuteNonQuery();
        return path;
    }

    [Fact]
    public void ReadSnapshot_LeavesNoTempCopiesBehind()
    {
        var reader = new AccessStateReader(CreateInstallDb(), CreateLocalCacheDb(), _dir);

        var snapshot = reader.ReadSnapshot();

        Assert.Single(snapshot.Updates);
        Assert.Empty(Directory.GetFiles(_dir, "*.copy"));
    }

    [Fact]
    public void RepeatedReads_DoNotAccumulateTempCopies()
    {
        var reader = new AccessStateReader(CreateInstallDb(), CreateLocalCacheDb(), _dir);

        for (var i = 0; i < 3; i++) reader.ReadSnapshot();

        Assert.Empty(Directory.GetFiles(_dir, "*.copy"));
    }

    [Fact]
    public void StaleCopies_ArePrunedOnRead_FreshOnesSurvive()
    {
        var stale = Path.Combine(_dir, "Install.db.stale.copy");
        var fresh = Path.Combine(_dir, "Install.db.fresh.copy");
        File.WriteAllText(stale, "stale");
        File.WriteAllText(fresh, "fresh");
        File.SetLastWriteTimeUtc(stale, DateTime.UtcNow.AddHours(-2));

        new AccessStateReader(CreateInstallDb(), CreateLocalCacheDb(), _dir).ReadSnapshot();

        Assert.False(File.Exists(stale));
        Assert.True(File.Exists(fresh));
    }
}
