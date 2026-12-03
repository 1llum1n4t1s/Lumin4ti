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

    [TestMethod]
    public async Task リセットとバランス有効化がこの順で成功すれば成功を返す()
    {
        var executor = new FakeExecutor(_ => true);

        var result = await new PowerPlanResetAction(executor).ExecuteAsync();

        Assert.AreEqual(MaintenanceActionStatus.Success, result.Status);
        Assert.AreEqual(2, executor.Calls.Count);
        Assert.AreEqual("powercfg.exe", executor.Calls[0].FileName);
        Assert.AreEqual("-restoredefaultschemes", executor.Calls[0].Arguments);
        Assert.AreEqual("powercfg.exe", executor.Calls[1].FileName);
        Assert.AreEqual("/setactive 381b4222-f694-41f0-9685-ff5bb260df2e", executor.Calls[1].Arguments);
    }

    [TestMethod]
    public async Task リセットが失敗したらバランス有効化を呼ばず失敗を返す()
    {
        var executor = new FakeExecutor(args => !args.StartsWith("-restoredefaultschemes", StringComparison.Ordinal));

        var result = await new PowerPlanResetAction(executor).ExecuteAsync();

        Assert.AreEqual(MaintenanceActionStatus.Failed, result.Status);
        Assert.AreEqual(1, executor.Calls.Count);
        StringAssert.Contains(result.Detail, "DENIED");
    }

    [TestMethod]
    public async Task リセット成功後にバランス有効化が失敗したら部分成功を返す()
    {
        var executor = new FakeExecutor(args => !args.StartsWith("/setactive", StringComparison.Ordinal));

        var result = await new PowerPlanResetAction(executor).ExecuteAsync();

        Assert.AreEqual(MaintenanceActionStatus.Partial, result.Status);
        Assert.IsFalse(result.Success);
        Assert.AreEqual(2, executor.Calls.Count);
        StringAssert.Contains(result.Detail, "DENIED");
    }

    [TestMethod]
    public async Task 開始前のキャンセルは何も実行せず中止を返す()
    {
        var executor = new FakeExecutor(_ => true);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var result = await new PowerPlanResetAction(executor).ExecuteAsync(cts.Token);

        Assert.AreEqual(MaintenanceActionStatus.Canceled, result.Status);
        Assert.AreEqual(0, executor.Calls.Count);
    }

    [TestMethod]
    public async Task リセット中のキャンセルは中止を返しバランス有効化へ進まない()
    {
        using var cts = new CancellationTokenSource();
        var throwing = new ThrowingOnCancelExecutor(cts);

        var result = await new PowerPlanResetAction(throwing).ExecuteAsync(cts.Token);

        Assert.AreEqual(MaintenanceActionStatus.Canceled, result.Status);
        Assert.AreEqual(1, throwing.Calls);
    }

    [TestMethod]
    public async Task リセット成功後に取消が来てもバランス有効化は取消されない()
    {
        using var cts = new CancellationTokenSource();
        var executor = new FakeExecutor(_ => true, args =>
        {
            if (args.StartsWith("-restoredefaultschemes", StringComparison.Ordinal))
            {
                cts.Cancel();
            }
        });

        var result = await new PowerPlanResetAction(executor).ExecuteAsync(cts.Token);

        Assert.AreEqual(MaintenanceActionStatus.Success, result.Status);
        Assert.AreEqual(2, executor.Calls.Count);
        Assert.IsFalse(executor.Calls[1].Token.CanBeCanceled);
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
