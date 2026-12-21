using Lumin4ti.Core.Models;

namespace Lumin4ti.Core.Interfaces;

/// <summary>
/// 画面に並ぶメンテナンス項目の共通メタデータ。
/// 実行ボタン型は <see cref="IMaintenanceAction"/>、ON/OFF 切替型は <see cref="IMaintenanceToggle"/>、
/// ON/OFF に収まらない選択式は <see cref="IMaintenanceChoice"/> を実装する。
/// </summary>
public interface IMaintenanceItem
{
    string Id { get; }

    /// <summary>直近の状態読み込みで判定できなかった技術的理由。ログ専用で、正常取得時は null。</summary>
    string? StateFailureReason => null;

    /// <summary>ラベルの日本語マスター (ローカライズ辞書に訳が無い場合のフォールバック)。</summary>
    string Label { get; }

    /// <summary>設定の意味・効果・注意点を利用者向けに説明する文章 (日本語マスター)。</summary>
    string Description { get; }

    /// <summary>ラベルのローカライズキー ("Action.{Id}.Label")。UI が App.Text で解決する。</summary>
    string LabelKey => $"Action.{Id}.Label";

    /// <summary>説明のローカライズキー ("Action.{Id}.Desc")。</summary>
    string DescriptionKey => $"Action.{Id}.Desc";

    CommandCategory Category { get; }

    /// <summary>変更の反映に OS 再起動が必要か。</summary>
    bool RequiresReboot { get; }

    /// <summary>
    /// エクスプローラー (シェル) に影響する変更か。true の項目は
    /// 実行成功後にエクスプローラーの再起動をセットで行う。
    /// </summary>
    bool AffectsExplorer => false;

    /// <summary>実行に数分かかる可能性があるか (UI の注記表示用)。</summary>
    bool IsLongRunning => false;

    /// <summary>
    /// 実行中にキャンセルしてよいか。DISM のコンポーネントストア清掃のように、途中終了すると
    /// 対象を中途状態にする処理は false を返し、UI のキャンセルボタンとアプリ終了時の
    /// キャンセル通知の両方から保護する (完了まで待たせる)。
    /// </summary>
    bool SupportsCancellation => true;

    /// <summary>
    /// 前提となる項目の Id (null なら独立項目)。OS 側で親の状態に連動する設定に付ける。
    /// UI は親カードの中に入れ子で描画し、親が OFF の間は操作不可にする。
    /// </summary>
    string? ParentId => null;
}

/// <summary>
/// 「実行」ボタンで 1 回実行する型のメンテナンス項目。
/// レジストリ・COM・WinRT 等で C# ネイティブに実装するのを基本とし、
/// OS 提供ツールの実行が唯一の手段のもの (DISM / regsvr32 / winget 等) のみ
/// ICommandExecutor 経由で外部プロセスを使う。
/// </summary>
public interface IMaintenanceAction : IMaintenanceItem
{
    Task<MaintenanceActionResult> ExecuteAsync(CancellationToken ct = default);

    /// <summary>
    /// 進捗行の通知付きで実行する。長時間コマンド (winget / DISM / defrag 等) が
    /// 実行中のライブ出力を UI に流すためにオーバーライドする。既定は通知なしで通常実行。
    /// </summary>
    Task<MaintenanceActionResult> ExecuteAsync(IProgress<string>? progress, CancellationToken ct = default) =>
        ExecuteAsync(ct);
}

/// <summary>削除前の走査結果。<paramref name="Count"/> が 1 以上なら利用者の確認を待ってから実行する。</summary>
public sealed record MaintenanceScanPreview(long Count, MaintenanceActionResult Result);

/// <summary>
/// 元に戻せない削除を行う実行型項目。先に何も変更せず走査し、利用者が件数を確認してから
/// <see cref="IMaintenanceAction.ExecuteAsync(CancellationToken)"/> で走査した対象だけを削除する。
/// 走査していない状態の実行は何も削除しない。
/// </summary>
public interface IMaintenanceConfirmedAction : IMaintenanceAction
{
    Task<MaintenanceScanPreview> ScanAsync(CancellationToken ct = default);

    /// <summary>確認をやめたときに走査結果を捨てる。</summary>
    void DiscardScan();
}

/// <summary>選択肢 1 つ分。<paramref name="Value"/> は永続的な識別子、表示名は UI がローカライズする。</summary>
/// <param name="Value">設定値の識別子 (数値設定ならその数値の文字列)。</param>
/// <param name="Label">日本語マスターの表示名。数値のように翻訳が不要なものはそのまま表示される。</param>
/// <param name="IsDefault">Windows 既定の選択肢か (UI が「既定」と併記する)。</param>
/// <param name="LabelKey">翻訳が要る選択肢のローカライズキー (null なら Label をそのまま表示)。</param>
public sealed record MaintenanceChoiceOption(
    string Value,
    string Label,
    bool IsDefault = false,
    string? LabelKey = null);

/// <summary>
/// ON/OFF では表せない設定 (数値や段階) を選択式で切り替える型のメンテナンス項目。
/// 例: オペレーションレコーダーは「無効」か記録ファイル数の指定で、二値に収まらない。
/// </summary>
public interface IMaintenanceChoice : IMaintenanceItem
{
    /// <summary>選べる値 (表示順)。</summary>
    IReadOnlyList<MaintenanceChoiceOption> Options { get; }

    /// <summary>現在選ばれている値。null = 判定できない (非対応環境・権限不足等)。</summary>
    Task<string?> GetSelectedValueAsync(CancellationToken ct = default);

    /// <summary>値を適用する。</summary>
    Task<MaintenanceActionResult> SetSelectedValueAsync(string value, CancellationToken ct = default);
}

/// <summary>
/// ON/OFF を切り替えられる型のメンテナンス項目。ON = 最適化 (tweak) が適用された状態、
/// OFF = 項目で定義した解除値または明示設定の削除。変更前の値は保存・復元しない。
/// </summary>
public interface IMaintenanceToggle : IMaintenanceItem
{
    /// <summary>この項目の標準状態。null は Windows の版・機器・構成による差異、または一律の既定値が未確認であることを表す。現在値や推奨値ではない。</summary>
    bool? DefaultState => null;

    /// <summary>直近の照会値が ON の適用値にも OFF の解除値にも一致しない。状態取得不能とは区別する。OFF と表示する範囲は各トグルが定める。</summary>
    bool IsCustomState => false;

    /// <summary>直近の状態照会が不明だった具体的な理由。正常取得時は null。</summary>
    MaintenanceStateDiagnostic? StateDiagnostic => null;

    /// <summary>
    /// 直近の状態照会で、この PC では設定が意味を持たないと確認できた理由 (機能が無い・前提のサービスが無効など)。
    /// まとめて適用する項目はこの理由があるとスキップする (失敗に数えない)。読み取り失敗だけでは設定しない。
    /// </summary>
    string? NotApplicableReason => null;

    /// <summary>現在の適用状態を読み取る。null = 状態を判定できない (非対応環境等)。</summary>
    Task<bool?> GetStateAsync(CancellationToken ct = default);

    /// <summary>ON (適用) / OFF (項目の解除値へ設定または明示上書きを削除) を設定する。</summary>
    Task<MaintenanceActionResult> SetStateAsync(bool on, CancellationToken ct = default);
}

/// <summary>現在の対象全件へ同じ設定を適用する。同じ方向への繰り返し実行も受け付ける。</summary>
public interface IMaintenanceBatchSetting : IMaintenanceItem
{
    /// <summary>対象機能を一括で有効 (true) または無効 (false) にする。</summary>
    Task<MaintenanceActionResult> ApplyAsync(bool enabled, CancellationToken ct = default);
}
