using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using FastExplorer.Services;
using Microsoft.UI.Xaml;

namespace FastExplorer
{
    public sealed partial class MainWindow
    {
        #region Wallpaper & Background

        private static string? _cachedWallpaperPath;
        private static long _cachedWallpaperLength;
        private static long _cachedWallpaperLastWriteTicks;
        private static Microsoft.UI.Xaml.Media.ImageSource? _cachedWallpaperBitmap;
        private string? _currentLoadedWallpaperPath;
        private CancellationTokenSource? _wallpaperEvalCts;

        private void ClearWallpaperVisuals(bool clearStaticCache)
        {
            if (BackgroundHostGrid != null) BackgroundHostGrid.Visibility = Visibility.Collapsed;
            if (BackgroundImageHost != null) BackgroundImageHost.Source = null;
            _currentLoadedWallpaperPath = null;

            if (clearStaticCache)
            {
                _cachedWallpaperBitmap = null;
                _cachedWallpaperPath = null;
                _cachedWallpaperLength = 0;
                _cachedWallpaperLastWriteTicks = 0;
            }
        }

        public async void ApplyWallpaper(bool isStartup = false, bool preferSyncDiskCache = false)
        {
            _wallpaperEvalCts?.Cancel();
            _wallpaperEvalCts?.Dispose();
            _wallpaperEvalCts = new CancellationTokenSource();
            var ct = _wallpaperEvalCts.Token;

            try
            {
                var ui = ConfigService.Current.Ui;
                string path = ui.BackgroundImagePath;

                if (string.IsNullOrWhiteSpace(path))
                {
                    ClearWallpaperVisuals(clearStaticCache: true);
                    WallpaperService.ClearStartupPrefetch();
                    WallpaperService.DeleteDiskCacheAsync();
                    return;
                }

                var fi = new FileInfo(path);
                if (!fi.Exists)
                {
                    ClearWallpaperVisuals(clearStaticCache: true);
                    WallpaperService.ClearStartupPrefetch();
                    WallpaperService.DeleteDiskCacheAsync();
                    return;
                }

                long fileLength = fi.Length;
                long lastWriteTicks = fi.LastWriteTimeUtc.Ticks;

                if (ui.DisableWallpaperOutsideHome)
                {
                    var ssids = ui.HomeSsids ?? [];
                    var macs = ui.HomeMacs ?? [];

                    if (NetworkLocationService.Instance.TryGetCachedIsAtHome(ssids, macs, out bool cachedHome))
                    {
                        if (!cachedHome)
                        {
                            ClearWallpaperVisuals(clearStaticCache: true);
                            return;
                        }
                    }
                    else
                    {
                        var homeTask = NetworkLocationService.Instance.GetOrStartIsAtHomeAsync(
                            ssids,
                            macs,
                            maxRetries: 10,
                            ct);
                        bool isAtHome = homeTask.IsCompletedSuccessfully
                            ? homeTask.Result
                            : await homeTask;

                        if (ct.IsCancellationRequested) return;

                        if (!isAtHome)
                        {
                            ClearWallpaperVisuals(clearStaticCache: true);
                            return;
                        }
                    }
                }

                // 不透明度・ティント・フィットを即時反映
                if (BackgroundHostGrid == null || BackgroundImageHost == null) return;
                UpdateWallpaperProperties();

                // 同一パス・同一ファイルメタデータの場合はメモリキャッシュを即座に再利用
                if (_cachedWallpaperBitmap != null &&
                    string.Equals(_cachedWallpaperPath, path, StringComparison.OrdinalIgnoreCase) &&
                    _cachedWallpaperLength == fileLength &&
                    _cachedWallpaperLastWriteTicks == lastWriteTicks)
                {
                    if (!ReferenceEquals(BackgroundImageHost.Source, _cachedWallpaperBitmap))
                    {
                        BackgroundImageHost.Source = _cachedWallpaperBitmap;
                    }
                    _currentLoadedWallpaperPath = path;
                    BackgroundHostGrid.Visibility = Visibility.Visible;
                    WallpaperService.ClearStartupPrefetch();
                    if (isStartup)
                    {
                        FastExplorer.Helpers.StartupProfiler.Mark("Wallpaper.Applied.Sync");
                    }
                    return;
                }

                int targetDecodeWidth = WallpaperService.GetTargetDecodeWidth();
                bool appliedSync = false;
                DecodedWallpaper? decoded = null;

                var decodeTask = WallpaperService.GetOrStartDecodeAsync(path, targetDecodeWidth, ct);
                if (decodeTask.IsCompletedSuccessfully)
                {
                    decoded = decodeTask.Result;
                    appliedSync = true;
                }
                else if (preferSyncDiskCache)
                {
                    decoded = WallpaperService.TryLoadFromDiskCacheSync(path, targetDecodeWidth);
                    if (decoded != null)
                    {
                        appliedSync = true;
                    }
                    else
                    {
                        decoded = await decodeTask;
                    }
                }
                else
                {
                    decoded = await decodeTask;
                }

                if (ct.IsCancellationRequested) return;
                WallpaperService.ClearStartupPrefetch();

                if (decoded != null && !decoded.RequiresBitmapImageFallback && decoded.PremultipliedBgraPixels != null)
                {
                    var wb = IconThumbnailService.CreateWriteableBitmapFromPremultipliedBgra8(
                        decoded.PremultipliedBgraPixels,
                        decoded.PremultipliedBgraPixels.Length,
                        decoded.Width,
                        decoded.Height);

                    if (wb != null)
                    {
                        _cachedWallpaperPath = path;
                        _cachedWallpaperLength = fileLength;
                        _cachedWallpaperLastWriteTicks = lastWriteTicks;
                        _cachedWallpaperBitmap = wb;
                        BackgroundImageHost.Source = wb;
                        _currentLoadedWallpaperPath = path;
                        BackgroundHostGrid.Visibility = Visibility.Visible;

                        if (isStartup)
                        {
                            FastExplorer.Helpers.StartupProfiler.Mark(appliedSync ? "Wallpaper.Applied.Sync" : "Wallpaper.Applied.Async");
                        }
                        return;
                    }
                }

                // アニメーション GIF 等や WIC デコード失敗時の BitmapImage フォールバック
                var bitmap = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage();
                if (!path.EndsWith(".gif", StringComparison.OrdinalIgnoreCase))
                {
                    bitmap.DecodePixelWidth = targetDecodeWidth;
                }

                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 65536, useAsync: true))
                using (var ras = fs.AsRandomAccessStream())
                {
                    await bitmap.SetSourceAsync(ras);
                }

                if (ct.IsCancellationRequested) return;

                _cachedWallpaperPath = path;
                _cachedWallpaperLength = fileLength;
                _cachedWallpaperLastWriteTicks = lastWriteTicks;
                _cachedWallpaperBitmap = bitmap;
                BackgroundImageHost.Source = bitmap;
                _currentLoadedWallpaperPath = path;
                BackgroundHostGrid.Visibility = Visibility.Visible;

                if (isStartup)
                {
                    FastExplorer.Helpers.StartupProfiler.Mark("Wallpaper.Applied.Async");
                }
            }
            catch (OperationCanceledException)
            {
                // 新しい壁紙適用リクエストによりキャンセルされた場合は何もしない
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[Wallpaper] Error applying wallpaper: {ex.Message}");
                if (BackgroundHostGrid != null) BackgroundHostGrid.Visibility = Visibility.Collapsed;
            }
        }

        public void UpdateWallpaperProperties()
        {
            if (BackgroundImageHost == null || BackgroundTintOverlay == null) return;
            try
            {
                var ui = ConfigService.Current.Ui;

                // 不透明度 (Opacity)
                BackgroundImageHost.Opacity = Math.Clamp(ui.BackgroundOpacity, 0.0, 1.0);

                // フィット方式 (Stretch)
                BackgroundImageHost.Stretch = ui.BackgroundFit switch
                {
                    "Uniform" => Microsoft.UI.Xaml.Media.Stretch.Uniform,
                    "Fill" => Microsoft.UI.Xaml.Media.Stretch.Fill,
                    "None" => Microsoft.UI.Xaml.Media.Stretch.None,
                    _ => Microsoft.UI.Xaml.Media.Stretch.UniformToFill
                };

                // 背景ティントオーバーレイ
                BackgroundTintOverlay.Opacity = Math.Clamp(ui.BackgroundTintOpacity, 0.0, 1.0);
            }
            catch { }
        }

        #endregion
    }
}
