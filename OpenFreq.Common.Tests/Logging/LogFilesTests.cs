using OpenFreq.Common.Logging;

namespace OpenFreq.Common.Tests.Logging;

public sealed class LogFilesTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("openfreq-logfiles-").FullName;
    private static readonly DateTime Now = new(2026, 12, 9, 12, 0, 0, DateTimeKind.Utc);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private string Touch(string name, DateTime lastWriteUtc)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllText(path, "x");
        File.SetLastWriteTimeUtc(path, lastWriteUtc);
        return path;
    }

    [Fact]
    public void DeletesOnlyOldLegacyFilesWithThePrefix()
    {
        var old = Now - TimeSpan.FromDays(40);
        var oldLegacy = Touch("openfreq-client-2026-08-2320260823.log", old);
        var oldLegacySplit = Touch("openfreq-client-2026-08-2320260823_001.log", old);
        var recentLegacy = Touch("openfreq-client-2026-11-2820261128.log", Now - TimeSpan.FromDays(10));
        var oldNewStyle = Touch("openfreq-client-20260823.log", old);         // the sink's own retention handles these
        var otherPrefix = Touch("openfreq-2026-08-2320260823.log", old);      // the server's, not the client's
        var unrelated = Touch("OpenFreqDCS.ArgScan.log", old);

        var deleted = LogFiles.DeleteLegacyLogs(_dir, "openfreq-client-", Now);

        Assert.Equal(2, deleted);
        Assert.False(File.Exists(oldLegacy));
        Assert.False(File.Exists(oldLegacySplit));
        Assert.True(File.Exists(recentLegacy));
        Assert.True(File.Exists(oldNewStyle));
        Assert.True(File.Exists(otherPrefix));
        Assert.True(File.Exists(unrelated));
    }

    [Fact]
    public void ServerPrefix_DoesNotTouchClientLogs()
    {
        var old = Now - TimeSpan.FromDays(40);
        var server = Touch("openfreq-2026-08-2320260823.log", old);
        var client = Touch("openfreq-client-2026-08-2320260823.log", old);

        Assert.Equal(1, LogFiles.DeleteLegacyLogs(_dir, "openfreq-", Now));
        Assert.False(File.Exists(server));
        Assert.True(File.Exists(client));
    }

    [Fact]
    public void MissingDirectory_IsNotAnError() =>
        Assert.Equal(0, LogFiles.DeleteLegacyLogs(Path.Combine(_dir, "nope"), "openfreq-", Now));

    [Fact]
    public void RollingPath_HasNoDate() =>
        Assert.Equal(Path.Combine(_dir, "openfreq-client-.log"), LogFiles.RollingPath(_dir, "openfreq-client-"));
}
