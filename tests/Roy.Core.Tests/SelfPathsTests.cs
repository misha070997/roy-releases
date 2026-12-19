using Microsoft.Extensions.Logging.Abstractions;
using Roy.Core.Sync;
using Xunit;

namespace Roy.Core.Tests;

public class SelfPathsTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "roy-tests", "Documents");

    private static List<string> MasksFor(string data, string? portable) => SelfPaths.Masks(Root,
        Path.Combine(data, "config.json"), Path.Combine(data, "state"), Path.Combine(data, "logs"), portable);

    [Fact]
    public void Portable_copy_inside_folder_is_excluded()
    {
        var app = Path.Combine(Root, "RoyPortable", "Roy");
        var masks = MasksFor(Path.Combine(app, "data"), app);

        Assert.True(FolderScanner.IsExcluded("RoyPortable/Roy/data/config.json", masks));
        Assert.True(FolderScanner.IsExcluded("RoyPortable/Roy/data/state/fleet.json", masks));
        Assert.True(FolderScanner.IsExcluded("RoyPortable/Roy/app/Roy.exe", masks));
        Assert.False(FolderScanner.IsExcluded("RoyPortable/readme.txt", masks));
        Assert.False(FolderScanner.IsExcluded("config.json", masks));
        Assert.False(FolderScanner.IsExcluded("work/data/config.json", masks));
    }

    [Fact]
    public void Nothing_is_excluded_when_roy_is_elsewhere() =>
        Assert.Empty(MasksFor(Path.Combine(Path.GetTempPath(), "roy-tests", "DocumentsRoy"), null));

    [Fact]
    public void Folder_equal_to_data_folder_keeps_other_files()
    {
        var masks = MasksFor(Root, null);
        Assert.True(FolderScanner.IsExcluded("config.json", masks));
        Assert.True(FolderScanner.IsExcluded("logs/a.log", masks));
        Assert.False(FolderScanner.IsExcluded("photo.jpg", masks));
    }

    /// <summary>Файлы, которые уже были в индексе до исключения, не должны разослаться как удалённые.</summary>
    [Fact]
    public async Task Newly_excluded_files_are_not_reported_as_deleted()
    {
        var dir = Directory.CreateTempSubdirectory("roy-scan-").FullName;
        Directory.CreateDirectory(Path.Combine(dir, "Roy", "data"));
        var ct = TestContext.Current.CancellationToken;
        await File.WriteAllTextAsync(Path.Combine(dir, "Roy", "data", "config.json"), "{}", ct);
        await File.WriteAllTextAsync(Path.Combine(dir, "a.txt"), "a", ct);
        var index = FolderIndex.Load("t", Path.Combine(dir, ".roy", "state"));

        await FolderScanner.ScanAsync(dir, index, "pc", [], NullLogger.Instance, ct);
        Assert.Equal(2, index.LiveCount);

        var changes = await FolderScanner.ScanAsync(dir, index, "pc", ["Roy/*"], NullLogger.Instance, ct);
        Assert.Equal(0, changes);
        Assert.Equal(2, index.LiveCount);
    }
}
