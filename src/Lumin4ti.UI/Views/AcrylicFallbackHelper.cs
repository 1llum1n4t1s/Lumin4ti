using System;
using System.Linq;
using System.Runtime.InteropServices;
using Avalonia.Controls;
using Microsoft.Win32;

namespace Lumin4ti.UI.Views;

/// <summary>
/// アクリルが効かない環境 (透過効果 OFF・リモートデスクトップ・非対応) では、ExperimentalAcrylicBorder の代わりに
/// テーマの窓の地色を不透明で表示する。Windows は透過効果 OFF でも AcrylicBlur を適用済みと報告するため、
/// OS 側の状態も見る。
/// </summary>
internal static class AcrylicFallbackHelper
{
    private const string FallbackBorderName = "AcrylicOpaqueFallback";
    private const int SmRemoteSession = 0x1000;

    /// <summary>開いた時・透過レベルの変化・再アクティブ化 (設定で透過を切り替えて戻った場合) で判定する。</summary>
    public static void Attach(Window window)
    {
        window.Opened += (_, _) => Apply(window);
        window.Activated += (_, _) => Apply(window);
        window.PropertyChanged += (_, e) =>
        {
            if (e.Property == TopLevel.ActualTransparencyLevelProperty)
            {
                Apply(window);
            }
        };
    }

    private static void Apply(Window window)
    {
        if (window.Content is not Panel rootPanel ||
            rootPanel.Children.OfType<ExperimentalAcrylicBorder>().FirstOrDefault() is not { } acrylic)
        {
            return;
        }

        var useFallback = ShouldUseOpaqueBackground(window);
        var fallback = rootPanel.Children.OfType<Border>().FirstOrDefault(b => b.Name == FallbackBorderName);
        if (fallback is null)
        {
            if (!useFallback)
            {
                return;
            }

            fallback = new Border { Name = FallbackBorderName, IsHitTestVisible = false };
            fallback.Bind(Border.BackgroundProperty, window.GetResourceObservable("Brush.Window"));
            rootPanel.Children.Insert(rootPanel.Children.IndexOf(acrylic), fallback);
        }

        acrylic.IsVisible = !useFallback;
        fallback.IsVisible = useFallback;
    }

    private static bool ShouldUseOpaqueBackground(Window window) =>
        window.ActualTransparencyLevel != WindowTransparencyLevel.AcrylicBlur ||
        (OperatingSystem.IsWindows() && (GetSystemMetrics(SmRemoteSession) != 0 || !IsTransparencyEnabled()));

    private static bool IsTransparencyEnabled()
    {
        if (!OperatingSystem.IsWindows())
        {
            return true;
        }

        try
        {
            var value = Registry.GetValue(
                @"HKEY_CURRENT_USER\SOFTWARE\Microsoft\Windows\CurrentVersion\Themes\Personalize",
                "EnableTransparency",
                1);
            // 値が無い・想定外の型なら透過有効とみなす。
            return value is not int enabled || enabled != 0;
        }
        catch (Exception)
        {
            return true;
        }
    }

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);
}
