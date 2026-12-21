using Lumin4ti.Core.Interfaces;
using Lumin4ti.Core.Models;
using Lumin4ti.Core.Services.Windows.Actions;

namespace Lumin4ti.Tests;

[TestClass]
public sealed class AutoSpeedupActionTests
{
    private sealed class FakeToggle(
        string id,
        bool? state,
        Func<MaintenanceActionResult>? set = null,
        bool requiresReboot = false) : IMaintenanceToggle
    {
        public bool? State { get; private set; } = state;
        public int SetCalls { get; private set; }
        public string Id => id;
        public string Label => id;
        public string Description => id;
        public CommandCategory Category => CommandCategory.Performance;
        public bool RequiresReboot => requiresReboot;
        public Task<bool?> GetStateAsync(CancellationToken ct = default) => Task.FromResult(State);

        public Task<MaintenanceActionResult> SetStateAsync(bool on, CancellationToken ct = default)
        {
            SetCalls++;
            var result = set?.Invoke() ?? MaintenanceActionResult.Ok();
            if (result.Status is MaintenanceActionStatus.Success or MaintenanceActionStatus.Partial)
            {
                State = on;
            }
            return Task.FromResult(result);
        }
    }

    private sealed class FakeAction(string id, Func<MaintenanceActionResult>? run = null) : IMaintenanceAction
    {
        public int Calls { get; private set; }
        public string Id => id;
        public string Label => id;
        public string Description => id;
        public CommandCategory Category => CommandCategory.Performance;
        public bool RequiresReboot => false;

        public Task<MaintenanceActionResult> ExecuteAsync(CancellationToken ct = default)
        {
            Calls++;
            return Task.FromResult(run?.Invoke() ?? MaintenanceActionResult.Ok());
        }
    }

    private sealed class FakeBatch(Func<MaintenanceActionResult>? run = null) : IMaintenanceBatchSetting
    {
        public List<bool> Applied { get; } = [];
        public string Id => "batch";
        public string Label => "batch";
        public string Description => "batch";
        public CommandCategory Category => CommandCategory.Performance;
        public bool RequiresReboot => false;

        public Task<MaintenanceActionResult> ApplyAsync(bool enabled, CancellationToken ct = default)
        {
            Applied.Add(enabled);
            return Task.FromResult(run?.Invoke() ?? MaintenanceActionResult.Ok());
        }
    }

    /// <summary>この PC では意味を持たないと状態照会で分かるトグル。</summary>
    private sealed class NotApplicableToggle : IMaintenanceToggle
    {
        public int SetCalls { get; private set; }
        public string Id => "na";
        public string Label => "na";
        public string Description => "na";
        public CommandCategory Category => CommandCategory.Performance;
        public bool RequiresReboot => false;
        public string? NotApplicableReason => "前提が無いため";
        public Task<bool?> GetStateAsync(CancellationToken ct = default) => Task.FromResult<bool?>(null);

        public Task<MaintenanceActionResult> SetStateAsync(bool on, CancellationToken ct = default)
        {
            SetCalls++;
            return Task.FromResult(MaintenanceActionResult.Ok());
        }
    }

    private sealed class SyncProgress(List<string> lines) : IProgress<string>
    {
        public void Report(string value) => lines.Add(value);
    }

    [TestMethod]
    public async Task OFF目標の項目は現在ONならOFFにし現在OFFならスキップする()
    {
        var on = new FakeToggle("on", true);
        var off = new FakeToggle("off", false);

        var result = await new AutoSpeedupAction(
            [new AutoSpeedupStep(on, TargetState: false), new AutoSpeedupStep(off, TargetState: false)]).ExecuteAsync();

        Assert.AreEqual(MaintenanceActionStatus.Success, result.Status);
        Assert.AreEqual(1, on.SetCalls);
        Assert.AreEqual(false, on.State);
        Assert.AreEqual(0, off.SetCalls);
        StringAssert.Contains(result.Detail, "適用 1 件");
        StringAssert.Contains(result.Detail, "スキップ 1 件");
    }

    [TestMethod]
    public async Task Actionは状態確認なしで毎回実行し束ねたトグルの後に順に動く()
    {
        var order = new List<string>();
        var toggle = new FakeToggle("toggle", false, () =>
        {
            order.Add("toggle");
            return MaintenanceActionResult.Ok();
        });
        var action = new FakeAction("action", () =>
        {
            order.Add("action");
            return MaintenanceActionResult.Ok();
        });
        var bundle = new AutoSpeedupAction([new AutoSpeedupStep(toggle), new AutoSpeedupStep(action)]);

        var first = await bundle.ExecuteAsync();
        var second = await bundle.ExecuteAsync();

        Assert.AreEqual(MaintenanceActionStatus.Success, first.Status);
        Assert.AreEqual(MaintenanceActionStatus.Success, second.Status);
        Assert.AreEqual(2, action.Calls);
        CollectionAssert.AreEqual(new[] { "toggle", "action", "action" }, order);
        CollectionAssert.AreEqual(new[] { "toggle", "action" }, bundle.BundledItemIds.ToArray());
    }

    [TestMethod]
    public async Task Actionの部分成功や失敗や例外は成功に数えない()
    {
        var partial = await new AutoSpeedupAction(
            [new AutoSpeedupStep(new FakeAction("a", () => MaintenanceActionResult.Partial("  - 一部")))]).ExecuteAsync();
        var failed = await new AutoSpeedupAction(
            [new AutoSpeedupStep(new FakeAction("a", () => MaintenanceActionResult.Fail("NG")))]).ExecuteAsync();
        var throwing = await new AutoSpeedupAction(
            [new AutoSpeedupStep(new FakeToggle("t", true)), new AutoSpeedupStep(new FakeAction("a", () => throw new InvalidOperationException("BOOM")))]).ExecuteAsync();

        Assert.AreEqual(MaintenanceActionStatus.Partial, partial.Status);
        Assert.AreEqual(MaintenanceActionStatus.Failed, failed.Status);
        Assert.AreEqual(MaintenanceActionStatus.Partial, throwing.Status);
        StringAssert.Contains(throwing.Detail, "BOOM");
    }

    [TestMethod]
    public async Task Actionがキャンセルを返したら後続を実行しない()
    {
        var action = new FakeAction("action", () => MaintenanceActionResult.Canceled());
        var after = new FakeToggle("after", false);

        var result = await new AutoSpeedupAction([new AutoSpeedupStep(action), new AutoSpeedupStep(after)]).ExecuteAsync();

        Assert.AreEqual(MaintenanceActionStatus.Canceled, result.Status);
        Assert.AreEqual(0, after.SetCalls);
    }

    [TestMethod]
    public async Task 適用済みはスキップし未適用だけをONにして成功を返す()
    {
        var done = new FakeToggle("done", true);
        var todo = new FakeToggle("todo", false);
        var lines = new List<string>();

        var result = await new AutoSpeedupAction([done, todo]).ExecuteAsync(new SyncProgress(lines));

        Assert.AreEqual(MaintenanceActionStatus.Success, result.Status);
        Assert.AreEqual(0, done.SetCalls);
        Assert.AreEqual(1, todo.SetCalls);
        Assert.AreEqual(true, todo.State);
        Assert.IsTrue(lines.Any(l => l.Contains("todo") && l.Contains("適用しました")));
        Assert.IsTrue(lines.Any(l => l.Contains("done") && l.Contains("スキップ")));
        StringAssert.Contains(result.Detail, "適用 1 件");
    }

    [TestMethod]
    public async Task すべて適用済みなら何も変更せず成功を返す()
    {
        var a = new FakeToggle("a", true);
        var b = new FakeToggle("b", true);

        var result = await new AutoSpeedupAction([a, b]).ExecuteAsync();

        Assert.AreEqual(MaintenanceActionStatus.Success, result.Status);
        Assert.AreEqual(0, a.SetCalls + b.SetCalls);
    }

    [TestMethod]
    public async Task 一部が失敗や例外や判定不能でも残りを続けて部分成功を返す()
    {
        var failing = new FakeToggle("failing", false, () => MaintenanceActionResult.Fail("DENIED"));
        var throwing = new FakeToggle("throwing", false, () => throw new InvalidOperationException("BOOM"));
        var unknown = new FakeToggle("unknown", null);
        var ok = new FakeToggle("ok", false);

        var result = await new AutoSpeedupAction([failing, throwing, unknown, ok]).ExecuteAsync();

        Assert.AreEqual(MaintenanceActionStatus.Partial, result.Status);
        Assert.IsFalse(result.Success);
        Assert.AreEqual(1, ok.SetCalls);
        Assert.AreEqual(0, unknown.SetCalls);
        StringAssert.Contains(result.Detail, "DENIED");
        StringAssert.Contains(result.Detail, "BOOM");
        StringAssert.Contains(result.Detail, "失敗 2 件");
        StringAssert.Contains(result.Detail, "判定不能 1 件");
    }

    [TestMethod]
    public async Task すべて失敗したときは失敗を返す()
    {
        var a = new FakeToggle("a", false, () => MaintenanceActionResult.Fail("NG"));

        var result = await new AutoSpeedupAction([a]).ExecuteAsync();

        Assert.AreEqual(MaintenanceActionStatus.Failed, result.Status);
    }

    [TestMethod]
    public async Task すべて判定不能のときは失敗を返す()
    {
        var a = new FakeToggle("a", null);
        var b = new FakeToggle("b", null);

        var result = await new AutoSpeedupAction([a, b]).ExecuteAsync();

        Assert.AreEqual(MaintenanceActionStatus.Failed, result.Status);
        Assert.AreEqual(0, a.SetCalls + b.SetCalls);
    }

    [TestMethod]
    public async Task 項目の一部適用は成功に数えず部分成功にする()
    {
        var half = new FakeToggle("half", false, () => MaintenanceActionResult.Partial("  - 再起動が必要"));

        var result = await new AutoSpeedupAction([half]).ExecuteAsync();

        Assert.AreEqual(MaintenanceActionStatus.Partial, result.Status);
    }

    [TestMethod]
    public async Task 開始前のキャンセルは後続を実行せず中止を返す()
    {
        var first = new FakeToggle("first", false);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var result = await new AutoSpeedupAction([first]).ExecuteAsync(cts.Token);

        Assert.AreEqual(MaintenanceActionStatus.Canceled, result.Status);
        Assert.AreEqual(0, first.SetCalls);
    }

    [TestMethod]
    public async Task 項目の実行中にキャンセルされたら次の項目へ進まない()
    {
        using var cts = new CancellationTokenSource();
        var first = new FakeToggle("first", false, () =>
        {
            cts.Cancel();
            return MaintenanceActionResult.Ok();
        });
        var second = new FakeToggle("second", false);

        var result = await new AutoSpeedupAction([first, second]).ExecuteAsync(cts.Token);

        Assert.AreEqual(MaintenanceActionStatus.Canceled, result.Status);
        Assert.AreEqual(1, first.SetCalls);
        Assert.AreEqual(0, second.SetCalls);
    }

    [TestMethod]
    public async Task 項目がキャンセルを返したら後続を実行しない()
    {
        var first = new FakeToggle("first", false, () => MaintenanceActionResult.Canceled());
        var second = new FakeToggle("second", false);

        var result = await new AutoSpeedupAction([first, second]).ExecuteAsync();

        Assert.AreEqual(MaintenanceActionStatus.Canceled, result.Status);
        Assert.AreEqual(0, second.SetCalls);
    }

    [TestMethod]
    public async Task 一括設定は指定した方向で毎回適用する()
    {
        var batch = new FakeBatch();
        var bundle = new AutoSpeedupAction([new AutoSpeedupStep(batch, TargetState: false)]);

        var first = await bundle.ExecuteAsync();
        var second = await bundle.ExecuteAsync();

        Assert.AreEqual(MaintenanceActionStatus.Success, first.Status);
        Assert.AreEqual(MaintenanceActionStatus.Success, second.Status);
        CollectionAssert.AreEqual(new[] { false, false }, batch.Applied);
    }

    [TestMethod]
    public async Task 一括設定の部分成功は部分成功にする()
    {
        var batch = new FakeBatch(() => MaintenanceActionResult.Partial("  - 一部のアプリを変更できませんでした"));

        var result = await new AutoSpeedupAction([new AutoSpeedupStep(batch, TargetState: false)]).ExecuteAsync();

        Assert.AreEqual(MaintenanceActionStatus.Partial, result.Status);
    }

    [TestMethod]
    public async Task 対象外の項目はスキップして失敗に数えない()
    {
        var notApplicable = new NotApplicableToggle();
        var todo = new FakeToggle("todo", false);

        var result = await new AutoSpeedupAction([notApplicable, todo]).ExecuteAsync();

        Assert.AreEqual(MaintenanceActionStatus.Success, result.Status);
        Assert.AreEqual(0, notApplicable.SetCalls);
        Assert.AreEqual(1, todo.SetCalls);
        StringAssert.Contains(result.Detail, "前提が無いため");
        StringAssert.Contains(result.Detail, "対象外 1 件");
        StringAssert.Contains(result.Detail, "判定不能 0 件");
    }

    [TestMethod]
    public void 再起動の要否は束ねた項目のいずれかが必要なら必要になる()
    {
        Assert.IsFalse(new AutoSpeedupAction([new FakeToggle("a", false)]).RequiresReboot);
        Assert.IsTrue(new AutoSpeedupAction(
            [new FakeToggle("a", false), new FakeToggle("b", false, requiresReboot: true)]).RequiresReboot);
    }
}
