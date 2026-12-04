using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using PROChineseOverlay.Core;

namespace PROChineseOverlay;

public partial class OverlayWindow : Window
{
    private static readonly FontFamily ChineseFont = new("Microsoft YaHei UI, Microsoft YaHei, SimHei");

    public OverlayWindow()
    {
        InitializeComponent();
        SourceInitialized += OnSourceInitialized;
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        NativeMethods.MakeWindowClickThrough(hwnd);
    }

    /// <summary>
    /// 按游戏窗口客户区的物理像素位置同步浮层窗口位置与大小（自动适配 Per-Monitor DPI）。
    /// </summary>
    public void SyncBounds(NativeMethods.RECT clientScreenRect)
    {
        var dpi = VisualTreeHelper.GetDpi(this);
        double scaleX = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
        double scaleY = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0;

        Left = clientScreenRect.Left / scaleX;
        Top = clientScreenRect.Top / scaleY;
        Width = clientScreenRect.Width / scaleX;
        Height = clientScreenRect.Height / scaleY;
    }

    /// <summary>
    /// 在浮层画布上原位绘制与原游戏底色、文字颜色及字号 1:1 融合的中文标签。
    /// </summary>
    public void RenderItems(IReadOnlyList<OverlayLabelItem> items)
    {
        OverlayCanvas.Children.Clear();
        if (items.Count == 0) return;

        var dpi = VisualTreeHelper.GetDpi(this);
        double scaleX = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
        double scaleY = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0;

        foreach (var item in items)
        {
            double dipX = item.X / scaleX;
            double dipY = item.Y / scaleY;
            double dipW = item.Width / scaleX;
            double dipH = item.Height / scaleY;

            // 扣除切块上下留边后按真实英文高度 1:1 匹配中文字号，避免撑大或遮挡上下行
            double realTextHeight = Math.Max(8.5, dipH - 4.5);
            double fontSize = Math.Clamp(realTextHeight * 0.88, 9.0, 22.0);

            var bgBrush = new SolidColorBrush(Color.FromArgb(246, item.BgR, item.BgG, item.BgB));
            bgBrush.Freeze();

            var fgBrush = new SolidColorBrush(Color.FromRgb(item.FgR, item.FgG, item.FgB));
            fgBrush.Freeze();

            var textBlock = new TextBlock
            {
                Text = item.TranslatedText,
                Foreground = fgBrush,
                FontFamily = ChineseFont,
                FontSize = fontSize,
                FontWeight = FontWeights.Normal,
                TextAlignment = TextAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
                LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
                LineHeight = Math.Max(fontSize + 1.5, dipH - 1.0),
                IsHitTestVisible = false
            };
            TextOptions.SetTextFormattingMode(textBlock, TextFormattingMode.Display);

            var border = new Border
            {
                Background = bgBrush,
                BorderThickness = new Thickness(0),
                CornerRadius = new CornerRadius(2),
                Padding = new Thickness(2, 0, 2, 0),
                MinWidth = Math.Max(dipW, 14),
                Height = Math.Max(dipH, fontSize + 2.0),
                Child = textBlock,
                IsHitTestVisible = false
            };

            Canvas.SetLeft(border, Math.Max(0, dipX));
            Canvas.SetTop(border, Math.Max(0, dipY));
            OverlayCanvas.Children.Add(border);
        }
    }

    public void ClearLabels()
    {
        OverlayCanvas.Children.Clear();
    }
}
