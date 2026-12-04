using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using PROChineseOverlay.Core;

namespace PROChineseOverlay;

public partial class ControlWindow : Window
{
    private readonly OverlayWindow _overlayWindow = new();
    private readonly TranslationEngine _engine = new();
    private readonly ScreenOcrService _ocrService = new();
    private readonly DispatcherTimer _scanTimer = new();
    private readonly DispatcherTimer _syncTimer = new();
    private readonly DispatcherTimer _hotkeyTimer = new();
    private readonly string _dictionaryDir;

    private bool _isEnabled = true;
    private bool _isBusy;
    private bool _forceNextRefresh;
    private double _upscaleFactor = 0; // 0 = 自动（小窗 2.5x，中窗 2.0x，大窗 1.5x）
    private IntPtr _gameHwnd = IntPtr.Zero;
    private NativeMethods.RECT _lastClientRect;

    // 游戏内左键拖拽状态（拖动精灵信息窗/背包等内部弹窗时隐藏旧标签，松手瞬间重绘）
    private bool _lButtonDownInGame;
    private bool _isInGameDragging;
    private NativeMethods.POINT _dragStartPos;

    private bool _f8Down;
    private bool _f9Down;
    private bool _f10Down;

    public ControlWindow()
    {
        InitializeComponent();

        _dictionaryDir = Path.Combine(AppContext.BaseDirectory, "Dictionaries");
        ReloadDictionaries();

        _scanTimer.Interval = TimeSpan.FromMilliseconds(100);
        _scanTimer.Tick += ScanTimer_Tick;

        // 独立 60Hz 窗口位置同步定时器：不受 OCR 耗时阻塞，拖动游戏窗口时浮层零延迟紧贴跟随
        _syncTimer.Interval = TimeSpan.FromMilliseconds(16);
        _syncTimer.Tick += SyncTimer_Tick;
        _syncTimer.Start();

        Loaded += async (_, _) =>
        {
            StatusText.Text = "正在初始化 RapidOCR (PP-OCRv4) 离线模型...";
            await Task.Run(() => _ocrService.WarmupAsync());
            UpdatePerfText();
            _scanTimer.Start();
        };

        _hotkeyTimer.Interval = TimeSpan.FromMilliseconds(80);
        _hotkeyTimer.Tick += HotkeyTimer_Tick;
        _hotkeyTimer.Start();

        Closed += (_, _) =>
        {
            _scanTimer.Stop();
            _syncTimer.Stop();
            _hotkeyTimer.Stop();
            _ocrService.Dispose();
            _overlayWindow.Close();
        };
    }

    private void ReloadDictionaries()
    {
        _engine.Reload(_dictionaryDir);
        _ocrService.InvalidateFrameCache();
        _forceNextRefresh = true;
        UpdatePerfText();
    }

    private void UpdatePerfText()
    {
        var stats = _engine.Stats;
        PerfText.Text = $"词典 {stats.Total} 条 (菜单{stats.Menus}/精灵{stats.Pokemon}/技能{stats.Moves}/道具{stats.Items}) | {_ocrService.ActiveEngineDisplayName}";
    }

    private void SyncTimer_Tick(object? sender, EventArgs e)
    {
        if (!_isEnabled || _gameHwnd == IntPtr.Zero)
            return;

        if (!NativeMethods.TryGetClientScreenRect(_gameHwnd, out var rect))
        {
            HideOverlay();
            return;
        }

        if (OnlyWhenFocusedCheck.IsChecked == true)
        {
            var fg = NativeMethods.GetForegroundWindow();
            var ctrlHwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            if (fg != _gameHwnd && fg != ctrlHwnd)
            {
                HideOverlay();
                return;
            }
        }

        bool moved = rect.Left != _lastClientRect.Left || rect.Top != _lastClientRect.Top;
        bool resized = rect.Width != _lastClientRect.Width || rect.Height != _lastClientRect.Height;

        if (moved || resized)
        {
            _lastClientRect = rect;
            if (_overlayWindow.IsVisible)
            {
                _overlayWindow.SyncBounds(rect);
                if (resized)
                {
                    // 窗口大小改变时，清空旧比例标签并立即重新识别
                    _overlayWindow.ClearLabels();
                    _ocrService.InvalidateFrameCache();
                    _forceNextRefresh = true;
                }
            }
        }

        // 检测游戏内部窗口拖拽（仅当光标在游戏客户区内按住左键且移动超过 8px 时触发）
        bool lDown = (NativeMethods.GetAsyncKeyState(NativeMethods.VK_LBUTTON) & 0x8000) != 0;
        if (lDown)
        {
            if (NativeMethods.GetCursorPos(out var pt))
            {
                bool insideGame =
                    pt.X >= rect.Left && pt.X <= rect.Right &&
                    pt.Y >= rect.Top && pt.Y <= rect.Bottom;

                if (!_lButtonDownInGame)
                {
                    if (insideGame)
                    {
                        _lButtonDownInGame = true;
                        _dragStartPos = pt;
                    }
                }
                else if (!_isInGameDragging)
                {
                    int dx = Math.Abs(pt.X - _dragStartPos.X);
                    int dy = Math.Abs(pt.Y - _dragStartPos.Y);
                    if (dx >= 8 || dy >= 8)
                    {
                        _isInGameDragging = true;
                        _overlayWindow.ClearLabels();
                    }
                }
            }
        }
        else if (_lButtonDownInGame)
        {
            _lButtonDownInGame = false;
            if (_isInGameDragging)
            {
                _isInGameDragging = false;
                // 松开左键瞬间立即强制刷新，在新位置贴出中文
                _ocrService.InvalidateFrameCache();
                _forceNextRefresh = true;
            }
        }
    }

    private async void ScanTimer_Tick(object? sender, EventArgs e)
    {
        if (_isBusy || _isInGameDragging) return;

        if (!_isEnabled)
        {
            HideOverlay();
            return;
        }

        _isBusy = true;
        try
        {
            if (_gameHwnd == IntPtr.Zero || !NativeMethods.IsWindow(_gameHwnd))
            {
                _gameHwnd = NativeMethods.FindGameWindow();
            }

            if (_gameHwnd == IntPtr.Zero)
            {
                StatusDot.Fill = new SolidColorBrush(Color.FromRgb(245, 158, 11));
                StatusText.Text = "等待 PROClient.exe 启动...";
                HideOverlay();
                return;
            }

            if (!NativeMethods.TryGetClientScreenRect(_gameHwnd, out var clientRect))
            {
                StatusDot.Fill = new SolidColorBrush(Color.FromRgb(245, 158, 11));
                StatusText.Text = "已找到 PROClient（窗口已最小化）";
                HideOverlay();
                return;
            }

            // 如果勾选了“仅游戏在前台时显示”，当用户切去浏览器/桌面时自动隐藏浮层
            if (OnlyWhenFocusedCheck.IsChecked == true)
            {
                var fg = NativeMethods.GetForegroundWindow();
                var ctrlHwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
                if (fg != _gameHwnd && fg != ctrlHwnd)
                {
                    HideOverlay();
                    StatusDot.Fill = new SolidColorBrush(Color.FromRgb(148, 163, 184));
                    StatusText.Text = "已附着 PROClient（后台待机中）";
                    return;
                }
            }

            if (!_overlayWindow.IsVisible)
            {
                _overlayWindow.Show();
            }
            _overlayWindow.SyncBounds(clientRect);

            bool force = _forceNextRefresh;
            _forceNextRefresh = false;

            var result = await Task.Run(() =>
                _ocrService.CaptureAndTranslateAsync(_gameHwnd, clientRect, _engine, _upscaleFactor, force));

            StatusDot.Fill = new SolidColorBrush(Color.FromRgb(34, 197, 94));

            if (!result.SkippedUnchanged && !_isInGameDragging)
            {
                _overlayWindow.RenderItems(result.Items);
                StatusText.Text = $"已附着 PROClient | 命中 {result.Items.Count} 处 | 耗时 {result.ElapsedMs} ms";
            }
        }
        catch (Exception ex)
        {
            StatusDot.Fill = Brushes.OrangeRed;
            StatusText.Text = $"识别异常: {ex.Message}";
        }
        finally
        {
            _isBusy = false;
        }
    }

    private void HotkeyTimer_Tick(object? sender, EventArgs e)
    {
        CheckHotkey(NativeMethods.VK_F8, ref _f8Down, ToggleEnabled);
        CheckHotkey(NativeMethods.VK_F9, ref _f9Down, ReloadDictionaries);
        CheckHotkey(NativeMethods.VK_F10, ref _f10Down, () =>
        {
            _ocrService.InvalidateFrameCache();
            _forceNextRefresh = true;
        });
    }

    private static void CheckHotkey(int vk, ref bool wasDown, Action onPress)
    {
        bool isDown = (NativeMethods.GetAsyncKeyState(vk) & 0x8000) != 0;
        if (isDown && !wasDown)
        {
            wasDown = true;
            onPress();
        }
        else if (!isDown)
        {
            wasDown = false;
        }
    }

    private void ToggleEnabled()
    {
        _isEnabled = !_isEnabled;
        if (_isEnabled)
        {
            ToggleButton.Content = "⏸ 暂停 (F8)";
            ToggleButton.Background = new SolidColorBrush(Color.FromRgb(37, 99, 235));
            _ocrService.InvalidateFrameCache();
            _forceNextRefresh = true;
        }
        else
        {
            ToggleButton.Content = "▶ 继续 (F8)";
            ToggleButton.Background = new SolidColorBrush(Color.FromRgb(22, 163, 74));
            HideOverlay();
            StatusDot.Fill = new SolidColorBrush(Color.FromRgb(148, 163, 184));
            StatusText.Text = "已暂停汉化（按 F8 恢复）";
        }
    }

    private void HideOverlay()
    {
        if (_overlayWindow.IsVisible)
        {
            _overlayWindow.ClearLabels();
            _overlayWindow.Hide();
        }
    }

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed)
        {
            DragMove();
        }
    }

    private void ToggleButton_Click(object sender, RoutedEventArgs e) => ToggleEnabled();

    private void ReloadButton_Click(object sender, RoutedEventArgs e) => ReloadDictionaries();

    private void RefreshButton_Click(object sender, RoutedEventArgs e)
    {
        _ocrService.InvalidateFrameCache();
        _forceNextRefresh = true;
    }

    private void IntervalBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (IntervalBox.SelectedItem is ComboBoxItem item &&
            item.Tag is string tag &&
            int.TryParse(tag, out int ms))
        {
            _scanTimer.Interval = TimeSpan.FromMilliseconds(ms);
        }
    }

    private async void EngineBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (EngineBox.SelectedItem is ComboBoxItem item && item.Tag is string tag)
        {
            _ocrService.Backend = tag == "winrt" ? OcrBackend.WindowsWinRt : OcrBackend.RapidOcrV4;
            _ocrService.InvalidateFrameCache();
            _forceNextRefresh = true;
            if (_ocrService.Backend == OcrBackend.RapidOcrV4)
            {
                StatusText.Text = "正在切换到 RapidOCR (PP-OCRv4)...";
                await Task.Run(() => _ocrService.WarmupAsync());
            }
            UpdatePerfText();
        }
    }

    private void OpenDictButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(_dictionaryDir);
            Process.Start(new ProcessStartInfo
            {
                FileName = _dictionaryDir,
                UseShellExecute = true
            });
        }
        catch
        {
            // 忽略
        }
    }

    private void ExitButton_Click(object sender, RoutedEventArgs e) => Close();

    private void CollapseButton_Click(object sender, RoutedEventArgs e)
    {
        if (BodyPanel.Visibility == Visibility.Visible)
        {
            BodyPanel.Visibility = Visibility.Collapsed;
            CollapseButton.Content = "▢";
        }
        else
        {
            BodyPanel.Visibility = Visibility.Visible;
            CollapseButton.Content = "—";
        }
    }

    private void FontScaleBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (FontScaleBox.SelectedItem is ComboBoxItem item &&
            item.Tag is string tag &&
            double.TryParse(tag, CultureInfo.InvariantCulture, out double scale))
        {
            _overlayWindow.FontScale = scale;
            _ocrService.InvalidateFrameCache();
            _forceNextRefresh = true;
        }
    }

    private void AdaptiveColorCheck_Changed(object sender, RoutedEventArgs e)
    {
        _overlayWindow.UseAdaptiveColor = AdaptiveColorCheck.IsChecked == true;
        _ocrService.InvalidateFrameCache();
        _forceNextRefresh = true;
    }
}
