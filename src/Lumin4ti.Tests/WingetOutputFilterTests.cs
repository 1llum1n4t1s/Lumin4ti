using Lumin4ti.Core.Interfaces;
using Lumin4ti.Core.Models;
using Lumin4ti.Core.Services.Windows.Actions;

namespace Lumin4ti.Tests;

[TestClass]
public sealed class WingetOutputFilterTests
{
    private const string OfficialSource =
        """{"Arg":"https://cdn.winget.microsoft.com/cache","Data":"Microsoft.Winget.Source_8wekyb3d8bbwe","Explicit":false,"Identifier":"Microsoft.Winget.Source_8wekyb3d8bbwe","Name":"winget","TrustLevel":["Trusted","StoreOrigin"],"Type":"Microsoft.PreIndexed.Package"}""";

    [TestMethod]
    public void プログレスバーとスピナー行は除外される()
    {
        Assert.IsFalse(WingetUpgradeAction.IsMeaningfulLine("██████████░░  45%"));
        Assert.IsFalse(WingetUpgradeAction.IsMeaningfulLine("▒▒▒▒▒▒"));
        Assert.IsFalse(WingetUpgradeAction.IsMeaningfulLine("-"));
        Assert.IsFalse(WingetUpgradeAction.IsMeaningfulLine("\\"));
        Assert.IsFalse(WingetUpgradeAction.IsMeaningfulLine("   "));
        Assert.IsFalse(WingetUpgradeAction.IsMeaningfulLine("---------------"));
    }

    [TestMethod]
    public void 意味のある行は通過する()
    {
        Assert.IsTrue(WingetUpgradeAction.IsMeaningfulLine("Google Chrome を更新しています"));
        Assert.IsTrue(WingetUpgradeAction.IsMeaningfulLine("インストールが完了しました"));
        Assert.IsTrue(WingetUpgradeAction.IsMeaningfulLine("2 個のパッケージにアップグレードがあります"));
    }

    [TestMethod]
    public void 公式ソースJSONは余計な診断行があっても検証できる()
    {
        var output = $"診断メッセージ{Environment.NewLine}{OfficialSource}{Environment.NewLine}完了";
        var reversedTrustLevel = OfficialSource.Replace(
            "[\"Trusted\",\"StoreOrigin\"]",
            "[\"StoreOrigin\",\"Trusted\"]",
            StringComparison.Ordinal);

        Assert.IsTrue(WingetUpgradeAction.IsOfficialSourceExport(output));
        Assert.IsTrue(WingetUpgradeAction.IsOfficialSourceExport(reversedTrustLevel));
    }

    [TestMethod]
    public void 不正または必須値欠損のソースJSONは拒否する()
    {
        string[] invalidOutputs =
        [
            "{\"Name\":\"winget\"}",
            "{\"Name\":\"winget\"",
            "[]",
        ];

        foreach (var output in invalidOutputs)
        {
            Assert.IsFalse(WingetUpgradeAction.IsOfficialSourceExport(output));
        }
    }

    [TestMethod]
    public void 公式ソースの識別値または信頼レベルが違えば拒否する()
    {
        string[] invalidOutputs =
        [
            OfficialSource.Replace(
                "https://cdn.winget.microsoft.com/cache",
                "https://evil.example/cache",
                StringComparison.Ordinal),
            OfficialSource.Replace(
                "\"Data\":\"Microsoft.Winget.Source_8wekyb3d8bbwe\"",
                "\"Data\":\"Untrusted.Source\"",
                StringComparison.Ordinal),
            OfficialSource.Replace(
                "\"Identifier\":\"Microsoft.Winget.Source_8wekyb3d8bbwe\"",
                "\"Identifier\":\"Untrusted.Source\"",
                StringComparison.Ordinal),
            OfficialSource.Replace(
                "\"Name\":\"winget\"",
                "\"Name\":\"untrusted\"",
                StringComparison.Ordinal),
            OfficialSource.Replace(
                "\"Type\":\"Microsoft.PreIndexed.Package\"",
                "\"Type\":\"Microsoft.Rest.Source\"",
                StringComparison.Ordinal),
            OfficialSource.Replace(
                "[\"Trusted\",\"StoreOrigin\"]",
                "[\"Trusted\"]",
                StringComparison.Ordinal),
            OfficialSource.Replace(
                "[\"Trusted\",\"StoreOrigin\"]",
                "[\"Trusted\",\"StoreOrigin\",\"Other\"]",
                StringComparison.Ordinal),
            OfficialSource.Replace(
                "[\"Trusted\",\"StoreOrigin\"]",
                "[\"Trusted\",\"Trusted\",\"StoreOrigin\"]",
                StringComparison.Ordinal),
        ];

        foreach (var output in invalidOutputs)
        {
            Assert.IsFalse(WingetUpgradeAction.IsOfficialSourceExport(output));
        }
    }

    [TestMethod]
    public void 複数のソースJSONは拒否する()
    {
        Assert.IsFalse(WingetUpgradeAction.IsOfficialSourceExport(
            OfficialSource + Environment.NewLine + OfficialSource));
    }

    [TestMethod]
    public void 必須プロパティの重複は拒否する()
    {
        var duplicateName = OfficialSource.Replace(
            "\"Name\":\"winget\"",
            "\"Name\":\"winget\",\"Name\":\"winget\"",
            StringComparison.Ordinal);

        Assert.IsFalse(WingetUpgradeAction.IsOfficialSourceExport(duplicateName));
    }

    [TestMethod]
    public async Task 公式ソース確認後だけ固定ソースで更新する()
    {
        var executor = new RecordingExecutor(
            Success(OfficialSource),
            Success(PackageTable(("Git", "Git.Git"))),
            Success(PackageTable(("Git", "Git.Git"))),
            Success("Successfully installed"));
        var action = new WingetUpgradeAction(executor);

        var result = await action.ExecuteAsync();

        Assert.IsTrue(result.Success);
        Assert.AreEqual(4, executor.Calls.Count);
        Assert.AreEqual(WingetUpgradeAction.SourceExportArguments, executor.Calls[0].Arguments);
        Assert.AreEqual(WingetUpgradeAction.ListUpgradesArguments, executor.Calls[1].Arguments);
        Assert.AreEqual(WingetUpgradeAction.BuildSearchArguments("Git.Git"), executor.Calls[2].Arguments);
        Assert.AreEqual(WingetUpgradeAction.BuildUpgradeArguments("Git.Git"), executor.Calls[3].Arguments);
        StringAssert.Contains(executor.Calls[3].Arguments, "--id Git.Git --exact");
        Assert.IsFalse(executor.Calls[3].Arguments.Contains("--all", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task 別アプリを指す名前の候補は更新しない()
    {
        var executor = new RecordingExecutor(
            Success(OfficialSource),
            Success(PackageTable(("Git", "Git.Git"))),
            Success(PackageTable(("Coin Miner", "Git.Git"))));
        var action = new WingetUpgradeAction(executor);

        var result = await action.ExecuteAsync();

        Assert.AreEqual(3, executor.Calls.Count);
        Assert.IsFalse(executor.Calls.Any(call =>
            call.Arguments.StartsWith("upgrade ", StringComparison.Ordinal)));
        StringAssert.Contains(result.Detail, "カタログ名「Coin Miner」と一致しないため除外");
    }

    [TestMethod]
    public async Task 更新チャネルが異なる候補は更新しない()
    {
        var executor = new RecordingExecutor(
            Success(OfficialSource),
            Success(PackageTable(("Brave Origin", "Brave.BraveOrigin.Nightly"))),
            Success(PackageTable(("Brave Origin Nightly", "Brave.BraveOrigin.Nightly"))));
        var action = new WingetUpgradeAction(executor);

        var result = await action.ExecuteAsync();

        Assert.AreEqual(MaintenanceActionStatus.Partial, result.Status);
        Assert.AreEqual(3, executor.Calls.Count);
        Assert.IsFalse(executor.Calls.Any(call =>
            call.Arguments.StartsWith("upgrade ", StringComparison.Ordinal)));
        StringAssert.Contains(result.Detail, "安全確認で除外 1 件 / 自動更新の対象外 0 件");
    }

    [TestMethod]
    public async Task カタログ照会失敗はpackage別診断を結果と進捗へ残す()
    {
        var executor = new RecordingExecutor(
            Success(OfficialSource),
            Success(PackageTable(("Git", "Git.Git"))),
            new CommandExecutionResult(
                false,
                string.Empty,
                17,
                "catalog stdout detail",
                "catalog stderr detail"));
        var action = new WingetUpgradeAction(executor);
        var received = new List<string>();

        var result = await action.ExecuteAsync(new InlineProgress<string>(received.Add));

        Assert.AreEqual(MaintenanceActionStatus.Partial, result.Status);
        StringAssert.Contains(result.Detail, "Git [Git.Git]");
        StringAssert.Contains(result.Detail, "exit=17/0x00000011");
        StringAssert.Contains(result.Detail, "stdout=catalog stdout detail");
        StringAssert.Contains(result.Detail, "stderr=catalog stderr detail");
        Assert.IsTrue(received.Any(line => result.Detail.Contains(line, StringComparison.Ordinal)
                                           && line.Contains("Git.Git", StringComparison.Ordinal)
                                           && line.Contains("exit=17/0x00000011", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task 除外があっても残りのpackageは更新する()
    {
        var executor = new RecordingExecutor(
            Success(OfficialSource),
            Success(PackageTable(("Git", "Git.Git"), ("uv", "astral-sh.uv"))),
            Success(PackageTable(("Coin Miner", "Git.Git"))),
            Success(PackageTable(("uv", "astral-sh.uv"))),
            Success("Successfully installed"));
        var action = new WingetUpgradeAction(executor);

        var result = await action.ExecuteAsync();

        Assert.AreEqual(MaintenanceActionStatus.Partial, result.Status);
        StringAssert.Contains(result.Detail, "成功 1 件 / 失敗 0 件 / 安全確認で除外 1 件 / 自動更新の対象外 0 件");
        Assert.AreEqual(
            WingetUpgradeAction.BuildUpgradeArguments("astral-sh.uv"),
            executor.Calls[4].Arguments);
    }

    [TestMethod]
    [DataRow("Brave Origin", "Brave Origin Nightly", false)]
    [DataRow("Microsoft Visual Studio Code", "Visual Studio Code", true)]
    [DataRow("7-Zip 24.09 (x64)", "7-Zip", true)]
    [DataRow("git", "Git", true)]
    [DataRow("Git", "Coin Miner", false)]
    [DataRow("Git", "", false)]
    public void 表記ゆれは許容し別名は拒否する(string installed, string catalog, bool expected) =>
        Assert.AreEqual(expected, WingetUpgradeAction.IsConsistentPackageName(installed, catalog));

    [TestMethod]
    public async Task 公式ソースと不一致なら更新を実行しない()
    {
        var maliciousSource = OfficialSource.Replace(
            "https://cdn.winget.microsoft.com/cache",
            "https://evil.example/cache",
            StringComparison.Ordinal);
        var executor = new RecordingExecutor(Success(maliciousSource));
        var action = new WingetUpgradeAction(executor);

        var result = await action.ExecuteAsync();

        Assert.IsFalse(result.Success);
        Assert.AreEqual(1, executor.Calls.Count);
        StringAssert.Contains(result.Detail, "更新を中止");
    }

    [TestMethod]
    public async Task ソース取得失敗時も更新を実行しない()
    {
        var executor = new RecordingExecutor(
            new CommandExecutionResult(false, string.Empty, 5, string.Empty, "error"));
        var action = new WingetUpgradeAction(executor);

        var result = await action.ExecuteAsync();

        Assert.IsFalse(result.Success);
        Assert.AreEqual(1, executor.Calls.Count);
    }

    [TestMethod]
    public async Task 一部packageだけ更新できた場合は部分成功を返す()
    {
        var executor = new RecordingExecutor(
            Success(OfficialSource),
            Success(PackageTable(("Git", "Git.Git"), ("SimplySign Desktop", "Certum.SmartSignSimplySignDesktop"))),
            Success(PackageTable(("Git", "Git.Git"))),
            Success("Successfully installed"),
            Success(PackageTable(("SimplySign Desktop", "Certum.SmartSignSimplySignDesktop"))),
            new CommandExecutionResult(
                false,
                string.Empty,
                -1978335090,
                "Installer failed with exit code: 0x8a15008e\u0001",
                "The install technology of the newer version is different"));
        var action = new WingetUpgradeAction(executor);
        var received = new List<string>();

        var result = await action.ExecuteAsync(new InlineProgress<string>(received.Add));

        Assert.AreEqual(MaintenanceActionStatus.Partial, result.Status);
        Assert.IsFalse(result.Success);
        StringAssert.Contains(result.Detail, "成功 1 件 / 失敗 1 件 / 安全確認で除外 0 件 / 自動更新の対象外 0 件");
        StringAssert.Contains(result.Detail, "Certum.SmartSignSimplySignDesktop");
        StringAssert.Contains(result.Detail, "exit=-1978335090/0x8A15008E");
        StringAssert.Contains(result.Detail, "stdout=Installer failed with exit code: 0x8a15008e");
        StringAssert.Contains(result.Detail, "stderr=The install technology of the newer version is different");
        StringAssert.Contains(result.Detail, "既存のインストール方式と更新方式が異なる");
        StringAssert.Contains(result.Detail, "公式インストーラー");
        Assert.IsFalse(result.Detail.Contains('\u0001'));
        Assert.IsTrue(received.Any(line => line.Contains("Certum.SmartSignSimplySignDesktop", StringComparison.Ordinal)
                                           && line.Contains("0x8A15008E", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task ライブ出力フィルタは呼出元SynchronizationContextを捕捉しない()
    {
        var executor = new RecordingExecutor(
            Success(OfficialSource),
            Success(PackageTable(("Git", "Git.Git"))),
            Success(PackageTable(("Git", "Git.Git"))),
            Success("更新が完了しました"))
        {
            OutputLines = ["████ 50%", "更新が完了しました"],
        };
        var action = new WingetUpgradeAction(executor);
        var received = new List<string>();
        var context = new CountingSynchronizationContext();
        var previousContext = SynchronizationContext.Current;
        Task<MaintenanceActionResult> execution;

        SynchronizationContext.SetSynchronizationContext(context);
        try
        {
            execution = action.ExecuteAsync(new InlineProgress<string>(received.Add));
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previousContext);
        }

        Assert.IsTrue((await execution).Success);
        Assert.AreEqual(0, context.PostCount);
        CollectionAssert.Contains(received, "更新が完了しました");
        Assert.IsFalse(received.Any(line => line.Contains('█')));
    }

    [TestMethod]
    public void 切り詰められた名前や不正なIDを含む一覧は拒否する()
    {
        Assert.IsFalse(WingetUpgradeAction.TryParsePackageTable(
            PackageTable(("Brave Origin…", "Brave.BraveOrigin.Nightly")),
            out _,
            out var truncatedTableFound));
        Assert.IsTrue(truncatedTableFound);

        Assert.IsFalse(WingetUpgradeAction.TryParsePackageTable(
            PackageTable(("安全でない候補", "invalid;command")),
            out _,
            out var unsafeTableFound));
        Assert.IsTrue(unsafeTableFound);
    }

    [TestMethod]
    public void 表末尾の集計行はpackageとして扱わない()
    {
        var output = PackageTable(("Git", "Git.Git"))
                     + Environment.NewLine
                     + "1 アップグレードを利用できます。";

        Assert.IsTrue(WingetUpgradeAction.TryParsePackageTable(
            output,
            out var packages,
            out var tableFound));
        Assert.IsTrue(tableFound);
        Assert.AreEqual(1, packages.Count);
        Assert.AreEqual("Git.Git", packages[0].Id);
    }

    [TestMethod]
    public void 日本語ヘッダーの全角幅で列位置がずれても解析できる()
    {
        const string output =
            "名前         ID                        バージョン   利用可能\n" +
            "---------------------------------------------------------------\n" +
            "Brave Origin Brave.BraveOrigin.Nightly 150.1.92.141 151.1.94.83\n" +
            "Git          Git.Git                   2.55.0.2     2.55.0.3\n" +
            "2 アップグレードを利用できます。";

        Assert.IsTrue(WingetUpgradeAction.TryParsePackageTable(
            output,
            out var packages,
            out var tableFound));
        Assert.IsTrue(tableFound);
        Assert.AreEqual(2, packages.Count);
        Assert.AreEqual("Brave Origin", packages[0].Name);
        Assert.AreEqual("Brave.BraveOrigin.Nightly", packages[0].Id);
    }

    [TestMethod]
    public void バージョン列の比較接頭辞があっても一覧を解析できる()
    {
        const string output =
            "名前                                ID                              バージョン          利用可能            ソース\n" +
            "------------------------------------------------------------------------------------------------------------------\n" +
            "cloudflared  Cloudflare.cloudflared  2026.10.7  2026.12.0  winget\n" +
            "Python Launcher  Python.Launcher  < 3.15.2  3.15.2  winget\n" +
            "WinMerge x64 (Current user, 64-bit) WinMerge.WinMerge 2.16.60.0 2.16.60.2 winget\n" +
            "12 アップグレードを利用できます。";

        Assert.IsTrue(WingetUpgradeAction.TryParsePackageTable(output, out var packages, out _));
        CollectionAssert.AreEqual(
            new[] { "Cloudflare.cloudflared", "Python.Launcher", "WinMerge.WinMerge" },
            packages.Select(package => package.Id).ToArray());
        CollectionAssert.AreEqual(
            new[] { "cloudflared", "Python Launcher", "WinMerge x64 (Current user, 64-bit)" },
            packages.Select(package => package.Name).ToArray());

        Assert.IsFalse(WingetUpgradeAction.TryParsePackageTable(
            output.Replace("Python.Launcher", "a|b", StringComparison.Ordinal), out _, out _));
        // 比較記号の後が版でない行と、ID が欠けて比較記号が ID 位置に来る行。
        Assert.IsFalse(WingetUpgradeAction.TryParsePackageTable(
            output.Replace("< 3.15.2", "< abc", StringComparison.Ordinal), out _, out _));
        Assert.IsFalse(WingetUpgradeAction.TryParsePackageTable(
            output.Replace("Python Launcher  Python.Launcher", "Python", StringComparison.Ordinal), out _, out _));
    }

    private const int PortableScopeFailure = unchecked((int)0x8A15007D);
    private const int NoApplicableUpgradeFailure = unchecked((int)0x8A150014);
    private const string GuidanceCommand = "winget upgrade --id Mozilla.Firefox --exact --source winget";

    private static CommandExecutionResult Failed(int exitCode, string output = "", string error = "") =>
        new(false, string.Empty, exitCode, output, error);

    private static RecordingExecutor UpgradeSequence(CommandExecutionResult upgrade, string id = "Mozilla.Firefox")
    {
        var table = PackageTable(("Firefox", id));
        return new RecordingExecutor(Success(OfficialSource), Success(table), Success(table), upgrade);
    }

    private sealed class RetryRecorder(Func<string, CancellationToken, Task<UnelevatedWingetRetryResult>> handler)
    {
        public List<string> PackageIds { get; } = [];

        public Task<UnelevatedWingetRetryResult> Invoke(string packageId, CancellationToken ct)
        {
            PackageIds.Add(packageId);
            return handler(packageId, ct);
        }
    }

    private static RetryRecorder RetryReturning(UnelevatedWingetRetryResult result) =>
        new((_, _) => Task.FromResult(result));

    [TestMethod]
    public async Task ポータブルのスコープ失敗だけ通常権限で1回再試行して成功に計上する()
    {
        var retry = RetryReturning(new(true, Success("done"), string.Empty));
        var action = new WingetUpgradeAction(UpgradeSequence(Failed(PortableScopeFailure)), retry.Invoke);
        var received = new List<string>();

        var result = await action.ExecuteAsync(new InlineProgress<string>(received.Add));

        Assert.AreEqual(MaintenanceActionStatus.Success, result.Status);
        CollectionAssert.AreEqual(new[] { "Mozilla.Firefox" }, retry.PackageIds);
        StringAssert.Contains(result.Detail, "成功 1 件 / 失敗 0 件 / 安全確認で除外 0 件 / 自動更新の対象外 0 件");
        StringAssert.Contains(result.Detail, "通常権限で更新完了");
        Assert.IsTrue(received.Any(line => line.Contains("通常権限で再試行しています", StringComparison.Ordinal)));
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(NoApplicableUpgradeFailure)]
    [DataRow(-1978335090)]
    public async Task ポータブル以外の失敗では通常権限で再試行しない(int exitCode)
    {
        var retry = RetryReturning(new(true, Success("done"), string.Empty));
        var action = new WingetUpgradeAction(UpgradeSequence(Failed(exitCode)), retry.Invoke);

        await action.ExecuteAsync();

        Assert.AreEqual(0, retry.PackageIds.Count);
    }

    [TestMethod]
    public async Task 昇格側が成功なら再試行しない()
    {
        var retry = RetryReturning(new(true, Success("done"), string.Empty));
        var action = new WingetUpgradeAction(UpgradeSequence(Success("ok")), retry.Invoke);

        var result = await action.ExecuteAsync();

        Assert.IsTrue(result.Success);
        Assert.AreEqual(0, retry.PackageIds.Count);
    }

    [TestMethod]
    public async Task 再試行も非0なら失敗し再試行側の終了コードと出力を残す()
    {
        var retry = RetryReturning(new(
            true,
            Failed(NoApplicableUpgradeFailure, "retry stdout", "retry stderr"),
            string.Empty));
        var action = new WingetUpgradeAction(UpgradeSequence(Failed(PortableScopeFailure)), retry.Invoke);

        var result = await action.ExecuteAsync();

        Assert.AreEqual(MaintenanceActionStatus.Failed, result.Status);
        Assert.AreEqual(1, retry.PackageIds.Count);
        StringAssert.Contains(result.Detail, "成功 0 件 / 失敗 1 件 / 安全確認で除外 0 件 / 自動更新の対象外 0 件");
        StringAssert.Contains(result.Detail, "exit=-1978335212/0x8A150014");
        StringAssert.Contains(result.Detail, "stdout=retry stdout");
        StringAssert.Contains(result.Detail, "stderr=retry stderr");
    }

    [TestMethod]
    public async Task 再試行を起動できないときは失敗し理由と案内コマンドを示す()
    {
        var retry = RetryReturning(new(false, null, "winget の実体を確認できませんでした"));
        var action = new WingetUpgradeAction(UpgradeSequence(Failed(PortableScopeFailure)), retry.Invoke);

        var result = await action.ExecuteAsync();

        Assert.AreEqual(MaintenanceActionStatus.Failed, result.Status);
        StringAssert.Contains(result.Detail, "winget の実体を確認できませんでした");
        StringAssert.Contains(result.Detail, GuidanceCommand);
        StringAssert.Contains(result.Detail, "exit=-1978335107/0x8A15007D");
    }

    [TestMethod]
    public async Task 再試行中の取消は例外として伝播する()
    {
        using var cancellation = new CancellationTokenSource();
        var retry = new RetryRecorder((_, ct) =>
        {
            cancellation.Cancel();
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(new UnelevatedWingetRetryResult(true, Success("done"), string.Empty));
        });
        var action = new WingetUpgradeAction(UpgradeSequence(Failed(PortableScopeFailure)), retry.Invoke);

        await Assert.ThrowsAsync<OperationCanceledException>(
            () => action.ExecuteAsync(null, cancellation.Token));
    }

    [TestMethod]
    public async Task 対象外の終了コードだけなら部分成功で失敗0と対象外1を示す()
    {
        var retry = RetryReturning(new(true, Success("done"), string.Empty));
        var action = new WingetUpgradeAction(
            UpgradeSequence(Failed(NoApplicableUpgradeFailure, "no applicable", "detail"), "Microsoft.PowerShell"),
            retry.Invoke);

        var result = await action.ExecuteAsync();

        Assert.AreEqual(MaintenanceActionStatus.Partial, result.Status);
        Assert.AreEqual(0, retry.PackageIds.Count);
        StringAssert.Contains(result.Detail, "成功 0 件 / 失敗 0 件 / 安全確認で除外 0 件 / 自動更新の対象外 1 件");
        StringAssert.Contains(result.Detail, "自動更新の対象外");
        StringAssert.Contains(result.Detail, "MSI から MSIX への変更");
        StringAssert.Contains(result.Detail, "exit=-1978335212/0x8A150014");
        StringAssert.Contains(result.Detail, "stdout=no applicable");
    }

    [TestMethod]
    public async Task 対象外と通常の失敗が混在し成功が無ければ失敗とする()
    {
        var table = PackageTable(("PowerShell", "Microsoft.PowerShell"), ("Git", "Git.Git"));
        var executor = new RecordingExecutor(
            Success(OfficialSource),
            Success(table),
            Success(PackageTable(("PowerShell", "Microsoft.PowerShell"))),
            Failed(NoApplicableUpgradeFailure),
            Success(PackageTable(("Git", "Git.Git"))),
            Failed(1, "boom"));
        var action = new WingetUpgradeAction(executor, RetryReturning(new(false, null, "unused")).Invoke);

        var result = await action.ExecuteAsync();

        Assert.AreEqual(MaintenanceActionStatus.Failed, result.Status);
        StringAssert.Contains(result.Detail, "失敗 1 件 / 安全確認で除外 0 件 / 自動更新の対象外 1 件");
    }

    private static CommandExecutionResult Success(string output) =>
        new(true, string.Empty, 0, output, string.Empty);

    private static string PackageTable(params (string Name, string Id)[] packages)
    {
        var nameWidth = Math.Max("名前".Length, packages.Max(package => package.Name.Length)) + 2;
        var header = "名前".PadRight(nameWidth) + "ID  バージョン";
        var rows = packages.Select(package =>
            package.Name.PadRight(nameWidth) + package.Id + "  1.0");
        return string.Join(
            Environment.NewLine,
            new[] { header, new string('-', header.Length) }.Concat(rows));
    }

    private sealed class RecordingExecutor(params CommandExecutionResult[] results) : ICommandExecutor
    {
        private readonly Queue<CommandExecutionResult> _results = new(results);

        public List<(string FileName, string Arguments)> Calls { get; } = [];

        public IReadOnlyList<string> OutputLines { get; init; } = [];

        public Task<CommandExecutionResult> RunAsync(
            string fileName,
            string arguments,
            CancellationToken ct = default,
            IProgress<string>? onOutputLine = null,
            TimeSpan? timeout = null)
        {
            Calls.Add((fileName, arguments));
            foreach (var line in OutputLines)
            {
                onOutputLine?.Report(line);
            }

            return Task.FromResult(_results.Dequeue());
        }
    }

    private sealed class InlineProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }

    private sealed class CountingSynchronizationContext : SynchronizationContext
    {
        public int PostCount { get; private set; }

        public override void Post(SendOrPostCallback d, object? state)
        {
            PostCount++;
            d(state);
        }
    }
}
