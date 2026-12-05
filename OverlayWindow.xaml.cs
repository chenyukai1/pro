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
    private static readonly FontFamily ChineseFont = new("Microsoft YaHei UI, Microsoft YaHei, SimHei, SimSun");

    public bool UseAdaptiveColor { get; set; } = true;
    public double FontScale { get; set; } = 1.0;

    private IReadOnlyList<OverlayLabelItem> _lastItems = Array.Empty<OverlayLabelItem>();

    private static readonly SolidColorBrush FallbackBgBrush = new(Color.FromArgb(228, 16, 22, 34));
    private static readonly SolidColorBrush FallbackFgBrush = new(Color.FromRgb(245, 248, 255));
    private static readonly SolidColorBrush FallbackBorderBrush = new(Color.FromArgb(130, 88, 166, 255));

    static OverlayWindow()
    {
        FallbackBgBrush.Freeze();
        FallbackFgBrush.Freeze();
        FallbackBorderBrush.Freeze();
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
    /// 立即基于最近一次 OCR 缓存结果重新绘制（拖动字号滑块或切换配色时 0ms 生效，不等待下次 OCR）。
    /// </summary>
    public void RerenderLast()
    {
        if (_lastItems.Count > 0)
        {
            RenderItems(_lastItems);
        }
    }

    /// <summary>
    /// 在浮层画布上原位绘制与原游戏底色、文字颜色及字号 1:1 融合的中文标签。
    /// </summary>
    public void RenderItems(IReadOnlyList<OverlayLabelItem> items)
    {
        _lastItems = items;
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

            // 先按 DPI 换算真实英文高度，再应用用户调节的 FontScale（范围 8~48）
            double baseSize = Math.Max(8.5, dipH - 4.5) * 0.88;
            double fontSize = Math.Clamp(baseSize * FontScale, 8.0, 48.0);

            SolidColorBrush bgBrush;
            SolidColorBrush fgBrush;
            Thickness borderThick;
            Brush? borderBrush;

            if (UseAdaptiveColor)
            {
                bgBrush = new SolidColorBrush(Color.FromArgb(246, item.BgR, item.BgG, item.BgB));
                bgBrush.Freeze();
                fgBrush = new SolidColorBrush(Color.FromRgb(item.FgR, item.FgG, item.FgB));
                fgBrush.Freeze();
                borderThick = new Thickness(0);
                borderBrush = null;
            }
            else
            {
                bgBrush = FallbackBgBrush;
                fgBrush = FallbackFgBrush;
                borderThick = new Thickness(0.8);
                borderBrush = FallbackBorderBrush;
            }

            var textBlock = new TextBlock
            {
                Text = item.TranslatedText,
                Foreground = fgBrush,
                FontFamily = ChineseFont,
                FontSize = fontSize,
                FontWeight = FontWeights.Normal,
                TextAlignment = TextAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
                IsHitTestVisible = false
            };
            TextOptions.SetTextFormattingMode(textBlock, TextFormattingMode.Display);

            // 使用 Viewbox (DownOnly) 约束：字号放大超过 OCR 框时只向内缩放，不溢出覆盖相邻元素
            double boxWidth = Math.Max(dipW + 6.0, 18.0);
            double boxHeight = Math.Max(dipH, Math.Min(fontSize + 4.0, dipH * Math.Max(1.0, FontScale)));

            var viewbox = new Viewbox
            {
                Stretch = Stretch.Uniform,
                StretchDirection = StretchDirection.DownOnly,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
                Child = textBlock,
                IsHitTestVisible = false
            };

            var border = new Border
            {
                Background = bgBrush,
                BorderBrush = borderBrush,
                BorderThickness = borderThick,
                CornerRadius = new CornerRadius(2),
                Padding = new Thickness(3, 0, 3, 0),
                Width = boxWidth,
                Height = boxHeight,
                Child = viewbox,
                IsHitTestVisible = false
            };

            Canvas.SetLeft(border, Math.Max(0, dipX - 2));
            Canvas.SetTop(border, Math.Max(0, dipY));
            OverlayCanvas.Children.Add(border);
        }
    }

    public void ClearLabels()
    {
        OverlayCanvas.Children.Clear();
    }
}
