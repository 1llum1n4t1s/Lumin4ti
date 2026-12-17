using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.LogicalTree;
using Avalonia.Media;

namespace Lumin4ti.UI.Views;

/// <summary>ダイアログの本文と操作領域を共通の枠で囲む。背景のアクリルは各窓の XAML がメイン画面と同じ形で持つ。</summary>
public partial class DialogChrome : UserControl
{
    public DialogChrome() => InitializeComponent();

    /// <summary>
    /// ダイアログの <c>InitializeComponent</c> 直後に呼ぶ。窓の直下は Panel で、その中の Grid <c>DialogBody</c> の
    /// 1 行に操作領域 <c>DialogActions</c> がある構造を、本文と操作領域に分けて枠へ移し替える。
    /// </summary>
    internal static void Attach(Window window)
    {
        AcrylicFallbackHelper.Attach(window);

        var body = window.FindControl<Grid>("DialogBody")!;
        var actions = window.FindControl<Panel>("DialogActions")!;
        var root = (Panel)window.Content!;
        var actionRow = Grid.GetRow(actions);
        body.Children.Remove(actions);
        body.RowDefinitions.RemoveAt(actionRow);
        root.Children.Remove(body);
        actions.ClearValue(Grid.RowProperty);
        foreach (var button in actions.GetLogicalDescendants().OfType<Button>())
        {
            button.Classes.Add("dialogAction");
        }

        var chrome = new DialogChrome();
        chrome.BodyHost.Content = body;
        chrome.ActionHost.Content = actions;
        chrome.Caption.Bind(TextBlock.TextProperty, window.GetObservable(Window.TitleProperty));
        chrome.CloseButton.Click += (_, _) => window.Close();
        chrome.TitleBar.PointerPressed += (_, e) =>
        {
            if (e.GetCurrentPoint(window).Properties.IsLeftButtonPressed)
            {
                window.BeginMoveDrag(e);
            }
        };
        var surface = chrome.Surface;
        surface.SizeChanged += (_, _) => surface.Clip = new RectangleGeometry(new Rect(surface.Bounds.Size), 14, 14);
        window.WindowDecorations = WindowDecorations.BorderOnly;
        window.ExtendClientAreaToDecorationsHint = true;
        window.ExtendClientAreaTitleBarHeightHint = 32;
        root.Children.Add(chrome);
    }
}
