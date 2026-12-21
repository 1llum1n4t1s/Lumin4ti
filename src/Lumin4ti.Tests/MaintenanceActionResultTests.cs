using Lumin4ti.Core.Interfaces;
using Lumin4ti.Core.Models;
using Lumin4ti.UI.ViewModels;

namespace Lumin4ti.Tests;

[TestClass]
public sealed class MaintenanceActionResultTests
{
    [TestMethod]
    public void Explorer再起動失敗は元の成功詳細を保った部分成功になる()
    {
        var result = CommandCategoryViewModel.MarkExplorerRestartFailed(
            MaintenanceActionResult.Ok("  - 設定変更済み"),
            "  - Explorer再起動失敗");

        Assert.AreEqual(MaintenanceActionStatus.Partial, result.Status);
        Assert.IsFalse(result.Success);
        StringAssert.Contains(result.Detail, "設定変更済み");
        StringAssert.Contains(result.Detail, "Explorer再起動失敗");
    }
}
