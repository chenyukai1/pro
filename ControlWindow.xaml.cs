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
    private readonly DispatcherTimer _copiedHintTimer = new();
    private readonly string _dictionaryDir;
    private readonly AppSettings _settings;

    private bool _isInitializing = true;
    private bool _isEnabled = true;
    private bool _isBusy;
    private bool _forceNextRefresh;
    private double _upscaleFactor = 0;
    private IntPtr _gameHwnd = IntPtr.Zero;
    private NativeMethods.RECT _lastClientRect;

    // 游戏内左键拖拽状态（拖动精灵信息窗/背包等内部弹窗时隐藏旧标签，松手瞬间重绘）
    private bool _lButtonDownInGame;
    private bool _isInGameDragging;
    private NativeMethods.POINT _dragStartPos;

    private bool _f8Down;
    private bool _f9Down;
    private bool _f10Down;
    private bool _f11Down;

    public ControlWindow()
    {
        InitializeComponent();

        _settings = AppSettings.Load();
        ApplyLoadedSettings();
        _isInitializing = false;

        _dictionaryDir = Path.Combine(AppContext.BaseDirectory, "Dictionaries");
        ReloadDictionaries();

        _scanTimer.Interval = TimeSpan.FromMilliseconds(_settings.IntervalMs);
        _scanTimer.Tick += ScanTimer_Tick;

        // 独立 60Hz 窗口位置同步定时器：不受 OCR 耗时阻塞，拖动游戏窗口时浮层零延迟紧贴跟随
        _syncTimer.Interval = TimeSpan.FromMilliseconds(16);
        _syncTimer.Tick += SyncTimer_Tick;
        _syncTimer.Start();

        _copiedHintTimer.Interval = TimeSpan.FromSeconds(1.8);
        _copiedHintTimer.Tick += (_, _) =>
        {
            _copiedHintTimer.Stop();
            CopiedHintText.Visibility = Visibility.Collapsed;
        };

        Loaded += async (_, _) =>
        {
            if (_ocrService.Backend == OcrBackend.RapidOcrV4)
            {
                StatusText.Text = "正在初始化 RapidOCR (EN-v4) 离线模型...";
                await Task.Run(() => _ocrService.WarmupAsync());
            }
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
            _copiedHintTimer.Stop();
            _settings.Save();
            _ocrService.Dispose();
            _overlayWindow.Close();
        };
    }

    private void ApplyLoadedSettings()
    {
        _overlayWindow.FontScale = _settings.FontScale;
        _overlayWindow.UseAdaptiveColor = _settings.UseAdaptiveColor;
        FontScaleSlider.Value = _settings.FontScale;
        FontScaleLabel.Text = $"{_settings.FontScale:0.0}x";

        AdaptiveColorCheck.IsChecked = _settings.UseAdaptiveColor;
        OnlyWhenFocusedCheck.IsChecked = _settings.OnlyWhenFocused;

        _ocrService.Backend = string.Equals(_settings.Engine, "winrt", StringComparison.OrdinalIgnoreCase)
            ? OcrBackend.WindowsWinRt
            : OcrBackend.RapidOcrV4;
        EngineBox.SelectedIndex = _ocrService.Backend == OcrBackend.WindowsWinRt ? 1 : 0;

        for (int i = 0; i < IntervalBox.Items.Count; i++)
        {
            if (IntervalBox.Items[i] is ComboBoxItem item &&
                item.Tag is string tag &&
                int.TryParse(tag, out int ms) &&
                ms == _settings.IntervalMs)
            {
                IntervalBox.SelectedIndex = i;
                break;
            }
        }
    }

    private void ReloadDictionaries()
    {
        _engine.Reload(_dictionaryDir);
        _ocrService.InvalidateFrameCache();
        _forceNextRefresh = true;
        UpdatePerfText();
        RefreshSearchResults();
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
        CheckHotkey(NativeMethods.VK_F11, ref _f11Down, ActivateAndFocusSearch);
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

    private void ActivateAndFocusSearch()
    {
        if (BodyPanel.Visibility != Visibility.Visible)
        {
            BodyPanel.Visibility = Visibility.Visible;
            CollapseButton.Content = "—";
        }
        Activate();
        SearchBox.Focus();
        SearchBox.SelectAll();
    }

    private void RefreshSearchResults()
    {
        var query = SearchBox.Text;
        SearchPlaceholder.Visibility = string.IsNullOrEmpty(query) ? Visibility.Visible : Visibility.Collapsed;

        if (string.IsNullOrWhiteSpace(query))
        {
            SearchResultsList.ItemsSource = null;
            SearchResultsList.Visibility = Visibility.Collapsed;
            return;
        }

        var hits = _engine.SearchChinese(query, 20);
        SearchResultsList.ItemsSource = hits;
        SearchResultsList.Visibility = hits.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (hits.Count > 0)
        {
            SearchResultsList.SelectedIndex = 0;
        }
    }

    private void CopyHitToClipboard(SearchHit hit)
    {
        try
        {
            Clipboard.SetText(hit.English);
            CopiedHintText.Text = $"✓ 已复制: {hit.English}";
            CopiedHintText.Visibility = Visibility.Visible;
            _copiedHintTimer.Stop();
            _copiedHintTimer.Start();
        }
        catch
        {
            // 忽略剪贴板被其他程序短暂锁定的情况
        }
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        RefreshSearchResults();
    }

    private void SearchBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            if (SearchResultsList.SelectedItem is SearchHit selected)
            {
                CopyHitToClipboard(selected);
                e.Handled = true;
            }
            else if (SearchResultsList.Items.Count > 0 && SearchResultsList.Items[0] is SearchHit first)
            {
                CopyHitToClipboard(first);
                e.Handled = true;
            }
        }
        else if (e.Key == Key.Down && SearchResultsList.Items.Count > 0)
        {
            SearchResultsList.Focus();
            SearchResultsList.SelectedIndex = Math.Min(SearchResultsList.SelectedIndex + 1, SearchResultsList.Items.Count - 1);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            SearchBox.Clear();
            e.Handled = true;
        }
    }

    private void SearchResultsList_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (SearchResultsList.SelectedItem is SearchHit hit)
        {
            CopyHitToClipboard(hit);
        }
    }

    private void SearchResultsList_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && SearchResultsList.SelectedItem is SearchHit hit)
        {
            CopyHitToClipboard(hit);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            SearchBox.Focus();
            e.Handled = true;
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
        if (_isInitializing) return;
        if (IntervalBox.SelectedItem is ComboBoxItem item &&
            item.Tag is string tag &&
            int.TryParse(tag, out int ms))
        {
            _scanTimer.Interval = TimeSpan.FromMilliseconds(ms);
            _settings.IntervalMs = ms;
            _settings.Save();
        }
    }

    private async void EngineBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing) return;
        if (EngineBox.SelectedItem is ComboBoxItem item && item.Tag is string tag)
        {
            _ocrService.Backend = tag == "winrt" ? OcrBackend.WindowsWinRt : OcrBackend.RapidOcrV4;
            _settings.Engine = tag;
            _settings.Save();
            _ocrService.InvalidateFrameCache();
            _forceNextRefresh = true;
            if (_ocrService.Backend == OcrBackend.RapidOcrV4)
            {
                StatusText.Text = "正在切换到 RapidOCR (EN-v4)...";
                await Task.Run(() => _ocrService.WarmupAsync());
            }
            UpdatePerfText();
        }
    }

    private void FontScaleSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isInitializing) return;
        double scale = Math.Round(e.NewValue, 1);
        FontScaleLabel.Text = $"{scale:0.0}x";
        _overlayWindow.FontScale = scale;
        // 立即基于最近一次 OCR 缓存结果重绘（0ms，不等待下次 OCR）
        _overlayWindow.RerenderLast();
        _settings.FontScale = scale;
        _settings.Save();
    }

    private void AdaptiveColorCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        bool useAdaptive = AdaptiveColorCheck.IsChecked == true;
        _overlayWindow.UseAdaptiveColor = useAdaptive;
        _overlayWindow.RerenderLast();
        _settings.UseAdaptiveColor = useAdaptive;
        _settings.Save();
    }

    private void OnlyWhenFocusedCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        _settings.OnlyWhenFocused = OnlyWhenFocusedCheck.IsChecked == true;
        _settings.Save();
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
}
