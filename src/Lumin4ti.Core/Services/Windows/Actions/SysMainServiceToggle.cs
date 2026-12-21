using System.Runtime.Versioning;
using Lumin4ti.Core.Interfaces;
using Lumin4ti.Core.Models;

namespace Lumin4ti.Core.Services.Windows.Actions;

/// <summary>
/// SysMain (旧 Superfetch) サービスの有効・無効。MMAgent の項目はこのサービスの機能なので、この項目の子として表示する。
/// ON = Windows 既定の自動開始で実行中、OFF = 無効にして停止。
/// 開始の種類は SCM の API、開始・停止は <c>net.exe</c> で変更し、結果は開始の種類と稼働状態を読み直して確かめる。
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class SysMainServiceToggle : IMaintenanceToggle
{
    public const string ItemId = "sysmain-service";
    internal const string ServiceName = "SysMain";

    private readonly ICommandExecutor _executor;
    private readonly Func<WindowsServiceState?> _queryState;
    private readonly Func<WindowsServiceStartType?> _queryStartType;
    private readonly Func<WindowsServiceStartType, string?> _setStartType;
    private readonly Func<bool> _canStop;

    public SysMainServiceToggle(ICommandExecutor executor)
        : this(executor,
            static () => WindowsServiceControl.TryQueryState(ServiceName),
            static () => WindowsServiceControl.TryQueryStartType(ServiceName),
            static startType => WindowsServiceControl.TrySetStartType(ServiceName, startType),
            static () => WindowsServiceControl.CanStopWithoutDependents(ServiceName))
    {
    }

    internal SysMainServiceToggle(
        ICommandExecutor executor,
        Func<WindowsServiceState?> queryState,
        Func<WindowsServiceStartType?> queryStartType,
        Func<WindowsServiceStartType, string?> setStartType,
        Func<bool> canStop)
    {
        _executor = executor;
        _queryState = queryState;
        _queryStartType = queryStartType;
        _setStartType = setStartType;
        _canStop = canStop;
    }

    public string Id => ItemId;

    public string Label => "SysMain (旧 Superfetch) サービス";

    public string Description =>
        "よく使うアプリの先読みとメモリ管理を行う Windows のサービスです。ON は Windows 既定の自動開始で実行し、OFF は無効にして停止します。" +
        "下のメモリ圧縮・ページ結合・アプリ起動プリフェッチ・UWP アプリの事前起動・オペレーションレコーダー API はこのサービスの機能のため、" +
        "OFF にすると切り替えも効果もなくなり、メモリ圧縮によるメモリの節約もなくなります。推奨は ON (Windows 既定) です。";

    public CommandCategory Category => CommandCategory.Performance;

    public bool RequiresReboot => false;

    public bool? DefaultState => true;

    public bool IsCustomState { get; private set; }

    public MaintenanceStateDiagnostic? StateDiagnostic { get; private set; }

    public string? StateFailureReason { get; private set; }

    /// <summary>
    /// 無効でなければ ON。自動開始で実行中、または無効で停止中のどちらでもない組み合わせ
    /// (手動開始・自動開始なのに停止・無効なのに実行中など) はカスタム状態として示す。
    /// </summary>
    public Task<bool?> GetStateAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        IsCustomState = false;
        StateDiagnostic = null;
        StateFailureReason = null;

        var state = _queryState();
        var startType = state is null or WindowsServiceState.NotInstalled ? null : _queryStartType();
        if (startType is null)
        {
            StateFailureReason = state == WindowsServiceState.NotInstalled
                ? "SysMain サービスがありません"
                : "SysMain サービスの状態または開始の種類を読み取れません";
            StateDiagnostic = new("Toggle.SysMainQueryFailed", "SysMain サービスの状態を取得できません。詳細はログを確認してください。");
            return Task.FromResult<bool?>(null);
        }

        var disabled = startType == WindowsServiceStartType.Disabled;
        IsCustomState = !(disabled
            ? state == WindowsServiceState.Stopped
            : startType == WindowsServiceStartType.Automatic && state == WindowsServiceState.Running);
        return Task.FromResult<bool?>(!disabled);
    }

    public async Task<MaintenanceActionResult> SetStateAsync(bool on, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (_queryState() is null or WindowsServiceState.NotInstalled)
        {
            return MaintenanceActionResult.Fail("  - SysMain サービスの状態を確認できないため、何も変更しませんでした");
        }

        // 開始の種類と稼働状態が食い違ったまま残らないよう、ここから先は取り消さない。
        var expectedStart = on ? WindowsServiceStartType.Automatic : WindowsServiceStartType.Disabled;
        var configError = _setStartType(expectedStart);
        if (_queryStartType() != expectedStart)
        {
            return MaintenanceActionResult.Fail($"  - SysMain の開始の種類を変更できませんでした: {configError ?? "読み戻した値が一致しません"}");
        }

        var changed = on ? "  - SysMain の開始の種類を自動にしました" : "  - SysMain を無効にしました";
        var expectedState = on ? WindowsServiceState.Running : WindowsServiceState.Stopped;
        string? controlError = null;
        if (_queryState() != expectedState)
        {
            if (!on && !_canStop())
            {
                return MaintenanceActionResult.Partial(
                    $"{changed}{Environment.NewLine}  - 依存しているサービスを確認できないか稼働中のため停止していません。再起動後に停止した状態になります");
            }

            controlError = await RunAsync("net.exe", $"{(on ? "start" : "stop")} \"{ServiceName}\"",
                on ? WindowsServiceControl.ServiceStartTimeout : WindowsServiceControl.ServiceStopTimeout);
        }

        if (_queryState() != expectedState)
        {
            return MaintenanceActionResult.Partial(
                $"{changed}{Environment.NewLine}  - SysMain を{(on ? "開始" : "停止")}できませんでした: {controlError ?? "状態を確認できません"}。再起動すると反映されます");
        }

        LoggerBootstrap.Log.Info($"{Id} → {(on ? "有効 (自動開始・実行中)" : "無効 (停止)")}");
        return MaintenanceActionResult.Ok($"{changed}し、{(on ? "実行中です" : "停止しました")}");
    }

    /// <summary>コマンドを実行し、失敗なら利用者向けの理由を返す。成否の判定は呼び出し側の読み戻しで行う。</summary>
    private async Task<string?> RunAsync(string fileName, string arguments, TimeSpan timeout)
    {
        try
        {
            var result = await _executor.RunAsync(fileName, arguments, CancellationToken.None, timeout: timeout);
            if (result.Success)
            {
                return null;
            }

            var reason = CommandFailureDiagnostic.Format(result);
            LoggerBootstrap.Log.Error($"{Id}: {fileName} {arguments}: {reason}");
            return reason;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            var reason = CommandFailureDiagnostic.Sanitize(ex.Message);
            LoggerBootstrap.Log.Error($"{Id}: {fileName} {arguments}: {reason}");
            return reason;
        }
    }
}
