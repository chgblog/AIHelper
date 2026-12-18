// Copyright (C) 2026 chgblog
// SPDX-License-Identifier: GPL-3.0
using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;

namespace AIHelper.Services
{
    /// <summary>
    /// 屏幕截图捕获、裁剪、保存以及选区/工具条定位计算服务
    /// </summary>
    public static class ScreenshotService
    {
        public const int MinSelectionPixels = 5;
        public const double ToolbarVerticalGapDip = 10.0;

        [DllImport("gdi32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DeleteObject(IntPtr hObject);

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

            using (var bitmap = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format32bppArgb))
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
