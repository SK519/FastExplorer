using System;
using System.Buffers;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using FastExplorer.Core;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace FastExplorer.Services
{
    public partial class IconThumbnailService
    {
        private static readonly int BitmapHeaderSize = Marshal.SizeOf<Win32Interop.BITMAPINFOHEADER>();
        private static readonly int BitmapStructSize = Marshal.SizeOf<Win32Interop.BITMAP>();

        /// <summary>
        /// UI スレッド上で SoftwareBitmap から独立した WriteableBitmap を同期生成する。
        /// WriteableBitmap はピクセルバッファを完全所有するため、生成直後に SoftwareBitmap.Dispose() しても
        /// WinUI 3 の RO_E_CLOSED (0x80000013) / 0xc000027b クラッシュが一切発生しない。
        /// </summary>
        public static Microsoft.UI.Xaml.Media.Imaging.WriteableBitmap? CreateWriteableBitmapFromSoftwareBitmap(SoftwareBitmap? softwareBitmap)
        {
            if (softwareBitmap == null) return null;
            try
            {
                int width = softwareBitmap.PixelWidth;
                int height = softwareBitmap.PixelHeight;
                if (width <= 0 || height <= 0) return null;

                SoftwareBitmap? converted = null;
                SoftwareBitmap source = softwareBitmap;
                if (softwareBitmap.BitmapPixelFormat != BitmapPixelFormat.Bgra8 ||
                    softwareBitmap.BitmapAlphaMode == BitmapAlphaMode.Straight)
                {
                    converted = SoftwareBitmap.Convert(softwareBitmap, BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied);
                    source = converted;
                }

                try
                {
                    var wb = new Microsoft.UI.Xaml.Media.Imaging.WriteableBitmap(width, height);
                    source.CopyToBuffer(wb.PixelBuffer);
                    wb.Invalidate();
                    return wb;
                }
                finally
                {
                    converted?.Dispose();
                }
            }
            catch
            {
                return null;
            }
        }

        public static Microsoft.UI.Xaml.Media.Imaging.WriteableBitmap? CreateWriteableBitmapFromPremultipliedBgra8(
            byte[] bgraPixels,
            int byteLength,
            int width,
            int height)
        {
            if (bgraPixels == null || byteLength <= 0 || width <= 0 || height <= 0) return null;
            try
            {
                var wb = new Microsoft.UI.Xaml.Media.Imaging.WriteableBitmap(width, height);
                using var stream = wb.PixelBuffer.AsStream();
                stream.Write(bgraPixels, 0, byteLength);
                wb.Invalidate();
                return wb;
            }
            catch
            {
                return null;
            }
        }

        public static SoftwareBitmap? ConvertHIconToSoftwareBitmap(nint hIcon)
        {
            if (hIcon == nint.Zero) return null;
            try
            {
                if (!Win32Interop.GetIconInfo(hIcon, out var iconInfo))
                    return null;

                nint hBitmap = iconInfo.hbmColor != nint.Zero ? iconInfo.hbmColor : iconInfo.hbmMask;
                int width = 16;
                int height = 16;
                try
                {
                    if (hBitmap != nint.Zero)
                    {
                        Win32Interop.GetObject(hBitmap, BitmapStructSize, out var bmp);
                        width = bmp.bmWidth;
                        height = bmp.bmHeight;
                        if (iconInfo.hbmColor == nint.Zero) height /= 2;
                    }
                }
                finally
                {
                    if (iconInfo.hbmColor != nint.Zero) Win32Interop.DeleteObject(iconInfo.hbmColor);
                    if (iconInfo.hbmMask != nint.Zero) Win32Interop.DeleteObject(iconInfo.hbmMask);
                }

                if (width <= 0 || height <= 0) return null;

                var bmi = new Win32Interop.BITMAPINFO
                {
                    bmiHeader = new Win32Interop.BITMAPINFOHEADER
                    {
                        biSize = (uint)BitmapHeaderSize,
                        biWidth = width,
                        biHeight = -height, // top-down
                        biPlanes = 1,
                        biBitCount = 32,
                        biCompression = Win32Interop.BI_RGB
                    }
                };

                nint hdcScreen = Win32Interop.GetDC(nint.Zero);
                try
                {
                    nint hdcMem = Win32Interop.CreateCompatibleDC(hdcScreen);
                    try
                    {
                        nint hDib = Win32Interop.CreateDIBSection(hdcMem, ref bmi, Win32Interop.DIB_RGB_COLORS, out nint ppvBits, nint.Zero, 0);
                        try
                        {
                            if (hDib == nint.Zero || ppvBits == nint.Zero) return null;

                            nint hOld = Win32Interop.SelectObject(hdcMem, hDib);
                            try
                            {
                                // DrawIconEx による Windows 純正の滑らかな 32bit アンチエイリアス描画
                                Win32Interop.DrawIconEx(hdcMem, 0, 0, hIcon, width, height, 0, nint.Zero, Win32Interop.DI_NORMAL);
                            }
                            finally
                            {
                                Win32Interop.SelectObject(hdcMem, hOld);
                            }

                            int requiredBytes = width * height * 4;
                            byte[] pixelData = ArrayPool<byte>.Shared.Rent(requiredBytes);
                            try
                            {
                                Marshal.Copy(ppvBits, pixelData, 0, requiredBytes);

                                bool hasAlpha = false;
                                for (int i = 3; i < requiredBytes; i += 4)
                                {
                                    if (pixelData[i] > 0)
                                    {
                                        hasAlpha = true;
                                        break;
                                    }
                                }

                                if (!hasAlpha)
                                {
                                    for (int i = 3; i < requiredBytes; i += 4)
                                    {
                                        pixelData[i] = 255;
                                    }
                                }

                                return SoftwareBitmap.CreateCopyFromBuffer(
                                    pixelData.AsBuffer(0, requiredBytes),
                                    BitmapPixelFormat.Bgra8,
                                    width,
                                    height,
                                    hasAlpha ? BitmapAlphaMode.Premultiplied : BitmapAlphaMode.Ignore);
                            }
                            finally
                            {
                                ArrayPool<byte>.Shared.Return(pixelData);
                            }
                        }
                        finally
                        {
                            if (hDib != nint.Zero) Win32Interop.DeleteObject(hDib);
                        }
                    }
                    finally
                    {
                        if (hdcMem != nint.Zero) Win32Interop.DeleteDC(hdcMem);
                    }
                }
                finally
                {
                    if (hdcScreen != nint.Zero) Win32Interop.ReleaseDC(nint.Zero, hdcScreen);
                }
            }
            catch
            {
                return null;
            }
        }

        public static SoftwareBitmap? ConvertHBitmapToSoftwareBitmap(nint hBitmap, bool isDirectory = false)
        {
            if (hBitmap == nint.Zero) return null;
            try
            {
                Win32Interop.GetObject(hBitmap, BitmapStructSize, out var bmp);
                int width = bmp.bmWidth;
                int height = bmp.bmHeight;
                if (width <= 0 || height <= 0) return null;

                var bmi = new Win32Interop.BITMAPINFO
                {
                    bmiHeader = new Win32Interop.BITMAPINFOHEADER
                    {
                        biSize = (uint)BitmapHeaderSize,
                        biWidth = width,
                        biHeight = -height,
                        biPlanes = 1,
                        biBitCount = 32,
                        biCompression = Win32Interop.BI_RGB
                    }
                };

                int requiredBytes = width * height * 4;
                byte[] pixelData = ArrayPool<byte>.Shared.Rent(requiredBytes);

                try
                {
                    nint hdc = Win32Interop.GetDC(nint.Zero);
                    try
                    {
                        int scanLines = Win32Interop.GetDIBits(
                            hdc,
                            hBitmap,
                            0,
                            (uint)height,
                            pixelData,
                            ref bmi,
                            Win32Interop.DIB_RGB_COLORS);

                        if (scanLines == 0) return null;
                    }
                    finally
                    {
                        Win32Interop.ReleaseDC(nint.Zero, hdc);
                    }

                    bool hasAlpha = false;
                    for (int i = 3; i < requiredBytes; i += 4)
                    {
                        if (pixelData[i] > 0)
                        {
                            hasAlpha = true;
                            break;
                        }
                    }

                    // フォルダーの場合で四隅が白の場合は白背景プレートとみなして破棄し、透過アイコンへフォールバック
                    if (isDirectory)
                    {
                        int tl = 0;
                        int tr = Math.Max(0, (width - 1) * 4);
                        int bl = Math.Max(0, (height - 1) * width * 4);
                        int br = Math.Max(0, ((height - 1) * width + width - 1) * 4);

                        if (br + 2 < requiredBytes)
                        {
                            bool isCornerWhite = (pixelData[tl] > 240 && pixelData[tl + 1] > 240 && pixelData[tl + 2] > 240) &&
                                                 (pixelData[tr] > 240 && pixelData[tr + 1] > 240 && pixelData[tr + 2] > 240);

                            if (isCornerWhite)
                            {
                                return null;
                            }
                        }
                    }

                    if (!hasAlpha)
                    {
                        for (int i = 3; i < requiredBytes; i += 4)
                        {
                            pixelData[i] = 255;
                        }
                    }

                    return SoftwareBitmap.CreateCopyFromBuffer(
                        pixelData.AsBuffer(0, requiredBytes),
                        BitmapPixelFormat.Bgra8,
                        width,
                        height,
                        hasAlpha ? BitmapAlphaMode.Premultiplied : BitmapAlphaMode.Ignore);
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(pixelData);
                }
            }
            catch
            {
                return null;
            }
        }
    }
}
