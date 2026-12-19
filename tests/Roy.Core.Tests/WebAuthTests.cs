using System.Net;
using Roy.Core.Web;
using Xunit;

namespace Roy.Core.Tests;

public class WebAuthTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);

    [Fact]
    public void Password()
    {
        var h = WebAuth.HashPassword("длинный пароль");
        Assert.DoesNotContain("пароль", h);
        Assert.True(WebAuth.VerifyPassword("длинный пароль", h));
        Assert.False(WebAuth.VerifyPassword("длинный парол", h));
        Assert.False(WebAuth.VerifyPassword("", ""));
        Assert.NotEqual(h, WebAuth.HashPassword("длинный пароль"));
    }

    [Fact]
    public void Session()
    {
        var t = WebAuth.NewSession("misha", "hash1", Now);
        Assert.True(WebAuth.CheckSession(t, "misha", "hash1", Now.AddDays(1)));
        Assert.False(WebAuth.CheckSession(t, "misha", "hash1", Now.AddDays(8)));
        Assert.False(WebAuth.CheckSession(t, "misha", "hash2", Now)); // пароль сменили
        Assert.False(WebAuth.CheckSession(t, "other", "hash1", Now));
        Assert.False(WebAuth.CheckSession("9" + t, "misha", "hash1", Now)); // продлили срок
        Assert.False(WebAuth.CheckSession(t, "misha", "", Now));
        Assert.False(WebAuth.CheckSession(null, "misha", "hash1", Now));
    }

    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("192.168.4.39", true)]
    [InlineData("172.31.0.1", true)]
    [InlineData("100.100.1.1", true)]
    [InlineData("::ffff:10.0.0.1", true)]
    [InlineData("fd7a:115c:a1e0::1", true)]
    [InlineData("8.8.8.8", false)]
    [InlineData("172.32.0.1", false)]
    [InlineData("100.128.0.1", false)]
    [InlineData("::ffff:8.8.8.8", false)]
    [InlineData("2001:4860:4860::8888", false)]
    public void OnlyOwnNetworks(string ip, bool ok) => Assert.Equal(ok, WebAuth.IsPrivateAddress(IPAddress.Parse(ip)));

    [Fact]
    public void Limiter()
    {
        var l = new LoginLimiter();
        for (var i = 0; i < 4; i++) l.Fail("a", Now);
        Assert.Equal(TimeSpan.Zero, l.Wait("a", Now));
        l.Fail("a", Now);
        Assert.Equal(30, l.Wait("a", Now).TotalSeconds);
        l.Fail("a", Now);
        Assert.Equal(60, l.Wait("a", Now).TotalSeconds);
        Assert.Equal(TimeSpan.Zero, l.Wait("b", Now));
        for (var i = 0; i < 50; i++) l.Fail("a", Now);
        Assert.Equal(3600, l.Wait("a", Now).TotalSeconds);
    }

    [Fact]
    public void FoldersStayInsideRoot()
    {
        if (OperatingSystem.IsWindows()) return; // выбор папок сервера есть только в Linux
        var root = Directory.CreateTempSubdirectory("roy").FullName;
        Directory.CreateDirectory(root + "/a/b");
        Directory.CreateDirectory(root + "-other");
        Directory.CreateSymbolicLink(root + "/link", "/etc");
        Assert.Equal(root, ServerFolders.Resolve(root, ""));
        Assert.Equal(root + "/a/b", ServerFolders.Resolve(root, root + "/a/b/"));
        foreach (var bad in new[] { "/etc", root + "/../x", root + "-other", root + "/link", root + "/link/ssl", "a/b" })
            Assert.Null(ServerFolders.Resolve(root, bad));
        Assert.Equal(["a"], ServerFolders.List(root, null)!.Dirs);
        Assert.Equal(root + "/a", ServerFolders.List(root, root + "/a/b")!.Parent);
        Assert.Equal(root + "/new", ServerFolders.Create(root, root, "new"));
        foreach (var bad in new[] { "..", "x/y", ".hidden", "" }) Assert.Null(ServerFolders.Create(root, root, bad));
    }
}
