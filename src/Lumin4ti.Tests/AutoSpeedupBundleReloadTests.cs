using Lumin4ti.Core.Interfaces;
using Lumin4ti.Core.Models;
using Lumin4ti.Core.Services.Windows;
using Lumin4ti.UI.Services;
using Lumin4ti.UI.ViewModels;

namespace Lumin4ti.Tests;

[TestClass]
public sealed class AutoSpeedupBundleReloadTests
{
    private sealed class NoopLease : IDisposable
    {
        public void Dispose() { }
    }

    private sealed class Bundle(IReadOnlyList<string> ids, MaintenanceActionResult? result = null)
        : IMaintenanceAction, IMaintenanceBundle
    {
        public string Id => "bundle";
        public string Label => "束ね";
        public string Description => "束ね";
        public CommandCategory Category => CommandCategory.Performance;
        public bool RequiresReboot => false;
        public IReadOnlyList<string> BundledItemIds => ids;
        public Task<MaintenanceActionResult> ExecuteAsync(CancellationToken ct = default) =>
            Task.FromResult(result ?? MaintenanceActionResult.Ok());
    }

    private sealed class LiveToggle(string id, bool? state, string? parentId = null) : IMaintenanceToggle
    {
        public string Id => id;
        public string Label => id;
        public string Description => id;
        public CommandCategory Category => CommandCategory.Performance;
        public bool RequiresReboot => false;
        public string? ParentId => parentId;
        public Task<bool?> GetStateAsync(CancellationToken ct = default) => Task.FromResult(state);
        public Task<MaintenanceActionResult> SetStateAsync(bool on, CancellationToken ct = default) =>
            Task.FromResult(MaintenanceActionResult.Ok());
    }

    private sealed class LiveChoice(string id, string? value) : IMaintenanceChoice
    {
        public string Id => id;
        public string Label => id;
        public string Description => id;
        public CommandCategory Category => CommandCategory.Performance;
        public bool RequiresReboot => false;
        public IReadOnlyList<MaintenanceChoiceOption> Options { get; } =
            [new("a", "A"), new("b", "B")];
        public Task<string?> GetSelectedValueAsync(CancellationToken ct = default) => Task.FromResult(value);
        public Task<MaintenanceActionResult> SetSelectedValueAsync(string v, CancellationToken ct = default) =>
            Task.FromResult(MaintenanceActionResult.Ok());
    }

    private static CommandCategoryViewModel Create(params IMaintenanceItem[] items) =>
        new(new MaintenanceActionCatalog(items),
            new MaintenanceOperationCoordinator(() => new NoopLease()),
            CommandCategory.Performance, "", "");

    [TestMethod]
    public async Task 束ねたIdのカードだけを実状態へ読み直す()
    {
        var category = Create(
            new Bundle(["bundled"]), new LiveToggle("bundled", true), new LiveToggle("other", true));
        var bundled = category.Items.Single(i => i.Item.Id == "bundled");
        var other = category.Items.Single(i => i.Item.Id == "other");
        bundled.ApplyState(false);
        other.ApplyState(false);

        await category.Items.Single(i => i.Item.Id == "bundle").RunCommand.ExecuteAsync(null);

        Assert.AreEqual(true, bundled.ToggleState);
        Assert.AreEqual(false, other.ToggleState);
    }

    [TestMethod]
    public async Task 親カードの中の子カードと選択式も読み直す()
    {
        var category = Create(
            new Bundle(["child", "choice"]),
            new LiveToggle("parent", true),
            new LiveToggle("child", true, parentId: "parent"),
            new LiveChoice("choice", "b"));
        var parent = category.Items.Single(i => i.Item.Id == "parent");
        var child = parent.Children.Single();
        var choice = category.Items.Single(i => i.Item.Id == "choice");
        parent.ApplyState(true);
        child.ApplyState(false);

        await category.Items.Single(i => i.Item.Id == "bundle").RunCommand.ExecuteAsync(null);

        Assert.AreEqual(true, child.ToggleState);
        Assert.AreEqual("b", choice.SelectedChoice?.Value);
    }

    [TestMethod]
    public void 祖父の項目がOFFなら孫も操作できず案内を出す()
    {
        var category = Create(
            new LiveToggle("root", true),
            new LiveToggle("middle", true, parentId: "root"),
            new LiveToggle("leaf", true, parentId: "middle"));
        var root = category.Items.Single(i => i.Item.Id == "root");
        var middle = root.Children.Single();
        var leaf = middle.Children.Single();
        root.ApplyState(true);
        middle.ApplyState(true);
        leaf.ApplyState(true);
        Assert.AreEqual(string.Empty, leaf.ParentHintText);

        root.ApplyState(false);

        Assert.IsFalse(middle.CanToggle);
        Assert.IsFalse(leaf.CanToggle);
        Assert.AreNotEqual(string.Empty, leaf.ParentHintText);
    }

    [TestMethod]
    public async Task キャンセル結果でも例外を出さず束ねたカードを読み直す()
    {
        var category = Create(
            new Bundle(["bundled"], MaintenanceActionResult.Canceled()), new LiveToggle("bundled", true));
        var bundled = category.Items.Single(i => i.Item.Id == "bundled");
        bundled.ApplyState(false);
        var action = category.Items.Single(i => i.Item.Id == "bundle");

        await action.RunCommand.ExecuteAsync(null);

        Assert.AreEqual(true, bundled.ToggleState);
        Assert.IsFalse(action.IsRunning);
    }
}
