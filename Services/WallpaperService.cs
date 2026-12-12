using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FastExplorer.Core;
using FastExplorer.Models;
using Windows.Graphics.Imaging;

namespace FastExplorer.Services
{
    public sealed class DecodedWallpaper
    {
        public string SourcePath { get; }
        public long SourceFileLength { get; }
        public long SourceLastWriteTimeUtcTicks { get; }
        public int Width { get; }
        public int Height { get; }
        public byte[]? PremultipliedBgraPixels { get; }
        public bool RequiresBitmapImageFallback { get; }

        public DecodedWallpaper(
            string sourcePath,
            long sourceFileLength,
            long sourceLastWriteTimeUtcTicks,
            int width,
            int height,
            byte[]? premultipliedBgraPixels,
            bool requiresBitmapImageFallback = false)
        {
            SourcePath = sourcePath;
            SourceFileLength = sourceFileLength;
            SourceLastWriteTimeUtcTicks = sourceLastWriteTimeUtcTicks;
            Width = width;
            Height = height;
            PremultipliedBgraPixels = premultipliedBgraPixels;
            RequiresBitmapImageFallback = requiresBitmapImageFallback;
        }

        public static DecodedWallpaper CreateBitmapImageFallback(
            string sourcePath,
            long fileLength,
            long lastWriteTicks)
        {
            return new DecodedWallpaper(
                sourcePath,
                fileLength,
                lastWriteTicks,
                0,
                0,
                null,
                requiresBitmapImageFallback: true);
        }
    }

    public static class WallpaperService
    {
        private const uint CacheMagic = 0x50574546; // "FEWP"
        private const int CacheVersion = 1;
        private const int FixedHeaderBytes = 40;
        private const int MaxDimension = 4096;
        private const long MaxCachedPixels = 8_388_608; // 32 MB BGRA8
        private const long MaxCachedPixelBytes = 64L * 1024 * 1024;

        private static readonly string CacheDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "FastExplorer",
            "Cache");

        private static readonly string CacheFilePath = Path.Combine(CacheDir, "wallpaper.cache");

        private static readonly object _prefetchLock = new();
        private static Task<DecodedWallpaper?>? _prefetchTask;
        private static string? _prefetchPath;
        private static int _prefetchTargetWidth;

        public static int GetTargetDecodeWidth()
        {
            try
            {
                int screenWidth = Win32Interop.GetSystemMetrics(Win32Interop.SM_CXSCREEN);
                if (screenWidth > 0)
                {
                    return Math.Clamp(screenWidth, 1280, 2560);
                }
            }
            catch
            {
                // ignored
            }
            return 2560;
        }

        public static void StartStartupPrefetch(UiConfig ui)
        {
            if (ui == null || string.IsNullOrWhiteSpace(ui.BackgroundImagePath))
            {
                return;
            }

            if (ui.DisableWallpaperOutsideHome)
            {
                _ = NetworkLocationService.Instance.GetOrStartIsAtHomeAsync(
                    ui.HomeSsids ?? [],
                    ui.HomeMacs ?? [],
                    maxRetries: 10);
            }

            string normalizedPath = NormalizePath(ui.BackgroundImagePath);
            int targetWidth = GetTargetDecodeWidth();

            lock (_prefetchLock)
            {
                if (_prefetchTask != null &&
                    !_prefetchTask.IsFaulted &&
                    !_prefetchTask.IsCanceled &&
                    _prefetchTargetWidth == targetWidth &&
                    string.Equals(_prefetchPath, normalizedPath, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                _prefetchPath = normalizedPath;
                _prefetchTargetWidth = targetWidth;
                _prefetchTask = Task.Run(() => LoadOrDecodeWallpaperAsync(normalizedPath, targetWidth, CancellationToken.None));
            }
        }

        public static void EnsureBackgroundWarmup(UiConfig ui)
        {
            if (ui == null) return;

            _ = Task.Run(async () =>
            {
                try
                {
                    if (ui.DisableWallpaperOutsideHome)
                    {
                        _ = NetworkLocationService.Instance.GetOrStartIsAtHomeAsync(
                            ui.HomeSsids ?? [],
                            ui.HomeMacs ?? [],
                            maxRetries: 10);
                    }

                    if (string.IsNullOrWhiteSpace(ui.BackgroundImagePath))
                    {
                        return;
                    }

                    string normalizedPath = NormalizePath(ui.BackgroundImagePath);
                    int targetWidth = GetTargetDecodeWidth();
                    if (!IsDiskCacheValidFor(normalizedPath, targetWidth))
                    {
                        _ = await LoadOrDecodeWallpaperAsync(normalizedPath, targetWidth, CancellationToken.None)
                            .ConfigureAwait(false);
                    }
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[WallpaperService] EnsureBackgroundWarmup error: {ex.Message}");
                }
            });
        }

        public static Task<DecodedWallpaper?> GetOrStartDecodeAsync(string path, int targetWidth, CancellationToken ct)
        {
            string normalizedPath = NormalizePath(path);
            Task<DecodedWallpaper?>? existing = null;

            lock (_prefetchLock)
            {
                if (_prefetchTask != null &&
                    !_prefetchTask.IsFaulted &&
                    !_prefetchTask.IsCanceled &&
                    _prefetchTargetWidth == targetWidth &&
                    string.Equals(_prefetchPath, normalizedPath, StringComparison.OrdinalIgnoreCase))
                {
                    existing = _prefetchTask;
                }
            }

            if (existing != null)
            {
                if (ct.CanBeCanceled && !existing.IsCompleted)
                {
                    return existing.WaitAsync(ct);
                }
                return existing;
            }

            return Task.Run(() => LoadOrDecodeWallpaperAsync(normalizedPath, targetWidth, ct), ct);
        }

        public static void ClearStartupPrefetch()
        {
            lock (_prefetchLock)
            {
                _prefetchTask = null;
                _prefetchPath = null;
                _prefetchTargetWidth = 0;
            }
        }

        public static DecodedWallpaper? TryLoadFromDiskCacheSync(string path, int targetWidth)
        {
            try
            {
                string normalizedPath = NormalizePath(path);
                var fi = new FileInfo(normalizedPath);
                if (!fi.Exists) return null;

                if (!File.Exists(CacheFilePath)) return null;

                using var fs = new FileStream(
                    CacheFilePath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete,
                    65536,
                    useAsync: false);

                if (fs.Length < FixedHeaderBytes) return null;

                Span<byte> header = stackalloc byte[FixedHeaderBytes];
                if (!TryReadExact(fs, header)) return null;

                if (!TryParseAndValidateHeader(
                        header,
                        targetWidth,
                        fi.Length,
                        fi.LastWriteTimeUtc.Ticks,
                        out int width,
                        out int height,
                        out int pathByteLen))
                {
                    return null;
                }

                long expectedPixelBytes = (long)width * height * 4L;
                if (expectedPixelBytes <= 0 || expectedPixelBytes > MaxCachedPixelBytes) return null;

                long expectedTotalLength = FixedHeaderBytes + (long)pathByteLen + expectedPixelBytes;
                if (fs.Length != expectedTotalLength) return null;

                byte[] pathBytes = new byte[pathByteLen];
                if (!TryReadExact(fs, pathBytes)) return null;

                string cachedPath = Encoding.UTF8.GetString(pathBytes);
                if (!string.Equals(cachedPath, normalizedPath, StringComparison.OrdinalIgnoreCase))
                {
                    return null;
                }

                byte[] pixels = new byte[expectedPixelBytes];
                if (!TryReadExact(fs, pixels)) return null;

                return new DecodedWallpaper(
                    normalizedPath,
                    fi.Length,
                    fi.LastWriteTimeUtc.Ticks,
                    width,
                    height,
                    pixels);
            }
            catch
            {
                return null;
            }
        }

        public static async Task<DecodedWallpaper?> LoadOrDecodeWallpaperAsync(
            string path,
            int targetWidth,
            CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();

            string normalizedPath = NormalizePath(path);
            var fi = new FileInfo(normalizedPath);
            if (!fi.Exists) return null;

            long fileLength = fi.Length;
            long lastWriteTicks = fi.LastWriteTimeUtc.Ticks;

            var cached = TryLoadFromDiskCacheSync(normalizedPath, targetWidth);
            if (cached != null)
            {
                return cached;
            }

            ct.ThrowIfCancellationRequested();

            try
            {
                using var fs = new FileStream(
                    normalizedPath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete,
                    65536,
                    useAsync: false);
                using var ras = fs.AsRandomAccessStream();

                var decoder = await BitmapDecoder.CreateAsync(ras).AsTask(ct).ConfigureAwait(false);

                if (decoder.FrameCount > 1 &&
                    normalizedPath.EndsWith(".gif", StringComparison.OrdinalIgnoreCase))
                {
                    return DecodedWallpaper.CreateBitmapImageFallback(normalizedPath, fileLength, lastWriteTicks);
                }

                uint orientedW = decoder.OrientedPixelWidth;
                uint orientedH = decoder.OrientedPixelHeight;
                if (orientedW == 0 || orientedH == 0)
                {
                    return DecodedWallpaper.CreateBitmapImageFallback(normalizedPath, fileLength, lastWriteTicks);
                }

                double scale = 1.0;
                if (orientedW > targetWidth)
                {
                    scale = Math.Min(scale, (double)targetWidth / orientedW);
                }

                long projectedPixels = (long)Math.Round(orientedW * scale) * (long)Math.Round(orientedH * scale);
                if (projectedPixels > MaxCachedPixels && projectedPixels > 0)
                {
                    scale *= Math.Sqrt((double)MaxCachedPixels / projectedPixels);
                }

                var transform = new BitmapTransform();
                if (scale < 1.0)
                {
                    transform.ScaledWidth = Math.Max(1u, (uint)Math.Round(decoder.PixelWidth * scale));
                    transform.ScaledHeight = Math.Max(1u, (uint)Math.Round(decoder.PixelHeight * scale));
                    transform.InterpolationMode = BitmapInterpolationMode.Fant;
                }

                using var softwareBitmap = await decoder.GetSoftwareBitmapAsync(
                        BitmapPixelFormat.Bgra8,
                        BitmapAlphaMode.Premultiplied,
                        transform,
                        ExifOrientationMode.RespectExifOrientation,
                        ColorManagementMode.ColorManageToSRgb)
                    .AsTask(ct)
                    .ConfigureAwait(false);

                int width = softwareBitmap.PixelWidth;
                int height = softwareBitmap.PixelHeight;
                long byteCount = (long)width * height * 4L;
                if (width <= 0 || height <= 0 || byteCount <= 0 || byteCount > MaxCachedPixelBytes)
                {
                    return DecodedWallpaper.CreateBitmapImageFallback(normalizedPath, fileLength, lastWriteTicks);
                }

                byte[] pixels = new byte[byteCount];
                softwareBitmap.CopyToBuffer(pixels.AsBuffer());

                var decoded = new DecodedWallpaper(
                    normalizedPath,
                    fileLength,
                    lastWriteTicks,
                    width,
                    height,
                    pixels);

                _ = Task.Run(() => SaveDiskCache(decoded, targetWidth));
                return decoded;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[WallpaperService] WIC decode failed, falling back to BitmapImage: {ex.Message}");
                return DecodedWallpaper.CreateBitmapImageFallback(normalizedPath, fileLength, lastWriteTicks);
            }
        }

        public static void DeleteDiskCacheAsync()
        {
            _ = Task.Run(() =>
            {
                try
                {
                    if (File.Exists(CacheFilePath))
                    {
                        File.Delete(CacheFilePath);
                    }
                }
                catch
                {
                    // ignored
                }
            });
        }

        private static bool IsDiskCacheValidFor(string normalizedPath, int targetWidth)
        {
            try
            {
                var fi = new FileInfo(normalizedPath);
                if (!fi.Exists || !File.Exists(CacheFilePath)) return false;

                using var fs = new FileStream(
                    CacheFilePath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete,
                    4096,
                    useAsync: false);

                if (fs.Length < FixedHeaderBytes) return false;

                Span<byte> header = stackalloc byte[FixedHeaderBytes];
                if (!TryReadExact(fs, header)) return false;

                if (!TryParseAndValidateHeader(
                        header,
                        targetWidth,
                        fi.Length,
                        fi.LastWriteTimeUtc.Ticks,
                        out int width,
                        out int height,
                        out int pathByteLen))
                {
                    return false;
                }

                long expectedTotalLength = FixedHeaderBytes + (long)pathByteLen + ((long)width * height * 4L);
                if (fs.Length != expectedTotalLength) return false;

                byte[] pathBytes = new byte[pathByteLen];
                if (!TryReadExact(fs, pathBytes)) return false;

                string cachedPath = Encoding.UTF8.GetString(pathBytes);
                return string.Equals(cachedPath, normalizedPath, StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        private static bool TryParseAndValidateHeader(
            ReadOnlySpan<byte> header,
            int expectedTargetWidth,
            long expectedFileLength,
            long expectedLastWriteTicks,
            out int width,
            out int height,
            out int pathByteLen)
        {
            width = 0;
            height = 0;
            pathByteLen = 0;

            uint magic = BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(0, 4));
            int version = BinaryPrimitives.ReadInt32LittleEndian(header.Slice(4, 4));
            int cachedTargetWidth = BinaryPrimitives.ReadInt32LittleEndian(header.Slice(8, 4));
            long fileLen = BinaryPrimitives.ReadInt64LittleEndian(header.Slice(12, 8));
            long lastWriteTicks = BinaryPrimitives.ReadInt64LittleEndian(header.Slice(20, 8));
            width = BinaryPrimitives.ReadInt32LittleEndian(header.Slice(28, 4));
            height = BinaryPrimitives.ReadInt32LittleEndian(header.Slice(32, 4));
            pathByteLen = BinaryPrimitives.ReadInt32LittleEndian(header.Slice(36, 4));

            if (magic != CacheMagic || version != CacheVersion) return false;
            if (cachedTargetWidth != expectedTargetWidth) return false;
            if (fileLen != expectedFileLength || lastWriteTicks != expectedLastWriteTicks) return false;
            if (width <= 0 || width > MaxDimension || height <= 0 || height > MaxDimension) return false;
            if (pathByteLen <= 0 || pathByteLen > 16384) return false;

            return true;
        }

        private static void SaveDiskCache(DecodedWallpaper decoded, int targetWidth)
        {
            if (decoded.PremultipliedBgraPixels == null || decoded.Width <= 0 || decoded.Height <= 0)
            {
                return;
            }

            string? tempPath = null;
            try
            {
                Directory.CreateDirectory(CacheDir);
                tempPath = Path.Combine(CacheDir, $"wallpaper.{Guid.NewGuid():N}.tmp");

                byte[] pathBytes = Encoding.UTF8.GetBytes(decoded.SourcePath);
                Span<byte> header = stackalloc byte[FixedHeaderBytes];
                BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(0, 4), CacheMagic);
                BinaryPrimitives.WriteInt32LittleEndian(header.Slice(4, 4), CacheVersion);
                BinaryPrimitives.WriteInt32LittleEndian(header.Slice(8, 4), targetWidth);
                BinaryPrimitives.WriteInt64LittleEndian(header.Slice(12, 8), decoded.SourceFileLength);
                BinaryPrimitives.WriteInt64LittleEndian(header.Slice(20, 8), decoded.SourceLastWriteTimeUtcTicks);
                BinaryPrimitives.WriteInt32LittleEndian(header.Slice(28, 4), decoded.Width);
                BinaryPrimitives.WriteInt32LittleEndian(header.Slice(32, 4), decoded.Height);
                BinaryPrimitives.WriteInt32LittleEndian(header.Slice(36, 4), pathBytes.Length);

                using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: false))
                {
                    fs.Write(header);
                    fs.Write(pathBytes);
                    fs.Write(decoded.PremultipliedBgraPixels);
                }

                File.Move(tempPath, CacheFilePath, overwrite: true);
                tempPath = null;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[WallpaperService] SaveDiskCache error: {ex.Message}");
            }
            finally
            {
                if (tempPath != null)
                {
                    try { File.Delete(tempPath); } catch { }
                }
            }
        }

        private static bool TryReadExact(Stream stream, Span<byte> buffer)
        {
            int totalRead = 0;
            while (totalRead < buffer.Length)
            {
                int read = stream.Read(buffer.Slice(totalRead));
                if (read <= 0) return false;
                totalRead += read;
            }
            return true;
        }

        private static string NormalizePath(string path)
        {
            try
            {
                return Path.GetFullPath(path.Trim());
            }
            catch
            {
                return path.Trim();
            }
        }
    }
}
