using Roy.Core.Fleet;
using Roy.Core.Config;
using Xunit;

namespace Roy.Core.Tests;

/// <summary>Подпись общих настроек должна совпадать на Windows и Linux (тесты идут в обеих системах).</summary>
public class FleetSignatureTests
{
    private const string Key = "00112233445566778899aabbccddeeff00112233445566778899aabbccddeeff";

    // Посчитано отдельно (openssl) по тексту с CRLF — так подписывает Roy 0.2.0 на Windows.
    private const string WindowsSig = "807f8a25450e54c60c84a5052ecca7c284cd79fd08501426b8d84ac1d10acb39";

    private static FleetSettings Sample() => new()
    {
        Version = 5,
        By = "PC-1",
        At = DateTimeOffset.Parse("2026-12-18T21:17:46.1663454+00:00"),
        Folders = [new SyncFolder { Id = "documents", Path = @"C:\Users\user\Documents" }],
        RemovedFolders = ["papka"],
        Exclude = ["*.ini"],
    };

    [Fact]
    public void Signature_is_the_same_on_every_system()
    {
        var f = Sample();
        FleetStore.Sign(f, Key);
        Assert.Equal(WindowsSig, f.Sig);
    }

    [Fact]
    public void Accepts_windows_signature_and_rejects_changes()
    {
        var f = Sample();
        f.Sig = WindowsSig;
        Assert.True(FleetStore.Verify(f, Key));
        f.HistoryDays = 1;
        Assert.False(FleetStore.Verify(f, Key));
    }
}
