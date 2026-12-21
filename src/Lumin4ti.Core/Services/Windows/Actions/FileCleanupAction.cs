using System.Runtime.Versioning;
using System.Runtime.ExceptionServices;
using Lumin4ti.Core.Interfaces;
using Lumin4ti.Core.Models;

namespace Lumin4ti.Core.Services.Windows.Actions;

/// <summary>
/// 固定のキャッシュ・インデックスをグループ単位でまとめて削除し作り直させる実行型項目 (修復・パフォーマンスの再構築カード用)。
/// 対象一覧 (<see cref="FileCleanupGroups"/>) を差し替えるだけでボタンが増やせるよう、
/// 削除ロジックは <see cref="FileCleanupEngine"/> に集約している。
/// </summary>
[SupportedOSPlatform("windows")]
public class FileCleanupAction : IMaintenanceAction, IMaintenanceCheckList
{
    private readonly Func<IEnumerable<CleanupTarget>> _targetProvider;
    private readonly ICommandExecutor? _executor;
    private readonly IReadOnlyList<string> _servicesToStop;
    private readonly bool _scheduleBlockedForReboot;
    private readonly IRebootCacheCleanupScheduler? _rebootScheduler;
    private readonly ICleanupPreferences? _preferences;
    private readonly string _preferenceId;
    private readonly Func<CleanupTarget, string> _checkListKeySelector;
    private readonly Func<ICommandExecutor, IReadOnlyList<string>, IProgress<string>?, CancellationToken, Task<ServiceSuspension>> _suspendServices;

    /// <param name="id">項目 Id (ローカライズキーの基点)。</param>
    /// <param name="label">日本語マスターのラベル。</param>
    /// <param name="description">日本語マスターの説明。</param>
    /// <param name="targetProvider">削除対象を返す関数 (実行時に評価する)。</param>
    /// <param name="executor">サービス停止に使う実行器。<paramref name="servicesToStop"/> があるときは必須。</param>
    /// <param name="servicesToStop">削除前に停止し、完了後に元の稼働状態へ戻すサービス。</param>
    /// <param name="requiresReboot">反映に再起動が必要か。</param>
    /// <param name="affectsExplorer">シェルの再起動が必要か。</param>
    /// <param name="scheduleBlockedForReboot">使用中のファイルを再起動時削除として予約するか。</param>
    /// <param name="preferences">利用者が外した対象を除くための設定 (null なら全対象を消す)。</param>
    /// <param name="checkListKeySelector">
    /// チェックリストの粒度。既定は対象 1 件 = 1 チェックだが、上位のまとまりを返して件数を畳める。
    /// </param>
    /// <param name="category">項目を置くカテゴリ。</param>
    /// <param name="preferenceId">
    /// 対象の除外設定を保存する項目 Id (省略時は <paramref name="id"/>)。項目を分けても以前の除外を引き継ぐために使う。
    /// </param>
    public FileCleanupAction(
        string id,
        string label,
        string description,
        Func<IEnumerable<CleanupTarget>> targetProvider,
        ICommandExecutor? executor = null,
        IReadOnlyList<string>? servicesToStop = null,
        bool requiresReboot = false,
        bool affectsExplorer = false,
        bool scheduleBlockedForReboot = false,
        ICleanupPreferences? preferences = null,
        Func<CleanupTarget, string>? checkListKeySelector = null,
        Func<ICommandExecutor, IReadOnlyList<string>, IProgress<string>?, CancellationToken, Task<ServiceSuspension>>? suspendServices = null,
        IRebootCacheCleanupScheduler? rebootScheduler = null,
        CommandCategory category = CommandCategory.Repair,
        string? preferenceId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentException.ThrowIfNullOrWhiteSpace(label);
        ArgumentException.ThrowIfNullOrWhiteSpace(description);
        ArgumentNullException.ThrowIfNull(targetProvider);

        _servicesToStop = servicesToStop ?? [];
        if (_servicesToStop.Count > 0)
        {
            ArgumentNullException.ThrowIfNull(executor);
        }

        Id = id;
        Category = category;
        _preferenceId = preferenceId ?? id;
        Label = label;
        Description = description;
        _targetProvider = targetProvider;
        _executor = executor;
        RequiresReboot = requiresReboot;
        AffectsExplorer = affectsExplorer;
        _scheduleBlockedForReboot = scheduleBlockedForReboot;
        _rebootScheduler = rebootScheduler;
        _preferences = preferences;
        _checkListKeySelector = checkListKeySelector ?? DescribeTarget;
        _suspendServices = suspendServices ?? WindowsServiceControl.SuspendAsync;
    }

    /// <summary>
    /// 対象 1 件を一意に表す文字列。設定への保存キーと画面表示を兼ねるため、
    /// パターン指定は「フォルダ + パターン」まで含めて別対象として区別する
    /// (同じフォルダに対する複数パターンを 1 つのチェックに潰さない)。
    /// </summary>
    public static string DescribeTarget(CleanupTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);

        return target.Kind switch
        {
            CleanupTargetKind.Files => $@"{target.RawPath.TrimEnd('\\')}\{target.Pattern}",
            _ => target.RawPath,
        };
    }

    /// <summary>設定で外されたものを含む、この項目が扱う全対象。</summary>
    public IReadOnlyList<CleanupTarget> EnumerateAllTargets() => [.. _targetProvider()];

    /// <summary>実際に削除する対象 (利用者が外したものを除く)。</summary>
    public IReadOnlyList<CleanupTarget> EnumerateSelectedTargets() => EnumerateSelectedTargets(CancellationToken.None);

    private IReadOnlyList<CleanupTarget> EnumerateSelectedTargets(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var targets = new List<CleanupTarget>();
        using var enumerator = _targetProvider().GetEnumerator();
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (!enumerator.MoveNext())
            {
                break;
            }

            ct.ThrowIfCancellationRequested();
            targets.Add(enumerator.Current);
        }

        ct.ThrowIfCancellationRequested();
        var selectedGroups = targets
            .GroupBy(_checkListKeySelector, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.All(IsTargetSelected))
            .Select(group => group.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        // 画面は group.All(IsTargetSelected) で 1 行へ畳んでいるため、旧パス単位の除外が
        // 1 件でも残るグループは実行時も全体を外す。表示が OFF なのに一部だけ消す状態を作らない。
        return [.. targets.Where(target => selectedGroups.Contains(_checkListKeySelector(target)))];
    }

    /// <summary>この対象がチェックリストのどの行に属するか。</summary>
    public string GetCheckListKey(CleanupTarget target) => _checkListKeySelector(target);

    private bool IsTargetSelected(CleanupTarget target) =>
        _preferences is null ||
        (_preferences.IsTargetEnabled(_preferenceId, _checkListKeySelector(target)) &&
         _preferences.IsTargetEnabled(_preferenceId, DescribeTarget(target)));

    public string CheckListCaption => "削除する対象を選ぶ";

    /// <summary>見出しは全グループ共通なので、項目ごとに翻訳キーを増やさず 1 つを共有する。</summary>
    public string CheckListCaptionKey => "CheckList.Targets";

    public IReadOnlyList<MaintenanceCheckListEntry> GetCheckListEntries() =>
    [
        .. EnumerateAllTargets()
            .GroupBy(_checkListKeySelector, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Any(FileCleanupEngine.HasCleanupCandidates))
            .Select(group => new MaintenanceCheckListEntry(
                group.Key,
                group.Key,
                group.All(IsTargetSelected))),
    ];

    public async Task SetCheckListEntrySelectedAsync(string value, bool selected, CancellationToken ct = default)
    {
        if (_preferences is null)
        {
            return;
        }

        _preferences.SetTargetEnabled(_preferenceId, value, selected);

        // 以前は対象パス単位で保存していた項目も、現在はブラウザ／アプリ／用途単位に畳める。
        // グループを明示的に操作した時点で、その配下に残る旧形式の除外値を消し、
        // 画面のチェック状態と実際の削除対象が一致するようにする。
        foreach (var target in EnumerateAllTargets().Where(t =>
                     string.Equals(_checkListKeySelector(t), value, StringComparison.OrdinalIgnoreCase)))
        {
            var legacyKey = DescribeTarget(target);
            if (!string.Equals(legacyKey, value, StringComparison.OrdinalIgnoreCase))
            {
                _preferences.SetTargetEnabled(_preferenceId, legacyKey, enabled: true);
            }
        }

        await _preferences.SaveAsync(ct);
    }

    public string Id { get; }

    public string Label { get; }

    public string Description { get; }

    public CommandCategory Category { get; }

    public bool RequiresReboot { get; }

    public bool AffectsExplorer { get; }

    /// <summary>数万ファイル規模の走査になり得るため、常に長時間扱いにする。</summary>
    public bool IsLongRunning => true;

    public Task<MaintenanceActionResult> ExecuteAsync(CancellationToken ct = default) => ExecuteAsync(null, ct);

    public async Task<MaintenanceActionResult> ExecuteAsync(IProgress<string>? progress, CancellationToken ct = default)
    {
        ServiceSuspension? suspension = null;
        IReadOnlyList<string> resumeFailures = [];
        CleanupOutcome? outcome = null;
        ExceptionDispatchInfo? operationFailure = null;
        IReadOnlyList<CleanupTarget> targets = [];

        try
        {
            // 探索中の取消も旧予約を解除する補償経路へ通す。未取得の snapshot は空とする。
            targets = await Task.Run(() => EnumerateSelectedTargets(ct), ct);
            ct.ThrowIfCancellationRequested();
            if (targets.Count > 0 && _servicesToStop.Count > 0)
            {
                suspension = await _suspendServices(_executor!, _servicesToStop, progress, ct);
            }

            ct.ThrowIfCancellationRequested();
            if (targets.Count > 0 && CanRunCleanup(suspension))
            {
                outcome = await Task.Run(
                    () => FileCleanupEngine.Run(targets, _scheduleBlockedForReboot, progress, ct),
                    ct);
            }
        }
        catch (Exception ex)
        {
            operationFailure = ExceptionDispatchInfo.Capture(ex);
        }
        finally
        {
            if (suspension is not null)
            {
                // 削除の失敗・キャンセルにかかわらず、止めたサービスは必ず元へ戻す。
                resumeFailures = await suspension.ResumeAsync();
            }
        }

        // 補償を完了してから予約を更新する。失敗・取消でも古い未選択対象を残さない。
        var canceled = ct.IsCancellationRequested || operationFailure?.SourceException is OperationCanceledException;
        if (canceled && operationFailure is null) operationFailure = ExceptionDispatchInfo.Capture(new OperationCanceledException(ct));
        var queue = await ReconcileRebootQueueAsync(targets, canceled ? [] : outcome?.BlockedTargets ?? [], CancellationToken.None);
        // この1回のsnapshotで取消か完了かを確定する。判定後のtokenを読んでCanceledへ変えない。
        var canceledAfterQueue = ct.IsCancellationRequested;
        if (!canceled && canceledAfterQueue && outcome is { BlockedTargets.Count: > 0 })
            queue = await ReconcileRebootQueueAsync(targets, [], CancellationToken.None);
        if (canceledAfterQueue && operationFailure is null) operationFailure = ExceptionDispatchInfo.Capture(new OperationCanceledException(ct));
        if (outcome is not null && queue is { Success: true }) outcome.ScheduledForReboot = queue.PendingTargets;

        // 補償結果を確認してからキャンセル・例外を確定する。復帰失敗を OCE で隠さない。
        if (operationFailure is not null)
        {
            var detail = operationFailure.SourceException is OperationCanceledException
                ? "  - 操作はキャンセルされました"
                : $"  - 削除処理に失敗しました: {CommandFailureDiagnostic.Sanitize(operationFailure.SourceException.Message)}";
            if (!string.IsNullOrEmpty(queue?.Detail)) detail += Environment.NewLine + "  - " + queue.Detail;
            if (resumeFailures.Count > 0)
            {
                return MaintenanceActionResult.Fail(detail + Environment.NewLine + DescribeResumeFailure(suspension!));
            }
            if (operationFailure.SourceException is OperationCanceledException)
            {
                if (queue is { Success: false }) return MaintenanceActionResult.Fail(detail + Environment.NewLine + "  - 削除作業は中断しましたが、旧起動時予約の解除に失敗しました");
                return MaintenanceActionResult.Canceled(detail);
            }
            if (queue is { Success: false }) return MaintenanceActionResult.Fail(detail);
            operationFailure.Throw();
        }

        if (targets.Count == 0)
        {
            LoggerBootstrap.Log.Info($"{Id}: 対象が 1 件も選ばれていないため何もしませんでした");
            var detail = "  - 対象が選ばれていないため、何も削除しませんでした" +
                (string.IsNullOrEmpty(queue?.Detail) ? string.Empty : Environment.NewLine + "  - " + queue.Detail);
            return queue is { Success: false } ? MaintenanceActionResult.Fail(detail) : MaintenanceActionResult.Ok(detail);
        }

        if (outcome is null)
        {
            var failedServices = string.Join(", ", suspension!.FailedToStop);
            var failureLines = new List<string>
            {
                $"  - 必要なサービスを停止できなかったため、削除を中止しました: {failedServices}",
            };
            if (!string.IsNullOrEmpty(queue?.Detail)) failureLines.Add("  - " + queue.Detail);
            if (resumeFailures.Count > 0)
            {
                failureLines.Add(DescribeResumeFailure(suspension!));
            }

            LoggerBootstrap.Log.Error($"{Id}: サービス停止失敗のため削除を中止: {failedServices}");
            return MaintenanceActionResult.Fail(string.Join(Environment.NewLine, failureLines));
        }

        var lines = FileCleanupEngine.DescribeOutcome(outcome).ToList();
        if (!string.IsNullOrEmpty(queue?.Detail)) lines.Add("  - " + queue.Detail);
        var degraded = outcome.Blocked > 0 || outcome.RejectedTargets.Count > 0 || queue is { Success: false };

        LoggerBootstrap.Log.Info(
            $"{Id}: files={outcome.DeletedFiles} dirs={outcome.DeletedDirectories} " +
            $"bytes={outcome.FreedBytes} blocked={outcome.Blocked} locked={outcome.LockBlocked} missing={outcome.MissingTargets} " +
            $"scheduled={outcome.ScheduledForReboot} rejected={outcome.RejectedTargets.Count}");
        foreach (var example in outcome.BlockedExamples)
        {
            LoggerBootstrap.Log.Info($"{Id}: 削除できなかった項目: {example}");
        }
        foreach (var rejected in outcome.RejectedTargets.Take(8))
        {
            LoggerBootstrap.Log.Info($"{Id}: 安全のため対象から除外: {rejected}");
        }

        if (resumeFailures.Count > 0)
        {
            lines.Add(DescribeResumeFailure(suspension!));
            return MaintenanceActionResult.Fail(string.Join(Environment.NewLine, lines));
        }

        return degraded
            ? MaintenanceActionResult.Partial(lines)
            : MaintenanceActionResult.Ok(lines);
    }

    internal static bool CanRunCleanup(ServiceSuspension? suspension) =>
        suspension is not { FailedToStop.Count: > 0 };

    private async Task<RebootCleanupQueueResult?> ReconcileRebootQueueAsync(IReadOnlyList<CleanupTarget> selected,
        IReadOnlyList<CleanupTarget> blocked, CancellationToken ct)
    {
        if (!_scheduleBlockedForReboot || _rebootScheduler is null) return null;
        try { return await _rebootScheduler.QueueAsync(selected, blocked, ct); }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            LoggerBootstrap.Log.Error($"{Id}: 起動時の予約更新に失敗しました", ex);
            return new(false, 0, "起動時の予約を更新できませんでした: " + CommandFailureDiagnostic.Sanitize(ex.Message));
        }
    }

    private static string DescribeResumeFailure(ServiceSuspension suspension) =>
        $"  - 停止したサービスを再開できませんでした: {string.Join("; ", suspension.ResumeFailureDetails)}" +
        Environment.NewLine +
        "  - Windows のサービス管理で対象サービスを開始し、開始できない場合は PC を再起動してください";
}
