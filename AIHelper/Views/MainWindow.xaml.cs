// Copyright (C) 2026 chgblog
// SPDX-License-Identifier: GPL-3.0
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AIHelper.Models;
using AIHelper.Services;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace AIHelper.Views
{
    public partial class MainWindow : Window
    {
        private const int WM_GETMINMAXINFO = 0x0024;
        private const uint MONITOR_DEFAULTTONEAREST = 0x00000002;

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT
        {
            public int x;
            public int y;
            public POINT(int x, int y) { this.x = x; this.y = y; }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MINMAXINFO
        {
            public POINT ptReserved;
            public POINT ptMaxSize;
            public POINT ptMaxPosition;
            public POINT ptMinTrackSize;
            public POINT ptMaxTrackSize;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
        private class MONITORINFO
        {
            public int cbSize = Marshal.SizeOf(typeof(MONITORINFO));
            public RECT rcMonitor = new RECT();
            public RECT rcWork = new RECT();
            public int dwFlags = 0;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int left;
            public int top;
            public int right;
            public int bottom;
        }

        [DllImport("user32.dll")]
        private static extern IntPtr MonitorFromWindow(IntPtr handle, uint flags);

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern bool GetMonitorInfo(IntPtr hMonitor, MONITORINFO lpmi);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern IntPtr GetAncestor(IntPtr hwnd, uint gaFlags);

        private const uint GA_ROOT = 2;

        // Max time to wait for a top-level navigation to complete
        private const int NavigationTimeoutMs = 30000;
        // A page is considered settled when no new navigation starts within this window
        // (sites often bounce through a client-side redirect right after loading)
        private const int NavigationQuietMs = 800;
        // How long to watch for a reload triggered by the new chat button. A click that
        // reloads the page starts navigating almost immediately, while a client side
        // (SPA) new chat never navigates at all — so this window is waited out in full
        // on most platforms and is kept short on purpose.
        private const int NewChatObserveMs = 800;

        private AppSettings _settings;
        private readonly PageInjector _pageInjector = new PageInjector();
        private int _panelHotkeyId = -1;
        private int _mainWindowHotkeyId = -1;
        private int _screenshotHotkeyId = -1;
        private readonly Dictionary<int, ActionItem> _hotkeyActionMap = new Dictionary<int, ActionItem>();
        private SelectionToolbarWindow _selectionToolbar;
        private readonly List<ScreenshotOverlayWindow> _screenshotOverlays = new List<ScreenshotOverlayWindow>();
        private ScreenshotOverlayWindow _activeScreenshotOverlay;
        private SettingsWindow _currentSettingsWindow;
        private WebView2 browserWebView;
        private bool _isBrowserMode = false;
        private System.Threading.CancellationTokenSource _simulateBrowsingCts;
        private readonly Random _random = new Random();
        private bool _currentBrowserWebViewUsesProxy;
        private string _currentBrowserProxyServer;
        private UpdateCheckService.UpdateInfo _availableUpdate;
        private System.Windows.Threading.DispatcherTimer _saveWindowSizeTimer;
        private bool _isWindowSizeLoaded = false;

        public bool IsExiting { get; set; } = false;
        public bool IsClosed { get; private set; } = false;

        public MainWindow()
        {
            InitializeComponent();
            LoadAndApplyWindowSize();
            this.SourceInitialized += MainWindow_SourceInitialized;
            this.StateChanged += MainWindow_StateChanged;
            this.SizeChanged += MainWindow_SizeChanged;
            this.Activated += (s, e) => TouchActiveTab();
            this.PreviewMouseDown += (s, e) => TouchActiveTab();
        }

        private void LoadAndApplyWindowSize()
        {
            try
            {
                if (_settings == null)
                {
                    _settings = SettingsService.Instance.Load();
                }

                double width = _settings?.WindowWidth > 0 ? _settings.WindowWidth : 800;
                double height = _settings?.WindowHeight > 0 ? _settings.WindowHeight : 600;

                if (width < this.MinWidth) width = this.MinWidth;
                if (height < this.MinHeight) height = this.MinHeight;

                var maxAllowedWidth = Math.Max(SystemParameters.WorkArea.Width, SystemParameters.VirtualScreenWidth);
                var maxAllowedHeight = Math.Max(SystemParameters.WorkArea.Height, SystemParameters.VirtualScreenHeight);
                if (maxAllowedWidth > 0 && width > maxAllowedWidth) width = maxAllowedWidth;
                if (maxAllowedHeight > 0 && height > maxAllowedHeight) height = maxAllowedHeight;

                this.Width = width;
                this.Height = height;

                _saveWindowSizeTimer = new System.Windows.Threading.DispatcherTimer
                {
                    Interval = TimeSpan.FromMilliseconds(500)
                };
                _saveWindowSizeTimer.Tick += (s, e) =>
                {
                    _saveWindowSizeTimer.Stop();
                    SaveWindowSize();
                };
            }
            catch (Exception ex)
            {
                Logger.LogError("Error in LoadAndApplyWindowSize", ex);
            }
        }

        private async void MainWindow_SourceInitialized(object sender, EventArgs e)
        {
            try
            {
                if (_settings == null)
                {
                    _settings = SettingsService.Instance.Load();
                }

                HotkeyService.Instance.Initialize(this);
                HotkeyService.Instance.HotkeyPressed += HotkeyService_HotkeyPressed;
                RegisterHotkeys();

                _selectionToolbar = new SelectionToolbarWindow();
                _selectionToolbar.ActionRequested += SelectionToolbar_ActionRequested;
                _selectionToolbar.FileActionRequested += SelectionToolbar_FileActionRequested;
                _selectionToolbar.ScreenshotActionRequested += SelectionToolbar_ScreenshotActionRequested;
                _selectionToolbar.ScreenshotSaveRequested += SelectionToolbar_ScreenshotSaveRequested;
                _selectionToolbar.ScreenshotCopied += SelectionToolbar_ScreenshotCopied;
                _selectionToolbar.ScreenshotDismissed += SelectionToolbar_ScreenshotDismissed;
                _selectionToolbar.ScreenshotMosaicModeChanged += SelectionToolbar_ScreenshotMosaicModeChanged;
                _selectionToolbar.ScreenshotMosaicBrushSizeChanged += SelectionToolbar_ScreenshotMosaicBrushSizeChanged;
                _selectionToolbar.ScreenshotMosaicUndoRequested += SelectionToolbar_ScreenshotMosaicUndoRequested;

                TextSelectionService.Instance.TextSelected += TextSelectionService_TextSelected;
                TextSelectionService.Instance.DismissRequested += TextSelectionService_DismissRequested;
                TextSelectionService.Instance.ShouldDismissOnLeftClick = pt =>
                    _selectionToolbar != null && _selectionToolbar.IsToolbarVisible && !_selectionToolbar.IsPointInside(pt);
                TextSelectionService.Instance.IsPointInsideToolbar = pt =>
                    _selectionToolbar != null && _selectionToolbar.IsToolbarVisible && _selectionToolbar.IsPointInside(pt);
                UpdateTextSelectionServiceState();

                // 新版本提示（后台检测完成后可能早于/晚于本窗口创建）
                UpdateCheckService.UpdateAvailable += UpdateCheckService_UpdateAvailable;
                LanguageManager.Instance.LanguageChanged += LanguageManager_LanguageChanged;
                ShowUpdateIndicator(UpdateCheckService.AvailableUpdate);

                var helper = new System.Windows.Interop.WindowInteropHelper(this);
                var source = System.Windows.Interop.HwndSource.FromHwnd(helper.Handle);
                source?.AddHook(WndProc);

                if (_settings?.WindowMaximized == true)
                {
                    this.WindowState = WindowState.Maximized;
                }
                _isWindowSizeLoaded = true;

                LoadPlatforms();
                LoadQuickActions();
                StartTabIdleTimer();

                // Start initializing active AI tab WebView2 immediately in background
                var initTask = InitializeWebViewAsync();

                if (_settings.IsFirstRun)
                {
                    _settings.IsFirstRun = false;
                    SettingsService.Instance.Save(_settings);
                    ShowSettings(2); // 平台设置界面
                }
                else
                {
                    if (_settings.AutoStart)
                    {
                        AutoStartService.SetAutoStart(true);
                    }
                    if (_settings.EnableContextMenu)
                    {
                        FileContextMenuService.SetContextMenuEnabled(true, _settings.Actions);
                    }
                }

                await initTask;
            }
            catch (Exception ex)
            {
                Logger.LogError("Error in MainWindow_SourceInitialized", ex);
            }
        }

        private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == App.WM_SHOWFIRSTINSTANCE)
            {
                Logger.LogInfo("WM_SHOWFIRSTINSTANCE received in MainWindow. Restoring window.");
                Dispatcher.Invoke(() => ShowAndActivate());
                handled = true;
            }
            else if (msg == WM_GETMINMAXINFO)
            {
                WmGetMinMaxInfo(hwnd, lParam);
                handled = true;
            }
            return IntPtr.Zero;
        }

        private static void WmGetMinMaxInfo(IntPtr hwnd, IntPtr lParam)
        {
            var mmi = (MINMAXINFO)Marshal.PtrToStructure(lParam, typeof(MINMAXINFO));
            IntPtr monitor = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
            if (monitor != IntPtr.Zero)
            {
                MONITORINFO monitorInfo = new MONITORINFO();
                GetMonitorInfo(monitor, monitorInfo);
                RECT rcWorkArea = monitorInfo.rcWork;
                RECT rcMonitorArea = monitorInfo.rcMonitor;

                mmi.ptMaxPosition.x = Math.Abs(rcWorkArea.left - rcMonitorArea.left);
                mmi.ptMaxPosition.y = Math.Abs(rcWorkArea.top - rcMonitorArea.top);
                mmi.ptMaxSize.x = Math.Abs(rcWorkArea.right - rcWorkArea.left);
                mmi.ptMaxSize.y = Math.Abs(rcWorkArea.bottom - rcWorkArea.top);
            }
            Marshal.StructureToPtr(mmi, lParam, true);
        }

        private void UpdateTextSelectionServiceState()
        {
            TextSelectionService.Instance.IsEnabled = _settings?.EnableSelectionToolbar ?? false;
            TextSelectionService.Instance.EnableClipboardEnhancement = false;
            TextSelectionService.Instance.AppScopeMode = _settings?.SelectionAppScopeMode ?? 0;
            TextSelectionService.Instance.AppScopeApps = _settings?.SelectionAppScopeApps ?? "";

            if (_settings?.EnableSelectionToolbar == true)
            {
                TextSelectionService.Instance.Install();
            }
            else
            {
                TextSelectionService.Instance.Uninstall();
            }
        }

        private void TextSelectionService_TextSelected(string selectedText, Point screenPos)
        {
            Dispatcher.Invoke(() =>
            {
                try
                {
                    if (IsScreenshotOverlayVisible()) return;
                    int copyMode = _settings?.SelectionToolbarCopyMode ?? 0;
                    bool hasActions = _settings?.Actions != null && _settings.Actions.Count > 0;
                    if (hasActions || copyMode > 0)
                    {
                        int autoHideSeconds = _settings.SelectionToolbarAutoHideSeconds > 0 ? _settings.SelectionToolbarAutoHideSeconds : 3;
                        _selectionToolbar?.ShowAt(selectedText, screenPos, _settings.Actions, autoHideSeconds, copyMode);
                    }
                }
                catch (Exception ex)
                {
                    Logger.LogError("Error in TextSelectionService_TextSelected", ex);
                }
            });
        }

        private void TextSelectionService_DismissRequested()
        {
            Dispatcher.Invoke(() =>
            {
                try
                {
                    if (IsScreenshotOverlayVisible()) return;
                    _selectionToolbar?.HideToolbar();
                }
                catch (Exception ex)
                {
                    Logger.LogError("Error in TextSelectionService_DismissRequested", ex);
                }
            });
        }

        private async void SelectionToolbar_ActionRequested(ActionItem action, string text)
        {
            // async void：这里不兜住异常就会直接冒泡到 Dispatcher
            try
            {
                if (action == null) return;
                if (action.IsBatchImage)
                {
                    // Let the toolbar hide before the file dialog opens
                    _ = Dispatcher.BeginInvoke(new Action(() => OpenBatchImage(action)));
                    return;
                }
                if (RejectWhileBatchRunning()) return;

                ShowAndActivate();
                string prompt = (action.Prompt ?? "{content}").Replace("{content}", text ?? string.Empty);
                var platform = GetPlatformForAction(action);
                await EnsurePlatformAndExecuteAsync(platform, prompt, action.Name);
            }
            catch (Exception ex)
            {
                Logger.LogError($"Error in SelectionToolbar_ActionRequested (action={action?.Name})", ex);
            }
        }

        private void SelectionToolbar_FileActionRequested(ActionItem action, string filePath)
        {
            ExecuteFileAction(action, filePath);
        }

        private async void SelectionToolbar_ScreenshotActionRequested(ActionItem action, BitmapSource screenshot)
        {
            try
            {
                CloseScreenshotOverlayOnly();
                if (action == null || screenshot == null) return;

                if (action.IsBatchImage)
                {
                    _ = Dispatcher.BeginInvoke(new Action(() => OpenBatchImage(action)));
                    return;
                }
                if (RejectWhileBatchRunning()) return;

                ClipboardService.SetImage(screenshot);
                var snapshot = ClipboardSnapshot.FromImage();
                var plan = HotkeyActionPlanner.Build(action.Prompt, snapshot);

                ShowAndActivate();
                var platform = GetPlatformForAction(action);
                await EnsurePlatformAndExecuteAsync(platform, plan.PromptText, action.Name, snapshot);
            }
            catch (Exception ex)
            {
                Logger.LogError($"Error in SelectionToolbar_ScreenshotActionRequested (action={action?.Name})", ex);
            }
        }

        private void SelectionToolbar_ScreenshotSaveRequested(BitmapSource screenshot)
        {
            try
            {
                CloseScreenshotOverlayOnly();
                if (screenshot == null) return;

                var saveDialog = new Microsoft.Win32.SaveFileDialog
                {
                    Title = LanguageManager.Instance["Screenshot_SaveDialogTitle"],
                    Filter = "PNG Image (*.png)|*.png|JPEG Image (*.jpg;*.jpeg)|*.jpg;*.jpeg|BMP Image (*.bmp)|*.bmp",
                    DefaultExt = ".png",
                    FileName = ScreenshotService.GenerateDefaultScreenshotFileName(DateTime.Now),
                    InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures)
                };

                if (saveDialog.ShowDialog() == true && !string.IsNullOrWhiteSpace(saveDialog.FileName))
                {
                    ScreenshotService.SaveBitmapToFile(screenshot, saveDialog.FileName);
                    UpdateStatus(LanguageManager.Instance.GetString("Screenshot_Status_Saved", saveDialog.FileName));
                }
            }
            catch (Exception ex)
            {
                Logger.LogError("Error saving screenshot", ex);
                UpdateStatus(LanguageManager.Instance.GetString("Screenshot_Status_SaveFailed", ex.Message));
            }
        }

        private void SelectionToolbar_ScreenshotCopied()
        {
            CloseScreenshotOverlayOnly();
            UpdateStatus(LanguageManager.Instance["Screenshot_Status_Copied"]);
        }

        private bool IsScreenshotOverlayVisible()
        {
            return _screenshotOverlays.Any(o => o != null && o.IsVisible);
        }

        private void SelectionToolbar_ScreenshotDismissed()
        {
            _activeScreenshotOverlay?.ClearSelection();
        }

        private void SelectionToolbar_ScreenshotMosaicModeChanged(bool enabled, int brushSize)
        {
            _activeScreenshotOverlay?.SetMosaicMode(enabled, brushSize);
        }

        private void SelectionToolbar_ScreenshotMosaicBrushSizeChanged(int brushSize)
        {
            _activeScreenshotOverlay?.SetMosaicBrushSize(brushSize);
        }

        private void SelectionToolbar_ScreenshotMosaicUndoRequested()
        {
            _activeScreenshotOverlay?.UndoMosaicStroke();
        }

        /// <summary>
        /// 启动全屏区域截图：先隐藏可能显示的工具条，逐显示器捕获真实物理分辨率画面并各自打开独立覆盖层
        /// </summary>
        public async void StartScreenshotCapture()
        {
            try
            {
                if (IsScreenshotOverlayVisible())
                {
                    (_activeScreenshotOverlay ?? _screenshotOverlays.FirstOrDefault(o => o != null && o.IsVisible))?.Activate();
                    return;
                }

                _selectionToolbar?.HideImmediately();
                await Task.Delay(50);

                var capturedScreens = ScreenshotService.CaptureAllScreens();
                if (capturedScreens == null || capturedScreens.Count == 0) return;

                CloseScreenshotOverlayOnly();

                var cursorPos = System.Windows.Forms.Cursor.Position;
                ScreenshotOverlayWindow overlayToActivate = null;

                foreach (var screen in capturedScreens)
                {
                    if (screen?.Image == null) continue;

                    var overlay = new ScreenshotOverlayWindow(screen.Image, screen.WindowBounds);
                    _screenshotOverlays.Add(overlay);

                    if (overlayToActivate == null && overlay.ContainsWindowPoint(cursorPos))
                    {
                        overlayToActivate = overlay;
                    }

                    overlay.SelectionStarted += () =>
                    {
                        if (!_screenshotOverlays.Contains(overlay)) return;
                        _activeScreenshotOverlay = overlay;
                        _selectionToolbar?.HideImmediately();
                        foreach (var other in _screenshotOverlays)
                        {
                            if (other != overlay)
                            {
                                other.ClearSelectionSilent();
                            }
                        }
                    };

                    overlay.SelectionCompleted += (cropped, selectionScreenPx) =>
                    {
                        if (!_screenshotOverlays.Contains(overlay)) return;
                        _activeScreenshotOverlay = overlay;
                        if (_selectionToolbar == null)
                        {
                            _selectionToolbar = new SelectionToolbarWindow();
                            _selectionToolbar.ActionRequested += SelectionToolbar_ActionRequested;
                            _selectionToolbar.FileActionRequested += SelectionToolbar_FileActionRequested;
                            _selectionToolbar.ScreenshotActionRequested += SelectionToolbar_ScreenshotActionRequested;
                            _selectionToolbar.ScreenshotSaveRequested += SelectionToolbar_ScreenshotSaveRequested;
                            _selectionToolbar.ScreenshotCopied += SelectionToolbar_ScreenshotCopied;
                            _selectionToolbar.ScreenshotDismissed += SelectionToolbar_ScreenshotDismissed;
                            _selectionToolbar.ScreenshotMosaicModeChanged += SelectionToolbar_ScreenshotMosaicModeChanged;
                            _selectionToolbar.ScreenshotMosaicBrushSizeChanged += SelectionToolbar_ScreenshotMosaicBrushSizeChanged;
                            _selectionToolbar.ScreenshotMosaicUndoRequested += SelectionToolbar_ScreenshotMosaicUndoRequested;
                        }

                        int copyMode = _settings?.SelectionToolbarCopyMode ?? 0;
                        _selectionToolbar.ShowForScreenshot(cropped, selectionScreenPx, _settings?.Actions, copyMode);
                    };

                    overlay.Activated += (s, e) =>
                    {
                        if (_activeScreenshotOverlay == overlay && _selectionToolbar != null && _selectionToolbar.IsToolbarVisible)
                        {
                            Dispatcher.BeginInvoke(
                                new Action(() => _selectionToolbar?.EnsureAboveOverlay()),
                                System.Windows.Threading.DispatcherPriority.Input);
                        }
                    };

                    overlay.PreviewMouseDown += (s, e) =>
                    {
                        if (_activeScreenshotOverlay == overlay && _selectionToolbar != null && _selectionToolbar.IsToolbarVisible)
                        {
                            Dispatcher.BeginInvoke(
                                new Action(() => _selectionToolbar?.EnsureAboveOverlay()),
                                System.Windows.Threading.DispatcherPriority.Input);
                        }
                    };

                    overlay.SelectionAdjusted += (cropped, selectionScreenPx) =>
                    {
                        if (_activeScreenshotOverlay != overlay) return;
                        if (_selectionToolbar != null && _selectionToolbar.IsToolbarVisible)
                        {
                            _selectionToolbar.UpdateScreenshotSelection(cropped, selectionScreenPx);
                        }
                        else
                        {
                            int copyMode = _settings?.SelectionToolbarCopyMode ?? 0;
                            _selectionToolbar?.ShowForScreenshot(cropped, selectionScreenPx, _settings?.Actions, copyMode);
                        }
                    };

                    overlay.SelectionImageUpdated += updatedImage =>
                    {
                        if (_activeScreenshotOverlay != overlay) return;
                        _selectionToolbar?.UpdateScreenshotImage(updatedImage);
                        _selectionToolbar?.EnsureAboveOverlay();
                    };

                    overlay.MosaicUndoStateChanged += canUndo =>
                    {
                        if (_activeScreenshotOverlay != overlay) return;
                        _selectionToolbar?.SetMosaicUndoAvailable(canUndo);
                    };

                    overlay.MosaicModeExited += () =>
                    {
                        if (_activeScreenshotOverlay != overlay) return;
                        _selectionToolbar?.ExitMosaicModeFromOverlay();
                    };

                    overlay.SelectionCleared += () =>
                    {
                        if (_activeScreenshotOverlay == overlay)
                        {
                            _selectionToolbar?.HideImmediately();
                        }
                    };

                    overlay.Cancelled += () =>
                    {
                        _selectionToolbar?.HideImmediately();
                        CloseScreenshotOverlayOnly();
                    };

                    overlay.Closed += (s, e) =>
                    {
                        _screenshotOverlays.Remove(overlay);
                        if (_activeScreenshotOverlay == overlay)
                        {
                            _activeScreenshotOverlay = null;
                        }
                        if (_screenshotOverlays.Count == 0)
                        {
                            _selectionToolbar?.HideImmediately();
                        }
                    };

                    overlay.Show();
                }

                (overlayToActivate ?? _screenshotOverlays.FirstOrDefault())?.Activate();
            }
            catch (Exception ex)
            {
                Logger.LogError("Error in StartScreenshotCapture", ex);
                UpdateStatus(LanguageManager.Instance.GetString("Screenshot_Status_CaptureFailed", ex.Message));
            }
        }

        private void CloseScreenshotOverlayOnly()
        {
            var overlays = _screenshotOverlays.ToList();
            _screenshotOverlays.Clear();
            _activeScreenshotOverlay = null;
            foreach (var overlay in overlays)
            {
                try
                {
                    overlay.Close();
                }
                catch { }
            }
        }

        /// <summary>
        /// 直接执行指定操作处理文件（放入剪贴板、构建 Prompt、呼出主界面并交由平台处理）
        /// </summary>
        public async void ExecuteFileAction(ActionItem action, string filePath)
        {
            try
            {
                if (action == null || string.IsNullOrEmpty(filePath) || !System.IO.File.Exists(filePath))
                {
                    Logger.LogWarning($"ExecuteFileAction called with invalid action or file: action={action?.Name}, file={filePath}");
                    return;
                }

                if (action.IsBatchImage)
                {
                    // Let the toolbar hide before a file dialog may open
                    _ = Dispatcher.BeginInvoke(new Action(() => OpenBatchImage(action, filePath)));
                    return;
                }
                if (RejectWhileBatchRunning()) return;

                ClipboardService.SetFileDropList(new[] { filePath });
                var snapshot = ClipboardSnapshot.FromFileDropList(new[] { filePath });
                var plan = HotkeyActionPlanner.Build(action.Prompt, snapshot);

                ShowAndActivate();
                var platform = GetPlatformForAction(action);
                await EnsurePlatformAndExecuteAsync(platform, plan.PromptText, action.Name, snapshot);
            }
            catch (Exception ex)
            {
                Logger.LogError($"Error in ExecuteFileAction (action={action?.Name}, file={filePath})", ex);
            }
        }

        /// <summary>
        /// 处理来自 Windows 文件右键菜单的调用，在当前鼠标位置弹出工具条
        /// </summary>
        public void HandleFileContextMenu(string filePath, bool isExpanded = false)
        {
            if (string.IsNullOrWhiteSpace(filePath) || !System.IO.File.Exists(filePath))
            {
                Logger.LogWarning($"HandleFileContextMenu called with invalid or missing file: {filePath}");
                return;
            }

            Dispatcher.Invoke(() =>
            {
                try
                {
                    if (_selectionToolbar == null)
                    {
                        _selectionToolbar = new SelectionToolbarWindow();
                        _selectionToolbar.ActionRequested += SelectionToolbar_ActionRequested;
                        _selectionToolbar.FileActionRequested += SelectionToolbar_FileActionRequested;
                        _selectionToolbar.ScreenshotActionRequested += SelectionToolbar_ScreenshotActionRequested;
                        _selectionToolbar.ScreenshotSaveRequested += SelectionToolbar_ScreenshotSaveRequested;
                        _selectionToolbar.ScreenshotCopied += SelectionToolbar_ScreenshotCopied;
                        _selectionToolbar.ScreenshotDismissed += SelectionToolbar_ScreenshotDismissed;
                        _selectionToolbar.ScreenshotMosaicModeChanged += SelectionToolbar_ScreenshotMosaicModeChanged;
                        _selectionToolbar.ScreenshotMosaicBrushSizeChanged += SelectionToolbar_ScreenshotMosaicBrushSizeChanged;
                        _selectionToolbar.ScreenshotMosaicUndoRequested += SelectionToolbar_ScreenshotMosaicUndoRequested;
                    }

                    int copyMode = _settings?.SelectionToolbarCopyMode ?? 0;
                    int autoHideSeconds = _settings?.SelectionToolbarAutoHideSeconds > 0 ? _settings.SelectionToolbarAutoHideSeconds : 3;

                    var mousePos = new Point(System.Windows.Forms.Cursor.Position.X, System.Windows.Forms.Cursor.Position.Y);
                    _selectionToolbar.ShowForFile(filePath, mousePos, _settings?.Actions, autoHideSeconds, copyMode, isExpanded);
                }
                catch (Exception ex)
                {
                    Logger.LogError($"Error in HandleFileContextMenu (file={filePath})", ex);
                }
            });
        }

        private void RegisterHotkeys()
        {
            HotkeyService.Instance.UnregisterAll();
            _hotkeyActionMap.Clear();
            _panelHotkeyId = -1;
            _mainWindowHotkeyId = -1;
            _screenshotHotkeyId = -1;

            var failedHotkeys = new List<string>();

            // Register Panel Hotkey
            if (!string.IsNullOrEmpty(_settings?.PanelHotkeyKey))
            {
                _panelHotkeyId = HotkeyService.Instance.RegisterHotkey(_settings.PanelHotkeyModifiers, _settings.PanelHotkeyKey);
                if (_panelHotkeyId < 0)
                {
                    string name = LanguageManager.Instance["Settings_Hotkey_PanelKey"].TrimEnd(':');
                    string formatted = HotkeyService.FormatHotkey(_settings.PanelHotkeyModifiers, _settings.PanelHotkeyKey);
                    failedHotkeys.Add($"{name} ({formatted})");
                    Logger.LogError($"Failed to register main panel hotkey: {_settings.PanelHotkeyModifiers}+{_settings.PanelHotkeyKey}");
                }
            }

            // Register Main Window Hotkey (打开主界面)
            if (!string.IsNullOrEmpty(_settings?.MainWindowHotkeyKey))
            {
                _mainWindowHotkeyId = HotkeyService.Instance.RegisterHotkey(_settings.MainWindowHotkeyModifiers, _settings.MainWindowHotkeyKey);
                if (_mainWindowHotkeyId < 0)
                {
                    string name = LanguageManager.Instance["Settings_Hotkey_MainWindowKey"].TrimEnd(':');
                    string formatted = HotkeyService.FormatHotkey(_settings.MainWindowHotkeyModifiers, _settings.MainWindowHotkeyKey);
                    failedHotkeys.Add($"{name} ({formatted})");
                    Logger.LogError($"Failed to register main window hotkey: {_settings.MainWindowHotkeyModifiers}+{_settings.MainWindowHotkeyKey}");
                }
            }

            // Register Screenshot Hotkey (区域截图)
            if (!string.IsNullOrEmpty(_settings?.ScreenshotHotkeyKey))
            {
                _screenshotHotkeyId = HotkeyService.Instance.RegisterHotkey(_settings.ScreenshotHotkeyModifiers, _settings.ScreenshotHotkeyKey);
                if (_screenshotHotkeyId < 0)
                {
                    string name = LanguageManager.Instance["Settings_Hotkey_ScreenshotKey"].TrimEnd(':');
                    string formatted = HotkeyService.FormatHotkey(_settings.ScreenshotHotkeyModifiers, _settings.ScreenshotHotkeyKey);
                    failedHotkeys.Add($"{name} ({formatted})");
                    Logger.LogError($"Failed to register screenshot hotkey: {_settings.ScreenshotHotkeyModifiers}+{_settings.ScreenshotHotkeyKey}");
                }
            }

            // Register Action Hotkeys
            if (_settings?.Actions != null)
            {
                foreach (var action in _settings.Actions.OrderBy(a => a.SortOrder))
                {
                    if (!string.IsNullOrEmpty(action.HotkeyKey))
                    {
                        int id = HotkeyService.Instance.RegisterHotkey(action.HotkeyModifiers, action.HotkeyKey);
                        if (id > 0)
                        {
                            _hotkeyActionMap[id] = action;
                        }
                        else
                        {
                            string formatted = HotkeyService.FormatHotkey(action.HotkeyModifiers, action.HotkeyKey);
                            failedHotkeys.Add($"{action.Name} ({formatted})");
                        }
                    }
                }
            }

            if (failedHotkeys.Count > 0)
            {
                string failedMsg = string.Join(", ", failedHotkeys);
                UpdateStatus(LanguageManager.Instance.GetString("Main_Status_HotkeyFailed", failedMsg));
            }
        }

        /// <summary>
        /// Determines whether the given platform should use proxy based on its UseProxy flag and global proxy config
        /// </summary>
        private bool ShouldUseProxy(AiPlatform platform)
        {
            return (platform?.UseProxy ?? true) && !string.IsNullOrWhiteSpace(_settings?.ProxyServer);
        }

        /// <summary>
        /// Determines whether the simulation visit / browser mode should use proxy based on SimulateVisitUseProxy flag and global proxy config
        /// </summary>
        private bool ShouldSimulateVisitUseProxy()
        {
            return (_settings?.SimulateVisitUseProxy ?? false) && !string.IsNullOrWhiteSpace(_settings?.ProxyServer);
        }

        /// <summary>
        /// Gets the appropriate userDataFolder path based on whether proxy is used.
        /// WebView2 requires separate userDataFolder for different environment options.
        /// </summary>
        private string GetUserDataFolder(bool useProxy)
        {
            string basePath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "AIHelper", "WebView2Data");
            return useProxy ? basePath + "_Proxy" : basePath + "_Direct";
        }

        private async Task InitializeWebViewAsync()
        {
            var activePlatform = _settings?.GetActivePlatform();
            if (activePlatform != null)
            {
                await ActivatePlatformTabAsync(activePlatform, persistSelection: false);
            }
            else
            {
                UpdateStatus(LanguageManager.Instance["Main_Status_Ready"]);
            }
        }

        /// <summary>
        /// Destroys the browser mode WebView2 control
        /// </summary>
        private void DestroyBrowserWebView()
        {
            StopSimulateBrowsing();
            if (browserWebView != null)
            {
                browserWebView.NavigationStarting -= BrowserWebView_NavigationStarting;
                browserWebView.NavigationCompleted -= BrowserWebView_NavigationCompleted;
                browserWebView.SourceChanged -= BrowserWebView_SourceChanged;
                webViewContainer.Children.Remove(browserWebView);
                var bw = browserWebView;
                browserWebView = null;
                _currentBrowserProxyServer = null;
                try
                {
                    if (bw.CoreWebView2 != null)
                    {
                        bw.CoreWebView2.Stop();
                    }
                }
                catch { }
                try
                {
                    bw.Dispose();
                }
                catch (Exception ex)
                {
                    Logger.LogError("Error disposing browser WebView2", ex);
                }
            }
        }



        private void LoadPlatforms()
        {
            cmbPlatforms.SelectionChanged -= CmbPlatforms_SelectionChanged;
            cmbPlatforms.ItemsSource = _settings.Platforms;
            var active = _settings.GetActivePlatform();
            if (active != null)
            {
                cmbPlatforms.SelectedItem = active;
                if (string.IsNullOrEmpty(_activeTabPlatformId) ||
                    _settings.Platforms?.Any(p => p.Id == _activeTabPlatformId) != true)
                {
                    _activeTabPlatformId = active.Id;
                }
            }
            cmbPlatforms.SelectionChanged += CmbPlatforms_SelectionChanged;
            RefreshAiTabBar();
        }

        private void HotkeyService_HotkeyPressed(int id)
        {
            if (id == _panelHotkeyId)
            {
                ShowAndActivate();
                ToggleActionPanel();
            }
            else if (id == _mainWindowHotkeyId)
            {
                ToggleMainWindow();
            }
            else if (id == _screenshotHotkeyId)
            {
                StartScreenshotCapture();
            }
            else if (_hotkeyActionMap.TryGetValue(id, out var action))
            {
                ExecuteAction(action);
            }
        }

        /// <summary>
        /// 循环切换主界面显示与隐藏：未处于前台激活状态时打开并激活，已处于前台激活状态时关闭（隐藏到托盘）
        /// </summary>
        public void ToggleMainWindow()
        {
            if (IsMainWindowActive())
            {
                SaveWindowSize();
                if (_currentSettingsWindow != null && _currentSettingsWindow.IsLoaded)
                {
                    _currentSettingsWindow.Close();
                }
                if (actionPanel != null && actionPanel.Visibility == Visibility.Visible)
                {
                    actionPanel.Visibility = Visibility.Collapsed;
                }
                if (popupMoreActions != null)
                {
                    popupMoreActions.IsOpen = false;
                }
                this.Hide();
                OnMainWindowHidden();
            }
            else
            {
                ShowAndActivate();
            }
        }

        private bool IsMainWindowActive()
        {
            if (!this.IsVisible || this.WindowState == WindowState.Minimized)
            {
                return false;
            }

            var helper = new System.Windows.Interop.WindowInteropHelper(this);
            IntPtr mainHwnd = helper.Handle;
            if (mainHwnd == IntPtr.Zero)
            {
                return false;
            }

            IntPtr foregroundHwnd = GetForegroundWindow();
            if (foregroundHwnd == mainHwnd)
            {
                return true;
            }

            if (foregroundHwnd != IntPtr.Zero)
            {
                IntPtr rootHwnd = GetAncestor(foregroundHwnd, GA_ROOT);
                if (rootHwnd == mainHwnd)
                {
                    return true;
                }
            }

            if (_currentSettingsWindow != null && _currentSettingsWindow.IsLoaded)
            {
                var settingsHelper = new System.Windows.Interop.WindowInteropHelper(_currentSettingsWindow);
                if (settingsHelper.Handle != IntPtr.Zero && (foregroundHwnd == settingsHelper.Handle || GetAncestor(foregroundHwnd, GA_ROOT) == settingsHelper.Handle))
                {
                    return true;
                }
            }

            return this.IsActive;
        }

        public void ShowAndActivate()
        {
            this.Show();
            if (this.WindowState == WindowState.Minimized)
            {
                this.WindowState = _settings?.WindowMaximized == true ? WindowState.Maximized : WindowState.Normal;
            }
            this.Activate();
            this.Topmost = true;
            this.Topmost = false;
            this.Focus();
            TouchActiveTab();

            if (!_isBrowserMode && GetActiveAiTabSession() == null)
            {
                var active = _settings?.Platforms?.FirstOrDefault(p => p.Id == _activeTabPlatformId)
                          ?? _settings?.GetActivePlatform();
                if (active != null)
                {
                    _ = ActivatePlatformTabAsync(active, persistSelection: false);
                }
            }
        }

        private void ToggleActionPanel()
        {
            if (actionPanel.Visibility == Visibility.Visible)
            {
                actionPanel.Visibility = Visibility.Collapsed;
            }
            else
            {
                actionPanel.Visibility = Visibility.Visible;
                actionPanel.LoadActions(_settings.Actions);
                var snapshot = ClipboardService.GetSnapshot();
                actionPanel.SetSnapshot(snapshot);
            }
        }

        private async void ExecuteAction(ActionItem action)
        {
            if (action == null) return;
            if (action.IsBatchImage)
            {
                OpenBatchImage(action);
                return;
            }
            if (RejectWhileBatchRunning()) return;

            ShowAndActivate();
            var clipboard = ClipboardService.GetSnapshot();
            var plan = HotkeyActionPlanner.Build(action.Prompt, clipboard);
            var platform = GetPlatformForAction(action);
            await EnsurePlatformAndExecuteAsync(platform, plan.PromptText, action.Name, clipboard);
        }

        private async void ActionPanel_ActionSubmitted(ActionItem action, string text, ClipboardSnapshot snapshot)
        {
            actionPanel.Visibility = Visibility.Collapsed;
            if (action == null) return;
            if (action.IsBatchImage)
            {
                OpenBatchImage(action);
                return;
            }
            if (RejectWhileBatchRunning()) return;

            ShowAndActivate();
            var platform = GetPlatformForAction(action);

            if (snapshot != null && HotkeyActionPlanner.IsAttachmentClipboard(snapshot))
            {
                if (snapshot.Kind == ClipboardContentKind.FileDropList && snapshot.FilePaths != null && snapshot.FilePaths.Count > 0)
                {
                    ClipboardService.SetFileDropList(snapshot.FilePaths);
                }

                var plan = HotkeyActionPlanner.Build(action.Prompt, snapshot);
                await EnsurePlatformAndExecuteAsync(platform, plan.PromptText, action.Name, snapshot);
            }
            else
            {
                string prompt = (action.Prompt ?? string.Empty).Replace("{content}", text ?? string.Empty);
                await EnsurePlatformAndExecuteAsync(platform, prompt, action.Name);
            }
        }

        private void ActionPanel_CloseRequested()
        {
            if (actionPanel != null)
            {
                actionPanel.Visibility = Visibility.Collapsed;
            }
        }

        private void MainWindow_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            TouchActiveTab();
            if (e.Key == Key.Escape)
            {
                if (actionPanel != null && actionPanel.Visibility == Visibility.Visible)
                {
                    actionPanel.Close();
                    e.Handled = true;
                    return;
                }

                if (popupMoreActions != null && popupMoreActions.IsOpen)
                {
                    popupMoreActions.IsOpen = false;
                    e.Handled = true;
                    return;
                }
            }
        }

        private const int MaxQuickActionsOnBar = 5;

        private void LoadQuickActions()
        {
            if (pnlQuickActions == null || pnlPopupActions == null) return;

            pnlQuickActions.Children.Clear();
            pnlPopupActions.Children.Clear();

            if (_settings?.Actions == null || _settings.Actions.Count == 0)
            {
                if (popupMoreActions != null) popupMoreActions.IsOpen = false;
                if (chkNewChat != null) chkNewChat.Visibility = Visibility.Collapsed;
                return;
            }

            if (chkNewChat != null)
            {
                chkNewChat.Visibility = Visibility.Visible;
                chkNewChat.IsChecked = _settings.QuickActionStartNewChat;
            }

            var sortedActions = _settings.Actions.OrderBy(a => a.SortOrder).ToList();
            bool hasMore = sortedActions.Count > MaxQuickActionsOnBar;
            var barActions = hasMore ? sortedActions.Take(MaxQuickActionsOnBar) : sortedActions;

            // 1. Add top actions to bottom taskbar
            foreach (var action in barActions)
            {
                var btn = new Button
                {
                    Content = (string.IsNullOrEmpty(action.Icon) ? "" : action.Icon + " ") + action.Name,
                    Tag = action,
                    ToolTip = action.Prompt,
                    Style = (Style)FindResource("QuickActionButtonStyle")
                };
                btn.Click += QuickActionButton_Click;
                pnlQuickActions.Children.Add(btn);
            }

            // 2. Add "More" button if more than 5 actions
            if (hasMore)
            {
                string moreText = LanguageManager.Instance["Main_QuickActions_More"];
                if (string.IsNullOrEmpty(moreText)) moreText = "更多 ▾";

                var moreBtn = new Button
                {
                    Content = moreText,
                    ToolTip = LanguageManager.Instance["Main_QuickActions_AllTitle"],
                    Style = (Style)FindResource("QuickActionButtonStyle")
                };

                moreBtn.Click += (s, e) =>
                {
                    popupMoreActions.PlacementTarget = moreBtn;
                    popupMoreActions.IsOpen = !popupMoreActions.IsOpen;
                };

                pnlQuickActions.Children.Add(moreBtn);

                // 3. Populate remaining actions (after the first 5) into floating popup
                var popupActions = sortedActions.Skip(MaxQuickActionsOnBar).ToList();
                pnlPopupActions.Columns = Math.Min(5, Math.Max(1, popupActions.Count));

                foreach (var action in popupActions)
                {
                    var popupBtn = new Button
                    {
                        Content = (string.IsNullOrEmpty(action.Icon) ? "" : action.Icon + " ") + action.Name,
                        Tag = action,
                        ToolTip = action.Prompt,
                        Style = (Style)FindResource("PopupActionButtonStyle")
                    };
                    popupBtn.Click += (s, e) =>
                    {
                        popupMoreActions.IsOpen = false;
                        QuickActionButton_Click(popupBtn, e);
                    };
                    pnlPopupActions.Children.Add(popupBtn);
                }
            }
        }

        private void ChkNewChat_Click(object sender, RoutedEventArgs e)
        {
            if (_settings != null)
            {
                _settings.QuickActionStartNewChat = chkNewChat.IsChecked == true;
                SettingsService.Instance.Save(_settings);
            }
        }

        private async void QuickActionButton_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.Tag is ActionItem action)
            {
                if (action.IsBatchImage)
                {
                    OpenBatchImage(action);
                    return;
                }
                await QuickInjectActionAsync(action);
            }
        }

        /// <summary>
        /// 快速注入提示词到当前平台输入框：可根据设置先新建会话再注入，或直接注入提示词，去除 {content} 占位符，不自动提交
        /// </summary>
        private async Task QuickInjectActionAsync(ActionItem action)
        {
            if (action == null) return;
            if (RejectWhileBatchRunning()) return;

            ShowAndActivate();

            var platform = _settings?.Platforms?.FirstOrDefault(p => p.Id == _activeTabPlatformId)
                        ?? _settings?.GetActivePlatform();
            if (platform == null)
            {
                UpdateStatus(LanguageManager.Instance.GetString("Main_Status_Failed", "No platform"));
                return;
            }

            var (ready, session) = await EnsurePlatformSessionReadyAsync(platform);
            if (!ready.Success || session?.WebView == null) return;

            var targetWebView = session.WebView;
            using (BeginTabTask(session))
            {
                // 只注入提示词，去除 {content}
                string prompt = (action.Prompt ?? "").Replace("{content}", "");

                bool shouldStartNewChat = chkNewChat?.IsChecked ?? _settings?.QuickActionStartNewChat ?? true;
                if (shouldStartNewChat)
                {
                    if (!await StartNewChatAndWaitAsync(targetWebView, platform)) return;
                }

                UpdateStatus(LanguageManager.Instance.GetString("Main_Status_Executing", action.Name));

                // 不自动提交，只注入提示词
                var result = await _pageInjector.InjectAndSubmitAsync(targetWebView, prompt, platform.InputSelector, platform.SubmitSelector, autoSubmit: false);
                if (!result.Success)
                {
                    Logger.LogError($"Quick injection failed ({platform.Name}): {result.Reason}");
                }
                else if (string.Equals(_activeTabPlatformId, platform.Id, StringComparison.Ordinal))
                {
                    targetWebView?.Focus();
                    Keyboard.Focus(targetWebView);
                }

                UpdateStatus(result.Success
                    ? LanguageManager.Instance.GetString("Main_Status_Success", result.Message)
                    : LanguageManager.Instance.GetString("Main_Status_Failed", result.Message));
            }
        }

        /// <summary>
        /// Gets the platform to use for the given action.
        /// If the action has a specified PlatformId, returns that platform;
        /// otherwise returns the active platform.
        /// </summary>
        private AiPlatform GetPlatformForAction(ActionItem action)
        {
            if (action != null && !string.IsNullOrEmpty(action.PlatformId))
            {
                var specified = _settings.Platforms?.FirstOrDefault(p => p.Id == action.PlatformId);
                if (specified != null) return specified;
            }
            return _settings.GetActivePlatform();
        }

        /// <summary>
        /// Gets the caret into the page input so a simulated Ctrl+V is delivered there.
        /// SendInput targets the foreground window, so the app window must be in front,
        /// the WebView2 must own Win32 focus, and the DOM element must be focused.
        /// </summary>
        private async Task<bool> FocusInputForPasteAsync(WebView2 targetWebView, AiPlatform platform)
        {
            if (targetWebView == null) return false;
            ShowAndActivate();

            var helper = new System.Windows.Interop.WindowInteropHelper(this);
            if (helper.Handle != IntPtr.Zero)
            {
                SetForegroundWindow(helper.Handle);
            }

            targetWebView.Focus();
            Keyboard.Focus(targetWebView);
            // Give WebView2 a moment to hand Win32 focus to the browser child window
            await Task.Delay(200);

            bool focused = await _pageInjector.FocusInputAsync(targetWebView, platform?.InputSelector);
            if (focused)
            {
                await Task.Delay(100);
            }
            return focused;
        }

        /// <summary>
        /// 切换到目标 AI 平台的独立标签并等待其输入框就绪（不关闭也不重载其他 AI 标签）
        /// </summary>
        private async Task<(InjectionResult Result, AiTabSession Session)> EnsurePlatformSessionReadyAsync(AiPlatform platform)
        {
            if (_isBrowserMode)
            {
                SwitchToAiMode();
            }

            if (platform == null)
            {
                UpdateStatus(LanguageManager.Instance.GetString("Main_Status_Failed", "No platform"));
                return (new InjectionResult { Success = false, Reason = "NO_PLATFORM", Message = "No platform" }, null);
            }

            var session = await ActivatePlatformTabAsync(platform, persistSelection: false, waitForNavigation: true);
            if (session == null || !session.IsInitialized)
            {
                return (new InjectionResult { Success = false, Reason = "WEBVIEW_NOT_READY", Message = LanguageManager.Instance["Inject_WebviewNotReady"] }, null);
            }

            using (BeginTabTask(session))
            {
                // The document navigation being complete does not mean the SPA is usable yet —
                // wait until the input element actually exists and stopped being re-created.
                UpdateStatus(LanguageManager.Instance["Main_Status_WaitingPage"]);
                var ready = await _pageInjector.WaitPageReadyAsync(session.WebView, platform.InputSelector);
                if (!ready.Success)
                {
                    Logger.LogError($"Page not ready before injection ({platform.Name}): {ready.Reason}");
                    UpdateStatus(LanguageManager.Instance.GetString("Main_Status_Failed", ready.Message));
                }
                return (ready, session);
            }
        }

        /// <summary>
        /// Makes the target platform's tab active and waits until its input is usable.
        /// </summary>
        private async Task<InjectionResult> EnsurePlatformReadyAsync(AiPlatform platform)
        {
            var (result, _) = await EnsurePlatformSessionReadyAsync(platform);
            return result;
        }

        /// <summary>
        /// 在目标平台的独立标签中执行问答：后续即使立即切换到其他 AI，也不会中断或覆盖彼此结果。
        /// </summary>
        private async Task EnsurePlatformAndExecuteAsync(AiPlatform platform, string prompt, string actionName = null, ClipboardSnapshot clipboard = null)
        {
            var (ready, session) = await EnsurePlatformSessionReadyAsync(platform);
            if (!ready.Success || session?.WebView == null) return;

            var targetWebView = session.WebView;
            using (BeginTabTask(session))
            {
                // Starting a new chat can reload the whole page, which would wipe the prompt,
                // so it happens as its own step with its own wait.
                if (!await StartNewChatAndWaitAsync(targetWebView, platform)) return;

                bool autoSubmit = _settings?.AutoSubmit ?? true;
                bool shouldPasteClipboard = HotkeyActionPlanner.IsAttachmentClipboard(clipboard);

                if (shouldPasteClipboard)
                {
                    // 附件（图片/文件）流程与纯文本不同：先把焦点放进输入框并模拟 Ctrl+V，
                    // 等附件真正进入输入框后再注入提示词，最后等上传完成才发送。
                    UpdateStatus(LanguageManager.Instance["Main_Status_Pasting"]);

                    if (!await FocusInputForPasteAsync(targetWebView, platform))
                    {
                        Logger.LogError($"Could not focus the input before paste ({platform.Name})");
                        UpdateStatus(LanguageManager.Instance.GetString("Main_Status_Failed", LanguageManager.Instance["Inject_InputNotFound"]));
                        return;
                    }

                    var watch = await _pageInjector.BeginPasteWatchAsync(targetWebView, platform.InputSelector);
                    bool pasteSucceeded = false;

                    if (watch != null && watch.started && !string.IsNullOrEmpty(watch.token))
                    {
                        if (!KeyboardInputService.SendCtrlV())
                        {
                            Logger.LogError($"Ctrl+V could not be injected ({platform.Name})");
                        }

                        var pasteResult = await _pageInjector.WaitForPasteAsync(targetWebView, watch.token, 5000);
                        pasteSucceeded = pasteResult.Success;
                        if (pasteSucceeded)
                        {
                            UpdateStatus(LanguageManager.Instance["Main_Status_PasteSuccess"]);
                        }
                        else
                        {
                            Logger.LogError($"Clipboard paste was not detected ({platform.Name}): {pasteResult.Reason}");
                        }
                    }
                    else
                    {
                        Logger.LogError($"Paste watch could not start ({platform.Name}): {watch?.reason ?? "NO_RESULT"}");
                    }

                    if (!HotkeyActionPlanner.ShouldProceedAfterPaste(clipboard, pasteSucceeded))
                    {
                        Logger.LogError($"Clipboard paste did not reach the input ({platform.Name})");
                        UpdateStatus(LanguageManager.Instance["Inject_Failed"]);
                        return;
                    }

                    // 附件已在输入框中，再补上提示词（不提交）
                    if (!string.IsNullOrWhiteSpace(prompt))
                    {
                        var injected = await _pageInjector.InjectAndSubmitAsync(targetWebView, prompt, platform?.InputSelector, platform?.SubmitSelector, autoSubmit: false);
                        if (!injected.Success)
                        {
                            Logger.LogError($"Clipboard prompt injection failed ({platform.Name}): {injected.Reason}");
                            UpdateStatus(LanguageManager.Instance.GetString("Main_Status_Failed", injected.Message));
                            return;
                        }
                    }

                    // 缓冲等待页面反应，让附件上传状态充分初始化
                    await Task.Delay(300);

                    UpdateStatus(LanguageManager.Instance["Main_Status_WaitingUpload"]);
                    var uploadReady = await _pageInjector.WaitForSubmitReadyAsync(targetWebView, platform.InputSelector, platform.SubmitSelector, 300000);
                    if (!uploadReady.Success)
                    {
                        if (uploadReady.Reason == "TIMEOUT")
                        {
                            Logger.LogWarning($"Upload wait timed out ({platform.Name}); clipboard may be unsupported.");
                            UpdateStatus(LanguageManager.Instance[HotkeyActionPlanner.GetUploadTimeoutStatusKey(clipboard)]);
                        }
                        else
                        {
                            Logger.LogError($"Upload wait failed ({platform.Name}): {uploadReady.Reason}");
                            UpdateStatus(LanguageManager.Instance.GetString("Main_Status_Failed", uploadReady.Message));
                        }
                        return;
                    }

                    if (autoSubmit)
                    {
                        UpdateStatus(LanguageManager.Instance["Main_Status_Submitting"]);
                        var submitResult = await _pageInjector.SubmitAsync(targetWebView, platform.InputSelector, platform.SubmitSelector);
                        if (!submitResult.Success)
                        {
                            Logger.LogError($"Submit after upload failed ({platform.Name}): {submitResult.Reason}");
                            UpdateStatus(LanguageManager.Instance.GetString("Main_Status_Failed", submitResult.Message));
                            return;
                        }
                    }

                    UpdateStatus(LanguageManager.Instance.GetString("Main_Status_Success", autoSubmit ? LanguageManager.Instance["Inject_SendSuccess"] : LanguageManager.Instance["Inject_InjectSuccess"]));
                    return;
                }

                string statusMsg = !string.IsNullOrEmpty(actionName)
                    ? LanguageManager.Instance.GetString("Main_Status_Executing", actionName)
                    : (autoSubmit ? LanguageManager.Instance["Main_Status_Submitting"] : LanguageManager.Instance["Main_Status_Injecting"]);
                UpdateStatus(statusMsg);

                var result = await _pageInjector.InjectAndSubmitAsync(targetWebView, prompt, platform?.InputSelector, platform?.SubmitSelector, autoSubmit);
                if (!result.Success)
                {
                    Logger.LogError($"Injection failed ({platform.Name}): {result.Reason}");
                }
                else if (!autoSubmit && string.Equals(_activeTabPlatformId, platform.Id, StringComparison.Ordinal))
                {
                    targetWebView?.Focus();
                    Keyboard.Focus(targetWebView);
                }
                UpdateStatus(result.Success
                    ? LanguageManager.Instance.GetString("Main_Status_Success", result.Message)
                    : LanguageManager.Instance.GetString("Main_Status_Failed", result.Message));
            }
        }

        /// <summary>
        /// True when the WebView is already on the platform's site. Only the host is
        /// compared, because these sites are SPAs that rewrite the path as soon as a
        /// conversation exists ("/new" → "/chat/&lt;id&gt;", "/" → "/a/chat/s/&lt;id&gt;").
        /// Comparing the full URL would make every action reload the whole page for
        /// nothing — starting a fresh conversation is <see cref="StartNewChatAndWaitAsync"/>'s job.
        /// </summary>
        private static bool IsSameSite(string currentUrl, string platformUrl)
        {
            if (string.IsNullOrEmpty(currentUrl) || string.IsNullOrEmpty(platformUrl)) return false;
            if (string.Equals(currentUrl.TrimEnd('/'), platformUrl.TrimEnd('/'), StringComparison.OrdinalIgnoreCase))
                return true;

            if (!Uri.TryCreate(currentUrl, UriKind.Absolute, out var current) ||
                !Uri.TryCreate(platformUrl, UriKind.Absolute, out var target))
            {
                return false;
            }

            // about:blank and the like have no host — never treat those as "already there"
            if (string.IsNullOrEmpty(current.Host) || string.IsNullOrEmpty(target.Host)) return false;

            return string.Equals(StripWww(current.Host), StripWww(target.Host), StringComparison.OrdinalIgnoreCase);
        }

        private static string StripWww(string host)
        {
            return host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? host.Substring(4) : host;
        }

        /// <summary>
        /// Navigates and waits until the navigation completed and the page stopped
        /// navigating (client-side redirects) for <see cref="NavigationQuietMs"/>.
        /// Returns false on timeout or a failed navigation; callers keep going anyway
        /// because the readiness probe is the real gate.
        /// </summary>
        private async Task<bool> NavigateAndWaitAsync(WebView2 targetWebView, string url, int timeoutMs = NavigationTimeoutMs)
        {
            var core = targetWebView?.CoreWebView2;
            if (core == null || string.IsNullOrEmpty(url)) return false;

            var navTcs = new TaskCompletionSource<bool>();
            DateTime lastNavStart = DateTime.UtcNow;
            bool lastSuccess = false;

            void onStarting(object s, CoreWebView2NavigationStartingEventArgs args) { lastNavStart = DateTime.UtcNow; }
            void onCompleted(object s, CoreWebView2NavigationCompletedEventArgs args)
            {
                lastSuccess = args.IsSuccess;
                navTcs.TrySetResult(args.IsSuccess);
            }

            // Subscribe before navigating so a fast completion cannot be missed
            core.NavigationStarting += onStarting;
            core.NavigationCompleted += onCompleted;
            try
            {
                core.Navigate(url);

                if (await Task.WhenAny(navTcs.Task, Task.Delay(timeoutMs)) != navTcs.Task)
                {
                    Logger.LogError($"Navigation to {url} timed out after {timeoutMs}ms");
                    return false;
                }

                // A redirect right after loading aborts the first navigation and starts
                // another one; wait until nothing new has started for a moment.
                var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
                while (DateTime.UtcNow < deadline &&
                       (DateTime.UtcNow - lastNavStart).TotalMilliseconds < NavigationQuietMs)
                {
                    await Task.Delay(100);
                }

                return lastSuccess;
            }
            catch (Exception ex)
            {
                Logger.LogError($"Navigation to {url} failed", ex);
                return false;
            }
            finally
            {
                core.NavigationStarting -= onStarting;
                core.NavigationCompleted -= onCompleted;
            }
        }

        /// <summary>
        /// Clicks the platform's new chat button, then waits out whatever it triggered:
        /// some platforms reload the page, which would discard a prompt injected too early.
        /// Returns false only when the page did not come back in a usable state.
        /// </summary>
        private Task<bool> StartNewChatAndWaitAsync(AiPlatform platform)
        {
            return StartNewChatAndWaitAsync(webView, platform);
        }

        private async Task<bool> StartNewChatAndWaitAsync(WebView2 targetWebView, AiPlatform platform)
        {
            var core = targetWebView?.CoreWebView2;
            if (core == null) return false;

            string token = Guid.NewGuid().ToString("N");
            bool navStarted = false;
            DateTime lastNavStart = DateTime.MinValue;
            var navCompletedTcs = new TaskCompletionSource<bool>();

            void onStarting(object s, CoreWebView2NavigationStartingEventArgs args)
            {
                navStarted = true;
                lastNavStart = DateTime.UtcNow;
            }
            void onCompleted(object s, CoreWebView2NavigationCompletedEventArgs args) { navCompletedTcs.TrySetResult(args.IsSuccess); }

            core.NavigationStarting += onStarting;
            core.NavigationCompleted += onCompleted;
            try
            {
                bool clicked = await _pageInjector.StartNewChatAsync(targetWebView, platform.NewChatSelector, token);
                if (!clicked)
                {
                    // Either there is no new chat button, or the click already destroyed the
                    // script context before it could answer. The marker tells the two apart:
                    // it only survives as long as the original document does.
                    string marker = await _pageInjector.GetPageTokenAsync(targetWebView);
                    if (!navStarted && marker == token)
                    {
                        // Nothing happened, the current page is still the one to inject into
                        return true;
                    }
                }

                UpdateStatus(LanguageManager.Instance["Main_Status_NewChat"]);

                // Watch for a reload caused by the click
                var observeDeadline = DateTime.UtcNow.AddMilliseconds(NewChatObserveMs);
                while (DateTime.UtcNow < observeDeadline && !navStarted)
                {
                    await Task.Delay(100);
                }

                if (!navStarted)
                {
                    // Backstop for document swaps that raise no navigation event:
                    // the marker only survives inside the original document.
                    string current = await _pageInjector.GetPageTokenAsync(targetWebView);
                    navStarted = current != token;
                }

                if (navStarted)
                {
                    await Task.WhenAny(navCompletedTcs.Task, Task.Delay(NavigationTimeoutMs));

                    var deadline = DateTime.UtcNow.AddMilliseconds(NavigationTimeoutMs);
                    while (DateTime.UtcNow < deadline &&
                           (DateTime.UtcNow - lastNavStart).TotalMilliseconds < NavigationQuietMs)
                    {
                        await Task.Delay(100);
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.LogError("New chat handling failed", ex);
            }
            finally
            {
                core.NavigationStarting -= onStarting;
                core.NavigationCompleted -= onCompleted;
            }

            // The DOM was rebuilt (either by the reload or by the SPA) — wait for it again
            UpdateStatus(LanguageManager.Instance["Main_Status_WaitingPage"]);
            var ready = await _pageInjector.WaitPageReadyAsync(targetWebView, platform.InputSelector);
            if (!ready.Success)
            {
                Logger.LogError($"Page not ready after new chat ({platform.Name}): {ready.Reason}");
                UpdateStatus(LanguageManager.Instance.GetString("Main_Status_Failed", ready.Message));
                return false;
            }
            return true;
        }

        private async void ExecutePrompt(string prompt)
        {
            if (RejectWhileBatchRunning()) return;
            var platform = _settings.GetActivePlatform();
            await EnsurePlatformAndExecuteAsync(platform, prompt);
        }


        private async void CmbPlatforms_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            // Settings reload re-binds the list and lands here too; a running batch owns the WebView
            if (IsBatchImageRunning) return;

            if (cmbPlatforms.SelectedItem is AiPlatform platform)
            {
                if (_isBrowserMode)
                {
                    SwitchToAiMode();
                }
                await ActivatePlatformTabAsync(platform, persistSelection: true);
            }
        }

        #region Browser Mode & Simulation

        private async Task<bool> EnsureBrowserWebViewReadyAsync()
        {
            bool needProxy = ShouldSimulateVisitUseProxy();
            string proxyServer = _settings?.ProxyServer?.Trim() ?? "";

            if (browserWebView?.CoreWebView2 != null)
            {
                if (_currentBrowserWebViewUsesProxy == needProxy &&
                    (!needProxy || _currentBrowserProxyServer == proxyServer))
                {
                    return true;
                }

                // Proxy setting changed for browser mode, destroy and recreate
                DestroyBrowserWebView();
                await Task.Delay(200);
            }

            try
            {
                if (browserWebView == null)
                {
                    browserWebView = new WebView2();
                    browserWebView.NavigationStarting += BrowserWebView_NavigationStarting;
                    browserWebView.NavigationCompleted += BrowserWebView_NavigationCompleted;
                    browserWebView.SourceChanged += BrowserWebView_SourceChanged;
                    webViewContainer.Children.Add(browserWebView);
                }

                _currentBrowserWebViewUsesProxy = needProxy;
                _currentBrowserProxyServer = proxyServer;

                var env = await GetOrCreateEnvironmentAsync(needProxy, proxyServer);
                if (env != null)
                {
                    await browserWebView.EnsureCoreWebView2Async(env);
                }
                else
                {
                    await browserWebView.EnsureCoreWebView2Async(null);
                }

                if (browserWebView?.CoreWebView2 != null)
                {
                    browserWebView.CoreWebView2.NewWindowRequested += (s, args) =>
                    {
                        args.Handled = true;
                        browserWebView?.CoreWebView2?.Navigate(args.Uri);
                    };
                }

                return browserWebView?.CoreWebView2 != null;
            }
            catch (Exception ex)
            {
                Logger.LogError("Error initializing browser mode WebView2", ex);
                UpdateStatus(LanguageManager.Instance.GetString("Main_Status_WebView2InitFailed", ex.Message));
                return false;
            }
        }

        private void BrowserWebView_NavigationStarting(object sender, CoreWebView2NavigationStartingEventArgs e)
        {
            if (_isBrowserMode)
            {
                UpdateStatus(LanguageManager.Instance.GetString("Main_Status_NavigatingTo", e.Uri));
            }
        }

        private void BrowserWebView_NavigationCompleted(object sender, CoreWebView2NavigationCompletedEventArgs e)
        {
            if (!_isBrowserMode) return;

            if (e.IsSuccess)
            {
                if (browserWebView?.Source != null && !txtBrowserUrl.IsKeyboardFocused)
                {
                    txtBrowserUrl.Text = browserWebView.Source.ToString();
                }

                if (chkSimulateHuman.IsChecked == true)
                {
                    if (!AutoVisitService.Instance.IsRunning)
                    {
                        var autoConfig = AutoVisitService.Instance.FindMatchingConfig(browserWebView.Source?.ToString(), _settings?.AutoVisitConfigs);
                        if (autoConfig != null)
                        {
                            StartSimulateBrowsing();
                        }
                        else if (_simulateBrowsingCts == null)
                        {
                            UpdateStatus(LanguageManager.Instance.GetString("Main_Status_SimulateActive", _settings.SimulateVisitMinIntervalSeconds.ToString("0.0"), _settings.SimulateVisitMinScrollDistance));
                            StartSimulateBrowsing();
                        }
                    }
                }
                else
                {
                    UpdateStatus(LanguageManager.Instance["Main_Status_PageLoadSuccess"]);
                }
            }

            else
            {
                UpdateStatus(LanguageManager.Instance.GetString("Main_Status_PageLoadFailed", e.WebErrorStatus));
            }
        }

        private void BrowserWebView_SourceChanged(object sender, CoreWebView2SourceChangedEventArgs e)
        {
            if (_isBrowserMode && browserWebView?.Source != null && !txtBrowserUrl.IsKeyboardFocused)
            {
                txtBrowserUrl.Text = browserWebView.Source.ToString();
            }
        }

        public async void SwitchToBrowserMode()
        {
            try
            {
                if (RejectWhileBatchRunning()) return;
                _isBrowserMode = true;
                pnlAiModeControls.Visibility = Visibility.Collapsed;
                if (aiTabBar != null) aiTabBar.Visibility = Visibility.Collapsed;
                pnlBrowserModeControls.Visibility = Visibility.Visible;
                pnlBottomAiActions.Visibility = Visibility.Collapsed;

                UpdateTabVisibilities();
                ScheduleImmediateSweepIfNeeded();

                bool ready = await EnsureBrowserWebViewReadyAsync();
                if (!ready) return;

                browserWebView.Visibility = Visibility.Visible;

                string targetUrl = _settings?.BrowserModeLastUrl;
                if (string.IsNullOrWhiteSpace(targetUrl))
                {
                    targetUrl = "https://www.bing.com";
                }

                if (browserWebView.Source == null || browserWebView.Source.ToString() == "about:blank")
                {
                    txtBrowserUrl.Text = targetUrl;
                    NavigateBrowser(targetUrl);
                }
                else
                {
                    txtBrowserUrl.Text = browserWebView.Source.ToString();
                    UpdateStatus(LanguageManager.Instance["Main_Status_BrowserMode"]);
                }
            }
            catch (Exception ex)
            {
                Logger.LogError("Error in SwitchToBrowserMode", ex);
            }
        }

        public void SwitchToAiMode()
        {
            try
            {
                _isBrowserMode = false;
                StopSimulateBrowsing();
                chkSimulateHuman.IsChecked = false;

                pnlBrowserModeControls.Visibility = Visibility.Collapsed;
                pnlAiModeControls.Visibility = Visibility.Visible;
                if (aiTabBar != null) aiTabBar.Visibility = Visibility.Visible;
                pnlBottomAiActions.Visibility = Visibility.Visible;

                if (browserWebView != null)
                {
                    browserWebView.Visibility = Visibility.Collapsed;
                }

                UpdateTabVisibilities();
                RefreshAiTabBar();

                if (GetActiveAiTabSession() == null)
                {
                    var active = _settings?.Platforms?.FirstOrDefault(p => p.Id == _activeTabPlatformId)
                              ?? _settings?.GetActivePlatform();
                    if (active != null)
                    {
                        _ = ActivatePlatformTabAsync(active, persistSelection: false);
                    }
                }
                else
                {
                    TouchActiveTab();
                    UpdateStatus(LanguageManager.Instance["Main_Status_Ready"]);
                }
            }
            catch (Exception ex)
            {
                Logger.LogError("Error in SwitchToAiMode", ex);
            }
        }

        private void NavigateBrowser(string rawUrl)
        {
            if (string.IsNullOrWhiteSpace(rawUrl)) return;
            string url = rawUrl.Trim();

            if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) &&
                !url.StartsWith("about:", StringComparison.OrdinalIgnoreCase) &&
                !url.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
            {
                url = "https://" + url;
            }

            txtBrowserUrl.Text = url;
            _settings.BrowserModeLastUrl = url;
            SettingsService.Instance.Save(_settings);

            if (browserWebView?.CoreWebView2 != null)
            {
                browserWebView.CoreWebView2.Navigate(url);
            }
        }

        private void BtnSwitchToBrowser_Click(object sender, RoutedEventArgs e)
        {
            SwitchToBrowserMode();
        }

        private void BtnSwitchToAi_Click(object sender, RoutedEventArgs e)
        {
            SwitchToAiMode();
        }

        private void TxtBrowserUrl_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                NavigateBrowser(txtBrowserUrl.Text);
            }
        }

        private void BtnBrowserGo_Click(object sender, RoutedEventArgs e)
        {
            NavigateBrowser(txtBrowserUrl.Text);
        }

        private void BtnBrowserRefresh_Click(object sender, RoutedEventArgs e)
        {
            if (browserWebView?.CoreWebView2 != null)
            {
                browserWebView.CoreWebView2.Reload();
            }
        }

        private void ChkSimulateHuman_Click(object sender, RoutedEventArgs e)
        {
            if (chkSimulateHuman.IsChecked == true)
            {
                StartSimulateBrowsing();
            }
            else
            {
                StopSimulateBrowsing();
            }
        }

        private void StartSimulateBrowsing()
        {
            StopSimulateBrowsing();

            if (browserWebView?.CoreWebView2 == null || !_isBrowserMode) return;

            string currentUrl = browserWebView.Source?.ToString();
            var autoConfig = AutoVisitService.Instance.FindMatchingConfig(currentUrl, _settings?.AutoVisitConfigs);

            if (autoConfig != null)
            {
                AutoVisitService.Instance.Start(
                    browserWebView,
                    autoConfig,
                    _settings,
                    status => UpdateStatus(status),
                    () => chkSimulateHuman.IsChecked == true && _isBrowserMode);
            }
            else
            {
                _simulateBrowsingCts = new System.Threading.CancellationTokenSource();
                _ = RunSimulateBrowsingLoopAsync(_simulateBrowsingCts.Token);
            }
        }

        private void StopSimulateBrowsing()
        {
            AutoVisitService.Instance.Stop();

            if (_simulateBrowsingCts != null)
            {
                try
                {
                    _simulateBrowsingCts.Cancel();
                    _simulateBrowsingCts.Dispose();
                }
                catch { }
                _simulateBrowsingCts = null;
            }
            if (_isBrowserMode)
            {
                UpdateStatus(LanguageManager.Instance["Main_Status_SimulateStopped"]);
            }
        }


        private async Task RunSimulateBrowsingLoopAsync(System.Threading.CancellationToken ct)
        {
            while (!ct.IsCancellationRequested && chkSimulateHuman.IsChecked == true && _isBrowserMode)
            {
                double minSec = Math.Max(0.1, _settings.SimulateVisitMinIntervalSeconds);
                double maxSec = Math.Max(minSec, _settings.SimulateVisitMaxIntervalSeconds);
                double intervalSec = minSec + _random.NextDouble() * (maxSec - minSec);
                int delayMs = (int)(intervalSec * 1000);

                try
                {
                    await Task.Delay(delayMs, ct);
                }
                catch (TaskCanceledException)
                {
                    break;
                }

                if (ct.IsCancellationRequested || chkSimulateHuman.IsChecked != true || !_isBrowserMode)
                    break;

                int minPx = Math.Max(1, _settings.SimulateVisitMinScrollDistance);
                int maxPx = Math.Max(minPx, _settings.SimulateVisitMaxScrollDistance);
                int distance = _random.Next(minPx, maxPx + 1);

                if (browserWebView?.CoreWebView2 != null)
                {
                    try
                    {
                        string script = $"(function() {{ window.scrollBy({{ top: {distance}, behavior: 'smooth' }}); }})();";
                        await browserWebView.CoreWebView2.ExecuteScriptAsync(script);
                        UpdateStatus(LanguageManager.Instance.GetString("Main_Status_SimulateActive", intervalSec.ToString("0.0"), distance));
                    }
                    catch (Exception ex)
                    {
                        Logger.LogError("Error executing simulation scroll script", ex);
                    }
                }
            }
        }

        #endregion

        private Point _dragStartPoint;
        private bool _isPotentialDrag;

        private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ClickCount == 2)
            {
                _isPotentialDrag = false;
                ToggleMaximize();
                return;
            }

            if (e.ButtonState == MouseButtonState.Pressed)
            {
                if (this.WindowState == WindowState.Maximized)
                {
                    _isPotentialDrag = true;
                    _dragStartPoint = e.GetPosition(this);
                }
                else
                {
                    this.DragMove();
                }
            }
        }

        private void TitleBar_MouseMove(object sender, MouseEventArgs e)
        {
            if (_isPotentialDrag && e.LeftButton == MouseButtonState.Pressed)
            {
                Point currentPoint = e.GetPosition(this);
                Vector diff = _dragStartPoint - currentPoint;
                if (Math.Abs(diff.X) > SystemParameters.MinimumHorizontalDragDistance ||
                    Math.Abs(diff.Y) > SystemParameters.MinimumVerticalDragDistance)
                {
                    _isPotentialDrag = false;

                    var screenPos = PointToScreen(currentPoint);
                    double percentX = currentPoint.X / this.ActualWidth;

                    this.WindowState = WindowState.Normal;
                    this.Left = screenPos.X - (this.RestoreBounds.Width * percentX);
                    this.Top = screenPos.Y - _dragStartPoint.Y;

                    this.DragMove();
                }
            }
        }

        private void TitleBar_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            _isPotentialDrag = false;
        }

        private void BtnMaximize_Click(object sender, RoutedEventArgs e)
        {
            ToggleMaximize();
        }

        private void ToggleMaximize()
        {
            this.WindowState = this.WindowState == WindowState.Maximized
                ? WindowState.Normal
                : WindowState.Maximized;
        }

        private void MainWindow_StateChanged(object sender, EventArgs e)
        {
            UpdateMaximizeRestoreState();

            if (!_isWindowSizeLoaded || _settings == null) return;

            if (this.WindowState == WindowState.Maximized)
            {
                _settings.WindowMaximized = true;
                _saveWindowSizeTimer?.Stop();
                _saveWindowSizeTimer?.Start();
            }
            else if (this.WindowState == WindowState.Normal)
            {
                _settings.WindowMaximized = false;
                if (this.ActualWidth > 0 && this.ActualHeight > 0)
                {
                    _settings.WindowWidth = Math.Round(this.ActualWidth);
                    _settings.WindowHeight = Math.Round(this.ActualHeight);
                }
                _saveWindowSizeTimer?.Stop();
                _saveWindowSizeTimer?.Start();
            }
        }

        private void MainWindow_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (!_isWindowSizeLoaded || _settings == null) return;

            if (this.WindowState == WindowState.Normal)
            {
                if (this.ActualWidth > 0 && this.ActualHeight > 0)
                {
                    _settings.WindowWidth = Math.Round(this.ActualWidth);
                    _settings.WindowHeight = Math.Round(this.ActualHeight);
                    _settings.WindowMaximized = false;
                    _saveWindowSizeTimer?.Stop();
                    _saveWindowSizeTimer?.Start();
                }
            }
        }

        public void SaveWindowSize()
        {
            if (!_isWindowSizeLoaded || _settings == null) return;

            try
            {
                _saveWindowSizeTimer?.Stop();

                if (this.WindowState == WindowState.Normal)
                {
                    if (this.ActualWidth > 0 && this.ActualHeight > 0)
                    {
                        _settings.WindowWidth = Math.Round(this.ActualWidth);
                        _settings.WindowHeight = Math.Round(this.ActualHeight);
                    }
                    _settings.WindowMaximized = false;
                }
                else if (this.WindowState == WindowState.Maximized)
                {
                    _settings.WindowMaximized = true;
                    if (this.RestoreBounds.Width > 0 && this.RestoreBounds.Height > 0)
                    {
                        _settings.WindowWidth = Math.Round(this.RestoreBounds.Width);
                        _settings.WindowHeight = Math.Round(this.RestoreBounds.Height);
                    }
                }

                SettingsService.Instance.Save(_settings);
            }
            catch (Exception ex)
            {
                Logger.LogError("Failed to save window size", ex);
            }
        }

        private void UpdateMaximizeRestoreState()
        {
            if (this.WindowState == WindowState.Maximized)
            {
                if (pathMaximize != null)
                    pathMaximize.Data = Geometry.Parse("M 2.5,0.5 L 9.5,0.5 L 9.5,7.5 L 7.5,7.5 M 2.5,2.5 L 2.5,0.5 M 0.5,2.5 L 7.5,2.5 L 7.5,9.5 L 0.5,9.5 Z");
                if (btnMaximize != null)
                    btnMaximize.ToolTip = LanguageManager.Instance["Main_Restore"];
                if (mainBorder != null)
                {
                    mainBorder.CornerRadius = new CornerRadius(0);
                    mainBorder.BorderThickness = new Thickness(0);
                }
            }
            else if (this.WindowState == WindowState.Normal)
            {
                if (pathMaximize != null)
                    pathMaximize.Data = Geometry.Parse("M 0.5,0.5 L 9.5,0.5 L 9.5,9.5 L 0.5,9.5 Z");
                if (btnMaximize != null)
                    btnMaximize.ToolTip = LanguageManager.Instance["Main_Maximize"];
                if (mainBorder != null)
                {
                    mainBorder.CornerRadius = new CornerRadius(8);
                    mainBorder.BorderThickness = new Thickness(1);
                }
            }
        }

        private void BtnSettings_Click(object sender, RoutedEventArgs e)
        {
            ShowSettings();
        }

        private void UpdateCheckService_UpdateAvailable(object sender, UpdateCheckService.UpdateInfo info)
        {
            Dispatcher.Invoke(() => ShowUpdateIndicator(info));
        }

        private void LanguageManager_LanguageChanged(object sender, EventArgs e)
        {
            // 提示文案带版本号，无法通过绑定自动刷新
            ShowUpdateIndicator(_availableUpdate);
            UpdateMaximizeRestoreState();
            LoadQuickActions();
            RefreshAiTabBar();

            if (_settings?.EnableContextMenu == true)
            {
                FileContextMenuService.SetContextMenuEnabled(true, _settings.Actions);
            }
        }

        /// <summary>
        /// 显示/隐藏标题栏的新版本提示
        /// </summary>
        private void ShowUpdateIndicator(UpdateCheckService.UpdateInfo info)
        {
            _availableUpdate = info;

            if (info == null)
            {
                btnUpdate.Visibility = Visibility.Collapsed;
                btnUpdate.ToolTip = null;
                return;
            }

            btnUpdate.ToolTip = LanguageManager.Instance.GetString("Main_UpdateAvailable_Tip", info.LatestVersion, info.CurrentVersion);
            btnUpdate.Visibility = Visibility.Visible;
        }

        private void BtnUpdate_Click(object sender, RoutedEventArgs e)
        {
            UpdateCheckService.OpenUpdatePage(_availableUpdate?.UpdateUrl);
        }

        public async void ShowSettings(int initialTabIndex = 0)
        {
            try
            {
                if (_currentSettingsWindow != null && _currentSettingsWindow.IsLoaded)
                {
                    _currentSettingsWindow.SelectTab(initialTabIndex);
                    _currentSettingsWindow.Activate();
                    return;
                }

                if (!this.IsVisible)
                {
                    ShowAndActivate();
                }

                _currentSettingsWindow = new SettingsWindow(initialTabIndex);
                _currentSettingsWindow.Owner = this;
                bool saved = _currentSettingsWindow.ShowDialog() == true;
                bool openBatchImage = saved && _currentSettingsWindow.OpenBatchImageRequested;
                if (saved)
                {
                    _settings = SettingsService.Instance.Load();
                    RegisterHotkeys();
                    UpdateTextSelectionServiceState();
                    LoadPlatforms();
                    LoadQuickActions();

                    ((App)Application.Current)?.UpdateTrayMenu();

                    // Reconcile all AI tabs with updated platform/proxy/auto-close settings
                    await ReconcileTabsAfterSettingsSavedAsync();

                    // Check if proxy settings changed for simulation visit / browser mode
                    bool browserNeedProxy = ShouldSimulateVisitUseProxy();
                    string currentProxyServer = _settings.ProxyServer?.Trim() ?? "";
                    bool browserProxyChanged = (browserNeedProxy != _currentBrowserWebViewUsesProxy) ||
                                               (browserNeedProxy && _currentBrowserProxyServer != currentProxyServer);
                    if (browserWebView != null && browserProxyChanged)
                    {
                        if (_isBrowserMode)
                        {
                            string currentUrl = browserWebView.Source?.ToString() ?? _settings.BrowserModeLastUrl;
                            DestroyBrowserWebView();
                            await EnsureBrowserWebViewReadyAsync();
                            if (browserWebView?.CoreWebView2 != null && !string.IsNullOrWhiteSpace(currentUrl))
                            {
                                browserWebView.Visibility = Visibility.Visible;
                                browserWebView.CoreWebView2.Navigate(currentUrl);
                            }
                        }
                        else
                        {
                            DestroyBrowserWebView();
                        }
                    }
                }
                _currentSettingsWindow = null;

                if (openBatchImage)
                {
                    var batchAction = _settings?.Actions?.FirstOrDefault(a => a.IsBatchImage);
                    if (batchAction != null) OpenBatchImage(batchAction, withoutCsv: true);
                }
            }
            catch (Exception ex)
            {
                Logger.LogError("Error in ShowSettings", ex);
            }
        }

        public void RefreshSettings()
        {
            SaveWindowSize();
            _settings = SettingsService.Instance.Load();
            UpdateTextSelectionServiceState();
            LoadQuickActions();
            ((App)Application.Current)?.UpdateTrayMenu();
        }

        private void BtnMinimize_Click(object sender, RoutedEventArgs e)
        {
            SaveWindowSize();
            this.Hide();
            OnMainWindowHidden();
        }

        private void BtnClose_Click(object sender, RoutedEventArgs e)
        {
            SaveWindowSize();
            this.Hide();
            OnMainWindowHidden();
        }

        protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
        {
            SaveWindowSize();
            if (!IsExiting)
            {
                e.Cancel = true;
                this.Hide();
                OnMainWindowHidden();
                return;
            }
            base.OnClosing(e);
        }

        protected override void OnClosed(EventArgs e)
        {
            SaveWindowSize();
            IsClosed = true;
            StopTabIdleTimer();
            this.SizeChanged -= MainWindow_SizeChanged;
            this.StateChanged -= MainWindow_StateChanged;
            // 静态事件会持有窗口引用，窗口可能被重建，必须解绑
            UpdateCheckService.UpdateAvailable -= UpdateCheckService_UpdateAvailable;
            LanguageManager.Instance.LanguageChanged -= LanguageManager_LanguageChanged;
            CloseScreenshotOverlayOnly();
            CloseAllTabSessions();
            DestroyBrowserWebView();
            base.OnClosed(e);
        }

        private void UpdateStatus(string message)
        {
            txtStatus.Text = message;
        }
    }
}
