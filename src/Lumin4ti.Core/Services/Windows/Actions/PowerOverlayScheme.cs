using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Lumin4ti.Core.Services.Windows.Actions;

/// <summary>
/// Windows の「電源モード」(電源スライダーのオーバーレイ) の読み書き。戻り値は Win32 エラーコード (0 = 成功)。
/// API が存在しない OS では <see cref="EntryPointNotFoundException"/> / <see cref="DllNotFoundException"/> を投げる。
/// </summary>
internal interface IPowerOverlayScheme
{
    uint SetActive(Guid scheme);

    uint GetEffective(out Guid scheme);
}

/// <summary>
/// powrprof.dll の非公開 API による本番実装。powercfg には電源モードを切り替える手段がない
/// (/setactiveoverlay などは無効なパラメーターになる) ため、設定アプリが使うこの API を呼ぶ。
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class PowrprofOverlayScheme : IPowerOverlayScheme
{
    /// <summary>電源モード「最適なパフォーマンス」のオーバーレイ GUID (Microsoft Learn の電源スライダーの仕様に記載)。</summary>
    internal static readonly Guid BestPerformance = new("ded574b5-45a0-4f42-8737-46345c09c238");

    public uint SetActive(Guid scheme) => PowerSetActiveOverlayScheme(scheme);

    public uint GetEffective(out Guid scheme) => PowerGetEffectiveOverlayScheme(out scheme);

    // 昇格対象の隣接ディレクトリに置かれた同名 DLL を読み込まない。
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("powrprof.dll", ExactSpelling = true)]
    private static extern uint PowerSetActiveOverlayScheme(Guid overlayGuid);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("powrprof.dll", ExactSpelling = true)]
    private static extern uint PowerGetEffectiveOverlayScheme(out Guid overlayGuid);
}
