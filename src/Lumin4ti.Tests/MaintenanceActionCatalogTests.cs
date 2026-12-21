using Lumin4ti.Core.Interfaces;
using Lumin4ti.Core.Models;
using Lumin4ti.Core.Services.Windows;
using Lumin4ti.Core.Services.Windows.Actions;

namespace Lumin4ti.Tests;

[TestClass]
public sealed class MaintenanceActionCatalogTests
{
    private sealed class NoopExecutor : ICommandExecutor
    {
        public Task<CommandExecutionResult> RunAsync(string fileName, string arguments, CancellationToken ct = default, IProgress<string>? onOutputLine = null, TimeSpan? timeout = null) =>
            Task.FromResult(new CommandExecutionResult(true, $"{fileName} {arguments}", 0, string.Empty, string.Empty));
    }

    private static MaintenanceActionCatalog CreateCatalog() => new(new NoopExecutor());

    [TestMethod]
    public void 復活対象以外の復元不能な削除アクションはカタログへ登録しない()
    {
        var ids = CreateCatalog().Items.Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
        string[] removedIds =
        [
            "gpu-preference-reset",
            "remove-ghost-packages",
            "event-log-clear",
            "wu-component-cleanup",
            "cleanup-drive-root-leftovers",
            "cleanup-outlook-offline-cache",
            "cleanup-nul-files",
            "cleanup-recycle-bin",
            "svchost-split-threshold",
        ];

        foreach (var id in removedIds)
        {
            Assert.IsFalse(ids.Contains(id), id);
        }
    }

    [TestMethod]
    public void おまかせ高速化は許可した項目だけをカタログ内の同じ項目で束ねる()
    {
        var items = CreateCatalog().Items;
        var action = items.OfType<AutoSpeedupAction>().Single();
        string[] expected =
        [
            "mmagent-memory-compression",
            "mmagent-launch-prefetch",
            "mmagent-page-combining",
            "mmagent-prelaunch",
            "edge-background-off",
            "recall-off",
            "power-throttling-off",
            "startup-speedup",
            "uwp-background-off",
            "repair-shell-folder-names",
            "tray-icon-reset",
            "paging-executive-reset",
            "nvidia-msi-fix",
            "env-path-sort",
            "power-plan-reset",
            "dwm-reset",
        ];
        CollectionAssert.AreEqual(expected, action.BundledItemIds.ToList());
        Assert.AreSame(action, items.First(item => item.Category == CommandCategory.Performance));
        foreach (var id in action.BundledItemIds)
        {
            Assert.AreEqual(1, items.Count(i => i.Id == id), id);
        }

        Assert.IsInstanceOfType<PowerPlanResetAction>(items.Single(i => i.Id == "power-plan-reset"));
        Assert.IsInstanceOfType<DwmResetAction>(items.Single(i => i.Id == "dwm-reset"));
    }

    [TestMethod]
    public void おまかせ高速化は保護低下や好みや症状向けの項目を束ねない()
    {
        var bundled = CreateCatalog().Items.OfType<AutoSpeedupAction>().Single().BundledItemIds.ToHashSet();
        string[] excluded =
        [
            "vbs-hvci-off",
            "sysmain-service",
            "prefetch-reset",
            "mouse-accel-off",
            "sticky-keys-off",
            "folder-template-general",
            "ceip-off",
            "mpo-off",
            "audio-priority",
            "rdp-framerate",
            "hibernate-off",
            "menu-delay-zero",
        ];
        foreach (var id in excluded)
        {
            Assert.IsFalse(bundled.Contains(id), id);
        }
    }

    [TestMethod]
    public void 不具合を直すための削除は修復カテゴリにまとめてクリーンアップにはSSD最適化だけを残す()
    {
        var items = CreateCatalog().Items;
        string[] repairs =
        [
            "tray-icon-reset",
            "cleanup-shell-cache",
            "cleanup-os-index",
            "repair-dns-cache",
            "repair-invalid-shortcuts",
            "repair-invalid-tasks",
        ];
        var repairIds = items.Where(i => i.Category == CommandCategory.Repair).Select(i => i.Id).ToList();
        CollectionAssert.AreEqual(repairs, repairIds.Skip(repairIds.IndexOf("tray-icon-reset")).Take(repairs.Length).ToArray());

        CollectionAssert.AreEqual(
            new[] { "ssd-trim" },
            items.Where(i => i.Category == CommandCategory.Cleanup).Select(i => i.Id).ToArray());
        Assert.AreEqual(CommandCategory.Performance, items.Single(i => i.Id == "prefetch-reset").Category);
        Assert.IsInstanceOfType<IMaintenanceConfirmedAction>(items.Single(i => i.Id == "repair-invalid-shortcuts"));
        Assert.IsInstanceOfType<IMaintenanceConfirmedAction>(items.Single(i => i.Id == "repair-invalid-tasks"));
    }

    [TestMethod]
    public void MMAgentの項目はSysMainの子にする()
    {
        var items = CreateCatalog().Items;
        var sysMain = items.Single(i => i.Id == "sysmain-service");

        Assert.IsNull(sysMain.ParentId);
        foreach (var id in new[]
                 {
                     "mmagent-memory-compression",
                     "mmagent-page-combining",
                     "mmagent-launch-prefetch",
                     "mmagent-prelaunch",
                 })
        {
            Assert.AreEqual("sysmain-service", items.Single(i => i.Id == id).ParentId, id);
        }

        // 親は子より先に並ぶ。
        Assert.IsTrue(items.ToList().IndexOf(sysMain) < items.ToList().FindIndex(i => i.ParentId == "sysmain-service"));
    }
}
