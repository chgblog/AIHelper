// Copyright (C) 2026 chgblog
// SPDX-License-Identifier: GPL-3.0
using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Windows.Shapes;
using AIHelper.Models;
using AIHelper.Services;

namespace AIHelper.Views
{
    public partial class SelectionToolbarWindow : Window
    {
        private string _selectedText;
        private string _currentFilePath;
        private bool _isForFile;
        private bool _isForScreenshot;
        private BitmapSource _screenshotImage;
        private Rect _screenshotSelectionScreenRect;
        private bool _disableAutoHide;
        private bool _isMosaicMode;
        private int _mosaicBrushSize = ScreenshotService.DefaultMosaicBrushSize;
        private bool _canUndoMosaic;
        private Button _mosaicUndoButton;
        private List<ActionItem> _actions;
        private DispatcherTimer _autoHideTimer;
        private Point _currentScreenPos;
        private bool _isExpanded;
        private int _autoHideSeconds = 3;
        private int _copyMode = 0;
        private const int MaxInitialActions = 5;
        private const int MaxActionsPerRowInMore = 6;

        private static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
        private const uint SWP_NOSIZE = 0x0001;
        private const uint SWP_NOMOVE = 0x0002;
        private const uint SWP_NOACTIVATE = 0x0010;

        [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
        [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

        private readonly IntPtr _hwnd;
        private volatile bool _isToolbarVisible;
        private bool _isHiding;
        private int _hideAnimationId;

        public event Action<ActionItem, string> ActionRequested;
        public event Action<ActionItem, string> FileActionRequested;
        public event Action<ActionItem, BitmapSource> ScreenshotActionRequested;
        public event Action<BitmapSource> ScreenshotSaveRequested;
        public event Action ScreenshotCopied;
        public event Action ScreenshotDismissed;
        public event Action<bool, int> ScreenshotMosaicModeChanged;
        public event Action<int> ScreenshotMosaicBrushSizeChanged;
        public event Action ScreenshotMosaicUndoRequested;

        public SelectionToolbarWindow()
        {
            InitializeComponent();

            _hwnd = new System.Windows.Interop.WindowInteropHelper(this).EnsureHandle();

            _autoHideTimer = new DispatcherTimer();
            _autoHideTimer.Interval = TimeSpan.FromSeconds(_autoHideSeconds);
            _autoHideTimer.Tick += (s, e) =>
            {
                try
                {
                    HideToolbar();
                }
                catch (Exception ex)
                {
                    Logger.LogError("SelectionToolbarWindow: Auto hide failed.", ex);
                }
            };
        }

        /// <summary>
        /// 获取工具条按钮的显示内容：有图标时仅显示图标，无图标时显示操作名称
        /// </summary>
        internal static string GetButtonDisplayContent(string icon, string name)
        {
            return !string.IsNullOrWhiteSpace(icon) ? icon.Trim() : (name ?? string.Empty);
        }

        /// <summary>
        /// 计算工具条在不同状态下的布局结构（行与各按钮显示文本），供自动化测试与逻辑校验
        /// </summary>
        internal static List<List<string>> ComputeButtonLayout(List<ActionItem> actions, bool isExpanded, int copyMode)
        {
            return ComputeButtonLayout(actions, isExpanded, copyMode, isForScreenshot: false);
        }

        internal static List<List<string>> ComputeButtonLayout(List<ActionItem> actions, bool isExpanded, int copyMode, bool isForScreenshot)
        {
            var result = new List<List<string>>();
            var sortedActions = actions?.Where(a => a != null).OrderBy(a => a.SortOrder).ToList() ?? new List<ActionItem>();
            bool hasActions = sortedActions.Count > 0;

            if (!hasActions && !isForScreenshot && (copyMode == 0 || isExpanded))
            {
                return result;
            }

            if (isExpanded)
            {
                var row = new List<string> { "◀" };
                var remaining = sortedActions.Skip(MaxInitialActions).ToList();
                int firstRowCount = Math.Min(remaining.Count, MaxActionsPerRowInMore);
                for (int i = 0; i < firstRowCount; i++)
                {
                    row.Add(GetButtonDisplayContent(remaining[i].Icon, remaining[i].Name));
                }
                result.Add(row);

                if (remaining.Count > MaxActionsPerRowInMore)
                {
                    for (int i = MaxActionsPerRowInMore; i < remaining.Count; i += MaxActionsPerRowInMore)
                    {
                        var nextRow = new List<string>();
                        int count = Math.Min(MaxActionsPerRowInMore, remaining.Count - i);
                        for (int j = 0; j < count; j++)
                        {
                            nextRow.Add(GetButtonDisplayContent(remaining[i + j].Icon, remaining[i + j].Name));
                        }
                        result.Add(nextRow);
                    }
                }
            }
            else
            {
                var row = new List<string>();
                if (isForScreenshot)
                {
                    row.Add("▦");
                    row.Add("📋");
                    row.Add("💾");
                    row.Add("📝");
                }
                if (!isForScreenshot && copyMode == 1)
                {
                    row.Add("📋");
                }

                if (hasActions)
                {
                    bool hasMore = sortedActions.Count > MaxInitialActions;
                    var display = hasMore ? sortedActions.Take(MaxInitialActions) : sortedActions;
                    foreach (var a in display)
                    {
                        row.Add(GetButtonDisplayContent(a.Icon, a.Name));
                    }
                    if (hasMore)
                    {
                        row.Add("更多 ▾");
                    }
                }

                if (!isForScreenshot && copyMode == 2)
                {
                    row.Add("📋");
                }

                result.Add(row);
            }

            return result;
        }

        internal int RowCountForTesting => buttonPanel?.Children.Count ?? 0;
        internal bool IsExpandedForTesting => _isExpanded;

        internal List<List<string>> GetCurrentVisualButtonLayoutForTesting()
        {
            var result = new List<List<string>>();
            if (buttonPanel == null) return result;

            foreach (UIElement child in buttonPanel.Children)
            {
                if (child is StackPanel rowPanel)
                {
                    var rowTexts = new List<string>();
                    foreach (UIElement rowChild in rowPanel.Children)
                    {
                        if (rowChild is Button btn && btn.Content is string text)
                        {
                            rowTexts.Add(text);
                        }
                    }
                    result.Add(rowTexts);
                }
            }
            return result;
        }

        internal List<List<(string Content, string ToolTip)>> GetCurrentVisualButtonsWithTooltipsForTesting()
        {
            var result = new List<List<(string Content, string ToolTip)>>();
            if (buttonPanel == null) return result;

            foreach (UIElement child in buttonPanel.Children)
            {
                if (child is StackPanel rowPanel)
                {
                    var rowItems = new List<(string Content, string ToolTip)>();
                    foreach (UIElement rowChild in rowPanel.Children)
                    {
                        if (rowChild is Button btn && btn.Content is string text)
                        {
                            rowItems.Add((text, btn.ToolTip as string));
                        }
                    }
                    result.Add(rowItems);
                }
            }
            return result;
        }

        internal bool ClickVisualButtonByContentForTesting(string content)
        {
            if (buttonPanel == null) return false;
            foreach (UIElement child in buttonPanel.Children)
            {
                if (child is StackPanel rowPanel)
                {
                    foreach (UIElement rowChild in rowPanel.Children)
                    {
                        if (rowChild is Button btn && string.Equals(btn.Content as string, content, StringComparison.Ordinal))
                        {
                            btn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            return true;
                        }
                    }
                }
            }
            return false;
        }

        internal void TriggerMoreClickForTesting()
        {
            _isExpanded = true;
            BuildButtons();
        }

        internal void TriggerBackClickForTesting()
        {
            _isExpanded = false;
            BuildButtons();
        }

        internal void SetupForTesting(List<ActionItem> actions, int copyMode = 0, bool isExpanded = false, bool isForScreenshot = false, bool isForFile = false, BitmapSource screenshotImage = null)
        {
            _actions = actions?.Where(a => a != null).OrderBy(a => a.SortOrder).ToList();
            _copyMode = copyMode;
            _isExpanded = isExpanded;
            _isForScreenshot = isForScreenshot;
            _isForFile = isForFile;
            _screenshotImage = screenshotImage;
            BuildButtons();
        }

        /// <summary>
        /// 显示划词工具条
        /// </summary>
        /// <param name="text">选中的文字</param>
        /// <param name="screenPos">鼠标屏幕坐标</param>
        /// <param name="actions">可用操作列表</param>
        /// <param name="autoHideSeconds">自动消失秒数</param>
        /// <param name="copyMode">复制按钮模式 (0: 不开启, 1: 开启且在第一个, 2: 开启且在最后一个)</param>
        public void ShowAt(string text, System.Windows.Point screenPos, List<ActionItem> actions, int autoHideSeconds = 3, int copyMode = 0)
        {
            try
            {
                _isHiding = false;
                ++_hideAnimationId;
                _isForFile = false;
                _isForScreenshot = false;
                _screenshotImage = null;
                _disableAutoHide = false;
                _isMosaicMode = false;
                _canUndoMosaic = false;
                _currentFilePath = null;
                _selectedText = text;
                _autoHideSeconds = autoHideSeconds > 0 ? autoHideSeconds : 3;
                _actions = actions?.Where(a => a != null).OrderBy(a => a.SortOrder).ToList();
                _currentScreenPos = screenPos;
                _isExpanded = false;
                _copyMode = copyMode;

                BuildButtons();
                PositionWindow(_currentScreenPos);

                this.BeginAnimation(Window.OpacityProperty, null);
                this.Show();
                _isToolbarVisible = true;
                _autoHideTimer.Interval = TimeSpan.FromSeconds(_autoHideSeconds);
                StartAutoHideTimer();
                PlayShowAnimation();
            }
            catch (Exception ex)
            {
                Logger.LogError("SelectionToolbarWindow: ShowAt failed.", ex);
            }
        }

        /// <summary>
        /// 显示文件快捷处理工具条
        /// </summary>
        /// <param name="filePath">文件路径</param>
        /// <param name="screenPos">鼠标屏幕坐标</param>
        /// <param name="actions">可用操作列表</param>
        /// <param name="autoHideSeconds">自动消失秒数</param>
        /// <param name="copyMode">复制按钮模式 (0: 不开启, 1: 开启且在第一个, 2: 开启且在最后一个)</param>
        /// <param name="isExpanded">是否直接展开显示全部操作</param>
        public void ShowForFile(string filePath, System.Windows.Point screenPos, List<ActionItem> actions, int autoHideSeconds = 3, int copyMode = 0, bool isExpanded = false)
        {
            try
            {
                _isHiding = false;
                ++_hideAnimationId;
                _isForFile = true;
                _isForScreenshot = false;
                _screenshotImage = null;
                _disableAutoHide = false;
                _isMosaicMode = false;
                _canUndoMosaic = false;
                _currentFilePath = filePath;
                _selectedText = null;
                _autoHideSeconds = autoHideSeconds > 0 ? autoHideSeconds : 3;
                _actions = actions?.Where(a => a != null).OrderBy(a => a.SortOrder).ToList();
                _currentScreenPos = screenPos;
                _isExpanded = isExpanded;
                _copyMode = copyMode;

                BuildButtons();
                PositionWindow(_currentScreenPos);

                this.BeginAnimation(Window.OpacityProperty, null);
                this.Show();
                _isToolbarVisible = true;
                _autoHideTimer.Interval = TimeSpan.FromSeconds(_autoHideSeconds);
                StartAutoHideTimer();
                PlayShowAnimation();
            }
            catch (Exception ex)
            {
                Logger.LogError("SelectionToolbarWindow: ShowForFile failed.", ex);
            }
        }

        /// <summary>
        /// 在截图选区下方显示工具条（最前面包含马赛克、复制、保存图片、提取文字按钮，不自动隐藏）
        /// </summary>
        public void ShowForScreenshot(BitmapSource image, Rect selectionScreenRect, List<ActionItem> actions, int copyMode = 0)
        {
            try
            {
                if (image == null) return;

                _isHiding = false;
                ++_hideAnimationId;
                _isForFile = false;
                _isForScreenshot = true;
                _screenshotImage = image;
                _screenshotSelectionScreenRect = selectionScreenRect;
                _disableAutoHide = true;
                _isMosaicMode = false;
                _canUndoMosaic = false;
                _currentFilePath = null;
                _selectedText = null;
                _actions = actions?.Where(a => a != null).OrderBy(a => a.SortOrder).ToList();
                _isExpanded = false;
                _copyMode = copyMode;

                StopAutoHideTimer();
                BuildButtons();
                PositionWindowBelowRect(_screenshotSelectionScreenRect);

                this.BeginAnimation(Window.OpacityProperty, null);
                this.Show();
                // 确保工具条位于全屏截图遮罩之上
                this.Topmost = false;
                this.Topmost = true;
                // 首次显示后按实际渲染尺寸再对齐一次，避免首次测量偏差
                PositionWindowBelowRect(_screenshotSelectionScreenRect);

                _isToolbarVisible = true;
                EnsureAboveOverlay();
                PlayShowAnimation();
            }
            catch (Exception ex)
            {
                Logger.LogError("SelectionToolbarWindow: ShowForScreenshot failed.", ex);
            }
        }

        /// <summary>
        /// 更新当前截图图像（例如用户打马赛克或撤销后实时同步，确保后续 AI 操作/保存/复制使用最新图像）
        /// </summary>
        public void UpdateScreenshotImage(BitmapSource image)
        {
            if (_isForScreenshot && image != null)
            {
                _screenshotImage = image;
            }
        }

        /// <summary>
        /// 在不重播入场动画的前提下实时更新截图图像与工具条位置（适用于键盘微调选区位置）
        /// </summary>
        public void UpdateScreenshotSelection(BitmapSource image, Rect selectionScreenRect)
        {
            if (!_isForScreenshot || !IsToolbarVisible) return;
            try
            {
                if (image != null)
                {
                    _screenshotImage = image;
                }
                _screenshotSelectionScreenRect = selectionScreenRect;
                PositionWindowBelowRect(_screenshotSelectionScreenRect);
                EnsureAboveOverlay();
            }
            catch (Exception ex)
            {
                Logger.LogError("SelectionToolbarWindow: UpdateScreenshotSelection failed.", ex);
            }
        }

        /// <summary>
        /// 在不抢占焦点的前提下将工具条置顶到截图覆盖层之上（避免点击覆盖层打马赛克时工具条被遮挡）
        /// </summary>
        public void EnsureAboveOverlay()
        {
            if (!_isForScreenshot || !IsToolbarVisible || _hwnd == IntPtr.Zero) return;
            try
            {
                SetWindowPos(_hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
            }
            catch (Exception ex)
            {
                Logger.LogError("SelectionToolbarWindow: EnsureAboveOverlay failed.", ex);
            }
        }

        /// <summary>
        /// 更新马赛克撤销按钮可用状态
        /// </summary>
        public void SetMosaicUndoAvailable(bool canUndo)
        {
            _canUndoMosaic = canUndo;
            if (_mosaicUndoButton != null)
            {
                _mosaicUndoButton.IsEnabled = canUndo;
            }
        }

        /// <summary>
        /// 从覆盖层（如右键）退出马赛克模式时同步刷新工具条状态
        /// </summary>
        public void ExitMosaicModeFromOverlay()
        {
            if (!_isForScreenshot || !_isMosaicMode) return;
            _isMosaicMode = false;
            BuildButtons();
            RepositionForCurrentMode();
        }

        /// <summary>
        /// 立即隐藏工具条（无渐隐动画，适用于截图重新框选或退出）
        /// </summary>
        public void HideImmediately()
        {
            _isHiding = false;
            _isToolbarVisible = false;
            _isMosaicMode = false;
            _canUndoMosaic = false;
            ++_hideAnimationId;
            StopAutoHideTimer();
            this.BeginAnimation(Window.OpacityProperty, null);
            this.Opacity = 0;
            if (this.Visibility == Visibility.Visible)
            {
                this.Hide();
            }
        }

        /// <summary>
        /// 隐藏工具条
        /// </summary>
        public void HideToolbar()
        {
            if (this.Visibility != Visibility.Visible || _isHiding) return;
            _isHiding = true;
            _isToolbarVisible = false;
            StopAutoHideTimer();
            int currentHideId = ++_hideAnimationId;
            PlayHideAnimation(() =>
            {
                if (_hideAnimationId == currentHideId)
                {
                    this.Hide();
                    _isHiding = false;
                }
            });
        }

        /// <summary>
        /// 获取工具条当前是否处于显示状态（非隐藏且非正在退出隐藏中）
        /// </summary>
        public bool IsToolbarVisible => _isToolbarVisible && !_isHiding;

        /// <summary>
        /// 判断屏幕物理坐标点是否在指定矩形范围内
        /// </summary>
        internal static bool IsPointInRect(Point screenPoint, Win32Api.RECT rect)
        {
            return screenPoint.X >= rect.Left && screenPoint.X <= rect.Right &&
                   screenPoint.Y >= rect.Top && screenPoint.Y <= rect.Bottom;
        }

        /// <summary>
        /// 判断屏幕物理坐标点是否在工具条窗口区域内
        /// </summary>
        public bool IsPointInside(Point screenPoint)
        {
            if (!IsToolbarVisible || _hwnd == IntPtr.Zero) return false;

            try
            {
                if (Win32Api.GetWindowRect(_hwnd, out Win32Api.RECT rect))
                {
                    return IsPointInRect(screenPoint, rect);
                }
            }
            catch (Exception ex)
            {
                Logger.LogError("SelectionToolbarWindow: IsPointInside check failed.", ex);
            }

            return false;
        }

        protected override void OnClosed(EventArgs e)
        {
            _isToolbarVisible = false;
            base.OnClosed(e);
        }

        private void Window_PreviewMouseRightButtonDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            if (_isForScreenshot && _isMosaicMode)
            {
                _isMosaicMode = false;
                BuildButtons();
                RepositionForCurrentMode();
                ScreenshotMosaicModeChanged?.Invoke(false, _mosaicBrushSize);
                e.Handled = true;
                return;
            }

            bool wasScreenshot = _isForScreenshot;
            HideToolbar();
            if (wasScreenshot)
            {
                ScreenshotDismissed?.Invoke();
            }
            e.Handled = true;
        }

        private void BuildButtons()
        {
            buttonPanel.Children.Clear();
            _mosaicUndoButton = null;
            bool hasActions = _actions != null && _actions.Count > 0;
            if (!hasActions && !_isForScreenshot && (_copyMode == 0 || _isExpanded)) return;

            StackPanel currentRow = null;
            bool isFirstInRow = true;

            StackPanel CreateRow()
            {
                var row = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    SnapsToDevicePixels = true,
                    UseLayoutRounding = true
                };
                if (buttonPanel.Children.Count > 0)
                {
                    row.Margin = new Thickness(0, 3, 0, 0);
                }
                buttonPanel.Children.Add(row);
                isFirstInRow = true;
                return row;
            }

            void AddButtonToRow(StackPanel row, Button btn)
            {
                if (!isFirstInRow)
                {
                    var sep = new Rectangle { Style = (Style)FindResource("SeparatorStyle") };
                    row.Children.Add(sep);
                }
                row.Children.Add(btn);
                isFirstInRow = false;
            }

            Button CreateMosaicButton()
            {
                string mosaicText = LanguageManager.Instance["SelectionToolbar_Mosaic"];
                if (string.IsNullOrEmpty(mosaicText)) mosaicText = "马赛克";

                var btn = new Button
                {
                    Content = "▦",
                    ToolTip = mosaicText,
                    Style = (Style)FindResource(_isMosaicMode ? "ToolbarButtonActiveStyle" : "ToolbarButtonStyle")
                };

                btn.Click += (s, e) => {
                    try
                    {
                        _isMosaicMode = !_isMosaicMode;
                        BuildButtons();
                        RepositionForCurrentMode();
                        ScreenshotMosaicModeChanged?.Invoke(_isMosaicMode, _mosaicBrushSize);
                    }
                    catch (Exception ex)
                    {
                        Logger.LogError("SelectionToolbarWindow: Toggle mosaic mode failed.", ex);
                    }
                };

                return btn;
            }

            Button CreateExtractTextButton()
            {
                string extractText = LanguageManager.Instance["SelectionToolbar_ExtractText"];
                if (string.IsNullOrEmpty(extractText)) extractText = "提取文字";

                var btn = new Button
                {
                    Content = "📝",
                    ToolTip = extractText,
                    Style = (Style)FindResource("ToolbarButtonStyle")
                };

                btn.Click += (s, e) => {
                    try
                    {
                        var img = _screenshotImage;
                        var extractAction = ScreenshotService.CreateExtractTextAction();
                        HideImmediately();
                        if (img != null)
                        {
                            ScreenshotActionRequested?.Invoke(extractAction, img);
                        }
                    }
                    catch (Exception ex)
                    {
                        Logger.LogError("SelectionToolbarWindow: Extract text failed.", ex);
                    }
                };

                return btn;
            }

            UIElement CreateMosaicControlsRow()
            {
                string brushLabelText = LanguageManager.Instance["Screenshot_Mosaic_BrushSize"];
                if (string.IsNullOrEmpty(brushLabelText)) brushLabelText = "画笔大小";
                string undoText = LanguageManager.Instance["Screenshot_Mosaic_Undo"];
                if (string.IsNullOrEmpty(undoText)) undoText = "撤销";
                string confirmCopyText = LanguageManager.Instance["SelectionToolbar_Copy"];
                if (string.IsNullOrEmpty(confirmCopyText)) confirmCopyText = "保存到剪贴板";

                var container = new Border
                {
                    BorderBrush = new SolidColorBrush(Color.FromRgb(0x38, 0x38, 0x54)),
                    BorderThickness = new Thickness(0, 1, 0, 0),
                    Margin = new Thickness(2, 4, 2, 0),
                    Padding = new Thickness(6, 5, 4, 2),
                    SnapsToDevicePixels = true
                };

                var row = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    VerticalAlignment = VerticalAlignment.Center,
                    SnapsToDevicePixels = true
                };

                var label = new TextBlock
                {
                    Text = brushLabelText,
                    Foreground = new SolidColorBrush(Color.FromRgb(0xD0, 0xD0, 0xE8)),
                    FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI, sans-serif"),
                    FontSize = 12,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 8, 0)
                };

                double ComputePreviewBoxSize(int brushSize)
                {
                    double ratio = (double)(brushSize - ScreenshotService.MinMosaicBrushSize) /
                                   (ScreenshotService.MaxMosaicBrushSize - ScreenshotService.MinMosaicBrushSize);
                    return 6.0 + Math.Max(0.0, Math.Min(1.0, ratio)) * 12.0;
                }

                var previewHost = new Grid
                {
                    Width = 20,
                    Height = 20,
                    Margin = new Thickness(0, 0, 8, 0),
                    VerticalAlignment = VerticalAlignment.Center
                };
                var previewSquare = new Border
                {
                    Width = ComputePreviewBoxSize(_mosaicBrushSize),
                    Height = ComputePreviewBoxSize(_mosaicBrushSize),
                    Background = new SolidColorBrush(Color.FromRgb(0x7C, 0x3A, 0xED)),
                    BorderBrush = Brushes.White,
                    BorderThickness = new Thickness(1),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    SnapsToDevicePixels = true
                };
                previewHost.Children.Add(previewSquare);

                var valueText = new TextBlock
                {
                    Text = $"{_mosaicBrushSize}px",
                    Foreground = Brushes.White,
                    FontFamily = new FontFamily("Consolas, Microsoft YaHei UI, Segoe UI, sans-serif"),
                    FontSize = 12,
                    Width = 34,
                    TextAlignment = TextAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(6, 0, 6, 0)
                };

                var slider = new Slider
                {
                    Minimum = ScreenshotService.MinMosaicBrushSize,
                    Maximum = ScreenshotService.MaxMosaicBrushSize,
                    Value = _mosaicBrushSize,
                    Width = 120,
                    TickFrequency = 2,
                    IsSnapToTickEnabled = true,
                    IsMoveToPointEnabled = true,
                    Focusable = false,
                    VerticalAlignment = VerticalAlignment.Center,
                    Cursor = System.Windows.Input.Cursors.Hand
                };
                slider.ValueChanged += (s, e) => {
                    int newSize = ScreenshotService.ClampMosaicBrushSize((int)Math.Round(e.NewValue));
                    if (newSize == _mosaicBrushSize) return;
                    _mosaicBrushSize = newSize;
                    valueText.Text = $"{_mosaicBrushSize}px";
                    double boxSize = ComputePreviewBoxSize(_mosaicBrushSize);
                    previewSquare.Width = boxSize;
                    previewSquare.Height = boxSize;
                    ScreenshotMosaicBrushSizeChanged?.Invoke(_mosaicBrushSize);
                };

                var sep = new Rectangle
                {
                    Width = 1,
                    Height = 16,
                    Margin = new Thickness(4, 0, 6, 0),
                    Fill = new SolidColorBrush(Color.FromRgb(0x38, 0x38, 0x54)),
                    VerticalAlignment = VerticalAlignment.Center,
                    SnapsToDevicePixels = true
                };

                var undoIcon = new System.Windows.Shapes.Path
                {
                    Data = Geometry.Parse("M 6,4 L 2,8 L 6,12 M 2.5,8 L 10.5,8 C 12.7,8 14,9.5 14,11.3 C 14,13 12.7,14 10.8,14 L 8,14"),
                    Stroke = Brushes.White,
                    StrokeThickness = 1.6,
                    StrokeStartLineCap = PenLineCap.Round,
                    StrokeEndLineCap = PenLineCap.Round,
                    StrokeLineJoin = PenLineJoin.Round,
                    Width = 14,
                    Height = 14,
                    Stretch = Stretch.Uniform,
                    SnapsToDevicePixels = true
                };

                var undoBtn = new Button
                {
                    Content = undoIcon,
                    ToolTip = undoText,
                    Style = (Style)FindResource("ToolbarButtonStyle"),
                    Padding = new Thickness(6, 4, 6, 4),
                    MinWidth = 28,
                    Height = 26,
                    IsEnabled = _canUndoMosaic
                };
                undoBtn.Click += (s, e) => {
                    try
                    {
                        ScreenshotMosaicUndoRequested?.Invoke();
                    }
                    catch (Exception ex)
                    {
                        Logger.LogError("SelectionToolbarWindow: Undo mosaic failed.", ex);
                    }
                };
                _mosaicUndoButton = undoBtn;

                var confirmCopyIcon = new System.Windows.Shapes.Path
                {
                    Data = Geometry.Parse("M 2.5,8.5 L 6.2,12.2 L 13.5,4.2"),
                    Stroke = new SolidColorBrush(Color.FromRgb(0x34, 0xD3, 0x99)),
                    StrokeThickness = 2.0,
                    StrokeStartLineCap = PenLineCap.Round,
                    StrokeEndLineCap = PenLineCap.Round,
                    StrokeLineJoin = PenLineJoin.Round,
                    Width = 14,
                    Height = 14,
                    Stretch = Stretch.Uniform,
                    SnapsToDevicePixels = true
                };

                var confirmCopyBtn = new Button
                {
                    Content = confirmCopyIcon,
                    ToolTip = confirmCopyText,
                    Style = (Style)FindResource("ToolbarButtonStyle"),
                    Padding = new Thickness(6, 4, 6, 4),
                    MinWidth = 28,
                    Height = 26
                };
                confirmCopyBtn.Click += (s, e) => {
                    bool copiedScreenshot = false;
                    try
                    {
                        if (_isForScreenshot && _screenshotImage != null)
                        {
                            ClipboardService.SetImage(_screenshotImage);
                            copiedScreenshot = true;
                        }
                    }
                    catch (Exception ex)
                    {
                        Logger.LogError("SelectionToolbarWindow: Confirm copy screenshot failed.", ex);
                    }
                    if (copiedScreenshot)
                    {
                        HideImmediately();
                        ScreenshotCopied?.Invoke();
                    }
                };

                row.Children.Add(label);
                row.Children.Add(previewHost);
                row.Children.Add(slider);
                row.Children.Add(valueText);
                row.Children.Add(sep);
                row.Children.Add(undoBtn);
                row.Children.Add(confirmCopyBtn);

                container.Child = row;
                return container;
            }

            Button CreateSaveImageButton()
            {
                string saveText = LanguageManager.Instance["SelectionToolbar_SaveImage"];
                if (string.IsNullOrEmpty(saveText)) saveText = "保存图片";

                var btn = new Button
                {
                    Content = "💾",
                    ToolTip = saveText,
                    Style = (Style)FindResource("ToolbarButtonStyle")
                };

                btn.Click += (s, e) => {
                    var img = _screenshotImage;
                    HideImmediately();
                    try
                    {
                        if (img != null)
                        {
                            ScreenshotSaveRequested?.Invoke(img);
                        }
                    }
                    catch (Exception ex)
                    {
                        Logger.LogError("SelectionToolbarWindow: Save image failed.", ex);
                    }
                };

                return btn;
            }

            Button CreateCopyButton()
            {
                string copyText = LanguageManager.Instance["SelectionToolbar_Copy"];
                if (string.IsNullOrEmpty(copyText)) copyText = "复制";

                var btn = new Button
                {
                    Content = "📋",
                    ToolTip = copyText,
                    Style = (Style)FindResource("ToolbarButtonStyle")
                };

                btn.Click += (s, e) => {
                    bool copiedScreenshot = false;
                    try
                    {
                        if (_isForScreenshot && _screenshotImage != null)
                        {
                            ClipboardService.SetImage(_screenshotImage);
                            copiedScreenshot = true;
                        }
                        else if (_isForFile)
                        {
                            ClipboardService.SetFileDropList(new[] { _currentFilePath });
                        }
                        else
                        {
                            ClipboardService.SetText(_selectedText);
                        }
                    }
                    catch (Exception ex)
                    {
                        Logger.LogError("SelectionToolbarWindow: Copy failed.", ex);
                    }
                    if (copiedScreenshot)
                    {
                        HideImmediately();
                        ScreenshotCopied?.Invoke();
                    }
                    else if (!_isForScreenshot)
                    {
                        HideToolbar();
                    }
                };

                return btn;
            }

            Button CreateActionButton(ActionItem action)
            {
                bool hasIcon = !string.IsNullOrWhiteSpace(action.Icon);
                var btn = new Button
                {
                    Content = GetButtonDisplayContent(action.Icon, action.Name),
                    ToolTip = hasIcon ? action.Name : null,
                    Tag = action,
                    Style = (Style)FindResource("ToolbarButtonStyle")
                };

                btn.Click += (s, e) => {
                    try
                    {
                        if (_isForScreenshot)
                        {
                            var img = _screenshotImage;
                            HideImmediately();
                            ScreenshotActionRequested?.Invoke(action, img);
                            return;
                        }
                        else if (_isForFile)
                        {
                            FileActionRequested?.Invoke(action, _currentFilePath);
                        }
                        else
                        {
                            ActionRequested?.Invoke(action, _selectedText);
                        }
                    }
                    catch (Exception ex)
                    {
                        Logger.LogError($"SelectionToolbarWindow: Action execution failed (action={action?.Name}, isForFile={_isForFile}, isForScreenshot={_isForScreenshot}).", ex);
                    }
                    HideToolbar();
                };

                return btn;
            }

            Button CreateMoreButton()
            {
                string moreText = LanguageManager.Instance["SelectionToolbar_More"];
                if (string.IsNullOrEmpty(moreText)) moreText = "更多 ▾";

                var moreBtn = new Button
                {
                    Content = moreText,
                    Style = (Style)FindResource("ToolbarButtonStyle")
                };

                moreBtn.Click += (s, e) => {
                    try
                    {
                        _isExpanded = true;
                        BuildButtons();
                        RepositionForCurrentMode();
                        if (!_disableAutoHide)
                        {
                            _autoHideTimer.Interval = TimeSpan.FromSeconds(_autoHideSeconds);
                            StartAutoHideTimer();
                        }
                    }
                    catch (Exception ex)
                    {
                        Logger.LogError("SelectionToolbarWindow: Expand failed.", ex);
                    }
                };

                return moreBtn;
            }

            Button CreateBackButton()
            {
                string backText = LanguageManager.Instance["SelectionToolbar_Back"];
                if (string.IsNullOrEmpty(backText)) backText = "返回";
                string backTooltip = backText.TrimStart('◀', '◂', '←', ' ');
                if (string.IsNullOrEmpty(backTooltip)) backTooltip = "返回";

                var backBtn = new Button
                {
                    Content = "◀",
                    ToolTip = backTooltip,
                    Style = (Style)FindResource("ToolbarButtonStyle")
                };

                backBtn.Click += (s, e) => {
                    try
                    {
                        _isExpanded = false;
                        BuildButtons();
                        RepositionForCurrentMode();
                        if (!_disableAutoHide)
                        {
                            _autoHideTimer.Interval = TimeSpan.FromSeconds(_autoHideSeconds);
                            StartAutoHideTimer();
                        }
                    }
                    catch (Exception ex)
                    {
                        Logger.LogError("SelectionToolbarWindow: Back to default failed.", ex);
                    }
                };

                return backBtn;
            }

            if (_isExpanded)
            {
                // 点击更多后：排除复制和前5项操作，第一项加返回，点击显示默认操作，剩余项操作超过6项显示多行
                var remainingActions = hasActions ? _actions.Skip(MaxInitialActions).ToList() : new List<ActionItem>();

                // 第一项加返回
                currentRow = CreateRow();
                AddButtonToRow(currentRow, CreateBackButton());

                if (remainingActions.Count > 0)
                {
                    bool isMultiLine = remainingActions.Count > MaxActionsPerRowInMore;

                    // 第一行最多放置 6 个剩余操作项
                    int firstRowActionCount = Math.Min(remainingActions.Count, MaxActionsPerRowInMore);
                    for (int i = 0; i < firstRowActionCount; i++)
                    {
                        AddButtonToRow(currentRow, CreateActionButton(remainingActions[i]));
                    }

                    // 剩余项操作超过6项显示多行：后续操作按每行最多 6 项换行显示
                    if (isMultiLine)
                    {
                        for (int i = MaxActionsPerRowInMore; i < remainingActions.Count; i += MaxActionsPerRowInMore)
                        {
                            currentRow = CreateRow();
                            int countInThisRow = Math.Min(MaxActionsPerRowInMore, remainingActions.Count - i);
                            for (int j = 0; j < countInThisRow; j++)
                            {
                                AddButtonToRow(currentRow, CreateActionButton(remainingActions[i + j]));
                            }
                        }
                    }
                }
            }
            else
            {
                currentRow = CreateRow();

                // 0. Screenshot-specific buttons: Mosaic (leftmost), Copy, Save image, Extract text
                if (_isForScreenshot)
                {
                    AddButtonToRow(currentRow, CreateMosaicButton());
                    AddButtonToRow(currentRow, CreateCopyButton());
                    AddButtonToRow(currentRow, CreateSaveImageButton());
                    AddButtonToRow(currentRow, CreateExtractTextButton());
                }

                // 1. Copy at first position (text / file toolbar; screenshot toolbar already places Copy left of Save)
                if (!_isForScreenshot && _copyMode == 1)
                {
                    AddButtonToRow(currentRow, CreateCopyButton());
                }

                // 2. Action buttons
                if (hasActions)
                {
                    bool hasMore = _actions.Count > MaxInitialActions;
                    var displayActions = hasMore ? _actions.Take(MaxInitialActions) : _actions;

                    foreach (var action in displayActions)
                    {
                        AddButtonToRow(currentRow, CreateActionButton(action));
                    }

                    if (hasMore)
                    {
                        AddButtonToRow(currentRow, CreateMoreButton());
                    }
                }

                // 3. Copy at last position (text / file toolbar)
                if (!_isForScreenshot && _copyMode == 2)
                {
                    AddButtonToRow(currentRow, CreateCopyButton());
                }

                // 4. Mosaic brush size & undo sub-bar when mosaic mode is active
                if (_isForScreenshot && _isMosaicMode)
                {
                    buttonPanel.Children.Add(CreateMosaicControlsRow());
                }
            }
        }

        private void RepositionForCurrentMode()
        {
            if (_isForScreenshot)
            {
                PositionWindowBelowRect(_screenshotSelectionScreenRect);
            }
            else
            {
                PositionWindow(_currentScreenPos);
            }
        }

        private void PositionWindowBelowRect(Rect selectionScreenRectPx)
        {
            this.UpdateLayout();
            this.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));

            double width = this.ActualWidth > 0 ? this.ActualWidth : this.DesiredSize.Width;
            double height = this.ActualHeight > 0 ? this.ActualHeight : this.DesiredSize.Height;

            double dpiScaleX = 1.0;
            double dpiScaleY = 1.0;
            var source = PresentationSource.FromVisual(this);
            if (source != null && source.CompositionTarget != null)
            {
                dpiScaleX = source.CompositionTarget.TransformFromDevice.M11;
                dpiScaleY = source.CompositionTarget.TransformFromDevice.M22;
            }

            int centerX = (int)Math.Round(selectionScreenRectPx.Left + selectionScreenRectPx.Width / 2.0);
            int bottomY = (int)Math.Round(selectionScreenRectPx.Bottom);
            var currentScreen = System.Windows.Forms.Screen.FromPoint(new System.Drawing.Point(centerX, bottomY));
            var workArea = currentScreen != null ? currentScreen.WorkingArea : System.Windows.Forms.Screen.PrimaryScreen.WorkingArea;

            var workAreaRect = new Rect(workArea.Left, workArea.Top, workArea.Width, workArea.Height);
            var pos = ScreenshotService.ComputeToolbarPositionBelowRect(
                selectionScreenRectPx,
                new Size(width, height),
                dpiScaleX,
                dpiScaleY,
                workAreaRect);

            this.Left = pos.X;
            this.Top = pos.Y;
        }

        private void PositionWindow(System.Windows.Point screenPos)
        {
            // Measure actual size before showing
            this.UpdateLayout();

            // Handle DPI scaling
            double dpiScaleX = 1.0;
            double dpiScaleY = 1.0;

            var source = PresentationSource.FromVisual(this);
            if (source != null && source.CompositionTarget != null)
            {
                dpiScaleX = source.CompositionTarget.TransformFromDevice.M11;
                dpiScaleY = source.CompositionTarget.TransformFromDevice.M22;
            }

            // Center horizontally above the cursor position
            double x = (screenPos.X * dpiScaleX) - (this.ActualWidth / 2.0);
            double y = (screenPos.Y * dpiScaleY) - this.ActualHeight - 10;

            // 获取当前鼠标所在的屏幕工作区（支持多显示器）
            var currentScreen = System.Windows.Forms.Screen.FromPoint(new System.Drawing.Point((int)screenPos.X, (int)screenPos.Y));
            var workArea = currentScreen != null ? currentScreen.WorkingArea : System.Windows.Forms.Screen.PrimaryScreen.WorkingArea;

            double workAreaLeft = workArea.Left * dpiScaleX;
            double workAreaTop = workArea.Top * dpiScaleY;
            double workAreaRight = workArea.Right * dpiScaleX;

            // Bounds adjustment
            if (y < workAreaTop) y = (screenPos.Y * dpiScaleY) + 20;
            if (x + this.ActualWidth > workAreaRight) x = workAreaRight - this.ActualWidth;
            if (x < workAreaLeft) x = workAreaLeft;

            // 对齐到物理设备像素，消除亚像素定位导致的整窗模糊
            if (dpiScaleX > 0 && dpiScaleY > 0)
            {
                x = Math.Round(x / dpiScaleX) * dpiScaleX;
                y = Math.Round(y / dpiScaleY) * dpiScaleY;
            }

            this.Left = x;
            this.Top = y;
        }

        private void PlayShowAnimation()
        {
            var sb = new Storyboard();

            var opacityAnim = new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(150))
            {
                EasingFunction = new QuarticEase { EasingMode = EasingMode.EaseOut }
            };
            Storyboard.SetTarget(opacityAnim, this);
            Storyboard.SetTargetProperty(opacityAnim, new PropertyPath(Window.OpacityProperty));

            var scaleXAnim = new DoubleAnimation(0.85, 1.0, TimeSpan.FromMilliseconds(150))
            {
                EasingFunction = new QuarticEase { EasingMode = EasingMode.EaseOut }
            };
            Storyboard.SetTarget(scaleXAnim, WindowScale);
            Storyboard.SetTargetProperty(scaleXAnim, new PropertyPath(ScaleTransform.ScaleXProperty));

            var scaleYAnim = new DoubleAnimation(0.85, 1.0, TimeSpan.FromMilliseconds(150))
            {
                EasingFunction = new QuarticEase { EasingMode = EasingMode.EaseOut }
            };
            Storyboard.SetTarget(scaleYAnim, WindowScale);
            Storyboard.SetTargetProperty(scaleYAnim, new PropertyPath(ScaleTransform.ScaleYProperty));

            sb.Children.Add(opacityAnim);
            sb.Children.Add(scaleXAnim);
            sb.Children.Add(scaleYAnim);

            sb.Completed += (s, e) =>
            {
                // 动画完成后剥离动画时钟并赋予静态值，使 WPF 脱离过渡渲染并稳定在整数像素栅格
                WindowScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
                WindowScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
                WindowScale.ScaleX = 1.0;
                WindowScale.ScaleY = 1.0;
            };

            sb.Begin();
        }

        private void PlayHideAnimation(Action onCompleted)
        {
            var opacityAnim = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(100));
            opacityAnim.Completed += (s, e) => onCompleted?.Invoke();
            this.BeginAnimation(Window.OpacityProperty, opacityAnim);
        }

        private void StartAutoHideTimer()
        {
            _autoHideTimer.Stop();
            _autoHideTimer.Start();
        }

        private void StopAutoHideTimer()
        {
            _autoHideTimer.Stop();
        }

        private void Window_MouseEnter(object sender, System.Windows.Input.MouseEventArgs e)
        {
            StopAutoHideTimer();
        }

        private void Window_MouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
        {
            if (_disableAutoHide) return;
            _autoHideTimer.Interval = TimeSpan.FromSeconds(_autoHideSeconds);
            StartAutoHideTimer();
        }
    }
}
