using System.Runtime.InteropServices;

namespace Lumin4ti.Core.Services.Windows;

/// <summary>タスクスケジューラー COM の HRESULT 由来の例外を判定する。</summary>
/// <remarks>
/// dynamic 経由の COM 呼び出しは HRESULT を Marshal.GetExceptionForHR の対応で変換するため、
/// 0x80070002 は FileNotFoundException、0x80070003 は DirectoryNotFoundException として届く。
/// </remarks>
internal static class TaskSchedulerComErrors
{
    private const int FileNotFound = unchecked((int)0x80070002);
    private const int PathNotFound = unchecked((int)0x80070003);

    /// <summary>フォルダー・タスクが存在しないことを示す例外だけを true とする。</summary>
    internal static bool IsMissing(Exception ex) =>
        ex is COMException or FileNotFoundException or DirectoryNotFoundException
        && ex.HResult is FileNotFound or PathNotFound;

    /// <summary>COM の失敗 HRESULT が変換されうる例外型 (読めない・操作できない) を true とする。</summary>
    internal static bool IsComFailure(Exception ex) =>
        ex is COMException or UnauthorizedAccessException or IOException;
}
