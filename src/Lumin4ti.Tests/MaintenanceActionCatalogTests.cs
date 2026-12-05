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
            "edge-background-off",
            "power-throttling-off",
            "startup-speedup",
            "power-plan-reset",
            "dwm-reset",
        ];
        CollectionAssert.AreEqual(expected, action.BundledItemIds.ToList());
        Assert.AreSame(action, items.First(item => item.Category == CommandCategory.Performance));
        foreach (var id in action.BundledItemIds)
        {
            var item = items.Single(i => i.Id == id);
            Assert.IsInstanceOfType<IMaintenanceItem>(item, id);
            Assert.AreEqual(CommandCategory.Performance, item.Category, id);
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
            "recall-off",
            "mouse-accel-off",
            "sticky-keys-off",
            "folder-template-general",
            "ceip-off",
            "mpo-off",
            "audio-priority",
            "rdp-framerate",
            "mmagent-prelaunch",
            "uwp-background-off",
            "hibernate-off",
            "paging-executive-reset",
            "menu-delay-zero",
        ];
        foreach (var id in excluded)
        {
            Assert.IsFalse(bundled.Contains(id), id);
        }
    }
}
