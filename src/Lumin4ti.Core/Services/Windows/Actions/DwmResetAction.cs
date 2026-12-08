using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Lumin4ti.Core.Interfaces;
using Lumin4ti.Core.Models;

namespace Lumin4ti.Core.Services.Windows.Actions;

/// <summary>
/// デスクトップ ウィンドウ マネージャー (dwm.exe) をリセットする。現在セッションの正規 dwm.exe を終了し、
/// Winlogon による自動再起動で別プロセスが現れたことを確認する。外部コマンドは使わず、自分で dwm.exe を起動もしない
/// (昇格プロセスから起動すると high token を継承するため、OS の再起動に任せる)。画面は一瞬暗転・ちらつく。
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class DwmResetAction : IMaintenanceAction
{
    private static readonly TimeSpan RestartTimeout = TimeSpan.FromSeconds(20);

    public string Id => "dwm-reset";

    public string Label => "DWM のリセット";

    public string Description =>
        "デスクトップ ウィンドウ マネージャー (dwm.exe) を再起動します。画面の描画の不具合やちらつきの解消に役立ちます。" +
        "実行中は画面が一瞬暗転またはちらつき、開いているウィンドウの表示が一時的に乱れることがあります。" +
        "Windows が自動で再起動するため、元に戻す操作はありません。";

    public CommandCategory Category => CommandCategory.Performance;

    public bool RequiresReboot => false;

    public async Task<MaintenanceActionResult> ExecuteAsync(CancellationToken ct = default)
    {
        try
        {
            ct.ThrowIfCancellationRequested();
            var dwmPath = ResolveDwmPath();
            if ((File.GetAttributes(dwmPath) & FileAttributes.ReparsePoint) != 0)
            {
                return MaintenanceActionResult.Fail("  - dwm.exe が再解析ポイントのため DWM をリセットできません");
            }

            // dwm.exe は埋め込み署名を持たずカタログ署名だけのため、OS ファイル向けの検証を使う。
            if (!ExecutableTrustVerifier.TryVerifyOperatingSystemFile(dwmPath, "Microsoft Windows",out var trustFailure))
            {
                return MaintenanceActionResult.Fail($"  - dwm.exe の署名を検証できないため DWM をリセットできません: {trustFailure}");
            }

            using var current = Process.GetCurrentProcess();
            var sessionId = current.SessionId;
            var stopped = KillCurrentSessionDwm(sessionId, dwmPath);
            if (stopped.Count == 0)
            {
                return MaintenanceActionResult.Fail("  - 現在のセッションの dwm.exe を特定できない、または終了できませんでした (権限不足の可能性があります)");
            }

            LoggerBootstrap.Log.Info($"{Id}: dwm.exe を終了しました。自動再起動を待ちます");
            // 終了後の再起動確認は、取消が来ても完了させる (画面の描画を担う dwm.exe が無いまま返さない)。
            var deadline = Stopwatch.StartNew();
            while (deadline.Elapsed < RestartTimeout)
            {
                if (HasReplacement(sessionId, dwmPath, stopped))
                {
                    return MaintenanceActionResult.Ok("  - DWM を再起動しました");
                }

                await Task.Delay(200, CancellationToken.None);
            }

            LoggerBootstrap.Log.Error($"{Id}: dwm.exe が {RestartTimeout.TotalSeconds:0} 秒以内に再起動しませんでした");
            return MaintenanceActionResult.Fail(
                "  - dwm.exe を終了しましたが、自動再起動を確認できませんでした。画面が乱れている場合はサインアウトまたは再起動してください");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return MaintenanceActionResult.Canceled("  - DWM のリセットを開始する前に中止しました");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception or InvalidOperationException)
        {
            LoggerBootstrap.Log.Error($"{Id}: {ex.Message}");
            return MaintenanceActionResult.Fail($"  - DWM のリセットに失敗しました: {ex.Message}");
        }
    }

    private static string ResolveDwmPath()
    {
        var path = Path.GetFullPath(Path.Combine(Environment.SystemDirectory, "dwm.exe"));
        if (!File.Exists(path))
        {
            throw new FileNotFoundException("System32 の dwm.exe が見つかりません。", path);
        }

        return path;
    }

    private static HashSet<int> KillCurrentSessionDwm(int sessionId, string dwmPath)
    {
        var stopped = new HashSet<int>();
        foreach (var process in Process.GetProcessesByName("dwm"))
        {
            try
            {
                if (process.SessionId != sessionId || !IsExpectedImage(process, dwmPath))
                {
                    continue;
                }

                process.Kill();
                stopped.Add(process.Id);
                _ = process.WaitForExit(5000);
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
            {
                // 列挙後に終了したプロセスは無視する。開けない場合は stopped が空になり呼び出し側が失敗として返す。
            }
            finally
            {
                process.Dispose();
            }
        }

        return stopped;
    }

    private static bool HasReplacement(int sessionId, string dwmPath, IReadOnlySet<int> stopped)
    {
        foreach (var process in Process.GetProcessesByName("dwm"))
        {
            try
            {
                if (!stopped.Contains(process.Id) && process.SessionId == sessionId && IsExpectedImage(process, dwmPath))
                {
                    return true;
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
            {
                // 起動直後または終了競合。タイムアウトまで再列挙する。
            }
            finally
            {
                process.Dispose();
            }
        }

        return false;
    }

    /// <summary>
    /// dwm.exe は別ユーザー (Window Manager\DWM-n) のプロセスで、<see cref="Process.MainModule"/> が要る PROCESS_VM_READ は
    /// 昇格済みでも拒否され得る。PROCESS_QUERY_LIMITED_INFORMATION だけで開いて画像パスを取得する。
    /// </summary>
    private static bool IsExpectedImage(Process process, string dwmPath)
    {
        using var handle = OpenProcess(ProcessQueryLimitedInformation, false, (uint)process.Id);
        if (handle.IsInvalid)
        {
            return false;
        }

        var buffer = new StringBuilder(1024);
        var size = (uint)buffer.Capacity;
        if (!QueryFullProcessImageNameW(handle, 0, buffer, ref size) || size == 0)
        {
            return false;
        }

        return Path.GetFullPath(buffer.ToString(0, (int)size)).Equals(dwmPath, StringComparison.OrdinalIgnoreCase);
    }

    private const uint ProcessQueryLimitedInformation = 0x1000;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint desiredAccess, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, uint processId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageNameW(SafeProcessHandle process, uint flags, StringBuilder exeName, ref uint size);
}
