using System.Text.Json;
using Roy.Core.Config;
using Roy.Core.Sync;
using Xunit;

namespace Roy.Core.Tests;

public class HistoryLimitTests
{
    private static void Add(string root, string path, int minute, int size)
    {
        var dir = Path.Combine(VersionStore.Root(root), path);
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(dir, $"20260101T00{minute:00}00000Z_{new string('a', 64)}"), new byte[size]);
    }

    private static List<string> Left(string root) => VersionStore.List(root, null).Select(v => v.Path).ToList();

    [Fact]
    public void OldestGoFirstAndFilesStay()
    {
        var root = Directory.CreateTempSubdirectory("roy").FullName;
        File.WriteAllBytes(Path.Combine(root, "doc.txt"), new byte[1000]);
        Add(root, "old", 1, 40); Add(root, "mid", 2, 40); Add(root, "new", 3, 40);

        Assert.Equal((0, 120L), VersionStore.Trim(root, 0));
        Assert.Equal((0, 120L), VersionStore.Trim(root, 120));
        Assert.Equal((1, 80L), VersionStore.Trim(root, 100));
        Assert.Equal(["mid", "new"], Left(root));
        Assert.True(File.Exists(Path.Combine(root, "doc.txt")));
    }

    [Fact]
    public void HugeVersionDoesNotPushOutOthers()
    {
        var root = Directory.CreateTempSubdirectory("roy").FullName;
        Add(root, "small", 1, 40); Add(root, "huge", 2, 500);
        Assert.Equal((1, 40L), VersionStore.Trim(root, 100));
        Assert.Equal(["small"], Left(root));
    }

    [Fact]
    public void TrimmedVersionIsNotFetchedAgain()
    {
        var root = Directory.CreateTempSubdirectory("roy").FullName;
        Add(root, "old", 1, 40); Add(root, "mid", 2, 40); Add(root, "new", 3, 40);
        var old = VersionStore.List(root, "old").Single();
        VersionStore.Trim(root, 100);
        var kept = VersionStore.List(root, null);
        Assert.False(VersionStore.Fits(kept, old, 100));
        Assert.True(VersionStore.Fits(kept, old, 120));
        Assert.True(VersionStore.Fits(kept, old, 0));
    }

    [Fact]
    public void NoLimitKeepsSignedJsonUnchanged()
    {
        Assert.DoesNotContain("imit", JsonSerializer.Serialize(new NodeConfig { Folders = [new SyncFolder { Id = "a", Path = "b" }] }, RoyJsonContext.Default.NodeConfig));
        Assert.Contains("\"historyLimitGb\": 5", JsonSerializer.Serialize(new NodeConfig { Folders = [new SyncFolder { HistoryLimitGb = 5 }] }, RoyJsonContext.Default.NodeConfig));
    }
}
