// Copyright (C) 2026 chgblog
// SPDX-License-Identifier: GPL-3.0
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AIHelper.Services;

namespace AIHelper.Views
{
    /// <summary>
    /// 全屏截图选区覆盖层：冻结当前屏幕，支持鼠标拖拽框选、拖动选区内部移动位置、拖动选区边界调整大小、方向键微调位置、选区内方形画笔打马赛克与撤销、重新框选、右键/Esc 取消
    /// </summary>
    public partial class ScreenshotOverlayWindow : Window
    {
        private static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
        private const uint SWP_SHOWWINDOW = 0x0040;
        private const int MaxMosaicUndoSteps = 20;
        private const double HandleVisualSizeDip = 7.0;

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

        private readonly BitmapSource _screenBitmap;
        private readonly Rectangle _virtualBoundsPx;

        private bool _isDragging;
        private bool _isResizing;
        private bool _isMoving;
        private ScreenshotService.SelectionHitRegion _activeResizeHandle = ScreenshotService.SelectionHitRegion.None;
        private Rect _resizeInitialSelectionDip = Rect.Empty;
        private System.Windows.Point _moveStartDip;
        private Rect _moveInitialSelectionDip = Rect.Empty;
        private bool _hasSelection;
        private System.Windows.Point _dragStartDip;
        private Rect _currentSelectionDip = Rect.Empty;
        private Int32Rect _selectionCropRect = Int32Rect.Empty;

        // 选区马赛克编辑状态
        private byte[] _originalCroppedPixels;
        private byte[] _workingCroppedPixels;
        private int _workingStride;
        private WriteableBitmap _workingCroppedBitmap;
        private readonly List<byte[]> _mosaicUndoStack = new List<byte[]>();
        private bool _isMosaicMode;
        private bool _isPaintingMosaic;
        private int _mosaicBrushSizeDip = ScreenshotService.DefaultMosaicBrushSize;
        private System.Windows.Point _lastMosaicPx;

        /// <summary>
        /// 用户开始新的框选时触发，用于清理其他显示器的选区并隐藏工具条
        /// </summary>
        public event Action SelectionStarted;

        /// <summary>
        /// 选区完成后触发，传入裁剪后的 BitmapSource 与选区在屏幕坐标中的矩形
        /// </summary>
        public event Action<BitmapSource, Rect> SelectionCompleted;

        /// <summary>
        /// 选区位置通过键盘微调后触发，用于无闪烁实时更新图像与工具条位置
        /// </summary>
        public event Action<BitmapSource, Rect> SelectionAdjusted;

        /// <summary>
        /// 选区图像被编辑（如打马赛克或撤销）后触发，传入最新的冻结 BitmapSource
        /// </summary>
        public event Action<BitmapSource> SelectionImageUpdated;

        /// <summary>
        /// 马赛克撤销可用状态变化时触发
        /// </summary>
        public event Action<bool> MosaicUndoStateChanged;

        /// <summary>
        /// 在覆盖层中通过右键退出马赛克模式时触发
        /// </summary>
        public event Action MosaicModeExited;

        /// <summary>
        /// 开始新的框选或清空选区时触发，用于隐藏已弹出的工具条
        /// </summary>
        public event Action SelectionCleared;

        /// <summary>
        /// 取消截图并关闭覆盖层时触发
        /// </summary>
        public event Action Cancelled;

        public ScreenshotOverlayWindow(BitmapSource screenBitmap, Rectangle virtualBoundsPx)
        {
            InitializeComponent();
            _screenBitmap = screenBitmap ?? throw new ArgumentNullException(nameof(screenBitmap));
            _virtualBoundsPx = virtualBoundsPx;

            imgBackground.Source = _screenBitmap;

            this.SourceInitialized += ScreenshotOverlayWindow_SourceInitialized;
            this.Loaded += ScreenshotOverlayWindow_Loaded;
            this.SizeChanged += (s, e) => UpdateMaskGeometry();
        }

        private void ScreenshotOverlayWindow_SourceInitialized(object sender, EventArgs e)
        {
            PositionToVirtualScreen();
        }

        private void ScreenshotOverlayWindow_Loaded(object sender, RoutedEventArgs e)
        {
            PositionToVirtualScreen();
            UpdateMaskGeometry();
            this.Activate();
            this.Focus();
        }

        private void PositionToVirtualScreen()
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero && _virtualBoundsPx.Width > 0 && _virtualBoundsPx.Height > 0)
            {
                SetWindowPos(
                    hwnd,
                    HWND_TOPMOST,
                    _virtualBoundsPx.Left,
                    _virtualBoundsPx.Top,
                    _virtualBoundsPx.Width,
                    _virtualBoundsPx.Height,
                    SWP_SHOWWINDOW);
            }
            else
            {
                this.Left = SystemParameters.VirtualScreenLeft;
                this.Top = SystemParameters.VirtualScreenTop;
                this.Width = SystemParameters.VirtualScreenWidth;
                this.Height = SystemParameters.VirtualScreenHeight;
            }
        }

        /// <summary>
        /// 开启或关闭选区马赛克绘制模式
        /// </summary>
        public void SetMosaicMode(bool enabled, int brushSizeDip)
        {
            _mosaicBrushSizeDip = ScreenshotService.ClampMosaicBrushSize(brushSizeDip);
            _isMosaicMode = enabled && _hasSelection && _workingCroppedBitmap != null;

            if (!_isMosaicMode)
            {
                StopMosaicPaintingIfNeeded();
                HideMosaicBrushCursor();
                UpdateSelectionHandles();
                UpdateCursorForPosition(Mouse.GetPosition(rootGrid));
            }
            else
            {
                this.Cursor = Cursors.Cross;
                UpdateSelectionHandles();
                var pos = Mouse.GetPosition(rootGrid);
                UpdateMosaicBrushCursor(pos);
            }
        }

        /// <summary>
        /// 更新方形马赛克画笔大小（DIP）
        /// </summary>
        public void SetMosaicBrushSize(int brushSizeDip)
        {
            _mosaicBrushSizeDip = ScreenshotService.ClampMosaicBrushSize(brushSizeDip);
            if (_isMosaicMode && _hasSelection)
            {
                var pos = Mouse.GetPosition(rootGrid);
                UpdateMosaicBrushCursor(pos);
            }
        }

        /// <summary>
        /// 撤销上一步马赛克涂抹
        /// </summary>
        public void UndoMosaicStroke()
        {
            if (!_hasSelection || _workingCroppedBitmap == null || _mosaicUndoStack.Count == 0)
            {
                return;
            }

            StopMosaicPaintingIfNeeded();

            int lastIdx = _mosaicUndoStack.Count - 1;
            byte[] prevPixels = _mosaicUndoStack[lastIdx];
            _mosaicUndoStack.RemoveAt(lastIdx);

            Buffer.BlockCopy(prevPixels, 0, _workingCroppedPixels, 0, _workingCroppedPixels.Length);
            _workingCroppedBitmap.WritePixels(
                new Int32Rect(0, 0, _selectionCropRect.Width, _selectionCropRect.Height),
                _workingCroppedPixels,
                _workingStride,
                0);

            MosaicUndoStateChanged?.Invoke(_mosaicUndoStack.Count > 0);
            NotifySelectionImageUpdated();
        }

        public bool ContainsWindowPoint(System.Drawing.Point pt)
        {
            return _virtualBoundsPx.Contains(pt);
        }

        public void ClearSelectionSilent()
        {
            _isDragging = false;
            _isResizing = false;
            _isMoving = false;
            _activeResizeHandle = ScreenshotService.SelectionHitRegion.None;
            _resizeInitialSelectionDip = Rect.Empty;
            _moveInitialSelectionDip = Rect.Empty;
            _hasSelection = false;
            _currentSelectionDip = Rect.Empty;
            _selectionCropRect = Int32Rect.Empty;
            ResetMosaicState();
            selectionBorder.Visibility = Visibility.Collapsed;
            HideResizeHandles();
            sizeBadge.Visibility = Visibility.Collapsed;
            hintBanner.Visibility = Visibility.Visible;
            this.Cursor = Cursors.Cross;
            UpdateMaskGeometry();
        }

        public void ClearSelection()
        {
            ClearSelectionSilent();
            SelectionCleared?.Invoke();
        }

        private void ResetMosaicState()
        {
            StopMosaicPaintingIfNeeded();
            _isMosaicMode = false;
            _originalCroppedPixels = null;
            _workingCroppedPixels = null;
            _workingStride = 0;
            _workingCroppedBitmap = null;
            _mosaicUndoStack.Clear();
            imgMosaicOverlay.Source = null;
            imgMosaicOverlay.Visibility = Visibility.Collapsed;
            HideMosaicBrushCursor();
            MosaicUndoStateChanged?.Invoke(false);
        }

        private void StopMosaicPaintingIfNeeded()
        {
            if (_isPaintingMosaic)
            {
                _isPaintingMosaic = false;
                if (rootGrid.IsMouseCaptured)
                {
                    rootGrid.ReleaseMouseCapture();
                }
            }
        }

        private void HideMosaicBrushCursor()
        {
            mosaicBrushCursor.Visibility = Visibility.Collapsed;
        }

        private void UpdateMosaicBrushCursor(System.Windows.Point posDip)
        {
            if (!_isMosaicMode || !_hasSelection || _currentSelectionDip.IsEmpty)
            {
                HideMosaicBrushCursor();
                return;
            }

            if (!_isPaintingMosaic && !_currentSelectionDip.Contains(posDip))
            {
                HideMosaicBrushCursor();
                return;
            }

            double clampedX = Math.Max(_currentSelectionDip.Left, Math.Min(_currentSelectionDip.Right, posDip.X));
            double clampedY = Math.Max(_currentSelectionDip.Top, Math.Min(_currentSelectionDip.Bottom, posDip.Y));
            double size = _mosaicBrushSizeDip;

            mosaicBrushCursor.Width = size;
            mosaicBrushCursor.Height = size;
            Canvas.SetLeft(mosaicBrushCursor, clampedX - size / 2.0);
            Canvas.SetTop(mosaicBrushCursor, clampedY - size / 2.0);
            mosaicBrushCursor.Visibility = Visibility.Visible;
        }

        private System.Windows.Point DipToSelectionPixel(System.Windows.Point posDip)
        {
            double clampedX = Math.Max(_currentSelectionDip.Left, Math.Min(_currentSelectionDip.Right, posDip.X));
            double clampedY = Math.Max(_currentSelectionDip.Top, Math.Min(_currentSelectionDip.Bottom, posDip.Y));

            double scaleX = _currentSelectionDip.Width > 0 ? _selectionCropRect.Width / _currentSelectionDip.Width : 1.0;
            double scaleY = _currentSelectionDip.Height > 0 ? _selectionCropRect.Height / _currentSelectionDip.Height : 1.0;

            double pxX = (clampedX - _currentSelectionDip.Left) * scaleX;
            double pxY = (clampedY - _currentSelectionDip.Top) * scaleY;
            return new System.Windows.Point(pxX, pxY);
        }

        private int GetMosaicBrushSizePx()
        {
            double scaleX = _currentSelectionDip.Width > 0 ? _selectionCropRect.Width / _currentSelectionDip.Width : 1.0;
            return Math.Max(4, (int)Math.Round(_mosaicBrushSizeDip * scaleX));
        }

        private void PushMosaicUndoSnapshot()
        {
            if (_workingCroppedPixels == null) return;
            if (_mosaicUndoStack.Count >= MaxMosaicUndoSteps)
            {
                _mosaicUndoStack.RemoveAt(0);
            }
            _mosaicUndoStack.Add((byte[])_workingCroppedPixels.Clone());
            MosaicUndoStateChanged?.Invoke(true);
        }

        private void ApplyMosaicSegment(System.Windows.Point fromPx, System.Windows.Point toPx)
        {
            if (_originalCroppedPixels == null || _workingCroppedPixels == null || _workingCroppedBitmap == null)
            {
                return;
            }

            int brushPx = GetMosaicBrushSizePx();
            var dirtyRect = ScreenshotService.ApplySquareMosaicStrokeToBuffer(
                _originalCroppedPixels,
                _workingCroppedPixels,
                _selectionCropRect.Width,
                _selectionCropRect.Height,
                _workingStride,
                fromPx,
                toPx,
                brushPx);

            if (!dirtyRect.IsEmpty && dirtyRect.Width > 0 && dirtyRect.Height > 0)
            {
                _workingCroppedBitmap.WritePixels(
                    dirtyRect,
                    _workingCroppedPixels,
                    _workingStride,
                    dirtyRect.X,
                    dirtyRect.Y);
            }
        }

        private BitmapSource GetCurrentCroppedBitmapSnapshot()
        {
            if (_workingCroppedPixels == null || _selectionCropRect.IsEmpty)
            {
                return null;
            }

            return ScreenshotService.CreateFrozenBitmapFromPixels(
                _workingCroppedPixels,
                _selectionCropRect.Width,
                _selectionCropRect.Height,
                _workingStride,
                _screenBitmap.DpiX,
                _screenBitmap.DpiY);
        }

        private void NotifySelectionImageUpdated()
        {
            var snapshot = GetCurrentCroppedBitmapSnapshot();
            if (snapshot != null)
            {
                SelectionImageUpdated?.Invoke(snapshot);
            }
        }

        private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                CancelAndClose();
                return;
            }

            if (e.Key == Key.Z && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
            {
                if (_hasSelection && _mosaicUndoStack.Count > 0)
                {
                    e.Handled = true;
                    UndoMosaicStroke();
                }
                return;
            }

            if (e.Key == Key.Left || e.Key == Key.Right || e.Key == Key.Up || e.Key == Key.Down)
            {
                if (_hasSelection && !_isDragging && !_isResizing && !_isMoving && !_isPaintingMosaic && !_isMosaicMode)
                {
                    int multiplier = (Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift ? 10 : 1;
                    double stepX = (_screenBitmap.PixelWidth > 0 && rootGrid.ActualWidth > 0)
                        ? rootGrid.ActualWidth / _screenBitmap.PixelWidth
                        : 1.0;
                    double stepY = (_screenBitmap.PixelHeight > 0 && rootGrid.ActualHeight > 0)
                        ? rootGrid.ActualHeight / _screenBitmap.PixelHeight
                        : 1.0;

                    double deltaX = 0;
                    double deltaY = 0;
                    if (e.Key == Key.Left) deltaX = -stepX * multiplier;
                    else if (e.Key == Key.Right) deltaX = stepX * multiplier;
                    else if (e.Key == Key.Up) deltaY = -stepY * multiplier;
                    else if (e.Key == Key.Down) deltaY = stepY * multiplier;

                    var moved = ScreenshotService.MoveSelectionRect(
                        _currentSelectionDip,
                        deltaX,
                        deltaY,
                        rootGrid.ActualWidth,
                        rootGrid.ActualHeight);

                    e.Handled = true;
                    if (moved != _currentSelectionDip)
                    {
                        _currentSelectionDip = moved;
                        FinalizeSelectionAndNotify(isIncrementalUpdate: true);
                        UpdateCursorForPosition(Mouse.GetPosition(rootGrid));
                    }
                }
            }
        }

        private void RootGrid_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (!this.IsFocused)
            {
                this.Focus();
            }

            var posDip = e.GetPosition(rootGrid);

            // 马赛克模式下，在选区内按下左键进行方形画笔涂抹；选区外点击不误删已有马赛克
            if (_isMosaicMode && _hasSelection && _workingCroppedBitmap != null)
            {
                if (_currentSelectionDip.Contains(posDip))
                {
                    // 必须在设置 _isPaintingMosaic 和 CaptureMouse 之前更新 _lastMosaicPx，
                    // 因为 CaptureMouse 会同步触发 MouseMove，若此时仍保留上次坐标会导致连线误涂
                    var startPx = DipToSelectionPixel(posDip);
                    PushMosaicUndoSnapshot();
                    _lastMosaicPx = startPx;
                    _isPaintingMosaic = true;
                    rootGrid.CaptureMouse();

                    ApplyMosaicSegment(startPx, startPx);
                    UpdateMosaicBrushCursor(posDip);
                }
                e.Handled = true;
                return;
            }

            // 已有选区时：命中边界/角点手柄进入调整大小模式，命中选区内部进入拖动移动模式
            if (_hasSelection)
            {
                var hitRegion = ScreenshotService.HitTestSelection(_currentSelectionDip, posDip);
                if (ScreenshotService.IsResizeHandle(hitRegion))
                {
                    ResetMosaicState();
                    SelectionCleared?.Invoke();
                    _isResizing = true;
                    _activeResizeHandle = hitRegion;
                    _resizeInitialSelectionDip = _currentSelectionDip;
                    this.Cursor = GetCursorForHitRegion(hitRegion);
                    rootGrid.CaptureMouse();
                    UpdateSelectionVisuals();
                    e.Handled = true;
                    return;
                }

                if (hitRegion == ScreenshotService.SelectionHitRegion.Inside)
                {
                    ResetMosaicState();
                    SelectionCleared?.Invoke();
                    _isMoving = true;
                    _moveStartDip = posDip;
                    _moveInitialSelectionDip = _currentSelectionDip;
                    this.Cursor = Cursors.SizeAll;
                    rootGrid.CaptureMouse();
                    UpdateSelectionVisuals();
                    e.Handled = true;
                    return;
                }

                ResetMosaicState();
                SelectionCleared?.Invoke();
            }

            SelectionStarted?.Invoke();
            _isDragging = true;
            _hasSelection = false;
            _dragStartDip = posDip;
            _currentSelectionDip = new Rect(_dragStartDip, _dragStartDip);
            this.Cursor = Cursors.Cross;
            hintBanner.Visibility = Visibility.Collapsed;
            rootGrid.CaptureMouse();
            UpdateSelectionVisuals();
            e.Handled = true;
        }

        private void RootGrid_MouseMove(object sender, MouseEventArgs e)
        {
            var currentPos = e.GetPosition(rootGrid);

            if (_isMosaicMode && _hasSelection)
            {
                UpdateMosaicBrushCursor(currentPos);
                if (_isPaintingMosaic)
                {
                    if (e.LeftButton != MouseButtonState.Pressed)
                    {
                        StopMosaicPaintingIfNeeded();
                        NotifySelectionImageUpdated();
                        return;
                    }

                    var currPx = DipToSelectionPixel(currentPos);
                    ApplyMosaicSegment(_lastMosaicPx, currPx);
                    _lastMosaicPx = currPx;
                }
                return;
            }

            if (_isMoving)
            {
                if (e.LeftButton != MouseButtonState.Pressed)
                {
                    CompleteMove(currentPos);
                    return;
                }

                ApplyMoveDrag(currentPos);
                return;
            }

            if (_isResizing)
            {
                if (e.LeftButton != MouseButtonState.Pressed)
                {
                    CompleteResize(currentPos);
                    return;
                }

                ApplyResizeDrag(currentPos);
                return;
            }

            if (_isDragging)
            {
                _currentSelectionDip = ScreenshotService.NormalizeSelectionRect(
                    _dragStartDip,
                    currentPos,
                    rootGrid.ActualWidth,
                    rootGrid.ActualHeight);
                UpdateSelectionVisuals();
                return;
            }

            if (_hasSelection)
            {
                UpdateCursorForPosition(currentPos);
            }
        }

        private void RootGrid_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (_isPaintingMosaic)
            {
                var endPos = e.GetPosition(rootGrid);
                var endPx = DipToSelectionPixel(endPos);
                ApplyMosaicSegment(_lastMosaicPx, endPx);
                _lastMosaicPx = endPx;
                StopMosaicPaintingIfNeeded();
                UpdateMosaicBrushCursor(endPos);
                NotifySelectionImageUpdated();
                e.Handled = true;
                return;
            }

            if (_isMoving)
            {
                CompleteMove(e.GetPosition(rootGrid));
                e.Handled = true;
                return;
            }

            if (_isResizing)
            {
                CompleteResize(e.GetPosition(rootGrid));
                e.Handled = true;
                return;
            }

            if (!_isDragging) return;

            _isDragging = false;
            if (rootGrid.IsMouseCaptured)
            {
                rootGrid.ReleaseMouseCapture();
            }

            var dragEndPos = e.GetPosition(rootGrid);
            _currentSelectionDip = ScreenshotService.NormalizeSelectionRect(
                _dragStartDip,
                dragEndPos,
                rootGrid.ActualWidth,
                rootGrid.ActualHeight);

            FinalizeSelectionAndNotify(isIncrementalUpdate: false);
            UpdateCursorForPosition(dragEndPos);
            e.Handled = true;
        }

        private void ApplyResizeDrag(System.Windows.Point currentPos)
        {
            double minWidthDip = (_screenBitmap.PixelWidth > 0 && rootGrid.ActualWidth > 0)
                ? Math.Max(1.0, ScreenshotService.MinSelectionPixels * rootGrid.ActualWidth / _screenBitmap.PixelWidth)
                : ScreenshotService.MinSelectionPixels;
            double minHeightDip = (_screenBitmap.PixelHeight > 0 && rootGrid.ActualHeight > 0)
                ? Math.Max(1.0, ScreenshotService.MinSelectionPixels * rootGrid.ActualHeight / _screenBitmap.PixelHeight)
                : ScreenshotService.MinSelectionPixels;

            _currentSelectionDip = ScreenshotService.ResizeSelectionRect(
                _resizeInitialSelectionDip,
                _activeResizeHandle,
                currentPos,
                rootGrid.ActualWidth,
                rootGrid.ActualHeight,
                minWidthDip,
                minHeightDip);
            UpdateSelectionVisuals();
        }

        private void CompleteResize(System.Windows.Point endPos)
        {
            ApplyResizeDrag(endPos);
            _isResizing = false;
            _activeResizeHandle = ScreenshotService.SelectionHitRegion.None;
            if (rootGrid.IsMouseCaptured)
            {
                rootGrid.ReleaseMouseCapture();
            }
            FinalizeSelectionAndNotify(isIncrementalUpdate: false);
            UpdateCursorForPosition(endPos);
        }

        private void ApplyMoveDrag(System.Windows.Point currentPos)
        {
            double deltaX = currentPos.X - _moveStartDip.X;
            double deltaY = currentPos.Y - _moveStartDip.Y;
            _currentSelectionDip = ScreenshotService.MoveSelectionRect(
                _moveInitialSelectionDip,
                deltaX,
                deltaY,
                rootGrid.ActualWidth,
                rootGrid.ActualHeight);
            UpdateSelectionVisuals();
        }

        private void CompleteMove(System.Windows.Point endPos)
        {
            ApplyMoveDrag(endPos);
            _isMoving = false;
            _moveInitialSelectionDip = Rect.Empty;
            if (rootGrid.IsMouseCaptured)
            {
                rootGrid.ReleaseMouseCapture();
            }
            FinalizeSelectionAndNotify(isIncrementalUpdate: false);
            UpdateCursorForPosition(endPos);
        }

        private void FinalizeSelectionAndNotify(bool isIncrementalUpdate)
        {
            var cropRect = ScreenshotService.ComputePhysicalCropRect(
                _currentSelectionDip,
                rootGrid.ActualWidth,
                rootGrid.ActualHeight,
                _screenBitmap.PixelWidth,
                _screenBitmap.PixelHeight);

            if (cropRect.IsEmpty ||
                cropRect.Width < ScreenshotService.MinSelectionPixels ||
                cropRect.Height < ScreenshotService.MinSelectionPixels)
            {
                ClearSelection();
                return;
            }

            _hasSelection = true;
            _selectionCropRect = cropRect;
            UpdateSelectionVisuals();

            var cropped = ScreenshotService.CropBitmap(_screenBitmap, cropRect);
            if (cropped == null)
            {
                ClearSelection();
                return;
            }

            InitializeMosaicLayer(cropped);

            var windowCropRect = ScreenshotService.ComputePhysicalCropRect(
                _currentSelectionDip,
                rootGrid.ActualWidth,
                rootGrid.ActualHeight,
                _virtualBoundsPx.Width,
                _virtualBoundsPx.Height);

            var selectionScreenPx = new Rect(
                _virtualBoundsPx.Left + windowCropRect.X,
                _virtualBoundsPx.Top + windowCropRect.Y,
                windowCropRect.Width,
                windowCropRect.Height);

            if (isIncrementalUpdate)
            {
                SelectionAdjusted?.Invoke(cropped, selectionScreenPx);
            }
            else
            {
                SelectionCompleted?.Invoke(cropped, selectionScreenPx);
            }
        }

        private void InitializeMosaicLayer(BitmapSource cropped)
        {
            var (pixels, width, height, stride) = ScreenshotService.ExtractBgra32Pixels(cropped);
            _originalCroppedPixels = pixels;
            _workingCroppedPixels = (byte[])pixels.Clone();
            _workingStride = stride;
            _workingCroppedBitmap = ScreenshotService.CreateWriteableBgra32(
                _workingCroppedPixels,
                width,
                height,
                stride,
                _screenBitmap.DpiX,
                _screenBitmap.DpiY);
            _mosaicUndoStack.Clear();
            _isMosaicMode = false;
            _isPaintingMosaic = false;

            Canvas.SetLeft(imgMosaicOverlay, _currentSelectionDip.Left);
            Canvas.SetTop(imgMosaicOverlay, _currentSelectionDip.Top);
            imgMosaicOverlay.Width = _currentSelectionDip.Width;
            imgMosaicOverlay.Height = _currentSelectionDip.Height;
            imgMosaicOverlay.Source = _workingCroppedBitmap;
            imgMosaicOverlay.Visibility = Visibility.Visible;
            HideMosaicBrushCursor();
            MosaicUndoStateChanged?.Invoke(false);
        }

        private void RootGrid_LostMouseCapture(object sender, MouseEventArgs e)
        {
            if (_isPaintingMosaic)
            {
                _isPaintingMosaic = false;
                NotifySelectionImageUpdated();
            }
            else if (_isMoving)
            {
                _isMoving = false;
                _moveInitialSelectionDip = Rect.Empty;
                FinalizeSelectionAndNotify(isIncrementalUpdate: false);
                UpdateCursorForPosition(Mouse.GetPosition(rootGrid));
            }
            else if (_isResizing)
            {
                _isResizing = false;
                _activeResizeHandle = ScreenshotService.SelectionHitRegion.None;
                FinalizeSelectionAndNotify(isIncrementalUpdate: false);
                UpdateCursorForPosition(Mouse.GetPosition(rootGrid));
            }
        }

        private void RootGrid_MouseRightButtonDown(object sender, MouseButtonEventArgs e)
        {
            e.Handled = true;
            if (_isPaintingMosaic)
            {
                StopMosaicPaintingIfNeeded();
                NotifySelectionImageUpdated();
            }

            if (_isMosaicMode)
            {
                _isMosaicMode = false;
                HideMosaicBrushCursor();
                UpdateSelectionHandles();
                UpdateCursorForPosition(e.GetPosition(rootGrid));
                MosaicModeExited?.Invoke();
                return;
            }

            if (_isMoving)
            {
                _isMoving = false;
                if (rootGrid.IsMouseCaptured)
                {
                    rootGrid.ReleaseMouseCapture();
                }
                _currentSelectionDip = _moveInitialSelectionDip;
                _moveInitialSelectionDip = Rect.Empty;
                FinalizeSelectionAndNotify(isIncrementalUpdate: false);
                UpdateCursorForPosition(e.GetPosition(rootGrid));
                return;
            }

            if (_isResizing)
            {
                _isResizing = false;
                _activeResizeHandle = ScreenshotService.SelectionHitRegion.None;
                if (rootGrid.IsMouseCaptured)
                {
                    rootGrid.ReleaseMouseCapture();
                }
                _currentSelectionDip = _resizeInitialSelectionDip;
                FinalizeSelectionAndNotify(isIncrementalUpdate: false);
                UpdateCursorForPosition(e.GetPosition(rootGrid));
                return;
            }

            if (_isDragging)
            {
                _isDragging = false;
                if (rootGrid.IsMouseCaptured)
                {
                    rootGrid.ReleaseMouseCapture();
                }
                ClearSelection();
                return;
            }

            if (_hasSelection)
            {
                ClearSelection();
                return;
            }

            CancelAndClose();
        }

        internal static Cursor GetCursorForHitRegion(ScreenshotService.SelectionHitRegion region)
        {
            switch (region)
            {
                case ScreenshotService.SelectionHitRegion.Left:
                case ScreenshotService.SelectionHitRegion.Right:
                    return Cursors.SizeWE;
                case ScreenshotService.SelectionHitRegion.Top:
                case ScreenshotService.SelectionHitRegion.Bottom:
                    return Cursors.SizeNS;
                case ScreenshotService.SelectionHitRegion.TopLeft:
                case ScreenshotService.SelectionHitRegion.BottomRight:
                    return Cursors.SizeNWSE;
                case ScreenshotService.SelectionHitRegion.TopRight:
                case ScreenshotService.SelectionHitRegion.BottomLeft:
                    return Cursors.SizeNESW;
                case ScreenshotService.SelectionHitRegion.Inside:
                    return Cursors.SizeAll;
                default:
                    return Cursors.Cross;
            }
        }

        private void UpdateCursorForPosition(System.Windows.Point posDip)
        {
            if (!_hasSelection || _isMosaicMode || _isDragging)
            {
                this.Cursor = Cursors.Cross;
                return;
            }

            if (_isMoving)
            {
                this.Cursor = Cursors.SizeAll;
                return;
            }

            if (_isResizing)
            {
                this.Cursor = GetCursorForHitRegion(_activeResizeHandle);
                return;
            }

            var hit = ScreenshotService.HitTestSelection(_currentSelectionDip, posDip);
            this.Cursor = GetCursorForHitRegion(hit);
        }

        private void HideResizeHandles()
        {
            handleTopLeft.Visibility = Visibility.Collapsed;
            handleTop.Visibility = Visibility.Collapsed;
            handleTopRight.Visibility = Visibility.Collapsed;
            handleRight.Visibility = Visibility.Collapsed;
            handleBottomRight.Visibility = Visibility.Collapsed;
            handleBottom.Visibility = Visibility.Collapsed;
            handleBottomLeft.Visibility = Visibility.Collapsed;
            handleLeft.Visibility = Visibility.Collapsed;
        }

        private void UpdateSelectionHandles()
        {
            if ((!_hasSelection && !_isResizing && !_isMoving) || _isMosaicMode ||
                _currentSelectionDip.IsEmpty || _currentSelectionDip.Width < 1 || _currentSelectionDip.Height < 1)
            {
                HideResizeHandles();
                return;
            }

            double left = _currentSelectionDip.Left;
            double top = _currentSelectionDip.Top;
            double right = _currentSelectionDip.Right;
            double bottom = _currentSelectionDip.Bottom;
            double midX = left + _currentSelectionDip.Width / 2.0;
            double midY = top + _currentSelectionDip.Height / 2.0;
            double half = HandleVisualSizeDip / 2.0;

            PlaceHandle(handleTopLeft, left - half, top - half);
            PlaceHandle(handleTop, midX - half, top - half);
            PlaceHandle(handleTopRight, right - half, top - half);
            PlaceHandle(handleRight, right - half, midY - half);
            PlaceHandle(handleBottomRight, right - half, bottom - half);
            PlaceHandle(handleBottom, midX - half, bottom - half);
            PlaceHandle(handleBottomLeft, left - half, bottom - half);
            PlaceHandle(handleLeft, left - half, midY - half);
        }

        private static void PlaceHandle(UIElement handle, double left, double top)
        {
            Canvas.SetLeft(handle, left);
            Canvas.SetTop(handle, top);
            handle.Visibility = Visibility.Visible;
        }

        private void UpdateSelectionVisuals()
        {
            UpdateMaskGeometry();

            if (_currentSelectionDip.IsEmpty || _currentSelectionDip.Width < 1 || _currentSelectionDip.Height < 1)
            {
                selectionBorder.Visibility = Visibility.Collapsed;
                HideResizeHandles();
                sizeBadge.Visibility = Visibility.Collapsed;
                return;
            }

            Canvas.SetLeft(selectionBorder, _currentSelectionDip.Left);
            Canvas.SetTop(selectionBorder, _currentSelectionDip.Top);
            selectionBorder.Width = _currentSelectionDip.Width;
            selectionBorder.Height = _currentSelectionDip.Height;
            selectionBorder.Visibility = Visibility.Visible;

            UpdateSelectionHandles();

            var cropRect = ScreenshotService.ComputePhysicalCropRect(
                _currentSelectionDip,
                rootGrid.ActualWidth,
                rootGrid.ActualHeight,
                _screenBitmap.PixelWidth,
                _screenBitmap.PixelHeight);

            int pxW = cropRect.IsEmpty ? 0 : cropRect.Width;
            int pxH = cropRect.IsEmpty ? 0 : cropRect.Height;
            tbSizeBadge.Text = $"{pxW} × {pxH}";
            sizeBadge.Visibility = Visibility.Visible;
            sizeBadge.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));

            double badgeWidth = sizeBadge.DesiredSize.Width;
            double badgeHeight = sizeBadge.DesiredSize.Height;
            double badgeLeft = _currentSelectionDip.Left;
            double badgeTop = _currentSelectionDip.Top - badgeHeight - 6;
            if (badgeTop < 4)
            {
                badgeTop = _currentSelectionDip.Top + 6;
            }
            if (badgeLeft + badgeWidth > rootGrid.ActualWidth - 4)
            {
                badgeLeft = Math.Max(4, rootGrid.ActualWidth - badgeWidth - 4);
            }

            Canvas.SetLeft(sizeBadge, badgeLeft);
            Canvas.SetTop(sizeBadge, badgeTop);
        }

        private void UpdateMaskGeometry()
        {
            double width = rootGrid.ActualWidth;
            double height = rootGrid.ActualHeight;
            if (width <= 0 || height <= 0) return;

            var fullRect = new RectangleGeometry(new Rect(0, 0, width, height));
            if (_currentSelectionDip.IsEmpty || _currentSelectionDip.Width < 1 || _currentSelectionDip.Height < 1)
            {
                maskPath.Data = fullRect;
            }
            else
            {
                var holeRect = new RectangleGeometry(_currentSelectionDip);
                maskPath.Data = new CombinedGeometry(GeometryCombineMode.Exclude, fullRect, holeRect);
            }
        }

        private void CancelAndClose()
        {
            Cancelled?.Invoke();
            try
            {
                this.Close();
            }
            catch { }
        }
    }
}
