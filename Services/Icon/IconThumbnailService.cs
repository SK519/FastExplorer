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
        private static readonly Lazy<IconThumbnailService> _instance = new(() => new IconThumbnailService());
        public static IconThumbnailService Instance => _instance.Value;

        private readonly ConcurrentDictionary<string, Microsoft.UI.Xaml.Media.ImageSource> _imageSourceCache = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, Microsoft.UI.Xaml.Media.ImageSource> _thumbnailSourceCache = new(StringComparer.OrdinalIgnoreCase);
        private readonly LinkedList<string> _imageSourceKeys = new();
        private readonly LinkedList<string> _thumbnailSourceKeys = new();
        private readonly Dictionary<string, LinkedListNode<string>> _imageSourceNodes = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, LinkedListNode<string>> _thumbnailSourceNodes = new(StringComparer.OrdinalIgnoreCase);
        private readonly object _lruLock = new();
        private const int MaxCacheEntries = 500;
        private const int MaxThumbnailCacheEntries = 240;
        private const int MaxWorkQueueSize = 512;
        private int _initializedFlag;

        // UI反映待ちの未解放 SoftwareBitmap 数を制限するバックプレッシャー (ネイティブメモリスパイク & 0xc000027b クラッシュ防止)
        private readonly SemaphoreSlim _inFlightSemaphore = new(16, 16);
        private int _queueGeneration = 0;

        private readonly record struct PendingIconUpdate(
            FileItem Item,
            SoftwareBitmap? Bitmap,
            Microsoft.UI.Xaml.Media.ImageSource? ReadySource,
            string CacheKey,
            bool DisposeAfterUpload,
            bool ReleaseSemaphore,
            int Generation);

        private readonly ConcurrentQueue<PendingIconUpdate> _pendingUiUpdates = new();
        private int _uiFlushScheduled;
        private const int MaxBitmapUploadsPerFlush = 12;
        private const int MaxTotalUpdatesPerFlush = 32;

        private readonly BlockingCollection<(FileItem Item, int Generation)> _workQueue = new();
        private readonly ConcurrentDictionary<string, byte> _queuedPaths = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<Thread> _workerThreads = [];
        private readonly ManualResetEventSlim _initEvent = new(false);
        private DispatcherQueue? _dispatcherQueue;

        private static SoftwareBitmap? _defaultFolderBitmap;
        private static SoftwareBitmap? _defaultFileBitmap;
        private static SoftwareBitmap? _defaultPcBitmap;
        private static SoftwareBitmap? _defaultHomeBitmap;
        private static SoftwareBitmap? _defaultRecycleBinBitmap;
        private static SoftwareBitmap? _defaultNetworkBitmap;
        private static SoftwareBitmap? _defaultWslBitmap;
        private static SoftwareBitmap? _defaultDriveBitmap;

        private static Microsoft.UI.Xaml.Media.ImageSource? _defaultFolderSource;
        private static Microsoft.UI.Xaml.Media.ImageSource? _defaultFileSource;
        private static Microsoft.UI.Xaml.Media.ImageSource? _defaultPcSource;
        private static Microsoft.UI.Xaml.Media.ImageSource? _defaultHomeSource;
        private static Microsoft.UI.Xaml.Media.ImageSource? _defaultRecycleBinSource;
        private static Microsoft.UI.Xaml.Media.ImageSource? _defaultNetworkSource;
        private static Microsoft.UI.Xaml.Media.ImageSource? _defaultWslSource;
        private static Microsoft.UI.Xaml.Media.ImageSource? _defaultDriveSource;
        private static readonly ConcurrentDictionary<string, Microsoft.UI.Xaml.Media.ImageSource> _extensionSourceCache = new(StringComparer.OrdinalIgnoreCase);

        public static SoftwareBitmap? DefaultFolderBitmap => _defaultFolderBitmap ??= GetFolderSoftwareBitmap(true);
        public static SoftwareBitmap? DefaultFileBitmap => _defaultFileBitmap ??= GetFileSoftwareBitmap(true);
        public static SoftwareBitmap? DefaultPcBitmap => _defaultPcBitmap ??= GetPcSoftwareBitmap(true);
        public static SoftwareBitmap? DefaultHomeBitmap => _defaultHomeBitmap ??= GetHomeSoftwareBitmap(96);
        public static SoftwareBitmap? DefaultRecycleBinBitmap => _defaultRecycleBinBitmap ??= GetRecycleBinSoftwareBitmap(true);
        public static SoftwareBitmap? DefaultNetworkBitmap => _defaultNetworkBitmap ??= GetNetworkSoftwareBitmap(true);
        public static SoftwareBitmap? DefaultWslBitmap => _defaultWslBitmap ??= GetWslSoftwareBitmap(96);
        public static SoftwareBitmap? DefaultDriveBitmap => _defaultDriveBitmap ??= GetDriveSoftwareBitmap("C:\\", false);

        public static Microsoft.UI.Xaml.Media.ImageSource? DefaultFolderSource => _defaultFolderSource;
        public static Microsoft.UI.Xaml.Media.ImageSource? DefaultFileSource => _defaultFileSource;
        public static Microsoft.UI.Xaml.Media.ImageSource? DefaultPcSource => _defaultPcSource;
        public static Microsoft.UI.Xaml.Media.ImageSource? DefaultHomeSource => _defaultHomeSource;
        public static Microsoft.UI.Xaml.Media.ImageSource? DefaultRecycleBinSource => _defaultRecycleBinSource;
        public static Microsoft.UI.Xaml.Media.ImageSource? DefaultNetworkSource => _defaultNetworkSource;
        public static Microsoft.UI.Xaml.Media.ImageSource? DefaultWslSource => _defaultWslSource;
        public static Microsoft.UI.Xaml.Media.ImageSource? DefaultDriveSource => _defaultDriveSource;

        private bool _workersStarted = false;
        private readonly object _workerLock = new();

        public event Action? DefaultIconsInitialized;

        private IconThumbnailService()
        {
            // コンストラクタではスレッドを作らず、最初のEnqueue時にオンデマンドで起動して起動時CPU競合を防止
        }

        private void EnsureWorkersStarted()
        {
            if (_workersStarted) return;
            lock (_workerLock)
            {
                if (_workersStarted) return;
                int workerCount = Math.Clamp(Environment.ProcessorCount / 2, 2, 3);
                for (int i = 0; i < workerCount; i++)
                {
                    int workerIndex = i;
                    var workerThread = new Thread(ProcessWorkQueue)
                    {
                        IsBackground = true,
                        Name = $"IconThumbnailWorker_{workerIndex}",
                        Priority = ThreadPriority.BelowNormal
                    };
                    workerThread.SetApartmentState(ApartmentState.STA);
                    workerThread.Start();
                    _workerThreads.Add(workerThread);
                }
                _workersStarted = true;
            }
        }

        public void Initialize(DispatcherQueue dispatcherQueue)
        {
            _dispatcherQueue = dispatcherQueue;
            _initEvent.Set();

            if (Interlocked.Exchange(ref _initializedFlag, 1) != 0)
            {
                return;
            }

            // 重い Win32/COM/GDI+ ビットマップ抽出はバックグラウンドスレッドで実行し、UIスレッドのブロックを完全排除
            System.Threading.Tasks.Task.Run(async () =>
            {
                try
                {
                    // 1. 最重要基本アイコンのビットマップをバックグラウンドで事前抽出
                    var folderBmp = GetFolderSoftwareBitmap(true);
                    var fileBmp = GetFileSoftwareBitmap(true);
                    var homeBmp = GetHomeSoftwareBitmap(96);
                    var recycleBmp = GetRecycleBinSoftwareBitmap(true);
                    var pcBmp = GetPcSoftwareBitmap(true);
                    var netBmp = GetNetworkSoftwareBitmap(true);
                    var wslBmp = GetWslSoftwareBitmap(96);
                    var driveBmp = GetDriveSoftwareBitmap("C:\\", false);

                    // 2. UIスレッド上で WriteableBitmap に変換し、元 SoftwareBitmap を即座に Dispose して二重保持を排除
                    _dispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.High, () =>
                    {
                        static void UploadAndDispose(
                            SoftwareBitmap? bmp,
                            ref Microsoft.UI.Xaml.Media.ImageSource? targetField)
                        {
                            if (bmp == null) return;
                            try
                            {
                                var wb = CreateWriteableBitmapFromSoftwareBitmap(bmp);
                                if (wb != null)
                                {
                                    targetField = wb;
                                }
                            }
                            finally
                            {
                                if (!IsSharedBitmap(bmp))
                                {
                                    try { bmp.Dispose(); } catch { }
                                }
                            }
                        }

                        try
                        {
                            UploadAndDispose(folderBmp, ref _defaultFolderSource);
                            UploadAndDispose(fileBmp, ref _defaultFileSource);
                            UploadAndDispose(homeBmp, ref _defaultHomeSource);
                            UploadAndDispose(recycleBmp, ref _defaultRecycleBinSource);
                            UploadAndDispose(pcBmp, ref _defaultPcSource);
                            UploadAndDispose(netBmp, ref _defaultNetworkSource);
                            UploadAndDispose(wslBmp, ref _defaultWslSource);
                            UploadAndDispose(driveBmp, ref _defaultDriveSource);

                            DefaultIconsInitialized?.Invoke();
                        }
                        catch { }
                    });

                    // 3. ドライブ固有アイコン・主要拡張子のウォームアップは初回UI描画が落ち着いた後にバックグラウンドで実行
                    await System.Threading.Tasks.Task.Delay(600);

                    // ドライブ一覧の取得とアイコンキャッシュ
                    try
                    {
                        var drives = DriveInfo.GetDrives();
                        foreach (var drive in drives)
                        {
                            try
                            {
                                string root = drive.RootDirectory.FullName;
                                var bmp = GetDriveSoftwareBitmap(root, false);
                                if (bmp != null)
                                {
                                    bool enqueued = _dispatcherQueue?.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
                                    {
                                        try
                                        {
                                            var wb = CreateWriteableBitmapFromSoftwareBitmap(bmp);
                                            if (wb != null)
                                            {
                                                _driveSourceCache[root] = wb;
                                                _driveSourceCache[root.TrimEnd('\\')] = wb;
                                            }
                                        }
                                        catch { }
                                        finally
                                        {
                                            if (!IsSharedBitmap(bmp))
                                            {
                                                try { bmp.Dispose(); } catch { }
                                            }
                                        }
                                    }) == true;

                                    if (!enqueued && !IsSharedBitmap(bmp))
                                    {
                                        try { bmp.Dispose(); } catch { }
                                    }
                                }
                            }
                            catch { }
                        }
                    }
                    catch { }

                    // 主要拡張子の非同期ウォームアップ
                    string[] commonExtensions =
                    {
                        ".txt", ".pdf", ".zip", ".png", ".jpg", ".jpeg",
                        ".mp4", ".docx", ".xlsx", ".pptx", ".exe"
                    };
                    WarmupExtensionIcons(commonExtensions);
                }
                catch { }
            });
        }

        /// <summary>
        /// UI スレッド上から指定拡張子の共有 ImageSource を取得または生成してキャッシュする。
        /// </summary>
        public static Microsoft.UI.Xaml.Media.ImageSource? GetOrCreateExtensionImageSource(string extension)
        {
            if (string.IsNullOrEmpty(extension))
            {
                return _defaultFileSource;
            }

            if (_extensionSourceCache.TryGetValue(extension, out var cached))
            {
                return cached;
            }

            var bmp = GetSoftwareBitmapForExtension(extension);
            if (bmp == null)
            {
                return _defaultFileSource;
            }

            try
            {
                var wb = CreateWriteableBitmapFromSoftwareBitmap(bmp);
                if (wb != null)
                {
                    _extensionSourceCache[extension] = wb;
                    return wb;
                }
            }
            finally
            {
                if (!IsSharedBitmap(bmp))
                {
                    try { bmp.Dispose(); } catch { }
                }
            }

            return _defaultFileSource;
        }

        /// <summary>
        /// バックグラウンドから未キャッシュ拡張子のアイコンを事前抽出し、UI スレッドで共有 ImageSource に登録する。
        /// </summary>
        public void WarmupExtensionIcons(IEnumerable<string> extensions)
        {
            if (extensions == null) return;
            var dq = _dispatcherQueue;
            if (dq == null) return;

            foreach (var ext in extensions)
            {
                if (string.IsNullOrEmpty(ext) || _extensionSourceCache.ContainsKey(ext)) continue;

                var bmp = GetSoftwareBitmapForExtension(ext);
                if (bmp == null) continue;

                bool enqueued = dq.TryEnqueue(DispatcherQueuePriority.Low, () =>
                {
                    try
                    {
                        if (!_extensionSourceCache.ContainsKey(ext))
                        {
                            var wb = CreateWriteableBitmapFromSoftwareBitmap(bmp);
                            if (wb != null)
                            {
                                _extensionSourceCache[ext] = wb;
                            }
                        }
                    }
                    catch { }
                    finally
                    {
                        if (!IsSharedBitmap(bmp))
                        {
                            try { bmp.Dispose(); } catch { }
                        }
                    }
                });

                if (!enqueued && !IsSharedBitmap(bmp))
                {
                    try { bmp.Dispose(); } catch { }
                }
            }
        }

        private static readonly ConcurrentDictionary<string, Microsoft.UI.Xaml.Media.ImageSource> _driveSourceCache = new(StringComparer.OrdinalIgnoreCase);

        public static bool IsDriveRootPath(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return false;
            string trimmed = path.TrimEnd('\\', '/');
            if (trimmed.Length == 2 && trimmed[1] == ':') return true;
            if (path.Length <= 3 && path.EndsWith(":\\", StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        public static bool IsWslRootPath(string path, string name = "")
        {
            if (string.IsNullOrEmpty(path)) return false;
            if (name.Equals("WSL", StringComparison.OrdinalIgnoreCase) || path.Equals("WSL", StringComparison.OrdinalIgnoreCase)) return true;
            if (name.Equals("Linux", StringComparison.OrdinalIgnoreCase) || path.Equals("Linux", StringComparison.OrdinalIgnoreCase)) return true;

            string trimmed = path.TrimEnd('\\');
            if (trimmed.Equals(@"\\wsl.localhost", StringComparison.OrdinalIgnoreCase) ||
                trimmed.Equals(@"\\wsl$", StringComparison.OrdinalIgnoreCase) ||
                trimmed.Equals(@"\\wsl", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return false;
        }

        public static bool IsWslUncPath(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            return path.StartsWith(@"\\wsl.localhost\", StringComparison.OrdinalIgnoreCase) ||
                   path.StartsWith(@"\\wsl$\", StringComparison.OrdinalIgnoreCase);
        }

        public static Microsoft.UI.Xaml.Controls.IconSource GetIconSourceForNavigationPath(string path)
        {
            if (string.IsNullOrEmpty(path))
            {
                return _defaultFolderSource != null
                    ? new Microsoft.UI.Xaml.Controls.ImageIconSource { ImageSource = _defaultFolderSource }
                    : new Microsoft.UI.Xaml.Controls.FontIconSource { Glyph = "\uE8B7" };
            }

            if (path.Equals("Home", StringComparison.OrdinalIgnoreCase))
            {
                if (_defaultHomeSource != null)
                    return new Microsoft.UI.Xaml.Controls.ImageIconSource { ImageSource = _defaultHomeSource };
                return new Microsoft.UI.Xaml.Controls.FontIconSource { Glyph = "\uE80F" };
            }
            if (RecycleBinService.IsRecycleBinPath(path))
            {
                if (_defaultRecycleBinSource != null)
                    return new Microsoft.UI.Xaml.Controls.ImageIconSource { ImageSource = _defaultRecycleBinSource };
                return new Microsoft.UI.Xaml.Controls.FontIconSource { Glyph = "\uE74D" };
            }
            if (path.Equals("ThisPC", StringComparison.OrdinalIgnoreCase))
            {
                if (_defaultPcSource != null)
                    return new Microsoft.UI.Xaml.Controls.ImageIconSource { ImageSource = _defaultPcSource };
                return new Microsoft.UI.Xaml.Controls.FontIconSource { Glyph = "\uE770" };
            }
            if (path.Equals("shell:NetworkPlacesFolder", StringComparison.OrdinalIgnoreCase) || path.Equals("Network", StringComparison.OrdinalIgnoreCase))
            {
                if (_defaultNetworkSource != null)
                    return new Microsoft.UI.Xaml.Controls.ImageIconSource { ImageSource = _defaultNetworkSource };
                return new Microsoft.UI.Xaml.Controls.FontIconSource { Glyph = "\uE968" };
            }
            if (IsWslRootPath(path))
            {
                if (_defaultWslSource != null)
                    return new Microsoft.UI.Xaml.Controls.ImageIconSource { ImageSource = _defaultWslSource };
                return new Microsoft.UI.Xaml.Controls.FontIconSource { Glyph = "\uE74C" };
            }
            if (IsDriveRootPath(path))
            {
                string root = path.TrimEnd('\\', '/').ToUpperInvariant() + "\\";
                if (_driveSourceCache.TryGetValue(root, out var driveSrc) || _driveSourceCache.TryGetValue(path, out driveSrc))
                {
                    return new Microsoft.UI.Xaml.Controls.ImageIconSource { ImageSource = driveSrc };
                }

                if (_defaultDriveSource != null)
                {
                    return new Microsoft.UI.Xaml.Controls.ImageIconSource { ImageSource = _defaultDriveSource };
                }
                return new Microsoft.UI.Xaml.Controls.FontIconSource { Glyph = "\uEDA2" };
            }

            if (_defaultFolderSource != null)
            {
                return new Microsoft.UI.Xaml.Controls.ImageIconSource { ImageSource = _defaultFolderSource };
            }

            return new Microsoft.UI.Xaml.Controls.FontIconSource { Glyph = "\uE8B7" };
        }

        public void ApplyImmediateDefaultIcon(FileItem item)
        {
            if (item.Icon != null) return;

            if (item.FullPath.Equals("Home", StringComparison.OrdinalIgnoreCase))
            {
                if (_defaultHomeSource != null) item.Icon = _defaultHomeSource;
            }
            else if (RecycleBinService.IsRecycleBinPath(item.FullPath))
            {
                if (_defaultRecycleBinSource != null) item.Icon = _defaultRecycleBinSource;
            }
            else if (item.FullPath.Equals("ThisPC", StringComparison.OrdinalIgnoreCase))
            {
                if (_defaultPcSource != null) item.Icon = _defaultPcSource;
            }
            else if (item.FullPath.Equals("shell:NetworkPlacesFolder", StringComparison.OrdinalIgnoreCase) || item.FullPath.Equals("Network", StringComparison.OrdinalIgnoreCase))
            {
                if (_defaultNetworkSource != null) item.Icon = _defaultNetworkSource;
            }
            else if (IsWslRootPath(item.FullPath, item.Name))
            {
                if (_defaultWslSource != null) item.Icon = _defaultWslSource;
            }
            else if (item.IsDrive || item.FileType == "ドライブ" || item.FileType == "ローカル ディスク" || item.FileType == "USB ドライブ" || item.FileType == "ネットワーク ドライブ" || item.FileType == "CD/DVD ドライブ" || item.FileType == "RAM ディスク" || IsDriveRootPath(item.FullPath))
            {
                string root = item.FullPath.TrimEnd('\\', '/').ToUpperInvariant() + "\\";
                if (_driveSourceCache.TryGetValue(root, out var driveSrc) || _driveSourceCache.TryGetValue(item.FullPath, out driveSrc))
                {
                    item.Icon = driveSrc;
                }
                else if (_defaultDriveSource != null)
                {
                    item.Icon = _defaultDriveSource;
                }
            }
            else if (item.IsDirectory)
            {
                if (_defaultFolderSource != null) item.Icon = _defaultFolderSource;
            }
            else
            {
                string ext = item.Extension;
                if (!string.IsNullOrEmpty(ext) && _extensionSourceCache.TryGetValue(ext, out var extSrc))
                {
                    item.Icon = extSrc;
                }
                else if (_defaultFileSource != null)
                {
                    item.Icon = _defaultFileSource;
                }
            }
        }

        /// <summary>
        /// 画面外へリサイクルされたアイテムやビュー切替時に、個別の画像サムネイル参照を外してデフォルト/拡張子アイコンへ戻す
        /// </summary>
        public void ResetToDefaultIcon(FileItem item)
        {
            if (item.IsDirectory || item.IsDrive) return;

            string ext = item.Extension;
            if (!string.IsNullOrEmpty(ext) && _extensionSourceCache.TryGetValue(ext, out var extSrc))
            {
                item.Icon = extSrc;
            }
            else if (_defaultFileSource != null)
            {
                item.Icon = _defaultFileSource;
            }
            else
            {
                item.Icon = null;
            }
        }

        public void Enqueue(FileItem item, bool force = false)
        {
            EnsureWorkersStarted();

            string key = GetCacheKey(item);
            if (_thumbnailSourceCache.TryGetValue(key, out var cachedThumbSource))
            {
                TouchThumbnailKey(key);
                item.Icon = cachedThumbSource;
                return;
            }
            if (_imageSourceCache.TryGetValue(key, out var cachedSource))
            {
                TouchImageKey(key);
                item.Icon = cachedSource;
                return;
            }

            // 読み込み待ちのチラつきを防ぐため、即座に事前作成済みデフォルトアイコン/拡張子別アイコンを同期適用
            ApplyImmediateDefaultIcon(item);

            int gen = Volatile.Read(ref _queueGeneration);

            // WSL UNC パス (\\wsl.localhost\*, \\wsl$\*) は 9P 越しの Shell/File.Exists 呼び出しが極端に遅いため、
            // デフォルトアイコンまたは拡張子キャッシュのみを使用する
            if (IsWslUncPath(item.FullPath))
            {
                if (item.IsDirectory || string.IsNullOrEmpty(item.Extension) || CustomIconExtensions.Contains(item.Extension))
                {
                    return;
                }
                if (_extensionSourceCache.ContainsKey(item.Extension))
                {
                    return;
                }
                if (_workQueue.Count < MaxWorkQueueSize && _queuedPaths.TryAdd(item.FullPath, 0))
                {
                    _workQueue.Add((item, gen));
                }
                return;
            }

            // 大量ファイル展開時のメモリスパイク防止のため、キュー上限を超える場合は追加抽出を抑制
            if (_workQueue.Count >= MaxWorkQueueSize && !force)
            {
                return;
            }

            // サムネイル無効モード（詳細・一覧・小アイコン）で、不要な重い抽出をスキップ
            if (!force && !item.AllowThumbnail)
            {
                // 通常のフォルダー（ReadOnly/System 属性がなく、ドライブや特殊フォルダでもない）は標準アイコンで確定
                if (item.IsDirectory && !item.HasCustomFolderAttribute && !item.IsDrive &&
                    (item.FullPath.Length > 3 || !item.FullPath.Contains(':')) &&
                    !item.FullPath.StartsWith("::") && !item.FullPath.StartsWith("shell:"))
                {
                    return;
                }

                bool isCustomIconTarget = item.IsDirectory || (item.FullPath.Length <= 3 && item.FullPath.Contains(':')) || string.IsNullOrEmpty(item.Extension) || CustomIconExtensions.Contains(item.Extension);
                if (!isCustomIconTarget)
                {
                    if (item.Icon != null && item.Icon != _defaultFolderSource && item.Icon != _defaultFileSource)
                    {
                        return;
                    }
                }
            }

            // キュー内の重複排除
            if (_queuedPaths.TryAdd(item.FullPath, 0))
            {
                _workQueue.Add((item, gen));
            }
        }

        public void ClearQueue()
        {
            int newGen = Interlocked.Increment(ref _queueGeneration);
            while (_workQueue.TryTake(out _)) { }
            _queuedPaths.Clear();

            // 未反映の古い世代のビットマップとセマフォを即時解放し、次フォルダーの抽出をブロックしない
            while (_pendingUiUpdates.TryDequeue(out var upd))
            {
                if (upd.Generation == newGen)
                {
                    EnqueuePendingUiUpdate(upd);
                    break;
                }
                if (upd.DisposeAfterUpload && upd.Bitmap != null && !IsSharedBitmap(upd.Bitmap))
                {
                    try { upd.Bitmap.Dispose(); } catch { }
                }
                if (upd.ReleaseSemaphore)
                {
                    try { _inFlightSemaphore.Release(); } catch { }
                }
            }
        }

        public static bool IsImageOrientedMode(FolderViewMode mode)
        {
            return mode is FolderViewMode.ExtraLargeIcons
                or FolderViewMode.LargeIcons
                or FolderViewMode.MediumIcons
                or FolderViewMode.Tiles;
        }
    }
}
