using Lumin4ti.Core.Interfaces;
using Lumin4ti.Core.Models;
using Lumin4ti.Core.Services;
using Lumin4ti.Core.Services.Windows.Actions;

namespace Lumin4ti.Tests;

[TestClass]
public sealed class DefenderActionTests
{
    private sealed class RecordingExecutor(params CommandExecutionResult[] results) : ICommandExecutor
    {
        private readonly Queue<CommandExecutionResult> _results = new(results);

        public List<(string FileName, string Arguments, CancellationToken Token)> Calls { get; } = [];

        public Task<CommandExecutionResult> RunAsync(
            string fileName,
            string arguments,
            CancellationToken ct = default,
            IProgress<string>? onOutputLine = null,
            TimeSpan? timeout = null)
        {
            Calls.Add((fileName, arguments, ct));
            return Task.FromResult(_results.Dequeue());
        }
    }

    [TestMethod]
    public void MpCmdRunは最新のPlatform版を選ぶ()
    {
        var oldDirectory = @"C:\ProgramData\Microsoft\Windows Defender\Platform\4.18.9.0-0";
        var latestDirectory = @"C:\ProgramData\Microsoft\Windows Defender\Platform\4.18.10.0-0";
        var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            Path.Combine(oldDirectory, "MpCmdRun.exe"),
            Path.Combine(latestDirectory, "MpCmdRun.exe"),
        };

        var selected = DefenderCommandSupport.SelectMpCmdRunPath(
            [oldDirectory, latestDirectory],
            @"C:\Program Files\Windows Defender\MpCmdRun.exe",
            existing.Contains);

        Assert.AreEqual(Path.Combine(latestDirectory, "MpCmdRun.exe"), selected);
    }

    [TestMethod]
    public void MpCmdRunは信頼検証に失敗した最新版を選ばない()
    {
        var oldDirectory = @"C:\ProgramData\Microsoft\Windows Defender\Platform\4.18.9.0-0";
        var latestDirectory = @"C:\ProgramData\Microsoft\Windows Defender\Platform\4.18.10.0-0";
        var trusted = Path.Combine(oldDirectory, "MpCmdRun.exe");

        var selected = DefenderCommandSupport.SelectMpCmdRunPath(
            [oldDirectory, latestDirectory],
            @"C:\Program Files\Windows Defender\MpCmdRun.exe",
            path => path.Equals(trusted, StringComparison.OrdinalIgnoreCase));

        Assert.AreEqual(trusted, selected);
    }

    [TestMethod]
    public async Task 動的シグネチャを削除してから定義の更新を確認する()
    {
        var executor = new RecordingExecutor(Available(), Success(), Success() with { StandardOutput = "Signature update finished. No updates needed" });
        var action = new DefenderSignatureUpdateAction(executor, () => @"C:\Defender\MpCmdRun.exe");

        var result = await action.ExecuteAsync();

        Assert.IsTrue(result.Success);
        Assert.AreEqual(3, executor.Calls.Count);
        Assert.AreEqual("-RemoveDefinitions -DynamicSignatures", executor.Calls[1].Arguments);
        Assert.AreEqual("-SignatureUpdate", executor.Calls[2].Arguments);
        StringAssert.Contains(result.Detail, "動的シグネチャの削除: OK");
        StringAssert.Contains(result.Detail, "定義の更新確認: OK");
        Assert.IsFalse(result.Detail.Contains("再取得", StringComparison.Ordinal));
        Assert.IsFalse(executor.Calls[2].Token.CanBeCanceled);
    }

    [TestMethod]
    [DataRow(0, "{\"AMServiceEnabled\":false,\"AntivirusEnabled\":false}", "")]
    [DataRow(1, "", "操作に失敗しました: 0x800106ba")]
    public async Task Defenderサービス無効時は定義の削除も更新もしない(int exitCode, string output, string error)
    {
        var executor = new RecordingExecutor(
            new CommandExecutionResult(exitCode == 0, "powershell.exe", exitCode, output, error));
        var action = new DefenderSignatureUpdateAction(executor, () => @"C:\Defender\MpCmdRun.exe");

        var result = await action.ExecuteAsync();

        Assert.AreEqual(MaintenanceActionStatus.Failed, result.Status);
        StringAssert.Contains(result.Detail, "無効");
        Assert.AreEqual(1, executor.Calls.Count);
    }

    [TestMethod]
    public async Task 利用状態を確認できないだけなら定義の更新を実行する()
    {
        var executor = new RecordingExecutor(Failure(1, "module not found"), Success(), Success());
        var action = new DefenderSignatureUpdateAction(executor, () => @"C:\Defender\MpCmdRun.exe");

        var result = await action.ExecuteAsync();

        Assert.IsTrue(result.Success);
        Assert.AreEqual(3, executor.Calls.Count);
    }

    [TestMethod]
    public async Task 削除がDefender無効で失敗したら更新確認を成功と表示しない()
    {
        var executor = new RecordingExecutor(Failure(1, "module not found"), Failure(2, "hr = 0x800106ba"));
        var action = new DefenderSignatureUpdateAction(executor, () => @"C:\Defender\MpCmdRun.exe");

        var result = await action.ExecuteAsync();

        Assert.AreEqual(MaintenanceActionStatus.Failed, result.Status);
        Assert.IsFalse(result.Detail.Contains("OK", StringComparison.Ordinal));
        Assert.AreEqual(2, executor.Calls.Count);
    }

    [TestMethod]
    public async Task 動的シグネチャの削除に失敗した場合は更新成功でも全体を失敗にする()
    {
        var executor = new RecordingExecutor(Available(), Failure(5, "Access denied"), Success());
        var action = new DefenderSignatureUpdateAction(executor, () => @"C:\Defender\MpCmdRun.exe");

        var result = await action.ExecuteAsync();

        Assert.IsFalse(result.Success);
        StringAssert.Contains(result.Detail, "Access denied");
    }

    [TestMethod]
    public void Defender停止エラーを利用可能状態の案内へ変換する()
    {
        var result = Failure(1, "操作に失敗しました: 0x800106ba");

        Assert.IsTrue(DefenderCommandSupport.IsDefenderUnavailable(result));
        StringAssert.Contains(DefenderCommandSupport.DescribeFailure(result), "Defender Antivirus が無効");
    }

    [TestMethod]
    public async Task 動的シグネチャ削除中のキャンセル後も更新確認を補償実行する()
    {
        using var cts = new CancellationTokenSource();
        var executor = new CancelThenRecoverExecutor(cts);
        var action = new DefenderSignatureUpdateAction(executor, () => @"C:\Defender\MpCmdRun.exe");

        await Assert.ThrowsAsync<OperationCanceledException>(
            () => action.ExecuteAsync(cts.Token));

        Assert.AreEqual(3, executor.Calls.Count);
        Assert.AreEqual(DefenderSignatureUpdateAction.RemoveDefinitionsArguments, executor.Calls[1].Arguments);
        Assert.AreEqual(DefenderSignatureUpdateAction.SignatureUpdateArguments, executor.Calls[2].Arguments);
        Assert.IsFalse(executor.Calls[2].Token.CanBeCanceled,
            "補償用の定義再取得は呼び出し元のキャンセルから独立している必要があります");
    }

    [TestMethod]
    public async Task キャンセル後の定義再取得失敗はキャンセルより失敗を優先する()
    {
        using var cts = new CancellationTokenSource();
        var executor = new CancelThenRecoverExecutor(cts, Failure(9, "signature recovery failed"));
        var action = new DefenderSignatureUpdateAction(executor, () => @"C:\Defender\MpCmdRun.exe");

        var result = await action.ExecuteAsync(cts.Token);

        Assert.AreEqual(MaintenanceActionStatus.Failed, result.Status);
        StringAssert.Contains(result.Detail, "signature recovery failed");
    }

    [TestMethod]
    public void 設定リセットは正しいモジュールと厳格なエラー処理を使う()
    {
        var script = DefenderResetAction.BuildResetScript();

        StringAssert.Contains(script, "Import-Module Defender -ErrorAction Stop");
        StringAssert.Contains(script, "$ErrorActionPreference = 'Stop'");
        StringAssert.Contains(script, "ControlledFolderAccessProtectedFolders");
        StringAssert.Contains(script, "AttackSurfaceReductionOnlyExclusions");
        StringAssert.Contains(script, "Get-MpComputerStatus -ErrorAction Stop");
        StringAssert.Contains(script, "if (-not [bool]$status.AMServiceEnabled)");
        StringAssert.Contains(script, "IsTamperProtected");
        StringAssert.Contains(script, "$after = Get-MpPreference -ErrorAction Stop");
        StringAssert.Contains(script, "$resetAppliedNames = @()");
        StringAssert.Contains(script, "$verifiableNames = @()");
        StringAssert.Contains(script, "if ([bool]$p.$name)");
        StringAssert.Contains(script, "foreach ($name in $verifiableNames)");
        StringAssert.Contains(script, "除外設定が ");
        StringAssert.Contains(script, "主要な保護設定の有効状態を確認しました");
        Assert.IsFalse(script.Contains("[System.IO.File]", StringComparison.Ordinal));
        Assert.IsFalse(script.Contains("バックアップ", StringComparison.Ordinal));
        Assert.IsTrue(script.IndexOf("if ($null -ne $status.IsTamperProtected", StringComparison.Ordinal) <
                      script.IndexOf("$p = Get-MpPreference", StringComparison.Ordinal));
        Assert.IsFalse(script.Contains("Set-Content", StringComparison.Ordinal));
        Assert.IsFalse(script.Contains("ConfigDefender", StringComparison.Ordinal));
        // 進捗の抑止だけを許し、エラーの握りつぶしには使わない。
        StringAssert.Contains(script, "$ProgressPreference = 'SilentlyContinue'");
        Assert.AreEqual(2, script.Split("SilentlyContinue").Length);
    }

    [TestMethod]
    public void Defender利用状態はサービスとアンチウイルス状態を厳格に読む()
    {
        Assert.IsTrue(DefenderResetAction.TryParseAvailability(
            "診断行\n{\"AMServiceEnabled\":true,\"AntivirusEnabled\":false}",
            out var passive));
        Assert.IsTrue(passive.AMServiceEnabled);
        Assert.IsFalse(passive.AntivirusEnabled, "他社製AVによるパッシブモードは許可対象です");

        Assert.IsFalse(DefenderResetAction.TryParseAvailability(
            "{\"AMServiceEnabled\":\"true\",\"AntivirusEnabled\":false}", out _));
        Assert.IsFalse(DefenderResetAction.TryParseAvailability(
            "{\"AMServiceEnabled\":true}", out _));
    }

    [TestMethod]
    public async Task Defenderサービス無効時はリセット前に中止する()
    {
        var executor = new RecordingExecutor(new CommandExecutionResult(
            true,
            "powershell.exe",
            0,
            "{\"AMServiceEnabled\":false,\"AntivirusEnabled\":false}",
            string.Empty));
        var action = new DefenderResetAction(executor);

        var result = await action.ExecuteAsync();

        Assert.IsFalse(result.Success);
        StringAssert.Contains(result.Detail, "サービスが無効");
        Assert.AreEqual(1, executor.Calls.Count);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task リセットは永続バックアップなしで結果と失敗原因を返す(bool success)
    {
        const string commandFailure = "Tamper Protection が有効なため Defender 設定を変更できません。";
        var executor = new RecordingExecutor(
            new(true, "powershell.exe", 0,
                "{\"AMServiceEnabled\":true,\"AntivirusEnabled\":true}", string.Empty),
            success
                ? Success()
                : Failure(1, "#< CLIXML\n" + commandFailure +
                    "\n<Objs Version=\"1.1.0.1\"><Obj><T>System.Management.Automation.ProgressRecord</T></Obj></Objs>"));
        var action = new DefenderResetAction(executor);

        var result = await action.ExecuteAsync();

        Assert.AreEqual(success, result.Success);
        Assert.AreEqual(2, executor.Calls.Count);
        Assert.IsFalse(executor.Calls[1].Token.CanBeCanceled);
        Assert.IsFalse(result.Detail.Contains("バックアップ", StringComparison.Ordinal));
        if (!success)
        {
            StringAssert.StartsWith(result.Detail, "リセットに失敗しました (exit=1)");
            StringAssert.Contains(result.Detail, commandFailure);
            Assert.IsFalse(result.Detail.Contains("<Objs", StringComparison.Ordinal));
        }
    }

    [TestMethod]
    public void Windowsセキュリティリセットは空pipelineを成功扱いしない()
    {
        var script = SecurityAppResetAction.BuildResetScript();

        StringAssert.Contains(script, "$package = @(Get-AppxPackage -Name Microsoft.SecHealthUI -ErrorAction Stop)");
        StringAssert.Contains(script, "if ($package.Count -eq 0)");
        StringAssert.Contains(script, "$package | Reset-AppxPackage -ErrorAction Stop");
        StringAssert.Contains(script, "$ProgressPreference = 'SilentlyContinue'");
        StringAssert.Contains(script, "$packageFamilyName = $package[0].PackageFamilyName");
        StringAssert.Contains(script, "[DateTime]::UtcNow.AddSeconds(30)");
        StringAssert.Contains(script, "$after = @(Get-AppxPackage -Name Microsoft.SecHealthUI -ErrorAction Stop)");
        StringAssert.Contains(script, "if ($matchingAfter.Count -eq 0)");
    }

    [TestMethod]
    public void Windowsセキュリティリセットの失敗表示からCLIXML進捗を除外する()
    {
        var result = new CommandExecutionResult(
            false,
            "powershell.exe",
            1,
            string.Empty,
            "#< CLIXML\n再登録を確認できませんでした。\n<Objs Version=\"1.1.0.1\"><Obj><T>System.Management.Automation.ProgressRecord</T></Obj></Objs>");

        Assert.AreEqual(
            "再登録を確認できませんでした。",
            SecurityAppResetAction.DescribeFailure(result));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void 失敗表示の最終行も秘密値と制御文字を除いて長さを制限する(bool securityApp)
    {
        var result = Failure(1, "前の診断\n\u001b[31mtoken=private-value\u001b[0m\t失敗 " + new string('x', 2000));

        var detail = securityApp
            ? SecurityAppResetAction.DescribeFailure(result)
            : DefenderCommandSupport.DescribeFailure(result);

        StringAssert.Contains(detail, "token=[redacted]");
        Assert.IsFalse(detail.Contains("private-value", StringComparison.Ordinal));
        Assert.IsFalse(detail.Contains("前の診断", StringComparison.Ordinal));
        Assert.IsFalse(detail.Any(char.IsControl));
        Assert.IsTrue(detail.Length <= (securityApp ? 501 : 305));
    }

    private static CommandExecutionResult Success() =>
        new(true, string.Empty, 0, string.Empty, string.Empty);

    private static CommandExecutionResult Available() =>
        Success() with { StandardOutput = "{\"AMServiceEnabled\":true,\"AntivirusEnabled\":true}" };

    private static CommandExecutionResult Failure(int exitCode, string standardError) =>
        new(false, string.Empty, exitCode, string.Empty, standardError);

    private sealed class CancelThenRecoverExecutor(
        CancellationTokenSource cancellation,
        CommandExecutionResult? recoveryResult = null) : ICommandExecutor
    {
        public List<(string Arguments, CancellationToken Token)> Calls { get; } = [];

        public Task<CommandExecutionResult> RunAsync(
            string fileName,
            string arguments,
            CancellationToken ct = default,
            IProgress<string>? onOutputLine = null,
            TimeSpan? timeout = null)
        {
            Calls.Add((arguments, ct));
            if (arguments == DefenderSignatureUpdateAction.RemoveDefinitionsArguments)
            {
                cancellation.Cancel();
                return Task.FromCanceled<CommandExecutionResult>(ct);
            }

            return Task.FromResult(recoveryResult ?? Success());
        }
    }
}
