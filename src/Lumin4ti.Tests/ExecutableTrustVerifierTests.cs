using Lumin4ti.Core.Services;

namespace Lumin4ti.Tests;

[TestClass]
public sealed class ExecutableTrustVerifierTests
{
    [TestMethod]
    public void 署名者CommonNameは属性境界まで一致させる()
    {
        Assert.IsTrue(ExecutableTrustVerifier.HasExpectedCommonName(
            "CN=Microsoft Windows, O=Microsoft Corporation, C=US",
            "Microsoft Windows"));
        Assert.IsFalse(ExecutableTrustVerifier.HasExpectedCommonName(
            "CN=Microsoft Windows Attacker, O=Example",
            "Microsoft Windows"));
    }

    [TestMethod]
    public void 失効確認モードはオンラインとキャッシュ限定を区別する()
    {
        var online = ExecutableTrustVerifier.BuildProviderFlags(AuthenticodeRevocationMode.Online);
        var cacheOnly = ExecutableTrustVerifier.BuildProviderFlags(AuthenticodeRevocationMode.CacheOnly);

        Assert.IsTrue(online.HasFlag(
            ExecutableTrustVerifier.WinTrustProviderFlags.RevocationCheckChainExcludeRoot));
        Assert.IsFalse(online.HasFlag(
            ExecutableTrustVerifier.WinTrustProviderFlags.CacheOnlyUrlRetrieval));
        Assert.IsTrue(cacheOnly.HasFlag(
            ExecutableTrustVerifier.WinTrustProviderFlags.RevocationCheckChainExcludeRoot));
        Assert.IsTrue(cacheOnly.HasFlag(
            ExecutableTrustVerifier.WinTrustProviderFlags.CacheOnlyUrlRetrieval));
    }

    [TestMethod]
    public void 不存在実行ファイルはfailClosedで拒否する()
    {
        var missing = Path.Combine(Path.GetTempPath(), $"missing-{Guid.NewGuid():N}.exe");

        Assert.IsFalse(ExecutableTrustVerifier.TryVerify(
            missing,
            "Microsoft Windows",
            out var reason));
        StringAssert.Contains(reason, "見つかりません");
    }

    [TestMethod]
    public void カタログ署名のみのdwmはOSファイル向けの検証だけが受け入れる()
    {
        var dwm = Path.Combine(Environment.SystemDirectory, "dwm.exe");

        Assert.IsTrue(
            ExecutableTrustVerifier.TryVerifyOperatingSystemFile(dwm, "Microsoft Windows", out var reason),
            reason);
        Assert.IsFalse(ExecutableTrustVerifier.TryVerify(dwm, "Microsoft Windows", out var embeddedOnly));
        StringAssert.Contains(embeddedOnly, "0x800B0100");
        Assert.IsFalse(ExecutableTrustVerifier.TryVerifyOperatingSystemFile(dwm, "Example", out var wrongSigner));
        StringAssert.Contains(wrongSigner, "署名者が想定と異なります");
    }

    [TestMethod]
    public void 署名もカタログもない実行ファイルは拒否する()
    {
        var directory = Directory.CreateTempSubdirectory("lumin4ti-trust-");
        try
        {
            // 非 PE だとカタログ照合の前に別の状態で落ちるため、未署名の有効な PE を使う。
            var unsigned = Path.Combine(directory.FullName, "unsigned.dll");
            File.Copy(typeof(ExecutableTrustVerifierTests).Assembly.Location, unsigned);

            Assert.IsFalse(ExecutableTrustVerifier.TryVerifyOperatingSystemFile(
                unsigned,
                "Microsoft Windows",
                out var reason));
            StringAssert.Contains(reason, "該当するカタログもありません");
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
