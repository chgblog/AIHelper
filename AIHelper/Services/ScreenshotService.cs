// Copyright (C) 2026 chgblog
// SPDX-License-Identifier: GPL-3.0
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AIHelper.Models;

namespace AIHelper.Services
{
    /// <summary>
    /// 屏幕截图捕获、裁剪、马赛克处理、保存以及选区/工具条定位计算服务
    /// </summary>
    public static class ScreenshotService
    {
        public const int MinSelectionPixels = 5;
        public const double ResizeHitMarginDip = 6.0;
        public const double ToolbarVerticalGapDip = 10.0;
        public const int MinMosaicBrushSize = 8;
        public const int MaxMosaicBrushSize = 80;
        public const int DefaultMosaicBrushSize = 24;

        internal enum SelectionHitRegion
        {
            None,
            Inside,
            Left,
            Right,
            Top,
            Bottom,
            TopLeft,
            TopRight,
            BottomLeft,
            BottomRight
        }

        private static readonly IntPtr DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2 = new IntPtr(-4);
        private const int SRCCOPY = 0x00CC0020;
        private const int CAPTUREBLT = 0x40000000;

        private delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdcMonitor, ref RECT lprcMonitor, IntPtr dwData);

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;

            public Rectangle ToRectangle() => Rectangle.FromLTRB(Left, Top, Right, Bottom);
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
        private struct MONITORINFOEX
        {
            public int cbSize;
            public RECT rcMonitor;
            public RECT rcWork;
            public uint dwFlags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
            public string szDevice;
        }

        public sealed class CapturedScreenInfo
        {
            public string DeviceName { get; set; }
            public BitmapSource Image { get; set; }
            /// <summary>
            /// 在进程当前 DPI 上下文下的显示器边界（用于覆盖层与工具条定位）
            /// </summary>
            public Rectangle WindowBounds { get; set; }
            /// <summary>
            /// 在 Per-Monitor V2 下的真实物理像素边界（用于 BitBlt 1:1 抓图）
            /// </summary>
            public Rectangle PhysicalBoundsPx { get; set; }
        }

        [DllImport("user32.dll")]
        private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr dpiContext);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr lprcClip, MonitorEnumProc lpfnEnum, IntPtr dwData);

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFOEX lpmi);

        [DllImport("user32.dll")]
        private static extern IntPtr GetDC(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

        [DllImport("gdi32.dll")]
        private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

        [DllImport("gdi32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DeleteDC(IntPtr hdc);

        [DllImport("gdi32.dll")]
        private static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int nWidth, int nHeight);

        [DllImport("gdi32.dll")]
        private static extern IntPtr SelectObject(IntPtr hdc, IntPtr hgdiobj);

        [DllImport("gdi32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool BitBlt(
            IntPtr hdcDest, int nXDest, int nYDest, int nWidth, int nHeight,
            IntPtr hdcSrc, int nXSrc, int nYSrc, int dwRop);

        [DllImport("gdi32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DeleteObject(IntPtr hObject);

        private static List<(string DeviceName, Rectangle Bounds)> EnumerateMonitorsInCurrentContext()
        {
            var monitors = new List<(string DeviceName, Rectangle Bounds)>();
            EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr hMonitor, IntPtr hdcMonitor, ref RECT lprcMonitor, IntPtr dwData) =>
            {
                var info = new MONITORINFOEX { cbSize = Marshal.SizeOf(typeof(MONITORINFOEX)) };
                if (GetMonitorInfo(hMonitor, ref info))
                {
                    monitors.Add((info.szDevice ?? string.Empty, info.rcMonitor.ToRectangle()));
                }
                else
                {
                    monitors.Add((string.Empty, lprcMonitor.ToRectangle()));
                }
                return true;
            }, IntPtr.Zero);
            return monitors;
        }

        private static BitmapSource CaptureRegionWithBitBlt(Rectangle bounds)
        {
            if (bounds.Width <= 0 || bounds.Height <= 0)
            {
                return null;
            }

            IntPtr hdcScreen = IntPtr.Zero;
            IntPtr hdcMem = IntPtr.Zero;
            IntPtr hBitmap = IntPtr.Zero;
            IntPtr hOld = IntPtr.Zero;

            try
            {
                hdcScreen = GetDC(IntPtr.Zero);
                if (hdcScreen == IntPtr.Zero) return null;

                hdcMem = CreateCompatibleDC(hdcScreen);
                if (hdcMem == IntPtr.Zero) return null;

                hBitmap = CreateCompatibleBitmap(hdcScreen, bounds.Width, bounds.Height);
                if (hBitmap == IntPtr.Zero) return null;

                hOld = SelectObject(hdcMem, hBitmap);
                BitBlt(hdcMem, 0, 0, bounds.Width, bounds.Height, hdcScreen, bounds.Left, bounds.Top, SRCCOPY | CAPTUREBLT);
                SelectObject(hdcMem, hOld);
                hOld = IntPtr.Zero;

                var source = Imaging.CreateBitmapSourceFromHBitmap(
                    hBitmap,
                    IntPtr.Zero,
                    Int32Rect.Empty,
                    BitmapSizeOptions.FromEmptyOptions());
                source.Freeze();
                return source;
            }
            finally
            {
                if (hOld != IntPtr.Zero && hdcMem != IntPtr.Zero)
                {
                    SelectObject(hdcMem, hOld);
                }
                if (hBitmap != IntPtr.Zero)
                {
                    DeleteObject(hBitmap);
                }
                if (hdcMem != IntPtr.Zero)
                {
                    DeleteDC(hdcMem);
                }
                if (hdcScreen != IntPtr.Zero)
                {
                    ReleaseDC(IntPtr.Zero, hdcScreen);
                }
            }
        }

        /// <summary>
        /// 逐显示器捕获各自真实物理分辨率画面（规避多显示器不同分辨率/DPI 下的缩放放大与裁切问题）
        /// </summary>
        public static List<CapturedScreenInfo> CaptureAllScreens()
        {
            var result = new List<CapturedScreenInfo>();
            var windowMonitors = EnumerateMonitorsInCurrentContext();
            if (windowMonitors.Count == 0)
            {
                var (fallbackImg, fallbackBounds) = CaptureVirtualScreen();
                if (fallbackImg != null)
                {
                    result.Add(new CapturedScreenInfo
                    {
                        DeviceName = string.Empty,
                        Image = fallbackImg,
                        WindowBounds = fallbackBounds,
                        PhysicalBoundsPx = fallbackBounds
                    });
                }
                return result;
            }

            IntPtr prevDpiContext = IntPtr.Zero;
            bool switchedDpiContext = false;
            try
            {
                try
                {
                    prevDpiContext = SetThreadDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
                    switchedDpiContext = prevDpiContext != IntPtr.Zero;
                }
                catch (EntryPointNotFoundException) { }
                catch (DllNotFoundException) { }

                var physicalMonitors = EnumerateMonitorsInCurrentContext();
                var physicalByDevice = new Dictionary<string, Rectangle>(StringComparer.OrdinalIgnoreCase);
                foreach (var pm in physicalMonitors)
                {
                    if (!string.IsNullOrEmpty(pm.DeviceName) && !physicalByDevice.ContainsKey(pm.DeviceName))
                    {
                        physicalByDevice[pm.DeviceName] = pm.Bounds;
                    }
                }

                for (int i = 0; i < windowMonitors.Count; i++)
                {
                    var wm = windowMonitors[i];
                    Rectangle physBounds = wm.Bounds;
                    if (!string.IsNullOrEmpty(wm.DeviceName) && physicalByDevice.TryGetValue(wm.DeviceName, out var matched))
                    {
                        physBounds = matched;
                    }
                    else if (i < physicalMonitors.Count)
                    {
                        physBounds = physicalMonitors[i].Bounds;
                    }

                    var img = CaptureRegionWithBitBlt(physBounds);
                    if (img != null)
                    {
                        result.Add(new CapturedScreenInfo
                        {
                            DeviceName = wm.DeviceName,
                            Image = img,
                            WindowBounds = wm.Bounds,
                            PhysicalBoundsPx = physBounds
                        });
                    }
                }
            }
            finally
            {
                if (switchedDpiContext && prevDpiContext != IntPtr.Zero)
                {
                    try
                    {
                        SetThreadDpiAwarenessContext(prevDpiContext);
                    }
                    catch { }
                }
            }

            return result;
        }

        /// <summary>
        /// 捕获完整虚拟桌面（多显示器）的物理像素截图
        /// </summary>
        public static (BitmapSource Image, Rectangle VirtualBoundsPx) CaptureVirtualScreen()
        {
            Rectangle bounds = System.Windows.Forms.SystemInformation.VirtualScreen;
            if (bounds.Width <= 0 || bounds.Height <= 0)
            {
                bounds = System.Windows.Forms.Screen.PrimaryScreen.Bounds;
            }

            using (var bitmap = new Bitmap(bounds.Width, bounds.Height, System.Drawing.Imaging.PixelFormat.Format32bppArgb))
            using (var graphics = Graphics.FromImage(bitmap))
            {
                graphics.CopyFromScreen(bounds.Left, bounds.Top, 0, 0, bounds.Size, CopyPixelOperation.SourceCopy);

                IntPtr hBitmap = bitmap.GetHbitmap();
                try
                {
                    var source = Imaging.CreateBitmapSourceFromHBitmap(
                        hBitmap,
                        IntPtr.Zero,
                        Int32Rect.Empty,
                        BitmapSizeOptions.FromEmptyOptions());
                    source.Freeze();
                    return (source, bounds);
                }
                finally
                {
                    DeleteObject(hBitmap);
                }
            }
        }

        /// <summary>
        /// 判断命中区域是否为选区边界或角点拖拽手柄
        /// </summary>
        internal static bool IsResizeHandle(SelectionHitRegion region)
        {
            return region != SelectionHitRegion.None && region != SelectionHitRegion.Inside;
        }

        /// <summary>
        /// 命中测试点位相对于选区的位置（四边、四角、内部或外部）
        /// </summary>
        internal static SelectionHitRegion HitTestSelection(Rect selectionDip, System.Windows.Point point, double hitMarginDip = ResizeHitMarginDip)
        {
            if (selectionDip.IsEmpty || selectionDip.Width <= 0 || selectionDip.Height <= 0)
            {
                return SelectionHitRegion.None;
            }

            double margin = Math.Max(1.0, hitMarginDip);
            if (point.X < selectionDip.Left - margin || point.X > selectionDip.Right + margin ||
                point.Y < selectionDip.Top - margin || point.Y > selectionDip.Bottom + margin)
            {
                return SelectionHitRegion.None;
            }

            double distLeft = Math.Abs(point.X - selectionDip.Left);
            double distRight = Math.Abs(point.X - selectionDip.Right);
            double distTop = Math.Abs(point.Y - selectionDip.Top);
            double distBottom = Math.Abs(point.Y - selectionDip.Bottom);

            bool nearLeft = distLeft <= margin;
            bool nearRight = distRight <= margin;
            bool nearTop = distTop <= margin;
            bool nearBottom = distBottom <= margin;

            // 选区较窄或较矮时，优先命中距离更近的一侧边界
            if (nearLeft && nearRight)
            {
                if (distLeft <= distRight) nearRight = false;
                else nearLeft = false;
            }
            if (nearTop && nearBottom)
            {
                if (distTop <= distBottom) nearBottom = false;
                else nearTop = false;
            }

            if (nearLeft && nearTop) return SelectionHitRegion.TopLeft;
            if (nearRight && nearTop) return SelectionHitRegion.TopRight;
            if (nearLeft && nearBottom) return SelectionHitRegion.BottomLeft;
            if (nearRight && nearBottom) return SelectionHitRegion.BottomRight;
            if (nearLeft) return SelectionHitRegion.Left;
            if (nearRight) return SelectionHitRegion.Right;
            if (nearTop) return SelectionHitRegion.Top;
            if (nearBottom) return SelectionHitRegion.Bottom;

            return SelectionHitRegion.Inside;
        }

        /// <summary>
        /// 根据拖拽的边界或角点调整选区大小，限制在覆盖层边界内并保持最小尺寸
        /// </summary>
        internal static Rect ResizeSelectionRect(
            Rect initialRect,
            SelectionHitRegion handle,
            System.Windows.Point currentPoint,
            double boundsWidth,
            double boundsHeight,
            double minWidthDip = 1.0,
            double minHeightDip = 1.0)
        {
            if (initialRect.IsEmpty || boundsWidth <= 0 || boundsHeight <= 0 || !IsResizeHandle(handle))
            {
                return initialRect;
            }

            double minW = Math.Max(1.0, Math.Min(minWidthDip, boundsWidth));
            double minH = Math.Max(1.0, Math.Min(minHeightDip, boundsHeight));

            double clampedX = Clamp(currentPoint.X, 0, boundsWidth);
            double clampedY = Clamp(currentPoint.Y, 0, boundsHeight);

            double left = initialRect.Left;
            double top = initialRect.Top;
            double right = initialRect.Right;
            double bottom = initialRect.Bottom;

            if (handle == SelectionHitRegion.Left || handle == SelectionHitRegion.TopLeft || handle == SelectionHitRegion.BottomLeft)
            {
                left = Math.Min(clampedX, right - minW);
                left = Clamp(left, 0, Math.Max(0, right - minW));
            }
            else if (handle == SelectionHitRegion.Right || handle == SelectionHitRegion.TopRight || handle == SelectionHitRegion.BottomRight)
            {
                right = Math.Max(clampedX, left + minW);
                right = Clamp(right, Math.Min(boundsWidth, left + minW), boundsWidth);
            }

            if (handle == SelectionHitRegion.Top || handle == SelectionHitRegion.TopLeft || handle == SelectionHitRegion.TopRight)
            {
                top = Math.Min(clampedY, bottom - minH);
                top = Clamp(top, 0, Math.Max(0, bottom - minH));
            }
            else if (handle == SelectionHitRegion.Bottom || handle == SelectionHitRegion.BottomLeft || handle == SelectionHitRegion.BottomRight)
            {
                bottom = Math.Max(clampedY, top + minH);
                bottom = Clamp(bottom, Math.Min(boundsHeight, top + minH), boundsHeight);
            }

            return new Rect(left, top, Math.Max(0, right - left), Math.Max(0, bottom - top));
        }

        /// <summary>
        /// 平移选区位置，保持宽高不变并限制在覆盖层边界内
        /// </summary>
        internal static Rect MoveSelectionRect(
            Rect currentRect,
            double deltaX,
            double deltaY,
            double boundsWidth,
            double boundsHeight)
        {
            if (currentRect.IsEmpty || boundsWidth <= 0 || boundsHeight <= 0)
            {
                return currentRect;
            }

            double maxLeft = Math.Max(0, boundsWidth - currentRect.Width);
            double maxTop = Math.Max(0, boundsHeight - currentRect.Height);

            double newLeft = Clamp(currentRect.Left + deltaX, 0, maxLeft);
            double newTop = Clamp(currentRect.Top + deltaY, 0, maxTop);

            return new Rect(newLeft, newTop, currentRect.Width, currentRect.Height);
        }

        /// <summary>
        /// 将拖拽起止点归一化并裁剪到覆盖层边界内
        /// </summary>
        internal static Rect NormalizeSelectionRect(System.Windows.Point start, System.Windows.Point end, double boundsWidth, double boundsHeight)
        {
            if (boundsWidth <= 0 || boundsHeight <= 0)
            {
                return Rect.Empty;
            }

            double x1 = Clamp(start.X, 0, boundsWidth);
            double y1 = Clamp(start.Y, 0, boundsHeight);
            double x2 = Clamp(end.X, 0, boundsWidth);
            double y2 = Clamp(end.Y, 0, boundsHeight);

            double left = Math.Min(x1, x2);
            double top = Math.Min(y1, y2);
            double right = Math.Max(x1, x2);
            double bottom = Math.Max(y1, y2);

            return new Rect(left, top, right - left, bottom - top);
        }

        /// <summary>
        /// 将覆盖层 WPF 坐标下的选区转换为源位图的物理像素裁剪矩形
        /// </summary>
        internal static Int32Rect ComputePhysicalCropRect(
            Rect selectionDip,
            double overlayWidthDip,
            double overlayHeightDip,
            int pixelWidth,
            int pixelHeight)
        {
            if (selectionDip.IsEmpty || overlayWidthDip <= 0 || overlayHeightDip <= 0 || pixelWidth <= 0 || pixelHeight <= 0)
            {
                return Int32Rect.Empty;
            }

            double scaleX = pixelWidth / overlayWidthDip;
            double scaleY = pixelHeight / overlayHeightDip;

            int left = (int)Math.Round(selectionDip.Left * scaleX);
            int top = (int)Math.Round(selectionDip.Top * scaleY);
            int right = (int)Math.Round(selectionDip.Right * scaleX);
            int bottom = (int)Math.Round(selectionDip.Bottom * scaleY);

            left = ClampInt(left, 0, pixelWidth - 1);
            top = ClampInt(top, 0, pixelHeight - 1);
            right = ClampInt(right, left, pixelWidth);
            bottom = ClampInt(bottom, top, pixelHeight);

            int width = right - left;
            int height = bottom - top;
            if (width <= 0 || height <= 0)
            {
                return Int32Rect.Empty;
            }

            return new Int32Rect(left, top, width, height);
        }

        /// <summary>
        /// 从全屏位图中裁剪指定物理像素矩形并生成独立的冻结 BitmapSource
        /// </summary>
        public static BitmapSource CropBitmap(BitmapSource source, Int32Rect cropRect)
        {
            if (source == null || cropRect.IsEmpty || cropRect.Width <= 0 || cropRect.Height <= 0)
            {
                return null;
            }

            var cropped = new CroppedBitmap(source, cropRect);
            var standalone = new WriteableBitmap(cropped);
            standalone.Freeze();
            return standalone;
        }

        /// <summary>
        /// 限制马赛克画笔大小到有效范围
        /// </summary>
        internal static int ClampMosaicBrushSize(int brushSize)
        {
            return ClampInt(brushSize, MinMosaicBrushSize, MaxMosaicBrushSize);
        }

        /// <summary>
        /// 根据方形画笔像素尺寸计算马赛克像素块边长
        /// </summary>
        internal static int ComputeMosaicBlockSize(int brushSizePx)
        {
            int clamped = Math.Max(4, brushSizePx);
            return ClampInt(clamped / 2, 6, 14);
        }

        /// <summary>
        /// 将任意 BitmapSource 转换为 Bgra32 像素缓冲区
        /// </summary>
        internal static (byte[] Pixels, int Width, int Height, int Stride) ExtractBgra32Pixels(BitmapSource source)
        {
            if (source == null) throw new ArgumentNullException(nameof(source));

            BitmapSource bgra = source.Format == PixelFormats.Bgra32
                ? source
                : new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);

            int width = bgra.PixelWidth;
            int height = bgra.PixelHeight;
            int stride = width * 4;
            byte[] pixels = new byte[height * stride];
            bgra.CopyPixels(pixels, stride, 0);
            return (pixels, width, height, stride);
        }

        /// <summary>
        /// 从 Bgra32 像素缓冲区创建可写位图
        /// </summary>
        internal static WriteableBitmap CreateWriteableBgra32(byte[] pixels, int width, int height, int stride, double dpiX = 96, double dpiY = 96)
        {
            var wb = new WriteableBitmap(
                width,
                height,
                dpiX > 0 ? dpiX : 96,
                dpiY > 0 ? dpiY : 96,
                PixelFormats.Bgra32,
                null);
            wb.WritePixels(new Int32Rect(0, 0, width, height), pixels, stride, 0);
            return wb;
        }

        /// <summary>
        /// 从 Bgra32 像素缓冲区创建独立的冻结 BitmapSource
        /// </summary>
        internal static BitmapSource CreateFrozenBitmapFromPixels(byte[] pixels, int width, int height, int stride, double dpiX = 96, double dpiY = 96)
        {
            var wb = CreateWriteableBgra32(pixels, width, height, stride, dpiX, dpiY);
            wb.Freeze();
            return wb;
        }

        /// <summary>
        /// 在 BGRA32 像素缓冲区上沿起止点用方形画笔绘制马赛克（基于原始像素块均值填充，返回发生变化的像素脏区域）
        /// </summary>
        internal static Int32Rect ApplySquareMosaicStrokeToBuffer(
            byte[] originalPixels,
            byte[] targetPixels,
            int width,
            int height,
            int stride,
            System.Windows.Point fromPx,
            System.Windows.Point toPx,
            int brushSizePx,
            int blockSizePx = 0)
        {
            if (originalPixels == null || targetPixels == null || width <= 0 || height <= 0 || stride < width * 4)
            {
                return Int32Rect.Empty;
            }

            int brush = Math.Max(4, brushSizePx);
            int block = blockSizePx > 0 ? blockSizePx : ComputeMosaicBlockSize(brush);
            double half = brush / 2.0;

            double dx = toPx.X - fromPx.X;
            double dy = toPx.Y - fromPx.Y;
            double distance = Math.Sqrt(dx * dx + dy * dy);
            double stepSize = Math.Max(1.0, brush / 4.0);
            int steps = Math.Max(1, (int)Math.Ceiling(distance / stepSize));

            int dirtyMinX = width;
            int dirtyMinY = height;
            int dirtyMaxX = -1;
            int dirtyMaxY = -1;

            var visitedBlocks = new HashSet<long>();

            for (int s = 0; s <= steps; s++)
            {
                double t = (double)s / steps;
                double cx = fromPx.X + dx * t;
                double cy = fromPx.Y + dy * t;

                int rectLeft = (int)Math.Floor(cx - half);
                int rectTop = (int)Math.Floor(cy - half);
                int rectRight = rectLeft + brush - 1;
                int rectBottom = rectTop + brush - 1;

                if (rectRight < 0 || rectBottom < 0 || rectLeft >= width || rectTop >= height)
                {
                    continue;
                }

                int minX = ClampInt(rectLeft, 0, width - 1);
                int minY = ClampInt(rectTop, 0, height - 1);
                int maxX = ClampInt(rectRight, 0, width - 1);
                int maxY = ClampInt(rectBottom, 0, height - 1);

                int startBlockX = (minX / block) * block;
                int startBlockY = (minY / block) * block;

                for (int by = startBlockY; by <= maxY; by += block)
                {
                    int bEndY = Math.Min(by + block, height);
                    for (int bx = startBlockX; bx <= maxX; bx += block)
                    {
                        int bEndX = Math.Min(bx + block, width);
                        long key = ((long)by << 32) | (uint)bx;
                        if (!visitedBlocks.Add(key))
                        {
                            continue;
                        }

                        long sumB = 0;
                        long sumG = 0;
                        long sumR = 0;
                        long sumA = 0;
                        int count = 0;

                        for (int py = by; py < bEndY; py++)
                        {
                            int rowOffset = py * stride;
                            for (int px = bx; px < bEndX; px++)
                            {
                                int idx = rowOffset + px * 4;
                                sumB += originalPixels[idx];
                                sumG += originalPixels[idx + 1];
                                sumR += originalPixels[idx + 2];
                                sumA += originalPixels[idx + 3];
                                count++;
                            }
                        }

                        if (count == 0) continue;

                        byte avgB = (byte)(sumB / count);
                        byte avgG = (byte)(sumG / count);
                        byte avgR = (byte)(sumR / count);
                        byte avgA = (byte)(sumA / count);

                        for (int py = by; py < bEndY; py++)
                        {
                            int rowOffset = py * stride;
                            for (int px = bx; px < bEndX; px++)
                            {
                                int idx = rowOffset + px * 4;
                                targetPixels[idx] = avgB;
                                targetPixels[idx + 1] = avgG;
                                targetPixels[idx + 2] = avgR;
                                targetPixels[idx + 3] = avgA;
                            }
                        }

                        if (bx < dirtyMinX) dirtyMinX = bx;
                        if (by < dirtyMinY) dirtyMinY = by;
                        if (bEndX - 1 > dirtyMaxX) dirtyMaxX = bEndX - 1;
                        if (bEndY - 1 > dirtyMaxY) dirtyMaxY = bEndY - 1;
                    }
                }
            }

            if (dirtyMaxX < dirtyMinX || dirtyMaxY < dirtyMinY)
            {
                return Int32Rect.Empty;
            }

            return new Int32Rect(dirtyMinX, dirtyMinY, dirtyMaxX - dirtyMinX + 1, dirtyMaxY - dirtyMinY + 1);
        }

        /// <summary>
        /// 对指定位图应用一段方形马赛克画笔轨迹并返回新的冻结位图
        /// </summary>
        public static BitmapSource ApplySquareMosaic(
            BitmapSource source,
            System.Windows.Point fromPx,
            System.Windows.Point toPx,
            int brushSizePx,
            int blockSizePx = 0)
        {
            if (source == null) return null;

            var (originalPixels, width, height, stride) = ExtractBgra32Pixels(source);
            byte[] workingPixels = (byte[])originalPixels.Clone();

            ApplySquareMosaicStrokeToBuffer(
                originalPixels,
                workingPixels,
                width,
                height,
                stride,
                fromPx,
                toPx,
                brushSizePx,
                blockSizePx);

            return CreateFrozenBitmapFromPixels(workingPixels, width, height, stride, source.DpiX, source.DpiY);
        }

        /// <summary>
        /// 创建截图工具条内置的“提取文字”AI 操作（提取文字并保留原排版）
        /// </summary>
        public static ActionItem CreateExtractTextAction()
        {
            string name = LanguageManager.Instance["SelectionToolbar_ExtractText"];
            if (string.IsNullOrEmpty(name)) name = "提取文字";

            string prompt = LanguageManager.Instance["Screenshot_ExtractText_Prompt"];
            if (string.IsNullOrEmpty(prompt))
            {
                prompt = "请准确提取图片中的所有文字内容，并尽可能完整保留原有的排版结构（包括标题层级、段落换行、缩进、列表编号、表格对齐以及代码块格式等）。仅输出提取后的文字内容，不要添加额外的解释、总结或无关说明。";
            }

            return new ActionItem
            {
                Id = "builtin-screenshot-extract-text",
                Name = name,
                Icon = "📝",
                Prompt = prompt,
                IsBuiltIn = true,
                PlatformId = ""
            };
        }

        /// <summary>
        /// 计算工具条在截图选区下方的位置（WPF DIP 坐标）：
        /// 默认水平居中显示在选区下方；若下方空间不足，优先移至选区上方；若上下都不足则贴在选区底部内侧，并限制在屏幕工作区内。
        /// </summary>
        internal static System.Windows.Point ComputeToolbarPositionBelowRect(
            Rect selectionScreenPx,
            System.Windows.Size toolbarSizeDip,
            double dpiScaleX,
            double dpiScaleY,
            Rect workAreaPx)
        {
            if (dpiScaleX <= 0) dpiScaleX = 1.0;
            if (dpiScaleY <= 0) dpiScaleY = 1.0;

            double selLeftDip = selectionScreenPx.Left * dpiScaleX;
            double selTopDip = selectionScreenPx.Top * dpiScaleY;
            double selRightDip = selectionScreenPx.Right * dpiScaleX;
            double selBottomDip = selectionScreenPx.Bottom * dpiScaleY;

            double workLeftDip = workAreaPx.Left * dpiScaleX;
            double workTopDip = workAreaPx.Top * dpiScaleY;
            double workRightDip = workAreaPx.Right * dpiScaleX;
            double workBottomDip = workAreaPx.Bottom * dpiScaleY;

            // 默认水平居中对齐选区
            double x = ((selLeftDip + selRightDip) / 2.0) - (toolbarSizeDip.Width / 2.0);
            // 默认显示在选区下方
            double y = selBottomDip + ToolbarVerticalGapDip;

            // 若下方超出工作区，则尝试放到选区上方
            if (y + toolbarSizeDip.Height > workBottomDip)
            {
                double aboveY = selTopDip - toolbarSizeDip.Height - ToolbarVerticalGapDip;
                if (aboveY >= workTopDip)
                {
                    y = aboveY;
                }
                else
                {
                    // 全屏或超大选区时，贴在工作区底部内侧
                    y = Math.Max(workTopDip, workBottomDip - toolbarSizeDip.Height - ToolbarVerticalGapDip);
                }
            }

            if (x + toolbarSizeDip.Width > workRightDip)
            {
                x = workRightDip - toolbarSizeDip.Width;
            }
            if (x < workLeftDip)
            {
                x = workLeftDip;
            }
            if (y < workTopDip)
            {
                y = workTopDip;
            }

            // 对齐到物理设备像素
            x = Math.Round(x / dpiScaleX) * dpiScaleX;
            y = Math.Round(y / dpiScaleY) * dpiScaleY;

            return new System.Windows.Point(x, y);
        }

        /// <summary>
        /// 生成默认截图文件名
        /// </summary>
        internal static string GenerateDefaultScreenshotFileName(DateTime timestamp)
        {
            return $"AIHelper_Screenshot_{timestamp:yyyyMMdd_HHmmss}.png";
        }

        /// <summary>
        /// 将截图位图按文件扩展名保存到磁盘（支持 PNG / JPG / BMP，默认 PNG）
        /// </summary>
        public static void SaveBitmapToFile(BitmapSource image, string filePath)
        {
            if (image == null) throw new ArgumentNullException(nameof(image));
            if (string.IsNullOrWhiteSpace(filePath)) throw new ArgumentException("File path is required.", nameof(filePath));

            string dir = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }

            string ext = Path.GetExtension(filePath)?.ToLowerInvariant();
            BitmapEncoder encoder;
            if (ext == ".jpg" || ext == ".jpeg")
            {
                encoder = new JpegBitmapEncoder { QualityLevel = 95 };
            }
            else if (ext == ".bmp")
            {
                encoder = new BmpBitmapEncoder();
            }
            else
            {
                encoder = new PngBitmapEncoder();
            }

            encoder.Frames.Add(BitmapFrame.Create(image));
            using (var stream = new FileStream(filePath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                encoder.Save(stream);
            }
        }

        private static double Clamp(double value, double min, double max)
        {
            if (value < min) return min;
            if (value > max) return max;
            return value;
        }

        private static int ClampInt(int value, int min, int max)
        {
            if (value < min) return min;
            if (value > max) return max;
            return value;
        }
    }
}
