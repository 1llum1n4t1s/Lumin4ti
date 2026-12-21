using Lumin4ti.Core.Interfaces;
using Lumin4ti.Core.Models;
using Lumin4ti.Core.Services.Windows;
using Lumin4ti.Core.Services.Windows.Actions;

namespace Lumin4ti.Tests;

[TestClass]
public sealed class SysMainServiceToggleTests
{
    /// <summary>実機の SCM を触らない偽のサービス。開始の種類の変更とコマンドに応じて状態を変え、呼出し順を記録する。</summary>
    private sealed class FakeService(WindowsServiceState? state, WindowsServiceStartType? startType) : ICommandExecutor
    {
        public WindowsServiceState? State { get; private set; } = state;
        public WindowsServiceStartType? StartType { get; private set; } = startType;
        public bool RejectConfig { get; init; }
        public bool RejectControl { get; init; }
        public bool CanStop { get; init; } = true;
        public List<string> Calls { get; } = [];

        public SysMainServiceToggle CreateToggle() =>
            new(this, () => State, () => StartType, SetStartType, () => CanStop);

        private string? SetStartType(WindowsServiceStartType startType)
        {
            Calls.Add($"start-type {startType}");
            if (RejectConfig)
            {
                return "DENIED";
            }

            StartType = startType;
            return null;
        }

        public Task<CommandExecutionResult> RunAsync(
            string fileName,
            string arguments,
            CancellationToken ct = default,
            IProgress<string>? onOutputLine = null,
            TimeSpan? timeout = null)
        {
            var command = $"{fileName} {arguments}";
            Calls.Add(command);
            if (!RejectControl)
            {
                switch (command)
                {
                    case "net.exe start \"SysMain\"":
                        State = WindowsServiceState.Running;
                        break;
                    case "net.exe stop \"SysMain\"":
                        State = WindowsServiceState.Stopped;
                        break;
                    default:
                        throw new InvalidOperationException(command);
                }
            }

            return Task.FromResult(new CommandExecutionResult(
                !RejectControl, command, RejectControl ? 5 : 0, string.Empty, RejectControl ? "DENIED" : string.Empty));
        }
    }

    [TestMethod]
    [DataRow(WindowsServiceState.Running, WindowsServiceStartType.Automatic, true, false)]
    [DataRow(WindowsServiceState.Stopped, WindowsServiceStartType.Disabled, false, false)]
    [DataRow(WindowsServiceState.Stopped, WindowsServiceStartType.Automatic, true, true)]
    [DataRow(WindowsServiceState.Running, WindowsServiceStartType.Manual, true, true)]
    [DataRow(WindowsServiceState.Running, WindowsServiceStartType.Disabled, false, true)]
    public async Task 開始の種類と稼働状態から表示を決める(
        WindowsServiceState state, WindowsServiceStartType startType, bool expected, bool custom)
    {
        var toggle = new FakeService(state, startType).CreateToggle();

        Assert.AreEqual(expected, await toggle.GetStateAsync());
        Assert.AreEqual(custom, toggle.IsCustomState);
    }

    [TestMethod]
    [DataRow(null, WindowsServiceStartType.Automatic)]
    [DataRow(WindowsServiceState.NotInstalled, WindowsServiceStartType.Automatic)]
    [DataRow(WindowsServiceState.Running, null)]
    public async Task 読み取れなければ判定不能にする(WindowsServiceState? state, WindowsServiceStartType? startType)
    {
        var toggle = new FakeService(state, startType).CreateToggle();

        Assert.IsNull(await toggle.GetStateAsync());
        Assert.AreEqual("Toggle.SysMainQueryFailed", toggle.StateDiagnostic?.Key);
        Assert.IsNotNull(toggle.StateFailureReason);
    }

    [TestMethod]
    public async Task OFFは開始を無効にしてから停止する()
    {
        var service = new FakeService(WindowsServiceState.Running, WindowsServiceStartType.Automatic);

        var result = await service.CreateToggle().SetStateAsync(false);

        Assert.AreEqual(MaintenanceActionStatus.Success, result.Status);
        CollectionAssert.AreEqual(new[] { "start-type Disabled", "net.exe stop \"SysMain\"" }, service.Calls);
        Assert.AreEqual(WindowsServiceState.Stopped, service.State);
    }

    [TestMethod]
    public async Task ONは自動開始に戻してから開始する()
    {
        var service = new FakeService(WindowsServiceState.Stopped, WindowsServiceStartType.Disabled);

        var result = await service.CreateToggle().SetStateAsync(true);

        Assert.AreEqual(MaintenanceActionStatus.Success, result.Status);
        CollectionAssert.AreEqual(new[] { "start-type Automatic", "net.exe start \"SysMain\"" }, service.Calls);
        Assert.AreEqual(WindowsServiceState.Running, service.State);
    }

    [TestMethod]
    public async Task 開始の種類を変えられなければ失敗にして停止しない()
    {
        var service = new FakeService(WindowsServiceState.Running, WindowsServiceStartType.Automatic) { RejectConfig = true };

        var result = await service.CreateToggle().SetStateAsync(false);

        Assert.AreEqual(MaintenanceActionStatus.Failed, result.Status);
        Assert.AreEqual(1, service.Calls.Count);
        StringAssert.Contains(result.Detail, "DENIED");
    }

    [TestMethod]
    public async Task 停止できなければ部分成功にする()
    {
        var service = new FakeService(WindowsServiceState.Running, WindowsServiceStartType.Automatic) { RejectControl = true };

        var result = await service.CreateToggle().SetStateAsync(false);

        Assert.AreEqual(MaintenanceActionStatus.Partial, result.Status);
        StringAssert.Contains(result.Detail, "DENIED");
    }

    [TestMethod]
    public async Task 依存サービスが稼働中なら停止せず部分成功にする()
    {
        var service = new FakeService(WindowsServiceState.Running, WindowsServiceStartType.Automatic) { CanStop = false };

        var result = await service.CreateToggle().SetStateAsync(false);

        Assert.AreEqual(MaintenanceActionStatus.Partial, result.Status);
        Assert.AreEqual(1, service.Calls.Count);
    }

    [TestMethod]
    public async Task 状態を確認できなければ何も変更しない()
    {
        var service = new FakeService(null, null);

        var result = await service.CreateToggle().SetStateAsync(false);

        Assert.AreEqual(MaintenanceActionStatus.Failed, result.Status);
        Assert.AreEqual(0, service.Calls.Count);
    }
}
