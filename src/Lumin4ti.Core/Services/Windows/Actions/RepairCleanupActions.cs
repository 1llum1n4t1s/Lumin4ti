using System.Runtime.Versioning;
using Lumin4ti.Core.Interfaces;
using Lumin4ti.Core.Models;
using Lumin4ti.Core.Services.Windows.Cleanup;
using Lumin4ti.Core.Services.Windows.Cleanup.Handlers;

namespace Lumin4ti.Core.Services.Windows.Actions;

// 容量を空けるためではなく不具合を直すための削除。走査・再確認・削除の安全策は
// クリーンアップのハンドラー (Cleanup/Handlers) をそのまま使い、修復カテゴリの単発項目にする。

/// <summary>DNS リゾルバーキャッシュを消去する。消しても次の名前解決で作り直されるため確認は挟まない。</summary>
[SupportedOSPlatform("windows")]
public sealed class DnsCacheRepairAction(ICommandExecutor executor) : IMaintenanceAction
{
    public string Id => "repair-dns-cache";

    public string Label => "DNS キャッシュを消去";

    public string Description =>
        "Windows が覚えている名前解決の結果 (DNS キャッシュ) を消去します。接続先が変わったサイトにつながらない・古い宛先へ接続する、といった不具合の解消に使います。";

    public CommandCategory Category => CommandCategory.Repair;

    public bool RequiresReboot => false;

    public async Task<MaintenanceActionResult> ExecuteAsync(CancellationToken ct = default)
    {
        var result = await new DnsCacheHandler(executor).RunAsync(null, ct);
        return result.Status switch
        {
            CleanupHandlerStatus.Succeeded => MaintenanceActionResult.Ok("  - DNS キャッシュを消去しました"),
            CleanupHandlerStatus.Canceled => MaintenanceActionResult.Canceled(),
            _ => MaintenanceActionResult.Fail(
                string.Join(Environment.NewLine, result.Details.Select(d => $"  - {CleanupMessage.ToJapanese(d)}"))),
        };
    }
}

/// <summary>
/// 走査で見つけた無効な登録を、利用者が件数を確認してから削除する項目。削除の直前の再確認はハンドラーが行う。
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class InvalidReferenceRepairAction : IMaintenanceConfirmedAction
{
    private readonly Func<ICleanupHandler> _createHandler;
    private readonly Func<bool> _isAvailable;
    private ICleanupHandler? _scanned;

    internal InvalidReferenceRepairAction(
        string id,
        string label,
        string description,
        Func<ICleanupHandler> createHandler,
        Func<bool> isAvailable)
    {
        Id = id;
        Label = label;
        Description = description;
        _createHandler = createHandler;
        _isAvailable = isAvailable;
    }

    /// <summary>
    /// 無効なショートカット。利用者のデスクトップ・スタートメニューが対象なので、
    /// 昇格した利用者が対話利用者と違う (または確認できない) 場合は何もしない。
    /// </summary>
    public static InvalidReferenceRepairAction Shortcuts() => new(
        "repair-invalid-shortcuts",
        "無効なショートカットを削除",
        "デスクトップとスタートメニューのうち、リンク先が無くなったと確認できたショートカットだけを削除します。" +
        "先に件数を調べ、確認してから削除します。削除すると元に戻せません。",
        static () => new InvalidShortcutHandler(),
        static () => InteractiveScope.EvaluateCurrent().UserScopeAvailable);

    public static InvalidReferenceRepairAction ScheduledTasks() => new(
        "repair-invalid-tasks",
        "無効なタスクを削除",
        "タスク スケジューラのうち、実行ファイルが無くなったと確認できたタスクだけを削除します (Windows 標準と Lumin4ti のタスクは対象外)。" +
        "先に件数を調べ、確認してから削除します。削除すると元に戻せません。",
        static () => new InvalidScheduledTaskHandler(),
        static () => true);

    public string Id { get; }

    public string Label { get; }

    public string Description { get; }

    public CommandCategory Category => CommandCategory.Repair;

    public bool RequiresReboot => false;

    public async Task<MaintenanceScanPreview> ScanAsync(CancellationToken ct = default)
    {
        _scanned = null;
        if (!_isAvailable())
        {
            return new(0, Unavailable());
        }

        var handler = _createHandler();
        var scan = await Task.Run(() => handler.ScanAsync(ct), ct);
        var lines = new List<string>();
        var count = scan.State == CleanupHandlerScanState.Found ? scan.Items ?? 0 : 0;
        if (scan.State != CleanupHandlerScanState.Unavailable)
        {
            lines.Add(count > 0 ? $"  - {count} 件が見つかりました" : "  - 削除するものはありません");
        }

        if (scan.Detail is not null)
        {
            lines.Add($"  - {CleanupMessage.ToJapanese(scan.Detail)}");
        }

        if (scan.State == CleanupHandlerScanState.Unavailable)
        {
            return new(0, MaintenanceActionResult.Fail(string.Join(Environment.NewLine, lines)));
        }

        if (count > 0)
        {
            _scanned = handler;
        }

        return new(count, MaintenanceActionResult.Ok(lines));
    }

    public void DiscardScan() => _scanned = null;

    public Task<MaintenanceActionResult> ExecuteAsync(CancellationToken ct = default) => ExecuteAsync(null, ct);

    public async Task<MaintenanceActionResult> ExecuteAsync(IProgress<string>? progress, CancellationToken ct = default)
    {
        // 走査して確認していない対象は削除しない。
        var handler = _scanned;
        _scanned = null;
        if (handler is null)
        {
            return MaintenanceActionResult.Fail("  - 削除する対象を確認していないため、何も削除しませんでした");
        }

        if (!_isAvailable())
        {
            return Unavailable();
        }

        var result = await Task.Run(() => handler.RunAsync(progress, ct), CancellationToken.None);
        var lines = new List<string>();
        if (result.Items > 0)
        {
            lines.Add($"  - {result.Items} 件を削除しました");
        }
        else if (result.Status == CleanupHandlerStatus.NothingToDo)
        {
            lines.Add("  - 削除するものはありませんでした");
        }

        lines.AddRange(result.Details.Select(d => $"  - {CleanupMessage.ToJapanese(d)}"));
        var detail = string.Join(Environment.NewLine, lines);
        return result.Status switch
        {
            CleanupHandlerStatus.Succeeded or CleanupHandlerStatus.NothingToDo => MaintenanceActionResult.Ok(detail),
            CleanupHandlerStatus.Partial => MaintenanceActionResult.Partial(detail),
            CleanupHandlerStatus.Canceled => MaintenanceActionResult.Canceled(detail),
            _ => MaintenanceActionResult.Fail(detail),
        };
    }

    private static MaintenanceActionResult Unavailable() =>
        MaintenanceActionResult.Fail($"  - {CleanupMessage.ToJapanese(CleanupMessage.Of("UserScopeUnavailable"))}");
}
