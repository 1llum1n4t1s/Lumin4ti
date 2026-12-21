using System.Runtime.Versioning;
using Lumin4ti.Core.Interfaces;
using Lumin4ti.Core.Models;

namespace Lumin4ti.Core.Services.Windows.Actions;

/// <summary>
/// 固定の再構築グループのカタログ。アイコン・サムネイル・フォントのキャッシュと検索インデックスは不具合の修復、
/// 先読みデータ (Prefetch) はパフォーマンスに置く。
/// 一時ファイル・アプリ・パッケージ・ブラウザー・Windows Update のキャッシュは新しいクリーンアップ画面の規則へ移した。
/// 認証情報・鍵・アプリ設定を持つフォルダ (.gnupg / .aws / .config 等) は
/// 再生成できないため、意図的にどのグループにも含めていない。
/// </summary>
[SupportedOSPlatform("windows")]
public static class FileCleanupGroups
{
    /// <summary>修復カテゴリへ登録するグループ (この順に画面へ並ぶ)。</summary>
    public static IEnumerable<IMaintenanceItem> CreateAll(
        ICommandExecutor executor,
        ICleanupPreferences? preferences = null,
        IRebootCacheCleanupScheduler? rebootScheduler = null)
    {
        ArgumentNullException.ThrowIfNull(executor);

        return
        [
            CreateShellCache(executor, preferences, rebootScheduler),
            CreateSearchIndex(executor, preferences),
        ];
    }

    // ═══ アイコン・サムネイル・フォントのキャッシュ ═══

    internal static readonly CleanupTarget[] ShellCacheTargets =
    [
        CleanupTarget.Files(@"%LOCALAPPDATA%", "IconCache.db"),
        CleanupTarget.Contents(@"%LOCALAPPDATA%\Microsoft\Windows\Explorer"),
        CleanupTarget.Contents(@"%LOCALAPPDATA%\Microsoft\FontCache"),
        CleanupTarget.Contents(@"%SystemRoot%\ServiceProfiles\LocalService\AppData\Local\FontCache"),
        CleanupTarget.Files(@"%SystemRoot%\System32", "FNTCACHE.DAT"),
    ];

    internal static string GetShellCacheGroupName(CleanupTarget target) =>
        target.RawPath.Contains(@"\Microsoft\Windows\Explorer", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(target.Pattern, "IconCache.db", StringComparison.OrdinalIgnoreCase)
            ? "Windows Explorer"
            : "Windows Font Cache";

    /// <summary>フォントキャッシュのファイルはフォントサービスが常時開いている。</summary>
    internal static readonly string[] ShellCacheServices = ["FontCache", "FontCache3.0.0.0"];

    internal static FileCleanupAction CreateShellCache(ICommandExecutor executor, ICleanupPreferences? preferences = null,
        IRebootCacheCleanupScheduler? rebootScheduler = null) => new(
        id: "cleanup-shell-cache",
        label: "アイコン・サムネイル・フォントのキャッシュを再構築",
        description:
            "エクスプローラーのアイコンキャッシュ、サムネイルキャッシュ、フォントキャッシュを削除して作り直させます。" +
            "アイコンが白紙・別アプリのものになる、サムネイルが古いまま更新されない、文字が正しく表示されない、といった表示の壊れに対する定番の修復です。" +
            "使用中の対象は署名済みの正規インストールで起動時の再列挙を予約します（最大3回・7日間）。" +
            "起動時もロック中のファイルは保持します。標準と異なるプロファイルなど予約できない対象は結果に表示します。キャッシュ再構築の間だけ表示が一時的に遅くなります。",
        targetProvider: () => ShellCacheTargets,
        executor: executor,
        servicesToStop: ShellCacheServices,
        requiresReboot: true,
        scheduleBlockedForReboot: true,
        preferences: preferences,
        checkListKeySelector: GetShellCacheGroupName,
        rebootScheduler: rebootScheduler ?? new RebootCacheCleanupService(executor));

    // ═══ 検索インデックス・先読みデータ ═══

    /// <summary>
    /// 検索インデックスと Prefetch を 1 項目で扱っていたときの項目 Id。検索インデックスはこの Id を引き継ぎ、
    /// Prefetch の除外設定もこの Id の下に保存し続ける (利用者が外した対象を外したままにする)。
    /// </summary>
    private const string SearchIndexId = "cleanup-os-index";

    internal static readonly CleanupTarget[] SearchIndexTargets =
    [
        CleanupTarget.Contents(@"%ProgramData%\Microsoft\Search\Data\Applications\Windows"),
    ];

    internal static readonly CleanupTarget[] PrefetchTargets =
    [
        CleanupTarget.Folder(@"%SystemRoot%\Prefetch"),
    ];

    internal static readonly string[] SearchIndexServices = ["wsearch"];

    /// <summary>削除の間だけ止める。停止・無効の SysMain は開始しない (WindowsServiceControl.SuspendAsync は停止させたサービスだけを再開する)。</summary>
    internal static readonly string[] PrefetchServices = ["SysMain"];

    internal static FileCleanupAction CreateSearchIndex(ICommandExecutor executor, ICleanupPreferences? preferences = null) => new(
        id: SearchIndexId,
        label: "検索インデックスを削除して再構築",
        description:
            "エクスプローラーの検索インデックスを削除し、Windows に作り直させます。" +
            "検索結果が出てこない・古いファイルが引っかかる、といったインデックス破損の修復に使います。" +
            "再構築が終わるまでの数十分〜数時間は検索が使いにくくなり、その間バックグラウンドの CPU 使用率が上がります。",
        targetProvider: () => SearchIndexTargets,
        executor: executor,
        servicesToStop: SearchIndexServices,
        preferences: preferences,
        checkListKeySelector: static _ => "Windows Search");

    internal static FileCleanupAction CreatePrefetch(ICommandExecutor executor, ICleanupPreferences? preferences = null) => new(
        id: "prefetch-reset",
        label: "Prefetch データを削除して作り直す",
        description:
            "アプリ起動を速くするための先読みデータ (Prefetch) を削除し、Windows に作り直させます。" +
            "SysMain サービスが実行中なら削除の間だけ停止して元に戻します。停止・無効にしている場合は開始しません " +
            "(その間は先読みデータは作り直されません)。作り直されるまではアプリの起動が遅くなります。",
        targetProvider: () => PrefetchTargets,
        executor: executor,
        servicesToStop: PrefetchServices,
        preferences: preferences,
        checkListKeySelector: static _ => "Prefetch",
        category: CommandCategory.Performance,
        preferenceId: SearchIndexId);
}
