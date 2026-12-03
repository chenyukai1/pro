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
    private static readonly SolidColorBrush LabelBackground = new(Color.FromArgb(222, 16, 22, 34));
    private static readonly SolidColorBrush LabelBorder = new(Color.FromArgb(140, 88, 166, 255));
    private static readonly SolidColorBrush LabelForeground = new(Color.FromRgb(245, 248, 255));
    private static readonly FontFamily ChineseFont = new("Microsoft YaHei UI, Microsoft YaHei, SimHei");

    static OverlayWindow()
    {
        LabelBackground.Freeze();
        LabelBorder.Freeze();
        LabelForeground.Freeze();
    }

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
    /// 在浮层画布上原位绘制命中的中文翻译标签。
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

            // 根据原英文高度自适应中文字号（限定在 11~24 之间保持清晰）
            double fontSize = Math.Clamp(dipH * 0.78, 11.0, 24.0);

            var textBlock = new TextBlock
            {
                Text = item.TranslatedText,
                Foreground = LabelForeground,
                FontFamily = ChineseFont,
                FontSize = fontSize,
                FontWeight = FontWeights.SemiBold,
                TextAlignment = TextAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                IsHitTestVisible = false
            };

            var border = new Border
            {
                Background = LabelBackground,
                BorderBrush = LabelBorder,
                BorderThickness = new Thickness(0.8),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(5, 1, 5, 1),
                MinWidth = Math.Max(dipW + 4, 24),
                MinHeight = Math.Max(dipH + 2, 16),
                Child = textBlock,
                IsHitTestVisible = false
            };

            Canvas.SetLeft(border, Math.Max(0, dipX - 2));
            Canvas.SetTop(border, Math.Max(0, dipY - 1));
            OverlayCanvas.Children.Add(border);
        }
    }

    public void ClearLabels()
    {
        OverlayCanvas.Children.Clear();
    }
}
