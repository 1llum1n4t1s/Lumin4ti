namespace Lumin4ti.Core.Interfaces;

/// <summary>
/// カタログ内の既存トグルを束ねて 1 回で適用する Action が実装する。
/// UI は実行後に <see cref="BundledItemIds"/> の項目の状態を読み直し、カードの表示を実状態へ揃える。
/// </summary>
public interface IMaintenanceBundle
{
    /// <summary>束ねているトグルの Id (カタログ内の同じ項目)。</summary>
    IReadOnlyList<string> BundledItemIds { get; }
}
