using Lumin4ti.Core.Models;
using Lumin4ti.Core.Services;
using Lumin4ti.Core.Services.Windows.Actions;

namespace Lumin4ti.Tests;

[TestClass]
public sealed class QuickAccessVerbTests
{
    [TestMethod]
    public void 日本語のピン留めverbを判定できる()
    {
        Assert.IsTrue(QuickAccessSortAction.IsPinVerb("クイック アクセスにピン留めする(&P)"));
        Assert.IsFalse(QuickAccessSortAction.IsPinVerb("クイック アクセスからピン留めを外す(&U)"));
        Assert.IsTrue(QuickAccessSortAction.IsUnpinVerb("クイック アクセスからピン留めを外す(&U)"));
        Assert.IsFalse(QuickAccessSortAction.IsUnpinVerb("クイック アクセスにピン留めする(&P)"));
    }

    [TestMethod]
    public void 英語のverbを判定できる()
    {
        Assert.IsTrue(QuickAccessSortAction.IsPinVerb("Pin to Quick access"));
        Assert.IsTrue(QuickAccessSortAction.IsUnpinVerb("Unpin from Quick access"));
        Assert.IsFalse(QuickAccessSortAction.IsPinVerb("Unpin from Quick access"));
    }

    [TestMethod]
    public void nullや無関係なverbは対象外()
    {
        Assert.IsFalse(QuickAccessSortAction.IsPinVerb(null));
        Assert.IsFalse(QuickAccessSortAction.IsUnpinVerb(null));
        Assert.IsFalse(QuickAccessSortAction.IsPinVerb("開く(&O)"));
    }

    [TestMethod]
    public void mediumプロセス用scriptは検証済みbackup作成後だけ変更を開始する()
    {
        var script = QuickAccessSortAction.PowerShellScript;

        StringAssert.Contains(script, "New-Object -ComObject Shell.Application");
        StringAssert.Contains(script, "f01b4d95cf55d32a.automaticDestinations-ms");
        StringAssert.Contains(script, ".lumin4tibak");
        StringAssert.Contains(script, "Get-FileHash -LiteralPath");
        StringAssert.Contains(script, "-Algorithm SHA256");
        StringAssert.Contains(script, "Restore-OriginalState");
        StringAssert.Contains(script, "Test-PathSequence");
        StringAssert.Contains(script, "$env:LUMIN4TI_RESULT_PATH");
        StringAssert.Contains(script, "ピン留め解除を開始しません");
        StringAssert.Contains(script, "CurrentUICulture.TwoLetterISOLanguageName");
        StringAssert.Contains(script, "$shellLanguage -notin @('ja', 'en')");
        StringAssert.Contains(script, "[pscustomobject]@{ Path = $path; Name = $name }");
        StringAssert.Contains(script, "Expression = { [string]$_.Path }");
        Assert.IsFalse(script.Contains("Expression = { [string]$_.Name }", StringComparison.Ordinal));
        StringAssert.Contains(script, ".lumin4tijournal.json");
        StringAssert.Contains(script, "Read-PendingJournal");
        StringAssert.Contains(script, "Remove-PendingJournal");
        var journalSaved = script.LastIndexOf(
            "Save-PendingJournal $journalPath $jumpList $backupPath $backupHash $pinned",
            StringComparison.Ordinal);
        Assert.IsTrue(journalSaved >= 0);
        var backupVerified = script.LastIndexOf(
            "$result.BackupVerified = $true",
            journalSaved,
            StringComparison.Ordinal);
        var mutationStarted = script.LastIndexOf("$result.MutationStarted = $true", StringComparison.Ordinal);
        Assert.IsTrue(backupVerified >= 0);
        Assert.IsTrue(journalSaved > backupVerified);
        Assert.IsTrue(mutationStarted > journalSaved);
        Assert.IsFalse(script.Contains("Add-Type", StringComparison.OrdinalIgnoreCase));
        Assert.IsFalse(script.Contains("[IO.File]::Replace", StringComparison.Ordinal));
    }

    [TestMethod]
    public void 開けないピン留めは外さずに残し残りだけを並べ替える()
    {
        var script = QuickAccessSortAction.PowerShellScript;

        // 再ピン留めできるかは pin verb ではなく Shell 名前空間を開けるかで判定する
        // (ピン留め済み項目は「外す」verb しか持たないため)。
        StringAssert.Contains(script, "function Test-FolderAvailable($shell, [string]$path)");
        StringAssert.Contains(script, "Where-Object { -not (Test-FolderAvailable $shell ([string]$_.Path)) }");
        // 開けない項目は解除対象から除外し、復元の Shell verb 経路でも外さない。
        StringAssert.Contains(script, "Remove-AllPinned $shell $preserved");
        StringAssert.Contains(script, "Remove-AllPinned $shell $unavailable");
        Assert.IsFalse(System.Text.RegularExpressions.Regex.IsMatch(
            script,
            @"Remove-AllPinned \$shell\s*$",
            System.Text.RegularExpressions.RegexOptions.Multiline));
        // スキップ判定・変更後・復元途中の実状態検証は位置に依存せず、
        // 集合の一致と「開ける項目だけの並びが昇順」を確かめる。
        Assert.IsFalse(script.Contains("$expected = @($preserved) + @($sorted)", StringComparison.Ordinal));
        StringAssert.Contains(script, "function Test-PinnedState($actual, $expected, $preserved, $order)");
        StringAssert.Contains(script, "Test-PinnedState $pinned $pinned $preserved $sorted");
        StringAssert.Contains(script, "Wait-PinnedState $remaining $preserved $sorted");
        StringAssert.Contains(script, "Wait-PinnedState $intermediateExpected $unavailable $repinPaths");
        // 反映遅れは新しい Shell.Application で最大約 5 秒・500ms ごとに取り直す。
        StringAssert.Contains(script, "$attempt -lt 10");
        StringAssert.Contains(script, "Start-Sleep -Milliseconds 500");
        // バックアップ復元後の最終検証は元の並びと完全一致のまま。
        StringAssert.Contains(script, "Test-PathSequence $finalPaths $originalPaths");
        // 不一致時は実際と期待の並びを警告へ残す。
        StringAssert.Contains(script, "Add-Warning ($label + ' 実際: '");
        // 開けない項目の判定は backup・journal・変更より前に行う。
        var classified = script.IndexOf("$result.PreservedPaths = @($preserved)", StringComparison.Ordinal);
        var backup = script.IndexOf("$backupHash = New-VerifiedBackup", StringComparison.Ordinal);
        Assert.IsTrue(classified >= 0 && backup > classified);
    }

    [TestMethod]
    public void 存在しないピン留めの判定はバックアップより前で外す処理はjournal保存より後()
    {
        var script = QuickAccessSortAction.PowerShellScript;

        var judged = script.IndexOf("Test-PinnedPathMissing ([string]$_.Path)", StringComparison.Ordinal);
        var backup = script.IndexOf("$backupHash = New-VerifiedBackup", StringComparison.Ordinal);
        var journalSaved = script.LastIndexOf("Save-PendingJournal $journalPath", StringComparison.Ordinal);
        var removed = script.IndexOf("Remove-MissingPin $missingPath", StringComparison.Ordinal);
        var sortedAgain = script.IndexOf("Add-PinnedPaths $shell $sorted $false", StringComparison.Ordinal);
        Assert.IsTrue(judged >= 0 && backup > judged);
        Assert.IsTrue(removed > journalSaved && journalSaved > backup);
        Assert.IsTrue(sortedAgain > removed);
        // 外す対象があれば「既に昇順」スキップにしない。journal には外す項目を含む元の全件を保存する。
        StringAssert.Contains(script, "if ($missing.Count -eq 0 -and (Test-PinnedState");
        // 失敗時は外した項目も含めて検証済みバックアップから全件復元する。
        StringAssert.Contains(script, "Restore-OriginalState $shell $pinned $jumpList $backupPath $backupHash");
    }

    [TestMethod]
    public void 存在判定はドライブ種類と例外の種類だけで行いUNCなどは対象外にする()
    {
        var script = QuickAccessSortAction.PowerShellScript;

        StringAssert.Contains(script, @"$path -notmatch '^[A-Za-z]:\\'");
        StringAssert.Contains(script, "[IO.DriveType]::NoRootDirectory");
        StringAssert.Contains(script, "[IO.DriveType]::Fixed, [IO.DriveType]::Ram");
        StringAssert.Contains(script, "$drive.IsReady");
        StringAssert.Contains(script, "[IO.File]::GetAttributes($path)");
        StringAssert.Contains(script, "$base -is [IO.FileNotFoundException]");
        StringAssert.Contains(script, "$base -is [IO.DirectoryNotFoundException]");
        StringAssert.Contains(script, "[IO.FileAttributes]::ReparsePoint");
        StringAssert.Contains(script, @"HKCU:\Network\");
        // UNC・::{GUID}・shell: は文字とコロンの形式に合わないため判定前に除外される。
        var driveFormat = script.IndexOf("$path -notmatch", StringComparison.Ordinal);
        var driveInfo = script.IndexOf("[IO.DriveInfo]::new", StringComparison.Ordinal);
        Assert.IsTrue(driveFormat >= 0 && driveInfo > driveFormat);
    }

    [TestMethod]
    public void 割り当てソフト導入済みなら未割り当て文字を外さず外す対象はFixedとRamだけ()
    {
        var script = QuickAccessSortAction.PowerShellScript;

        foreach (var name in new[]
                 {
                     "GoogleDriveFS.exe", "Drive File Stream", "VeraCrypt", "rclone", "Cryptomator",
                     "pCloud", "Box", "ImDisk", "WinFsp", "Dokan",
                 })
        {
            StringAssert.Contains(script, name);
        }

        StringAssert.Contains(script, @"\Google\Drive File Stream\*\GoogleDriveFS.exe");
        StringAssert.Contains(script, "$installedDriveLetterSoftware.Count -gt 0");
        StringAssert.Contains(script, "@([IO.DriveType]::Fixed, [IO.DriveType]::Ram)");
        Assert.IsFalse(script.Contains("[IO.DriveType]::Removable", StringComparison.Ordinal));
        // 導入判定はファイルの存在確認だけで、判定は外す候補の判定より前に行う。
        var detected = script.IndexOf("$installedDriveLetterSoftware = @(Get-InstalledDriveLetterSoftware)", StringComparison.Ordinal);
        var judged = script.IndexOf("Test-PinnedPathMissing ([string]$_.Path)", StringComparison.Ordinal);
        Assert.IsTrue(detected >= 0 && judged > detected);
    }

    [TestMethod]
    public void 外す件数は上限で打ち切り復元後の最終確認は取り直す()
    {
        var script = QuickAccessSortAction.PowerShellScript;

        StringAssert.Contains(script, "$maximumMissingRemovals = 50");
        StringAssert.Contains(script, "Select-Object -First $maximumMissingRemovals");
        StringAssert.Contains(script, "if ($null -ne $unpinVerb) { break }");
        StringAssert.Contains(script, "$finalMatched = Test-PathSequence $finalPaths $originalPaths");
    }

    [TestMethod]
    public void 割り当て済み文字は大文字だけを置換記号へ埋め込む()
    {
        var script = QuickAccessSortAction.BuildPowerShellScript(['c', 'D', '1', ';', 'D']);

        StringAssert.Contains(script, "$hklmAssignedLetters = @('C','D')");
        Assert.IsFalse(script.Contains("PLACEHOLDER", StringComparison.Ordinal));
        StringAssert.Contains(QuickAccessSortAction.PowerShellScript, "$hklmAssignedLetters = @()");
    }

    [TestMethod]
    public void レジストリの値名から割り当て済みドライブ文字を取り出す()
    {
        var letters = QuickAccessSortAction.ParseAssignedLetters(
        [
            @"\DosDevices\C:",
            @"\DosDevices\d:",
            "Z:",
            @"\??\Volume{ca7601f2-5891-11f1-abe4-acf23c12ec58}",
            "AUX",
            @"\DosDevices\CD:",
            @"\DosDevices\G:\x",
            string.Empty,
        ]);

        CollectionAssert.AreEqual(new[] { 'C', 'D', 'Z' }, letters.ToArray());
    }

    [TestMethod]
    public void 開けない項目を残した成功結果を解析できる()
    {
        const string json =
            """
            {"SchemaVersion":4,"Status":"ok","PinnedCount":3,"PreservedPaths":["G:\\マイドライブ"],"SkipReason":null,"BackupPath":"C:\\Users\\test\\backup.lumin4tibak","BackupFailed":false,"BackupVerified":true,"MutationStarted":true,"RecoveryAttempted":false,"RestoredFromBackup":false,"VerificationSucceeded":true,"SuccessCount":2,"FailedPaths":[],"UnrecoveredPaths":[],"Warnings":[],"Error":null}
            """;

        Assert.IsTrue(QuickAccessSortAction.TryParseScriptResult(json, out var result, out var failure), failure);
        Assert.AreEqual(2, result.SuccessCount);
        CollectionAssert.AreEqual(new[] { @"G:\マイドライブ" }, result.PreservedPaths);
    }

    [TestMethod]
    public void 残した項目と成功件数が全件と一致しない成功結果を拒否する()
    {
        const string json =
            """
            {"SchemaVersion":4,"Status":"ok","PinnedCount":3,"PreservedPaths":["G:\\マイドライブ"],"SkipReason":null,"BackupPath":"C:\\Users\\test\\backup.lumin4tibak","BackupFailed":false,"BackupVerified":true,"MutationStarted":true,"RecoveryAttempted":false,"RestoredFromBackup":false,"VerificationSucceeded":true,"SuccessCount":3,"FailedPaths":[],"UnrecoveredPaths":[],"Warnings":[],"Error":null}
            """;

        Assert.IsFalse(QuickAccessSortAction.TryParseScriptResult(json, out _, out var failure));
        StringAssert.Contains(failure, "成功結果");
    }

    [TestMethod]
    public void 旧schemaの結果を拒否する()
    {
        const string json =
            """
            {"SchemaVersion":2,"Status":"ok","PinnedCount":3,"SkipReason":null,"BackupPath":"C:\\Users\\test\\backup.lumin4tibak","BackupFailed":false,"BackupVerified":true,"MutationStarted":true,"RecoveryAttempted":false,"RestoredFromBackup":false,"VerificationSucceeded":true,"SuccessCount":3,"FailedPaths":[],"UnrecoveredPaths":[],"Warnings":[],"Error":null}
            """;

        Assert.IsFalse(QuickAccessSortAction.TryParseScriptResult(json, out _, out _));
    }

    [TestMethod]
    public async Task 開けない項目を残して並べ替えた場合は部分成功として残した項目を示す()
    {
        var action = new QuickAccessSortAction(new RecordingExecutor((_, _) => Task.FromResult(
            new UnelevatedCommandExecutionResult(
                true,
                0,
                """
                {"SchemaVersion":4,"Status":"ok","PinnedCount":3,"PreservedPaths":["G:\\マイドライブ"],"SkipReason":null,"BackupPath":"C:\\Users\\test\\backup.lumin4tibak","BackupFailed":false,"BackupVerified":true,"MutationStarted":true,"RecoveryAttempted":false,"RestoredFromBackup":false,"VerificationSucceeded":true,"SuccessCount":2,"FailedPaths":[],"UnrecoveredPaths":[],"Warnings":[],"Error":null}
                """,
                string.Empty))), () => []);

        var result = await action.ExecuteAsync();

        Assert.AreEqual(MaintenanceActionStatus.Partial, result.Status);
        StringAssert.Contains(result.Detail, @"G:\マイドライブ");
        StringAssert.Contains(result.Detail, "外さずに残しました");
        Assert.IsFalse(result.Detail.Contains("先頭", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task 開けない項目以外が昇順なら部分成功のスキップとして残した項目を示す()
    {
        var action = new QuickAccessSortAction(new RecordingExecutor((_, _) => Task.FromResult(
            new UnelevatedCommandExecutionResult(
                true,
                0,
                """
                {"SchemaVersion":4,"Status":"ok","PinnedCount":3,"PreservedPaths":["G:\\マイドライブ"],"SkipReason":"sorted","BackupPath":null,"BackupFailed":false,"BackupVerified":false,"MutationStarted":false,"RecoveryAttempted":false,"RestoredFromBackup":false,"VerificationSucceeded":false,"SuccessCount":0,"FailedPaths":[],"UnrecoveredPaths":[],"Warnings":[],"Error":null}
                """,
                string.Empty))), () => []);

        var result = await action.ExecuteAsync();

        Assert.AreEqual(MaintenanceActionStatus.Partial, result.Status);
        StringAssert.Contains(result.Detail, "既に昇順");
        StringAssert.Contains(result.Detail, @"G:\マイドライブ");
    }

    [TestMethod]
    public void 正常なmedium結果を解析できる()
    {
        const string json =
            """
            {"SchemaVersion":4,"Status":"ok","PinnedCount":3,"SkipReason":null,"BackupPath":"C:\\Users\\test\\backup.lumin4tibak","BackupFailed":false,"BackupVerified":true,"MutationStarted":true,"RecoveryAttempted":false,"RestoredFromBackup":false,"VerificationSucceeded":true,"SuccessCount":3,"FailedPaths":[],"UnrecoveredPaths":[],"Warnings":[],"Error":null}
            """;

        Assert.IsTrue(QuickAccessSortAction.TryParseScriptResult(json, out var result, out var failure), failure);
        Assert.AreEqual(3, result.PinnedCount);
        Assert.AreEqual(3, result.SuccessCount);
        Assert.IsTrue(result.VerificationSucceeded);
    }

    [TestMethod]
    public void 失敗pathを含む成功結果を拒否する()
    {
        const string json =
            """
            {"SchemaVersion":4,"Status":"ok","PinnedCount":3,"SkipReason":null,"BackupPath":"C:\\Users\\test\\backup.lumin4tibak","BackupFailed":false,"BackupVerified":true,"MutationStarted":true,"RecoveryAttempted":false,"RestoredFromBackup":false,"VerificationSucceeded":true,"SuccessCount":3,"FailedPaths":["C:\\B"],"UnrecoveredPaths":[],"Warnings":[],"Error":null}
            """;

        Assert.IsFalse(QuickAccessSortAction.TryParseScriptResult(json, out _, out var failure));
        StringAssert.Contains(failure, "成功結果");
    }

    [TestMethod]
    public void 実状態未検証の成功結果を拒否する()
    {
        const string json =
            """
            {"SchemaVersion":4,"Status":"ok","PinnedCount":3,"SkipReason":null,"BackupPath":"C:\\Users\\test\\backup.lumin4tibak","BackupFailed":false,"BackupVerified":true,"MutationStarted":true,"RecoveryAttempted":false,"RestoredFromBackup":false,"VerificationSucceeded":false,"SuccessCount":3,"FailedPaths":[],"UnrecoveredPaths":[],"Warnings":[],"Error":null}
            """;

        Assert.IsFalse(QuickAccessSortAction.TryParseScriptResult(json, out _, out var failure));
        StringAssert.Contains(failure, "成功結果");
    }

    [TestMethod]
    public void backup失敗後に変更開始と報告する結果を拒否する()
    {
        const string json =
            """
            {"SchemaVersion":4,"Status":"error","PinnedCount":3,"SkipReason":null,"BackupPath":null,"BackupFailed":true,"BackupVerified":false,"MutationStarted":true,"RecoveryAttempted":true,"RestoredFromBackup":false,"VerificationSucceeded":false,"SuccessCount":0,"FailedPaths":["C:\\B"],"UnrecoveredPaths":["C:\\A"],"Warnings":[],"Error":"backup失敗後に変更開始"}
            """;

        Assert.IsFalse(QuickAccessSortAction.TryParseScriptResult(json, out _, out var failure));
        StringAssert.Contains(failure, "バックアップ");
    }

    [TestMethod]
    public void エラー理由のない失敗結果を拒否する()
    {
        const string json =
            """
            {"SchemaVersion":4,"Status":"error","PinnedCount":0,"SkipReason":null,"BackupPath":null,"BackupFailed":false,"BackupVerified":false,"MutationStarted":false,"RecoveryAttempted":false,"RestoredFromBackup":false,"VerificationSucceeded":false,"SuccessCount":0,"FailedPaths":[],"UnrecoveredPaths":[],"Warnings":[],"Error":null}
            """;

        Assert.IsFalse(QuickAccessSortAction.TryParseScriptResult(json, out _, out var failure));
        StringAssert.Contains(failure, "エラー理由");
    }

    [TestMethod]
    public void 前回中断から復元して実状態を検証した結果を解析できる()
    {
        const string json =
            """
            {"SchemaVersion":4,"Status":"ok","PinnedCount":3,"SkipReason":"recovered","BackupPath":"C:\\Users\\test\\backup.lumin4tibak","BackupFailed":false,"BackupVerified":true,"MutationStarted":true,"RecoveryAttempted":true,"RestoredFromBackup":true,"VerificationSucceeded":true,"SuccessCount":0,"FailedPaths":[],"UnrecoveredPaths":[],"Warnings":[],"Error":null}
            """;

        Assert.IsTrue(QuickAccessSortAction.TryParseScriptResult(json, out var result, out var failure), failure);
        Assert.AreEqual("recovered", result.SkipReason);
        Assert.IsTrue(result.RestoredFromBackup);
        Assert.IsTrue(result.VerificationSucceeded);
    }

    [TestMethod]
    public void 実状態未検証の中断復元結果を拒否する()
    {
        const string json =
            """
            {"SchemaVersion":4,"Status":"ok","PinnedCount":3,"SkipReason":"recovered","BackupPath":"C:\\Users\\test\\backup.lumin4tibak","BackupFailed":false,"BackupVerified":true,"MutationStarted":true,"RecoveryAttempted":true,"RestoredFromBackup":true,"VerificationSucceeded":false,"SuccessCount":0,"FailedPaths":[],"UnrecoveredPaths":[],"Warnings":[],"Error":null}
            """;

        Assert.IsFalse(QuickAccessSortAction.TryParseScriptResult(json, out _, out var failure));
        StringAssert.Contains(failure, "バックアップ");
    }

    [TestMethod]
    public async Task 変更開始後でも呼出元cancelをmediumプロセスへ伝播する()
    {
        using var cts = new CancellationTokenSource();
        var executor = new RecordingExecutor((_, executorToken) =>
        {
            Assert.IsTrue(executorToken.CanBeCanceled);
            cts.Cancel();
            return Task.FromResult(SuccessExecution());
        });
        var action = new QuickAccessSortAction(executor, () => []);

        await Assert.ThrowsAsync<OperationCanceledException>(() => action.ExecuteAsync(cts.Token));
        Assert.AreEqual(1, executor.InvocationCount);
        Assert.AreEqual(QuickAccessSortAction.TransactionTimeout, executor.RequestedTimeout);
        Assert.AreNotEqual(Timeout.InfiniteTimeSpan, executor.RequestedTimeout);
    }

    [TestMethod]
    public async Task backup復元と実状態検証後に呼出元cancelを再送出する()
    {
        using var cts = new CancellationTokenSource();
        var executor = new RecordingExecutor((_, executorToken) =>
        {
            Assert.IsTrue(executorToken.CanBeCanceled);
            cts.Cancel();
            return Task.FromResult(RecoveredFailureExecution());
        });
        var action = new QuickAccessSortAction(executor, () => []);

        await Assert.ThrowsAsync<OperationCanceledException>(() => action.ExecuteAsync(cts.Token));
    }

    [TestMethod]
    public async Task 未復元なら呼出元cancelより失敗を優先する()
    {
        using var cts = new CancellationTokenSource();
        var executor = new RecordingExecutor((_, executorToken) =>
        {
            Assert.IsTrue(executorToken.CanBeCanceled);
            cts.Cancel();
            return Task.FromResult(UnrecoveredFailureExecution());
        });
        var action = new QuickAccessSortAction(executor, () => []);

        var result = await action.ExecuteAsync(cts.Token);

        Assert.IsFalse(result.Success);
        StringAssert.Contains(result.Detail, "自動復元できていません");
    }

    [TestMethod]
    public async Task 復元済みでも並べ替え失敗を成功扱いしない()
    {
        var action = new QuickAccessSortAction(
            new RecordingExecutor((_, _) => Task.FromResult(RecoveredFailureExecution())),
            () => []);

        var result = await action.ExecuteAsync();

        Assert.IsFalse(result.Success);
        StringAssert.Contains(result.Detail, "実状態も確認済み");
    }

    [TestMethod]
    public async Task 次回実行で中断状態を復元した場合は復元完了を表示する()
    {
        var action = new QuickAccessSortAction(
            new RecordingExecutor((_, _) => Task.FromResult(RecoveredInterruptionExecution())),
            () => []);

        var result = await action.ExecuteAsync();

        Assert.IsTrue(result.Success);
        StringAssert.Contains(result.Detail, "前回中断された並べ替え");
        StringAssert.Contains(result.Detail, "実状態を確認しました");
    }

    private static string RemovedResultJson(
        int pinned,
        int success,
        string preservedJson,
        string removedJson,
        string status = "ok",
        string mutationFields = "\"MutationStarted\":true,\"RecoveryAttempted\":false,\"RestoredFromBackup\":false,\"VerificationSucceeded\":true") =>
        "{\"SchemaVersion\":4,\"Status\":\"" + status + "\",\"PinnedCount\":" + pinned +
        ",\"PreservedPaths\":" + preservedJson + ",\"RemovedMissingPaths\":" + removedJson +
        ",\"SkipReason\":null,\"BackupPath\":\"C:\\\\Users\\\\test\\\\backup.lumin4tibak\",\"BackupFailed\":false," +
        "\"BackupVerified\":true," + mutationFields + ",\"SuccessCount\":" + success +
        ",\"FailedPaths\":[],\"UnrecoveredPaths\":[],\"Warnings\":[],\"Error\":null}";

    [TestMethod]
    public void 存在しないため外した項目つきの成功結果を解析できる()
    {
        var json = RemovedResultJson(4, 1, "[\"G:\\\\マイドライブ\"]", "[\"E:\\\\gone\",\"F:\\\\gone\"]");

        Assert.IsTrue(QuickAccessSortAction.TryParseScriptResult(json, out var result, out var failure), failure);
        CollectionAssert.AreEqual(new[] { @"E:\gone", @"F:\gone" }, result.RemovedMissingPaths);
    }

    [TestMethod]
    public void 残した項目と重複して外した項目を含む結果を拒否する()
    {
        var json = RemovedResultJson(3, 1, "[\"G:\\\\x\"]", "[\"g:\\\\X\"]");

        Assert.IsFalse(QuickAccessSortAction.TryParseScriptResult(json, out _, out var failure));
        StringAssert.Contains(failure, "値域");
    }

    [TestMethod]
    public void 外した項目を含めた件数が全件と一致しない成功結果を拒否する()
    {
        var json = RemovedResultJson(4, 3, "[]", "[\"E:\\\\gone\",\"F:\\\\gone\"]");

        Assert.IsFalse(QuickAccessSortAction.TryParseScriptResult(json, out _, out var failure));
        StringAssert.Contains(failure, "成功結果");
    }

    [TestMethod]
    public void 外した項目が250件を超える結果を拒否する()
    {
        var removed = "[" + string.Join(",", Enumerable.Range(0, 251).Select(i => "\"E:\\\\p" + i + "\"")) + "]";
        var json = RemovedResultJson(251, 0, "[]", removed);

        Assert.IsFalse(QuickAccessSortAction.TryParseScriptResult(json, out _, out _));
    }

    [TestMethod]
    public void RemovedMissingPathsがnullの結果を拒否する()
    {
        var json = RemovedResultJson(2, 2, "[]", "null");

        Assert.IsFalse(QuickAccessSortAction.TryParseScriptResult(json, out _, out _));
    }

    [TestMethod]
    public void 失敗結果とスキップ結果に外した項目があれば拒否する()
    {
        var failed = RemovedResultJson(
            3,
            0,
            "[]",
            "[\"E:\\\\gone\"]",
            status: "error",
            mutationFields: "\"MutationStarted\":true,\"RecoveryAttempted\":true,\"RestoredFromBackup\":true,\"VerificationSucceeded\":true")
            .Replace("\"Error\":null", "\"Error\":\"失敗\"", StringComparison.Ordinal);
        var skipped = RemovedResultJson(3, 0, "[]", "[\"E:\\\\gone\"]")
            .Replace("\"SkipReason\":null", "\"SkipReason\":\"sorted\"", StringComparison.Ordinal)
            .Replace("\"BackupPath\":\"C:\\\\Users\\\\test\\\\backup.lumin4tibak\"", "\"BackupPath\":null", StringComparison.Ordinal)
            .Replace("\"BackupVerified\":true", "\"BackupVerified\":false", StringComparison.Ordinal)
            .Replace("\"MutationStarted\":true", "\"MutationStarted\":false", StringComparison.Ordinal)
            .Replace("\"VerificationSucceeded\":true", "\"VerificationSucceeded\":false", StringComparison.Ordinal);

        Assert.IsFalse(QuickAccessSortAction.TryParseScriptResult(failed, out _, out var failedReason));
        StringAssert.Contains(failedReason, "失敗結果");
        Assert.IsFalse(QuickAccessSortAction.TryParseScriptResult(skipped, out _, out var skippedReason));
        StringAssert.Contains(skippedReason, "スキップ");
    }

    [TestMethod]
    public void 旧schema3の結果を拒否する()
    {
        var json = RemovedResultJson(3, 3, "[]", "[]").Replace("\"SchemaVersion\":4", "\"SchemaVersion\":3", StringComparison.Ordinal);

        Assert.IsFalse(QuickAccessSortAction.TryParseScriptResult(json, out _, out _));
    }

    [TestMethod]
    public async Task 存在しない項目を外しただけなら成功として外した項目を示す()
    {
        var action = new QuickAccessSortAction(
            new RecordingExecutor((_, _) => Task.FromResult(new UnelevatedCommandExecutionResult(
                true,
                0,
                RemovedResultJson(3, 2, "[]", "[\"G:\\\\マイドライブ\"]"),
                string.Empty))),
            () => ['C']);

        var result = await action.ExecuteAsync();

        Assert.AreEqual(MaintenanceActionStatus.Success, result.Status);
        StringAssert.Contains(result.Detail, @"存在しないため外しました: G:\マイドライブ");
    }

    [TestMethod]
    public async Task 存在しない項目を外し開けない項目も残した場合は部分成功にする()
    {
        var action = new QuickAccessSortAction(
            new RecordingExecutor((_, _) => Task.FromResult(new UnelevatedCommandExecutionResult(
                true,
                0,
                RemovedResultJson(4, 2, "[\"\\\\\\\\server\\\\share\"]", "[\"G:\\\\gone\"]"),
                string.Empty))),
            () => ['C']);

        var result = await action.ExecuteAsync();

        Assert.AreEqual(MaintenanceActionStatus.Partial, result.Status);
        StringAssert.Contains(result.Detail, @"存在しないため外しました: G:\gone");
        StringAssert.Contains(result.Detail, @"外さずに残しました: \\server\share");
    }

    [TestMethod]
    public async Task 外した項目が21件以上なら残りを件数で示す()
    {
        var removed = "[" + string.Join(",", Enumerable.Range(0, 25).Select(i => "\"E:\\\\p" + i + "\"")) + "]";
        var action = new QuickAccessSortAction(
            new RecordingExecutor((_, _) => Task.FromResult(new UnelevatedCommandExecutionResult(
                true,
                0,
                RemovedResultJson(26, 1, "[]", removed),
                string.Empty))),
            () => ['C']);

        var result = await action.ExecuteAsync();

        StringAssert.Contains(result.Detail, "ほか 5 件");
        Assert.IsFalse(result.Detail.Contains(@"E:\p20", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task 割り当て済み文字の取得に失敗したら全文字を割り当て済みとして渡す()
    {
        string? requestedScript = null;
        var action = new QuickAccessSortAction(
            new RecordingExecutor((script, _) =>
            {
                requestedScript = script;
                return Task.FromResult(SuccessExecution());
            }),
            () => throw new InvalidOperationException("読めません"));

        _ = await action.ExecuteAsync();

        StringAssert.Contains(requestedScript, "@('A','B','C',");
        StringAssert.Contains(requestedScript, "'Z')");
    }

    private static UnelevatedCommandExecutionResult SuccessExecution() => new(
        true,
        0,
        """
        {"SchemaVersion":4,"Status":"ok","PinnedCount":3,"SkipReason":null,"BackupPath":"C:\\Users\\test\\backup.lumin4tibak","BackupFailed":false,"BackupVerified":true,"MutationStarted":true,"RecoveryAttempted":false,"RestoredFromBackup":false,"VerificationSucceeded":true,"SuccessCount":3,"FailedPaths":[],"UnrecoveredPaths":[],"Warnings":[],"Error":null}
        """,
        string.Empty);

    private static UnelevatedCommandExecutionResult RecoveredFailureExecution() => new(
        false,
        1,
        """
        {"SchemaVersion":4,"Status":"error","PinnedCount":3,"SkipReason":null,"BackupPath":"C:\\Users\\test\\backup.lumin4tibak","BackupFailed":false,"BackupVerified":true,"MutationStarted":true,"RecoveryAttempted":true,"RestoredFromBackup":true,"VerificationSucceeded":true,"SuccessCount":0,"FailedPaths":["C:\\B"],"UnrecoveredPaths":[],"Warnings":[],"Error":"並べ替え失敗。元状態は復元済み"}
        """,
        "script failed");

    private static UnelevatedCommandExecutionResult UnrecoveredFailureExecution() => new(
        false,
        1,
        """
        {"SchemaVersion":4,"Status":"error","PinnedCount":3,"SkipReason":null,"BackupPath":"C:\\Users\\test\\backup.lumin4tibak","BackupFailed":false,"BackupVerified":true,"MutationStarted":true,"RecoveryAttempted":true,"RestoredFromBackup":false,"VerificationSucceeded":false,"SuccessCount":0,"FailedPaths":["C:\\B"],"UnrecoveredPaths":["C:\\A","C:\\B","C:\\C"],"Warnings":[],"Error":"並べ替えと自動復元に失敗"}
        """,
        "script failed");

    private static UnelevatedCommandExecutionResult RecoveredInterruptionExecution() => new(
        true,
        0,
        """
        {"SchemaVersion":4,"Status":"ok","PinnedCount":3,"SkipReason":"recovered","BackupPath":"C:\\Users\\test\\backup.lumin4tibak","BackupFailed":false,"BackupVerified":true,"MutationStarted":true,"RecoveryAttempted":true,"RestoredFromBackup":true,"VerificationSucceeded":true,"SuccessCount":0,"FailedPaths":[],"UnrecoveredPaths":[],"Warnings":[],"Error":null}
        """,
        string.Empty);

    private sealed class RecordingExecutor(
        Func<string, CancellationToken, Task<UnelevatedCommandExecutionResult>> execute)
        : IUnelevatedCommandExecutor
    {
        public int InvocationCount { get; private set; }

        public TimeSpan? RequestedTimeout { get; private set; }

        public Task<UnelevatedCommandExecutionResult> RunPowerShellAsync(
            string script,
            CancellationToken ct = default)
        {
            InvocationCount++;
            return execute(script, ct);
        }

        public Task<UnelevatedCommandExecutionResult> RunPowerShellAsync(
            string script,
            TimeSpan timeout,
            CancellationToken ct = default)
        {
            RequestedTimeout = timeout;
            InvocationCount++;
            return execute(script, ct);
        }
    }
}
