using Lumin4ti.Core.Services;

namespace Lumin4ti.Tests;

/// <summary>進捗行のまとめ。DISM の進捗バーは積まず割合へ、経過時間は最新の 1 行へまとめる。</summary>
[TestClass]
public sealed class ProgressLineBufferTests
{
    private const string Bar976 = "[===========================97.6%======================== ]";

    private static readonly string Heartbeat = ProcessCommandExecutor.FormatHeartbeat(TimeSpan.FromMinutes(5));

    private static string[] Lines(ProgressLineBuffer buffer) => buffer.Render().Split(Environment.NewLine);

    [TestMethod]
    public void SameBarFiveTimes_RendersOneLineWithPercent()
    {
        var buffer = new ProgressLineBuffer(5);
        for (var i = 0; i < 5; i++)
        {
            buffer.Add(Bar976);
        }

        Assert.AreEqual("97.6%", buffer.Render());
        Assert.AreEqual(97.6, buffer.Percent);
    }

    [TestMethod]
    public void BarHeartbeatBar_KeepsHeartbeat_AndDoesNotStackBars()
    {
        var buffer = new ProgressLineBuffer(5);
        buffer.Add("  - コンポーネントストアを解析しています");
        buffer.Add("[==========                 20.0%                          ]");
        buffer.Add(Heartbeat);
        buffer.Add(Bar976);

        CollectionAssert.AreEqual(
            new[] { "  - コンポーネントストアを解析しています", "97.6% · " + Heartbeat },
            Lines(buffer));
    }

    [TestMethod]
    public void NormalLineAfterPercentAndHeartbeat_ClearsStatusLine()
    {
        var buffer = new ProgressLineBuffer(5);
        buffer.Add("  - 手順1");
        buffer.Add(Bar976);
        buffer.Add(Heartbeat);
        buffer.Add("  - 手順1");
        Assert.AreEqual(97.6, buffer.Percent);

        buffer.Add("  - 手順2");

        Assert.IsNull(buffer.Percent);
        CollectionAssert.AreEqual(new[] { "  - 手順1", "  - 手順2" }, Lines(buffer));
    }

    [TestMethod]
    public void HeartbeatOnly_RendersHeartbeatAlone_AndNewerHeartbeatReplacesOlder()
    {
        var buffer = new ProgressLineBuffer(5);
        buffer.Add(ProcessCommandExecutor.FormatHeartbeat(TimeSpan.FromMinutes(1)));
        buffer.Add(Heartbeat);

        Assert.AreEqual(Heartbeat, buffer.Render());
        Assert.IsNull(buffer.Percent);
    }

    [TestMethod]
    [DataRow("[==========================100.0%==========================]", 100.0)]
    [DataRow("   [=====97.6%=====]   ", 97.6)]
    [DataRow("[                           0.0%                           ]", 0.0)]
    [DataRow("[==========================42%===========================]", 42.0)]
    public void TryParseProgressBar_AcceptsDismBars(string line, double expected)
    {
        Assert.IsTrue(ProgressLineBuffer.TryParseProgressBar(line, out var percent));
        Assert.AreEqual(expected, percent, 1e-9);
    }

    [TestMethod]
    [DataRow("[Microsoft.Windows.Foo]")]
    [DataRow("[==========================]")]
    [DataRow("[====97.6%==== ] 残り")]
    [DataRow("97.6%")]
    [DataRow("[1000.0%]")]
    public void TryParseProgressBar_RejectsNonBars(string line)
    {
        Assert.IsFalse(ProgressLineBuffer.TryParseProgressBar(line, out _));
    }

    [TestMethod]
    public void BracketLineWithoutPercent_IsKeptAsNormalLine()
    {
        var buffer = new ProgressLineBuffer(5);
        buffer.Add("[Microsoft.Windows.Foo]");

        Assert.AreEqual("[Microsoft.Windows.Foo]", buffer.Render());
        Assert.IsNull(buffer.Percent);
    }

    [TestMethod]
    public void NormalLines_KeepLastN_AndDropImmediateDuplicates()
    {
        var buffer = new ProgressLineBuffer(3);
        foreach (var line in new[] { "a", "a", "b", "", "   ", "b", "c", "d", "c" })
        {
            buffer.Add(line);
        }

        CollectionAssert.AreEqual(new[] { "c", "d", "c" }, Lines(buffer));
    }

    [TestMethod]
    public void HeartbeatLine_IsRecognizedOnlyForItsOwnFormat()
    {
        Assert.IsTrue(ProcessCommandExecutor.IsHeartbeatLine(Heartbeat));
        Assert.IsTrue(ProcessCommandExecutor.IsHeartbeatLine("  " + ProcessCommandExecutor.FormatHeartbeat(TimeSpan.FromMinutes(125)) + " "));
        Assert.IsFalse(ProcessCommandExecutor.IsHeartbeatLine(Heartbeat.Replace("5", "x", StringComparison.Ordinal)));
        Assert.IsFalse(ProcessCommandExecutor.IsHeartbeatLine("  - コンポーネントストアを解析しています"));
    }
}
