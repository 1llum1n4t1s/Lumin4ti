using Lumin4ti.Core.Interfaces;
using Lumin4ti.Core.Models;
using Lumin4ti.Core.Services.Windows;
using Lumin4ti.Core.Services.Windows.Actions;
using Lumin4ti.Core.Services.Windows.Cleanup.Handlers;
using Lumin4ti.UI.Services;
using Lumin4ti.UI.ViewModels;

namespace Lumin4ti.Tests;

[TestClass]
public sealed class ConfirmedRepairActionTests
{
    private sealed class FakeHandler(CleanupHandlerScan scan) : ICleanupHandler
    {
        public int Runs { get; private set; }
        public CleanupHandlerResult Result { get; init; } = new(CleanupHandlerStatus.Succeeded, Items: 2);
        public string Id => "fake";
        public IReadOnlyList<string> Services => [];
        public Task<CleanupHandlerScan> ScanAsync(CancellationToken ct) => Task.FromResult(scan);

        public Task<CleanupHandlerResult> RunAsync(IProgress<string>? progress, CancellationToken ct)
        {
            Runs++;
            return Task.FromResult(Result);
        }
    }

    private sealed class NoopLease : IDisposable
    {
        public void Dispose() { }
    }

    private static InvalidReferenceRepairAction Create(FakeHandler handler, bool available = true) =>
        new("repair-test", "テスト", "テスト", () => handler, () => available);

    private static FakeHandler Found() => new(new(CleanupHandlerScanState.Found, Items: 2));

    [TestMethod]
    public async Task 走査していなければ何も削除しない()
    {
        var handler = Found();

        var result = await Create(handler).ExecuteAsync();

        Assert.AreEqual(MaintenanceActionStatus.Failed, result.Status);
        Assert.AreEqual(0, handler.Runs);
    }

    [TestMethod]
    public async Task 走査した対象を一度だけ削除する()
    {
        var handler = Found();
        var action = Create(handler);

        var preview = await action.ScanAsync();
        Assert.AreEqual(2, preview.Count);
        Assert.AreEqual(0, handler.Runs);

        Assert.AreEqual(MaintenanceActionStatus.Success, (await action.ExecuteAsync()).Status);
        Assert.AreEqual(MaintenanceActionStatus.Failed, (await action.ExecuteAsync()).Status);
        Assert.AreEqual(1, handler.Runs);
    }

    [TestMethod]
    public async Task 走査結果を捨てたら削除しない()
    {
        var handler = Found();
        var action = Create(handler);
        await action.ScanAsync();

        action.DiscardScan();
        await action.ExecuteAsync();

        Assert.AreEqual(0, handler.Runs);
    }

    [TestMethod]
    public async Task 対話利用者を確認できなければ走査しない()
    {
        var handler = Found();

        var preview = await Create(handler, available: false).ScanAsync();

        Assert.AreEqual(0, preview.Count);
        Assert.AreEqual(MaintenanceActionStatus.Failed, preview.Result.Status);
    }

    [TestMethod]
    public async Task 一部だけ削除できたら部分成功にする()
    {
        var handler = new FakeHandler(new(CleanupHandlerScanState.Found, Items: 2))
        {
            Result = new(CleanupHandlerStatus.Partial, Items: 1),
        };
        var action = Create(handler);
        await action.ScanAsync();

        Assert.AreEqual(MaintenanceActionStatus.Partial, (await action.ExecuteAsync()).Status);
    }

    [TestMethod]
    public async Task 画面では件数を確認してから削除しやめれば削除しない()
    {
        var handler = Found();
        var category = new CommandCategoryViewModel(
            new MaintenanceActionCatalog([Create(handler)]),
            new MaintenanceOperationCoordinator(() => new NoopLease()),
            CommandCategory.Repair, "", "");
        var card = category.Items.Single();

        await card.RunCommand.ExecuteAsync(null);
        Assert.IsTrue(card.IsAwaitingConfirmation);
        Assert.AreEqual(0, handler.Runs);

        card.DismissConfirmCommand.Execute(null);
        Assert.IsFalse(card.IsAwaitingConfirmation);
        Assert.AreEqual(0, handler.Runs);

        await card.RunCommand.ExecuteAsync(null);
        await card.ConfirmCommand.ExecuteAsync(null);
        Assert.IsFalse(card.IsAwaitingConfirmation);
        Assert.AreEqual(1, handler.Runs);
    }
}
