using Lumin4ti.Core.Interfaces;
using Lumin4ti.Core.Models;
using Lumin4ti.Core.Services.Windows.Actions;

namespace Lumin4ti.Tests;

[TestClass]
public sealed class PowerPlanResetActionTests
{
    private sealed record Call(string FileName, string Arguments, CancellationToken Token);

    private sealed class FakeExecutor(Func<string, bool> succeeds, Action<string>? onRun = null) : ICommandExecutor
    {
        public List<Call> Calls { get; } = [];

        public Task<CommandExecutionResult> RunAsync(
            string fileName,
            string arguments,
            CancellationToken ct = default,
            IProgress<string>? onOutputLine = null,
            TimeSpan? timeout = null)
        {
            Calls.Add(new Call(fileName, arguments, ct));
            onRun?.Invoke(arguments);
            var ok = succeeds(arguments);
            return Task.FromResult(new CommandExecutionResult(ok, $"{fileName} {arguments}", ok ? 0 : 5, string.Empty, ok ? string.Empty : "DENIED"));
        }
    }

    /// <summary>実 API を呼ばない電源モードの偽物。既定は設定成功・読み戻しも設定値どおり。</summary>
    private sealed class FakeOverlay : IPowerOverlayScheme
    {
        public uint SetResult { get; init; }
        public uint GetResult { get; init; }
        public Guid? ReadBack { get; init; }
        public bool Missing { get; init; }
        public List<Guid> SetCalls { get; } = [];
        private Guid _current = Guid.NewGuid();

        public uint SetActive(Guid scheme)
        {
            if (Missing)
            {
                throw new EntryPointNotFoundException("PowerSetActiveOverlayScheme");
            }

            SetCalls.Add(scheme);
            if (SetResult == 0)
            {
                _current = scheme;
            }
            return SetResult;
        }

        public uint GetEffective(out Guid scheme)
        {
            scheme = ReadBack ?? _current;
            return GetResult;
        }
    }

    [TestMethod]
    public async Task リセットとバランス有効化がこの順で成功すれば成功を返す()
    {
        var executor = new FakeExecutor(_ => true);
        var overlay = new FakeOverlay();

        var result = await new PowerPlanResetAction(executor, overlay).ExecuteAsync();

        Assert.AreEqual(MaintenanceActionStatus.Success, result.Status);
        Assert.IsTrue(executor.Calls.All(c => c.FileName == "powercfg.exe"));
        CollectionAssert.AreEqual(
            new[]
            {
                "-restoredefaultschemes",
                "/setactive 381b4222-f694-41f0-9685-ff5bb260df2e",
                "/change monitor-timeout-ac 120",
                "/change standby-timeout-ac 0",
                "/change monitor-timeout-dc 15",
                "/change standby-timeout-dc 30",
            },
            executor.Calls.Select(c => c.Arguments).ToArray());
        CollectionAssert.AreEqual(
            new[] { Guid.Parse("ded574b5-45a0-4f42-8737-46345c09c238") }, overlay.SetCalls);
        StringAssert.Contains(result.Detail, "最適なパフォーマンス");
        StringAssert.Contains(result.Detail, "画面オフとスリープの時間を設定しました");
    }

    [TestMethod]
    public async Task タイムアウトの設定が一部失敗したら全項目を試して失敗項目付きで部分成功を返す()
    {
        var executor = new FakeExecutor(args => !args.StartsWith("/change standby-timeout-ac", StringComparison.Ordinal));
        var overlay = new FakeOverlay();

        var result = await new PowerPlanResetAction(executor, overlay).ExecuteAsync();

        Assert.AreEqual(MaintenanceActionStatus.Partial, result.Status);
        Assert.AreEqual(6, executor.Calls.Count);
        Assert.IsTrue(executor.Calls.Skip(2).All(c => !c.Token.CanBeCanceled));
        StringAssert.Contains(result.Detail, "電源接続時のスリープ なし");
        StringAssert.Contains(result.Detail, "DENIED");
        Assert.AreEqual(1, overlay.SetCalls.Count);
    }

    [TestMethod]
    public async Task タイムアウトの設定が失敗し電源モードも失敗すれば両方を詳細に残す()
    {
        var executor = new FakeExecutor(args => !args.StartsWith("/change monitor-timeout-dc", StringComparison.Ordinal));
        var overlay = new FakeOverlay { SetResult = 87 };

        var result = await new PowerPlanResetAction(executor, overlay).ExecuteAsync();

        Assert.AreEqual(MaintenanceActionStatus.Partial, result.Status);
        StringAssert.Contains(result.Detail, "バッテリー時の画面オフ 15 分");
        StringAssert.Contains(result.Detail, "電源モードの設定に失敗");
    }

    [TestMethod]
    public async Task リセットが失敗したらバランス有効化も電源モードも呼ばず失敗を返す()
    {
        var executor = new FakeExecutor(args => !args.StartsWith("-restoredefaultschemes", StringComparison.Ordinal));
        var overlay = new FakeOverlay();

        var result = await new PowerPlanResetAction(executor, overlay).ExecuteAsync();

        Assert.AreEqual(MaintenanceActionStatus.Failed, result.Status);
        Assert.AreEqual(1, executor.Calls.Count);
        Assert.AreEqual(0, overlay.SetCalls.Count);
        StringAssert.Contains(result.Detail, "DENIED");
    }

    [TestMethod]
    public async Task リセット成功後にバランス有効化が失敗したら電源モードを触らず部分成功を返す()
    {
        var executor = new FakeExecutor(args => !args.StartsWith("/setactive", StringComparison.Ordinal));
        var overlay = new FakeOverlay();

        var result = await new PowerPlanResetAction(executor, overlay).ExecuteAsync();

        Assert.AreEqual(MaintenanceActionStatus.Partial, result.Status);
        Assert.IsFalse(result.Success);
        Assert.AreEqual(2, executor.Calls.Count);
        Assert.AreEqual(0, overlay.SetCalls.Count);
        StringAssert.Contains(result.Detail, "DENIED");
    }

    [TestMethod]
    public async Task 電源モードの設定が失敗したら部分成功を返す()
    {
        var overlay = new FakeOverlay { SetResult = 87 };

        var result = await new PowerPlanResetAction(new FakeExecutor(_ => true), overlay).ExecuteAsync();

        Assert.AreEqual(MaintenanceActionStatus.Partial, result.Status);
        StringAssert.Contains(result.Detail, "設定に失敗");
        StringAssert.Contains(result.Detail, "87");
    }

    [TestMethod]
    public async Task 電源モードを読み戻せなければ部分成功を返す()
    {
        var overlay = new FakeOverlay { GetResult = 5 };

        var result = await new PowerPlanResetAction(new FakeExecutor(_ => true), overlay).ExecuteAsync();

        Assert.AreEqual(MaintenanceActionStatus.Partial, result.Status);
        StringAssert.Contains(result.Detail, "読み戻せません");
    }

    [TestMethod]
    public async Task 電源モードの読み戻しが設定値と違えば部分成功を返す()
    {
        var other = Guid.Empty;
        var overlay = new FakeOverlay { ReadBack = other };

        var result = await new PowerPlanResetAction(new FakeExecutor(_ => true), overlay).ExecuteAsync();

        Assert.AreEqual(MaintenanceActionStatus.Partial, result.Status);
        StringAssert.Contains(result.Detail, "最適なパフォーマンスになっていません");
        StringAssert.Contains(result.Detail, other.ToString());
    }

    [TestMethod]
    public async Task 電源モードのAPIが無いOSでは省略した旨を書き電源プランの結果だけを返す()
    {
        var overlay = new FakeOverlay { Missing = true };

        var result = await new PowerPlanResetAction(new FakeExecutor(_ => true), overlay).ExecuteAsync();

        Assert.AreEqual(MaintenanceActionStatus.Success, result.Status);
        StringAssert.Contains(result.Detail, "省略");
        StringAssert.Contains(result.Detail, "電源プランを既定へリセット");
    }

    [TestMethod]
    public async Task 開始前のキャンセルは何も実行せず中止を返す()
    {
        var executor = new FakeExecutor(_ => true);
        var overlay = new FakeOverlay();
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var result = await new PowerPlanResetAction(executor, overlay).ExecuteAsync(cts.Token);

        Assert.AreEqual(MaintenanceActionStatus.Canceled, result.Status);
        Assert.AreEqual(0, executor.Calls.Count);
        Assert.AreEqual(0, overlay.SetCalls.Count);
    }

    [TestMethod]
    public async Task リセット中のキャンセルは中止を返しバランス有効化へ進まない()
    {
        using var cts = new CancellationTokenSource();
        var throwing = new ThrowingOnCancelExecutor(cts);
        var overlay = new FakeOverlay();

        var result = await new PowerPlanResetAction(throwing, overlay).ExecuteAsync(cts.Token);

        Assert.AreEqual(MaintenanceActionStatus.Canceled, result.Status);
        Assert.AreEqual(1, throwing.Calls);
        Assert.AreEqual(0, overlay.SetCalls.Count);
    }

    [TestMethod]
    public async Task リセット成功後に取消が来てもバランス有効化と電源モードは取消されない()
    {
        using var cts = new CancellationTokenSource();
        var executor = new FakeExecutor(_ => true, args =>
        {
            if (args.StartsWith("-restoredefaultschemes", StringComparison.Ordinal))
            {
                cts.Cancel();
            }
        });
        var overlay = new FakeOverlay();

        var result = await new PowerPlanResetAction(executor, overlay).ExecuteAsync(cts.Token);

        Assert.AreEqual(MaintenanceActionStatus.Success, result.Status);
        Assert.AreEqual(6, executor.Calls.Count);
        Assert.IsTrue(executor.Calls.Skip(1).All(c => !c.Token.CanBeCanceled));
        Assert.AreEqual(1, overlay.SetCalls.Count);
    }

    private sealed class ThrowingOnCancelExecutor(CancellationTokenSource cts) : ICommandExecutor
    {
        public int Calls { get; private set; }

        public Task<CommandExecutionResult> RunAsync(
            string fileName,
            string arguments,
            CancellationToken ct = default,
            IProgress<string>? onOutputLine = null,
            TimeSpan? timeout = null)
        {
            Calls++;
            cts.Cancel();
            ct.ThrowIfCancellationRequested();
            throw new InvalidOperationException("取消が反映されていない");
        }
    }
}
