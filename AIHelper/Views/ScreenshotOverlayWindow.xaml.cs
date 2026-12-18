// Copyright (C) 2026 chgblog
// SPDX-License-Identifier: GPL-3.0
using System;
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
    /// 全屏截图选区覆盖层：冻结当前屏幕，支持鼠标拖拽框选区域、重新框选、右键/Esc 取消
    /// </summary>
    public partial class ScreenshotOverlayWindow : Window
    {
        private static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
        private const uint SWP_SHOWWINDOW = 0x0040;

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

        private readonly BitmapSource _screenBitmap;
        private readonly Rectangle _virtualBoundsPx;

        private bool _isDragging;
        private bool _hasSelection;
        private System.Windows.Point _dragStartDip;
        private Rect _currentSelectionDip = Rect.Empty;

        /// <summary>
        /// 选区完成后触发，传入裁剪后的 BitmapSource 与选区在屏幕物理像素中的矩形
        /// </summary>
        public event Action<BitmapSource, Rect> SelectionCompleted;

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

        public void ClearSelection()
        {
            _isDragging = false;
            _hasSelection = false;
            _currentSelectionDip = Rect.Empty;
            selectionBorder.Visibility = Visibility.Collapsed;
            sizeBadge.Visibility = Visibility.Collapsed;
            hintBanner.Visibility = Visibility.Visible;
            UpdateMaskGeometry();
            SelectionCleared?.Invoke();
        }

        private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                CancelAndClose();
            }
        }

        private void RootGrid_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (_hasSelection)
            {
                SelectionCleared?.Invoke();
            }

            _isDragging = true;
            _hasSelection = false;
            _dragStartDip = e.GetPosition(rootGrid);
            _currentSelectionDip = new Rect(_dragStartDip, _dragStartDip);
            hintBanner.Visibility = Visibility.Collapsed;
            rootGrid.CaptureMouse();
            UpdateSelectionVisuals();
            e.Handled = true;
        }

        private void RootGrid_MouseMove(object sender, MouseEventArgs e)
        {
            if (!_isDragging) return;

            var currentPos = e.GetPosition(rootGrid);
            _currentSelectionDip = ScreenshotService.NormalizeSelectionRect(
                _dragStartDip,
                currentPos,
                rootGrid.ActualWidth,
                rootGrid.ActualHeight);
            UpdateSelectionVisuals();
        }

        private void RootGrid_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (!_isDragging) return;

            _isDragging = false;
            if (rootGrid.IsMouseCaptured)
            {
                rootGrid.ReleaseMouseCapture();
            }

            var endPos = e.GetPosition(rootGrid);
            _currentSelectionDip = ScreenshotService.NormalizeSelectionRect(
                _dragStartDip,
                endPos,
                rootGrid.ActualWidth,
                rootGrid.ActualHeight);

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
            UpdateSelectionVisuals();

            var cropped = ScreenshotService.CropBitmap(_screenBitmap, cropRect);
            if (cropped == null)
            {
                ClearSelection();
                return;
            }

            var selectionScreenPx = new Rect(
                _virtualBoundsPx.Left + cropRect.X,
                _virtualBoundsPx.Top + cropRect.Y,
                cropRect.Width,
                cropRect.Height);

            SelectionCompleted?.Invoke(cropped, selectionScreenPx);
            e.Handled = true;
        }

        private void RootGrid_MouseRightButtonDown(object sender, MouseButtonEventArgs e)
        {
            e.Handled = true;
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

        private void UpdateSelectionVisuals()
        {
            UpdateMaskGeometry();

            if (_currentSelectionDip.IsEmpty || _currentSelectionDip.Width < 1 || _currentSelectionDip.Height < 1)
            {
                selectionBorder.Visibility = Visibility.Collapsed;
                sizeBadge.Visibility = Visibility.Collapsed;
                return;
            }

            Canvas.SetLeft(selectionBorder, _currentSelectionDip.Left);
            Canvas.SetTop(selectionBorder, _currentSelectionDip.Top);
            selectionBorder.Width = _currentSelectionDip.Width;
            selectionBorder.Height = _currentSelectionDip.Height;
            selectionBorder.Visibility = Visibility.Visible;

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
