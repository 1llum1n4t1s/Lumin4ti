using System.Runtime.Versioning;
using Lumin4ti.Core.Interfaces;
using Lumin4ti.Core.Models;

namespace Lumin4ti.Core.Services.Windows.Actions;

/// <summary>
/// 電源プランを Windows 既定へリセットし、バランスを有効にする。
/// <c>powercfg -restoredefaultschemes</c> は既定プランを再作成し、利用者が作ったカスタムプランを削除し、
/// ノート PC の個別設定も既定へ戻す。リセット後は有効プランが未定になり得るため、バランスを明示的に有効化する。
/// OS 提供の powercfg が唯一の手段のため <see cref="ICommandExecutor"/> 経由で実行する。
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class PowerPlanResetAction : IMaintenanceAction
{
    private readonly ICommandExecutor executor;
    private readonly IPowerOverlayScheme overlay;

    public PowerPlanResetAction(ICommandExecutor executor)
        : this(executor, new PowrprofOverlayScheme())
    {
    }

    internal PowerPlanResetAction(ICommandExecutor executor, IPowerOverlayScheme overlay)
    {
        this.executor = executor;
        this.overlay = overlay;
    }

    /// <summary>バランス電源プランの GUID (Windows 固定)。</summary>
    internal const string BalancedSchemeGuid = "381b4222-f694-41f0-9685-ff5bb260df2e";

    public string Id => "power-plan-reset";

    public string Label => "電源プランのリセット";

    public string Description =>
        "電源プランを Windows 既定へリセットし、バランスを有効にします。続けて Windows 11 の電源モードを最適なパフォーマンスにします (ノート PC ではバッテリー消費が増えます)。" +
        "最後に画面オフとスリープの時間を、電源接続時は画面オフ 120 分・スリープなし、バッテリー時は画面オフ 15 分・スリープ 30 分に設定します。" +
        "自分で作ったカスタム電源プランは削除され、" +
        "ノート PC のメーカー設定を含む個別の電源設定も既定に戻ります。実行のたびにリセットされ、元に戻すことはできません。" +
        "カスタム電源プランを使っている場合は実行しないでください。";

    public CommandCategory Category => CommandCategory.Performance;

    public bool RequiresReboot => false;

    public async Task<MaintenanceActionResult> ExecuteAsync(CancellationToken ct = default)
    {
        try
        {
            ct.ThrowIfCancellationRequested();
            var reset = await executor.RunAsync("powercfg.exe", "-restoredefaultschemes", ct);
            if (!reset.Success)
            {
                var reason = CommandFailureDiagnostic.Format(reset);
                LoggerBootstrap.Log.Error($"{Id}: powercfg -restoredefaultschemes: {reason}");
                return MaintenanceActionResult.Fail($"電源プランのリセットに失敗しました: {reason}");
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return MaintenanceActionResult.Canceled("  - 電源プランのリセットを開始する前に中止しました");
        }

        // リセットは成功済み。有効プランを未定のまま残さないため、取消が来ていてもバランスの有効化までは完了させる。
        var activate = await executor.RunAsync("powercfg.exe", $"/setactive {BalancedSchemeGuid}", CancellationToken.None);
        if (activate.Success)
        {
            LoggerBootstrap.Log.Info($"{Id}: 既定の電源プランへリセットし、バランスを有効化");
            var timeoutFailures = await ApplyTimeoutsAsync();
            return MergeTimeouts(ApplyBalancedOverlay(), timeoutFailures);
        }

        var activateReason = CommandFailureDiagnostic.Format(activate);
        LoggerBootstrap.Log.Error($"{Id}: powercfg /setactive: {activateReason}");
        return MaintenanceActionResult.Partial(
            $"  - 電源プランは既定へリセットしましたが、バランスの有効化に失敗しました: {activateReason}");
    }

    /// <summary>リセット後に明示する画面オフ・スリープの時間 (分)。powercfg /change の設定名と値。</summary>
    internal static readonly (string Setting, int Minutes, string Label)[] Timeouts =
    [
        ("monitor-timeout-ac", 120, "電源接続時の画面オフ 120 分"),
        ("standby-timeout-ac", 0, "電源接続時のスリープ なし"),
        ("monitor-timeout-dc", 15, "バッテリー時の画面オフ 15 分"),
        ("standby-timeout-dc", 30, "バッテリー時のスリープ 30 分"),
    ];

    /// <summary>リセット成功後のため取消は受け付けず、4 項目すべてを試す。失敗した項目の説明を返す。</summary>
    private async Task<List<string>> ApplyTimeoutsAsync()
    {
        var failures = new List<string>();
        foreach (var (setting, minutes, label) in Timeouts)
        {
            var result = await executor.RunAsync("powercfg.exe", $"/change {setting} {minutes}", CancellationToken.None);
            if (result.Success)
            {
                continue;
            }

            var reason = CommandFailureDiagnostic.Format(result);
            LoggerBootstrap.Log.Error($"{Id}: powercfg /change {setting}: {reason}");
            failures.Add($"{label}の設定に失敗しました: {reason}");
        }

        return failures;
    }

    private static MaintenanceActionResult MergeTimeouts(MaintenanceActionResult overlayResult, List<string> failures)
    {
        const string timeoutsDone = "  - 画面オフとスリープの時間を設定しました (電源接続時: 画面オフ 120 分・スリープなし、バッテリー時: 画面オフ 15 分・スリープ 30 分)";
        if (failures.Count == 0)
        {
            return overlayResult with { Detail = $"{overlayResult.Detail}{Environment.NewLine}{timeoutsDone}" };
        }

        var lines = failures.Select(f => $"  - {f}");
        var detail = $"{overlayResult.Detail}{Environment.NewLine}{string.Join(Environment.NewLine, lines)}";
        var status = overlayResult.Status == MaintenanceActionStatus.Success ? MaintenanceActionStatus.Partial : overlayResult.Status;
        return overlayResult with { Status = status, Detail = detail };
    }

    /// <summary>
    /// Windows 11 の電源モード (オーバーレイ) を最適なパフォーマンスにし、実効値を読み戻して確かめる。
    /// API が無い OS には電源モードの概念がなく設定対象が無いため、その旨を Detail に書いて電源プランの結果だけを返す。
    /// </summary>
    private MaintenanceActionResult ApplyBalancedOverlay()
    {
        const string planDone = "  - 電源プランを既定へリセットし、バランスを有効にしました";
        try
        {
            var set = overlay.SetActive(PowrprofOverlayScheme.BestPerformance);
            var actual = Guid.Empty;
            var read = set == 0 ? overlay.GetEffective(out actual) : set;
            if (set == 0 && read == 0 && actual == PowrprofOverlayScheme.BestPerformance)
            {
                return MaintenanceActionResult.Ok($"{planDone}{Environment.NewLine}  - 電源モードを最適なパフォーマンスにしました");
            }

            var problem = set != 0
                ? $"電源モードの設定に失敗しました (エラー {set})"
                : read != 0
                    ? $"電源モードを読み戻せませんでした (エラー {read})"
                    : $"電源モードが最適なパフォーマンスになっていません (現在 {actual})";
            LoggerBootstrap.Log.Error($"{Id}: {problem}");
            return MaintenanceActionResult.Partial($"{planDone}{Environment.NewLine}  - {problem}");
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException)
        {
            LoggerBootstrap.Log.Warn($"{Id}: 電源モードの API が無いため省略: {ex.Message}");
            return MaintenanceActionResult.Ok(
                $"{planDone}{Environment.NewLine}  - この OS には電源モードの API が無く設定対象が無いため、電源モードの設定は省略しました");
        }
    }
}
