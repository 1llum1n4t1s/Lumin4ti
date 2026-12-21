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

    private static readonly Guid BestPerformance = Guid.Parse("ded574b5-45a0-4f42-8737-46345c09c238");
    private static readonly Guid BestEfficiency = Guid.Parse("961cc777-2547-4f9d-8174-7d86181b8a7a");

    /// <summary>実 API を呼ばない電源モードの偽物。既定は設定成功・読み戻しも設定値どおり。</summary>
    private sealed class FakePowerModes : IPowerModeSettings
    {
        public uint SetResult { get; init; }
        public uint? BatterySetResult { get; init; }
        public uint GetResult { get; init; }
        public Guid? ReadBack { get; init; }
        public bool Missing { get; init; }
        public List<(bool Battery, Guid Mode)> SetCalls { get; } = [];
        private readonly Dictionary<bool, Guid> _current = [];

        public uint Set(bool battery, Guid mode)
        {
            if (Missing)
            {
                throw new EntryPointNotFoundException("PowerSetUserConfiguredACPowerMode");
            }

            SetCalls.Add((battery, mode));
            var result = battery ? BatterySetResult ?? SetResult : SetResult;
            if (result == 0)
            {
                _current[battery] = mode;
            }
            return result;
        }

        public uint Get(bool battery, out Guid mode)
        {
            mode = ReadBack ?? _current.GetValueOrDefault(battery);
            return GetResult;
        }
    }

    /// <summary>実 API を呼ばない旧 overlay の偽物。</summary>
    private sealed class FakeOverlay : IPowerOverlayScheme
    {
        public bool? OnBattery { get; init; } = false;
        public uint SetResult { get; init; }
        public bool Missing { get; init; }
        public List<Guid> SetCalls { get; } = [];
        public bool? IsOnBattery() => OnBattery;

        public uint SetActive(Guid scheme)
        {
            if (Missing)
            {
                throw new EntryPointNotFoundException("PowerSetActiveOverlayScheme");
            }

            SetCalls.Add(scheme);
            return SetResult;
        }

        public uint GetEffective(out Guid scheme)
        {
            scheme = SetCalls.LastOrDefault();
            return 0;
        }
    }

    private static PowerPlanResetAction Create(
        ICommandExecutor executor, IPowerModeSettings powerModes, IPowerOverlayScheme? overlay = null) =>
        new(executor, powerModes, overlay ?? new FakeOverlay { Missing = true });

    [TestMethod]
    public async Task リセットとバランス有効化がこの順で成功すれば成功を返す()
    {
        var executor = new FakeExecutor(_ => true);
        var overlay = new FakePowerModes();

        var result = await Create(executor, overlay).ExecuteAsync();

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
            new[] { (false, BestPerformance), (true, BestEfficiency) }, overlay.SetCalls);
        StringAssert.Contains(result.Detail, "電源接続時の電源モードを最適なパフォーマンスにしました");
        StringAssert.Contains(result.Detail, "バッテリー時の電源モードを最適な電力効率にしました");
        StringAssert.Contains(result.Detail, "画面オフとスリープの時間を設定しました");
    }

    [TestMethod]
    public async Task 片方の電源モードが失敗してももう片方は設定して部分成功を返す()
    {
        var overlay = new FakePowerModes { BatterySetResult = 87 };

        var result = await Create(new FakeExecutor(_ => true), overlay).ExecuteAsync();

        Assert.AreEqual(MaintenanceActionStatus.Partial, result.Status);
        Assert.AreEqual(2, overlay.SetCalls.Count);
        StringAssert.Contains(result.Detail, "電源接続時の電源モードを最適なパフォーマンスにしました");
        StringAssert.Contains(result.Detail, "バッテリー時の電源モードの設定に失敗しました (エラー 87)");
    }

    [TestMethod]
    public async Task タイムアウトの設定が一部失敗したら全項目を試して失敗項目付きで部分成功を返す()
    {
        var executor = new FakeExecutor(args => !args.StartsWith("/change standby-timeout-ac", StringComparison.Ordinal));
        var overlay = new FakePowerModes();

        var result = await Create(executor, overlay).ExecuteAsync();

        Assert.AreEqual(MaintenanceActionStatus.Partial, result.Status);
        Assert.AreEqual(6, executor.Calls.Count);
        Assert.IsTrue(executor.Calls.Skip(2).All(c => !c.Token.CanBeCanceled));
        StringAssert.Contains(result.Detail, "電源接続時のスリープ なし");
        StringAssert.Contains(result.Detail, "DENIED");
        Assert.AreEqual(2, overlay.SetCalls.Count);
    }

    [TestMethod]
    public async Task タイムアウトの設定が失敗し電源モードも失敗すれば両方を詳細に残す()
    {
        var executor = new FakeExecutor(args => !args.StartsWith("/change monitor-timeout-dc", StringComparison.Ordinal));
        var overlay = new FakePowerModes { SetResult = 87 };

        var result = await Create(executor, overlay).ExecuteAsync();

        Assert.AreEqual(MaintenanceActionStatus.Partial, result.Status);
        StringAssert.Contains(result.Detail, "バッテリー時の画面オフ 15 分");
        StringAssert.Contains(result.Detail, "電源モードの設定に失敗");
    }

    [TestMethod]
    public async Task リセットが失敗したらバランス有効化も電源モードも呼ばず失敗を返す()
    {
        var executor = new FakeExecutor(args => !args.StartsWith("-restoredefaultschemes", StringComparison.Ordinal));
        var overlay = new FakePowerModes();

        var result = await Create(executor, overlay).ExecuteAsync();

        Assert.AreEqual(MaintenanceActionStatus.Failed, result.Status);
        Assert.AreEqual(1, executor.Calls.Count);
        Assert.AreEqual(0, overlay.SetCalls.Count);
        StringAssert.Contains(result.Detail, "DENIED");
    }

    [TestMethod]
    public async Task リセット成功後にバランス有効化が失敗したら電源モードを触らず部分成功を返す()
    {
        var executor = new FakeExecutor(args => !args.StartsWith("/setactive", StringComparison.Ordinal));
        var overlay = new FakePowerModes();

        var result = await Create(executor, overlay).ExecuteAsync();

        Assert.AreEqual(MaintenanceActionStatus.Partial, result.Status);
        Assert.IsFalse(result.Success);
        Assert.AreEqual(2, executor.Calls.Count);
        Assert.AreEqual(0, overlay.SetCalls.Count);
        StringAssert.Contains(result.Detail, "DENIED");
    }

    [TestMethod]
    public async Task 電源モードの設定が失敗したら部分成功を返す()
    {
        var overlay = new FakePowerModes { SetResult = 87 };

        var result = await Create(new FakeExecutor(_ => true), overlay).ExecuteAsync();

        Assert.AreEqual(MaintenanceActionStatus.Partial, result.Status);
        StringAssert.Contains(result.Detail, "設定に失敗");
        StringAssert.Contains(result.Detail, "87");
    }

    [TestMethod]
    public async Task 電源モードを読み戻せなければ部分成功を返す()
    {
        var overlay = new FakePowerModes { GetResult = 5 };

        var result = await Create(new FakeExecutor(_ => true), overlay).ExecuteAsync();

        Assert.AreEqual(MaintenanceActionStatus.Partial, result.Status);
        StringAssert.Contains(result.Detail, "読み戻せません");
    }

    [TestMethod]
    public async Task 電源モードの読み戻しが設定値と違えば部分成功を返す()
    {
        var other = Guid.Empty;
        var overlay = new FakePowerModes { ReadBack = other };

        var result = await Create(new FakeExecutor(_ => true), overlay).ExecuteAsync();

        Assert.AreEqual(MaintenanceActionStatus.Partial, result.Status);
        StringAssert.Contains(result.Detail, "最適なパフォーマンスになっていません");
        StringAssert.Contains(result.Detail, other.ToString());
    }

    [TestMethod]
    public async Task 電源モードのAPIがどちらも無いOSでは省略した旨を書き電源プランの結果だけを返す()
    {
        var overlay = new FakePowerModes { Missing = true };

        var result = await Create(new FakeExecutor(_ => true), overlay).ExecuteAsync();

        Assert.AreEqual(MaintenanceActionStatus.Success, result.Status);
        StringAssert.Contains(result.Detail, "省略");
        StringAssert.Contains(result.Detail, "電源プランを既定へリセット");
    }

    [TestMethod]
    [DataRow(false, "ded574b5-45a0-4f42-8737-46345c09c238", "電源接続時の電源モードを最適なパフォーマンス", "バッテリー時の電源モードは変えていません")]
    [DataRow(true, "961cc777-2547-4f9d-8174-7d86181b8a7a", "バッテリー時の電源モードを最適な電力効率", "電源接続時の電源モードは変えていません")]
    public async Task AC_DCを分けるAPIが無ければ今の電源の側だけを旧APIで設定する(
        bool onBattery, string mode, string applied, string untouched)
    {
        var overlay = new FakeOverlay { OnBattery = onBattery };

        var result = await Create(new FakeExecutor(_ => true), new FakePowerModes { Missing = true }, overlay).ExecuteAsync();

        Assert.AreEqual(MaintenanceActionStatus.Success, result.Status);
        CollectionAssert.AreEqual(new[] { Guid.Parse(mode) }, overlay.SetCalls);
        StringAssert.Contains(result.Detail, applied);
        StringAssert.Contains(result.Detail, untouched);
    }

    [TestMethod]
    public async Task 旧APIの設定失敗と電源状態の判定不能は部分成功にする()
    {
        var missing = new FakePowerModes { Missing = true };
        var failing = new FakeOverlay { SetResult = 87 };
        var unknown = new FakeOverlay { OnBattery = null };

        var failed = await Create(new FakeExecutor(_ => true), missing, failing).ExecuteAsync();
        var skipped = await Create(new FakeExecutor(_ => true), missing, unknown).ExecuteAsync();

        Assert.AreEqual(MaintenanceActionStatus.Partial, failed.Status);
        StringAssert.Contains(failed.Detail, "87");
        Assert.AreEqual(MaintenanceActionStatus.Partial, skipped.Status);
        Assert.AreEqual(0, unknown.SetCalls.Count);
    }

    [TestMethod]
    public async Task AC_DCを分けるAPIがあれば旧APIは呼ばない()
    {
        var overlay = new FakeOverlay();

        await Create(new FakeExecutor(_ => true), new FakePowerModes(), overlay).ExecuteAsync();

        Assert.AreEqual(0, overlay.SetCalls.Count);
    }

    [TestMethod]
    public async Task 開始前のキャンセルは何も実行せず中止を返す()
    {
        var executor = new FakeExecutor(_ => true);
        var overlay = new FakePowerModes();
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var result = await Create(executor, overlay).ExecuteAsync(cts.Token);

        Assert.AreEqual(MaintenanceActionStatus.Canceled, result.Status);
        Assert.AreEqual(0, executor.Calls.Count);
        Assert.AreEqual(0, overlay.SetCalls.Count);
    }

    [TestMethod]
    public async Task リセット中のキャンセルは中止を返しバランス有効化へ進まない()
    {
        using var cts = new CancellationTokenSource();
        var throwing = new ThrowingOnCancelExecutor(cts);
        var overlay = new FakePowerModes();

        var result = await Create(throwing, overlay).ExecuteAsync(cts.Token);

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
        var overlay = new FakePowerModes();

        var result = await Create(executor, overlay).ExecuteAsync(cts.Token);

        Assert.AreEqual(MaintenanceActionStatus.Success, result.Status);
        Assert.AreEqual(6, executor.Calls.Count);
        Assert.IsTrue(executor.Calls.Skip(1).All(c => !c.Token.CanBeCanceled));
        Assert.AreEqual(2, overlay.SetCalls.Count);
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
