using Lumin4ti.Core.Interfaces;
using Lumin4ti.Core.Models;

namespace Lumin4ti.Core.Services.Windows.Actions;

/// <summary>
/// おまかせ高速化の 1 手順。トグルは <paramref name="TargetState"/> (ON/OFF) を目標状態として持ち、
/// 現在状態が目標と同じならスキップする。Action は状態確認をせず毎回実行する (<paramref name="TargetState"/> は使わない)。
/// </summary>
public readonly record struct AutoSpeedupStep(IMaintenanceItem Item, bool TargetState = true);

/// <summary>
/// 「おまかせ高速化設定」。カタログにある安全な高速化項目を、ボタン 1 つでまとめて適用する。
/// 新しい設定は持たず、束ねたトグルの <see cref="IMaintenanceToggle.SetStateAsync"/> と
/// Action の <see cref="IMaintenanceAction.ExecuteAsync(CancellationToken)"/> を順に呼ぶだけ。
/// トグルは目標状態と一致していれば触らない。永続バックアップ・一括の元に戻す・復元ポイントは持たず、
/// 元に戻すときは各トグルのカードで個別に切り替える。
/// </summary>
public sealed class AutoSpeedupAction : IMaintenanceAction, IMaintenanceBundle
{
    private enum Outcome { Applied, Skipped, Unknown, Partial, Failed, Canceled }

    private readonly IReadOnlyList<AutoSpeedupStep> steps;

    public AutoSpeedupAction(IReadOnlyList<AutoSpeedupStep> steps)
    {
        this.steps = steps;
        BundledItemIds = steps.Select(s => s.Item.Id).ToList();
    }

    /// <summary>全項目をトグルの ON 目標として束ねる (目標状態の指定が要らない場合の簡易版)。</summary>
    public AutoSpeedupAction(IReadOnlyList<IMaintenanceToggle> toggles)
        : this(toggles.Select(t => new AutoSpeedupStep(t)).ToList())
    {
    }

    public string Id => "auto-speedup";

    public string Label => "おまかせ高速化設定";

    public string Description =>
        "推奨の高速化設定をまとめて適用します。メモリ圧縮とページ結合を ON、アプリ起動プリフェッチを OFF (SSD では効果が小さいため) にし、" +
        "Edge のバックグラウンド常駐の無効化、電力スロットリングの無効化、スタートアップアプリの起動遅延の解除を行い、" +
        "最後に電源プランを Windows 既定へリセットしてバランスを有効にします。Windows 11 の電源モードは最適なパフォーマンスにします (ノート PC ではバッテリー消費が増えます)。" +
        "さらに画面オフとスリープの時間を、電源接続時は画面オフ 120 分・スリープなし、バッテリー時は画面オフ 15 分・スリープ 30 分に設定します。" +
        "最後に DWM (デスクトップ ウィンドウ マネージャー) をリセットするため、画面が一瞬暗転またはちらつきます。" +
        "目標の状態と同じ項目は変更しません。結果は各項目のカードに反映され、元に戻すときは各カードで切り替えます。" +
        "電源プランのリセットは実行のたびに行われ、自分で作ったカスタム電源プランは削除され、ノート PC の個別の電源設定も既定に戻ります。" +
        "アプリ起動プリフェッチを OFF にすると、オペレーションレコーダーも連動して無効になります。" +
        "Edge の常駐を止めるため、Edge の起動がやや遅くなり、拡張機能の通知が届かなくなります。" +
        "ノート PC ではバッテリー消費が増える項目を含み、電力スロットリングの変更は再起動後に有効になります。";

    public CommandCategory Category => CommandCategory.Performance;

    public bool RequiresReboot => steps.Any(s => s.Item.RequiresReboot);

    public bool AffectsExplorer => steps.Any(s => s.Item.AffectsExplorer);

    public IReadOnlyList<string> BundledItemIds { get; }

    public Task<MaintenanceActionResult> ExecuteAsync(CancellationToken ct = default) => ExecuteAsync(null, ct);

    public async Task<MaintenanceActionResult> ExecuteAsync(IProgress<string>? progress, CancellationToken ct = default)
    {
        var lines = new List<string>();
        var counts = new int[Enum.GetValues<Outcome>().Length];

        void Report(string line)
        {
            lines.Add(line);
            progress?.Report(line);
        }

        foreach (var step in steps)
        {
            // キャンセルは項目の間で止める。実行中の項目は各項目自身の補償に任せる。
            var outcome = ct.IsCancellationRequested ? Outcome.Canceled : await RunStepAsync(step, Report, ct);
            counts[(int)outcome]++;
            if (outcome == Outcome.Canceled)
            {
                return MaintenanceActionResult.Canceled(Summarize(lines, counts, canceled: true));
            }
        }

        var detail = Summarize(lines, counts, canceled: false);
        var bad = counts[(int)Outcome.Failed] + counts[(int)Outcome.Unknown] + counts[(int)Outcome.Partial];
        if (bad == 0)
        {
            return MaintenanceActionResult.Ok(detail);
        }

        var progressed = counts[(int)Outcome.Applied] + counts[(int)Outcome.Partial] + counts[(int)Outcome.Skipped];
        return progressed == 0 ? MaintenanceActionResult.Fail(detail) : MaintenanceActionResult.Partial(detail);
    }

    private static async Task<Outcome> RunStepAsync(AutoSpeedupStep step, Action<string> report, CancellationToken ct)
    {
        var item = step.Item;
        try
        {
            MaintenanceActionResult result;
            if (item is IMaintenanceToggle toggle)
            {
                var state = await toggle.GetStateAsync(ct);
                if (state is null)
                {
                    report($"  - {item.Label}: 状態を判定できないためスキップしました");
                    return Outcome.Unknown;
                }

                if (state == step.TargetState)
                {
                    report($"  - {item.Label}: 目標の状態のためスキップしました");
                    return Outcome.Skipped;
                }

                report($"  - {item.Label}: 適用中…");
                result = await toggle.SetStateAsync(step.TargetState, ct);
            }
            else if (item is IMaintenanceAction action)
            {
                report($"  - {item.Label}: 実行中…");
                result = await action.ExecuteAsync(ct);
            }
            else
            {
                report($"  - {item.Label}: 対応していない項目のためスキップしました");
                return Outcome.Failed;
            }

            return Classify(item, result, report);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return Outcome.Canceled;
        }
        catch (Exception ex)
        {
            report($"  - {item.Label}: 適用に失敗しました ({ex.Message})");
            return Outcome.Failed;
        }
    }

    private static Outcome Classify(IMaintenanceItem item, MaintenanceActionResult result, Action<string> report)
    {
        switch (result.Status)
        {
            case MaintenanceActionStatus.Success:
                report($"  - {item.Label}: 適用しました");
                return Outcome.Applied;
            case MaintenanceActionStatus.Partial:
                report($"  - {item.Label}: 一部のみ適用しました ({FirstLine(result.Detail)})");
                return Outcome.Partial;
            case MaintenanceActionStatus.Canceled:
                return Outcome.Canceled;
            default:
                report($"  - {item.Label}: 適用に失敗しました ({FirstLine(result.Detail)})");
                return Outcome.Failed;
        }
    }

    private static string FirstLine(string detail)
    {
        var line = detail.Split('\n', 2)[0].Trim().TrimStart('-').Trim();
        return line.Length == 0 ? "詳細なし" : line;
    }

    private static string Summarize(List<string> lines, int[] counts, bool canceled)
    {
        var head = canceled ? "途中で中止しました。" : "完了しました。";
        var summary =
            $"{head}適用 {counts[(int)Outcome.Applied]} 件、一部のみ {counts[(int)Outcome.Partial]} 件、" +
            $"目標どおりでスキップ {counts[(int)Outcome.Skipped]} 件、判定不能 {counts[(int)Outcome.Unknown]} 件、" +
            $"失敗 {counts[(int)Outcome.Failed]} 件";
        return string.Join(Environment.NewLine, [.. lines, summary]);
    }
}
