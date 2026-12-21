using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Lumin4ti.Core.Services.Windows.Actions;

/// <summary>
/// Windows 11 の「電源モード」の利用者設定を、電源接続時 (AC) とバッテリー時 (DC) に分けて読み書きする。
/// 戻り値は Win32 エラーコード (0 = 成功)。API が存在しない OS では
/// <see cref="EntryPointNotFoundException"/> / <see cref="DllNotFoundException"/> を投げる。
/// </summary>
internal interface IPowerModeSettings
{
    uint Set(bool battery, Guid mode);

    uint Get(bool battery, out Guid mode);
}

/// <summary>
/// AC/DC を分けて設定できない OS (Windows 10 など) の「電源モード」(電源スライダーのオーバーレイ)。
/// 今の電源の分だけを読み書きする。戻り値と例外の扱いは <see cref="IPowerModeSettings"/> と同じ。
/// </summary>
internal interface IPowerOverlayScheme
{
    /// <summary>今の電源がバッテリーなら true、電源接続中なら false、判定できなければ null。</summary>
    bool? IsOnBattery();

    uint SetActive(Guid scheme);

    uint GetEffective(out Guid scheme);
}

/// <summary>
/// powrprof.dll の非公開 API による本番実装。<see cref="IPowerModeSettings"/> の API が無い OS だけで使う。
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class PowrprofOverlayScheme : IPowerOverlayScheme
{
    public bool? IsOnBattery() =>
        GetSystemPowerStatus(out var status)
            ? status.ACLineStatus switch { 0 => true, 1 => false, _ => null }
            : null;

    public uint SetActive(Guid scheme) => PowerSetActiveOverlayScheme(scheme);

    public uint GetEffective(out Guid scheme) => PowerGetEffectiveOverlayScheme(out scheme);

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemPowerStatus
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public uint BatteryLifeTime;
        public uint BatteryFullLifeTime;
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemPowerStatus(out SystemPowerStatus status);

    // 昇格対象の隣接ディレクトリに置かれた同名 DLL を読み込まない。
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("powrprof.dll", ExactSpelling = true)]
    private static extern uint PowerSetActiveOverlayScheme(Guid overlayGuid);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("powrprof.dll", ExactSpelling = true)]
    private static extern uint PowerGetEffectiveOverlayScheme(out Guid overlayGuid);
}

/// <summary>
/// powrprof.dll の PowerSet/GetUserConfiguredAC/DCPowerMode (Microsoft Learn、Windows 11 以降) による本番実装。
/// powercfg には電源モードを切り替える手段がないため、この API を呼ぶ。
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class PowrprofPowerModeSettings : IPowerModeSettings
{
    /// <summary>電源モード「最適なパフォーマンス」。</summary>
    internal static readonly Guid BestPerformance = new("ded574b5-45a0-4f42-8737-46345c09c238");

    /// <summary>電源モード「最適な電力効率」。</summary>
    internal static readonly Guid BestEfficiency = new("961cc777-2547-4f9d-8174-7d86181b8a7a");

    public uint Set(bool battery, Guid mode) =>
        battery ? PowerSetUserConfiguredDCPowerMode(in mode) : PowerSetUserConfiguredACPowerMode(in mode);

    public uint Get(bool battery, out Guid mode) =>
        battery ? PowerGetUserConfiguredDCPowerMode(out mode) : PowerGetUserConfiguredACPowerMode(out mode);

    // 昇格対象の隣接ディレクトリに置かれた同名 DLL を読み込まない。
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("powrprof.dll", ExactSpelling = true)]
    private static extern uint PowerSetUserConfiguredACPowerMode(in Guid powerModeGuid);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("powrprof.dll", ExactSpelling = true)]
    private static extern uint PowerSetUserConfiguredDCPowerMode(in Guid powerModeGuid);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("powrprof.dll", ExactSpelling = true)]
    private static extern uint PowerGetUserConfiguredACPowerMode(out Guid powerModeGuid);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("powrprof.dll", ExactSpelling = true)]
    private static extern uint PowerGetUserConfiguredDCPowerMode(out Guid powerModeGuid);
}
