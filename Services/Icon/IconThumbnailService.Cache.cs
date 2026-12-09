using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using FastExplorer.Models;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics.Imaging;

namespace FastExplorer.Services
{
    public partial class IconThumbnailService
    {
        public void ClearCache()
        {
            lock (_lruLock)
            {
                _imageSourceCache.Clear();
                _thumbnailSourceCache.Clear();
                _imageSourceKeys.Clear();
                _thumbnailSourceKeys.Clear();
                _imageSourceNodes.Clear();
                _thumbnailSourceNodes.Clear();
            }
        }

        private void TouchImageKey(string key)
        {
            if (Monitor.TryEnter(_lruLock))
            {
                try
                {
                    if (_imageSourceNodes.TryGetValue(key, out var node) && node.List == _imageSourceKeys && node != _imageSourceKeys.Last)
                    {
                        _imageSourceKeys.Remove(node);
                        _imageSourceKeys.AddLast(node);
                    }
                }
                finally
                {
                    Monitor.Exit(_lruLock);
                }
            }
        }

        private void TouchThumbnailKey(string key)
        {
            if (Monitor.TryEnter(_lruLock))
            {
                try
                {
                    if (_thumbnailSourceNodes.TryGetValue(key, out var node) && node.List == _thumbnailSourceKeys && node != _thumbnailSourceKeys.Last)
                    {
                        _thumbnailSourceKeys.Remove(node);
                        _thumbnailSourceKeys.AddLast(node);
                    }
                }
                finally
                {
                    Monitor.Exit(_lruLock);
                }
            }
        }

        public static bool IsSharedBitmap(SoftwareBitmap? bmp)
        {
            if (bmp == null) return false;
            return ReferenceEquals(bmp, _defaultFolderBitmap) ||
                   ReferenceEquals(bmp, _defaultFileBitmap) ||
                   ReferenceEquals(bmp, _defaultPcBitmap) ||
                   ReferenceEquals(bmp, _defaultHomeBitmap) ||
                   ReferenceEquals(bmp, _defaultRecycleBinBitmap) ||
                   ReferenceEquals(bmp, _defaultNetworkBitmap) ||
                   ReferenceEquals(bmp, _defaultWslBitmap) ||
                   ReferenceEquals(bmp, _defaultDriveBitmap);
        }

        private static string GetCacheKey(FileItem item)
        {
            string sizePrefix = item.AllowThumbnail ? "large::" : "small::";

            if (item.FullPath.Equals("Home", StringComparison.OrdinalIgnoreCase))
            {
                return "special::" + sizePrefix + "home";
            }
            if (RecycleBinService.IsRecycleBinPath(item.FullPath))
            {
                return "special::" + sizePrefix + "recyclebin";
            }
            if (item.FullPath.Equals("ThisPC", StringComparison.OrdinalIgnoreCase))
            {
                return "special::" + sizePrefix + "thispc";
            }
            if (item.FullPath.Equals("shell:NetworkPlacesFolder", StringComparison.OrdinalIgnoreCase) || item.FullPath.Equals("Network", StringComparison.OrdinalIgnoreCase))
            {
                return "special::" + sizePrefix + "network";
            }
            if (IsWslRootPath(item.FullPath, item.Name))
            {
                return "special::wsl::" + sizePrefix + item.FullPath.ToLowerInvariant();
            }
            if (IsWslUncPath(item.FullPath))
            {
                if (item.IsDirectory)
                {
                    return "special::wsl::folder";
                }
                string wslExt = item.Extension;
                if (!string.IsNullOrEmpty(wslExt))
                {
                    return "ext::small::" + wslExt;
                }
                return "special::wsl::file";
            }

            if (item.FullPath.StartsWith("::") || item.FullPath.StartsWith("shell:") || item.FullPath.StartsWith("urn:"))
            {
                return "shellitem::" + sizePrefix + item.FullPath.ToLowerInvariant();
            }

            // ドライブ
            if (item.FullPath.Length <= 3 && item.FullPath.Contains(':'))
            {
                return "drive::" + sizePrefix + item.FullPath.ToUpperInvariant();
            }

            // フォルダーはカスタム属性やサムネイル対象でなければ共有キーを使用
            if (item.IsDirectory)
            {
                if (!item.AllowThumbnail && !item.HasCustomFolderAttribute)
                {
                    return "special::small::folder";
                }
                return "folder::" + sizePrefix + item.FullPath.ToLowerInvariant();
            }

            // ファイル
            string ext = item.Extension;
            if (item.AllowThumbnail)
            {
                if (MediaPreviewExtensions.Contains(ext) || string.IsNullOrEmpty(ext) || CustomIconExtensions.Contains(ext))
                {
                    return "file::" + sizePrefix + item.FullPath.ToLowerInvariant();
                }
                return "ext::large::" + ext;
            }
            if (string.IsNullOrEmpty(ext) || CustomIconExtensions.Contains(ext))
            {
                return "file::" + sizePrefix + item.FullPath.ToLowerInvariant();
            }
            return "ext::" + sizePrefix + ext;
        }

        private static bool IsFileThumbnailKey(string key) =>
            key.StartsWith("file::large::", StringComparison.OrdinalIgnoreCase);

        private void ProcessWorkQueue()
        {
            try
            {
                Core.Win32Interop.OleInitialize(nint.Zero);
            }
            catch { }

            // UI DispatcherQueue の初期化完了を待機（最大5秒）
            _initEvent.Wait(5000);

            foreach (var (item, gen) in _workQueue.GetConsumingEnumerable())
            {
                _queuedPaths.TryRemove(item.FullPath, out _);

                // 古いフォルダー世代のアイテムは即座にスキップ
                if (gen != Volatile.Read(ref _queueGeneration))
                {
                    continue;
                }

                try
                {
                    string key = GetCacheKey(item);
                    if (_thumbnailSourceCache.TryGetValue(key, out var cachedThumb))
                    {
                        TouchThumbnailKey(key);
                        _dispatcherQueue?.TryEnqueue(DispatcherQueuePriority.Low, () =>
                        {
                            if (gen == Volatile.Read(ref _queueGeneration))
                                item.Icon = cachedThumb;
                        });
                        continue;
                    }
                    if (_imageSourceCache.TryGetValue(key, out var cachedSrc))
                    {
                        TouchImageKey(key);
                        _dispatcherQueue?.TryEnqueue(DispatcherQueuePriority.Low, () =>
                        {
                            if (gen == Volatile.Read(ref _queueGeneration))
                                item.Icon = cachedSrc;
                        });
                        continue;
                    }

                    // UI 反映待ちの SoftwareBitmap 総数を制限（バックプレッシャー）
                    _inFlightSemaphore.Wait();
                    bool ownershipTransferred = false;
                    SoftwareBitmap? bitmap = null;
                    try
                    {
                        if (gen != Volatile.Read(ref _queueGeneration))
                        {
                            continue;
                        }

                        bitmap = ExtractIconAsSoftwareBitmap(item);
                        if (bitmap != null)
                        {
                            bool disposeAfter = !IsSharedBitmap(bitmap);
                            ownershipTransferred = SetIconToItem(item, bitmap, key, disposeAfter, releaseSemaphore: true, gen);
                        }
                    }
                    finally
                    {
                        if (!ownershipTransferred)
                        {
                            if (bitmap != null && !IsSharedBitmap(bitmap))
                            {
                                try { bitmap.Dispose(); } catch { }
                            }
                            _inFlightSemaphore.Release();
                        }
                    }
                }
                catch
                {
                    // アイコン抽出エラーはスキップ
                }
            }
        }

        private void AddSourceToCache(string key, Microsoft.UI.Xaml.Media.ImageSource source)
        {
            if (IsFileThumbnailKey(key))
            {
                lock (_lruLock)
                {
                    if (_thumbnailSourceCache.ContainsKey(key))
                    {
                        _thumbnailSourceCache[key] = source;
                        if (_thumbnailSourceNodes.TryGetValue(key, out var existingNode) && existingNode.List == _thumbnailSourceKeys)
                        {
                            _thumbnailSourceKeys.Remove(existingNode);
                            _thumbnailSourceKeys.AddLast(existingNode);
                        }
                        return;
                    }

                    while (_thumbnailSourceKeys.Count >= MaxThumbnailCacheEntries && _thumbnailSourceKeys.First != null)
                    {
                        string oldestKey = _thumbnailSourceKeys.First.Value;
                        _thumbnailSourceKeys.RemoveFirst();
                        _thumbnailSourceNodes.Remove(oldestKey);
                        _thumbnailSourceCache.TryRemove(oldestKey, out _);
                    }

                    _thumbnailSourceCache[key] = source;
                    _thumbnailSourceNodes[key] = _thumbnailSourceKeys.AddLast(key);
                }
                return;
            }

            if (key.StartsWith("ext::small::", StringComparison.OrdinalIgnoreCase))
            {
                string ext = key["ext::small::".Length..];
                if (!string.IsNullOrEmpty(ext))
                {
                    _extensionSourceCache[ext] = source;
                }
            }

            int limit = Math.Clamp(ConfigService.Current.Cache.MaxEntries, 200, MaxCacheEntries);
            lock (_lruLock)
            {
                if (_imageSourceCache.ContainsKey(key))
                {
                    _imageSourceCache[key] = source;
                    if (_imageSourceNodes.TryGetValue(key, out var existingNode) && existingNode.List == _imageSourceKeys)
                    {
                        _imageSourceKeys.Remove(existingNode);
                        _imageSourceKeys.AddLast(existingNode);
                    }
                    return;
                }

                while (_imageSourceKeys.Count >= limit && _imageSourceKeys.First != null)
                {
                    string oldestKey = _imageSourceKeys.First.Value;
                    _imageSourceKeys.RemoveFirst();
                    _imageSourceNodes.Remove(oldestKey);
                    _imageSourceCache.TryRemove(oldestKey, out _);
                }

                _imageSourceCache[key] = source;
                _imageSourceNodes[key] = _imageSourceKeys.AddLast(key);
            }
        }

        public void TrimCache(int maxKeep = 200)
        {
            int thumbKeep = Math.Min(maxKeep, 80);
            lock (_lruLock)
            {
                while (_imageSourceKeys.Count > maxKeep && _imageSourceKeys.First != null)
                {
                    string oldestKey = _imageSourceKeys.First.Value;
                    _imageSourceKeys.RemoveFirst();
                    _imageSourceNodes.Remove(oldestKey);
                    _imageSourceCache.TryRemove(oldestKey, out _);
                }
                while (_thumbnailSourceKeys.Count > thumbKeep && _thumbnailSourceKeys.First != null)
                {
                    string oldestKey = _thumbnailSourceKeys.First.Value;
                    _thumbnailSourceKeys.RemoveFirst();
                    _thumbnailSourceNodes.Remove(oldestKey);
                    _thumbnailSourceCache.TryRemove(oldestKey, out _);
                }
            }
        }

        public void TrimThumbnailCache(int maxKeep = 80)
        {
            lock (_lruLock)
            {
                while (_thumbnailSourceKeys.Count > maxKeep && _thumbnailSourceKeys.First != null)
                {
                    string oldestKey = _thumbnailSourceKeys.First.Value;
                    _thumbnailSourceKeys.RemoveFirst();
                    _thumbnailSourceNodes.Remove(oldestKey);
                    _thumbnailSourceCache.TryRemove(oldestKey, out _);
                }
            }
        }

        /// <summary>
        /// UIスレッドへディスパッチし、成功すれば bitmap / semaphore の所有権を引き継ぐ。
        /// WriteableBitmap へのピクセルコピー後に即座に SoftwareBitmap を Dispose するため、
        /// SoftwareBitmapSource 特有の RO_E_CLOSED (0x80000013) クラッシュを完全に排除する。
        /// </summary>
        private bool SetIconToItem(
            FileItem item,
            SoftwareBitmap softwareBitmap,
            string cacheKey,
            bool disposeAfterUpload,
            bool releaseSemaphore,
            int gen)
        {
            if (_dispatcherQueue == null)
            {
                _initEvent.Wait(2000);
            }

            if (_dispatcherQueue == null)
            {
                return false;
            }

            if (_thumbnailSourceCache.TryGetValue(cacheKey, out var existingThumb))
            {
                TouchThumbnailKey(cacheKey);
                if (_dispatcherQueue.HasThreadAccess)
                {
                    if (gen == Volatile.Read(ref _queueGeneration))
                        item.Icon = existingThumb;
                }
                else
                {
                    _dispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
                    {
                        if (gen == Volatile.Read(ref _queueGeneration))
                            item.Icon = existingThumb;
                    });
                }
                return false;
            }
            if (_imageSourceCache.TryGetValue(cacheKey, out var existingImg))
            {
                TouchImageKey(cacheKey);
                if (_dispatcherQueue.HasThreadAccess)
                {
                    if (gen == Volatile.Read(ref _queueGeneration))
                        item.Icon = existingImg;
                }
                else
                {
                    _dispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
                    {
                        if (gen == Volatile.Read(ref _queueGeneration))
                            item.Icon = existingImg;
                    });
                }
                return false;
            }

            bool enqueued = _dispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
            {
                try
                {
                    if (gen != Volatile.Read(ref _queueGeneration))
                    {
                        return;
                    }

                    if (_thumbnailSourceCache.TryGetValue(cacheKey, out var cachedSource) ||
                        _imageSourceCache.TryGetValue(cacheKey, out cachedSource))
                    {
                        item.Icon = cachedSource;
                        return;
                    }

                    var wb = CreateWriteableBitmapFromSoftwareBitmap(softwareBitmap);
                    if (wb != null)
                    {
                        AddSourceToCache(cacheKey, wb);
                        if (gen == Volatile.Read(ref _queueGeneration))
                        {
                            item.Icon = wb;
                        }
                    }
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[IconThumbnailService] SetIconToItem error: {ex.Message}");
                }
                finally
                {
                    if (disposeAfterUpload)
                    {
                        try { softwareBitmap.Dispose(); } catch { }
                    }
                    if (releaseSemaphore)
                    {
                        try { _inFlightSemaphore.Release(); } catch { }
                    }
                }
            });

            return enqueued;
        }
    }
}
