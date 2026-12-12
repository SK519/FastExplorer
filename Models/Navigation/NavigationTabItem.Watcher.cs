using System;
using System.IO;
using FastExplorer.Services;

namespace FastExplorer
{
    public partial class NavigationTabItem
    {
        private readonly object _watcherLock = new();
        private int _watcherGeneration;
        private bool _isDisposed;

        private void SetupWatcher(string path)
        {
            int gen = System.Threading.Interlocked.Increment(ref _watcherGeneration);
            DisposeWatcher();

            if (_isDisposed ||
                string.IsNullOrEmpty(path) ||
                path.Equals("ThisPC", StringComparison.OrdinalIgnoreCase) ||
                path.Equals("Home", StringComparison.OrdinalIgnoreCase) ||
                RecycleBinService.IsRecycleBinPath(path) ||
                path.StartsWith("shell:", StringComparison.OrdinalIgnoreCase) ||
                path.StartsWith("::", StringComparison.OrdinalIgnoreCase) ||
                ArchiveService.IsSupportedArchive(path) ||
                // WSL UNC パスは FileSystemWatcher 非対応のためスキップ
                path.StartsWith(@"\\wsl", StringComparison.OrdinalIgnoreCase))
                return;

            System.Threading.Tasks.Task.Run(() =>
            {
                if (_isDisposed || gen != System.Threading.Volatile.Read(ref _watcherGeneration))
                {
                    return;
                }

                try
                {
                    var watcher = new FileSystemWatcher(path)
                    {
                        NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.Attributes,
                        IncludeSubdirectories = false,
                        InternalBufferSize = 65536
                    };

                    watcher.Created += OnFolderChanged;
                    watcher.Deleted += OnFolderChanged;
                    watcher.Renamed += OnFolderChanged;
                    watcher.Changed += OnFolderChanged;
                    watcher.Error += OnWatcherError;
                    watcher.EnableRaisingEvents = true;

                    lock (_watcherLock)
                    {
                        if (_isDisposed || gen != System.Threading.Volatile.Read(ref _watcherGeneration))
                        {
                            try
                            {
                                watcher.EnableRaisingEvents = false;
                                watcher.Created -= OnFolderChanged;
                                watcher.Deleted -= OnFolderChanged;
                                watcher.Renamed -= OnFolderChanged;
                                watcher.Changed -= OnFolderChanged;
                                watcher.Error -= OnWatcherError;
                                watcher.Dispose();
                            }
                            catch { }
                            return;
                        }
                        _watcher = watcher;
                    }
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[NavigationTabItem] SetupWatcher error for {path}: {ex.Message}");
                }
            });
        }

        private void OnWatcherError(object sender, ErrorEventArgs e)
        {
            // バッファオーバーフロー等のエラー時はウォッチャーを再起動して手動リフレッシュ
            var dq = DispatcherQueue;
            dq?.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Normal, () =>
            {
                SetupWatcher(CurrentPath);
                Refresh();
            });
        }

        private void OnFolderChanged(object sender, FileSystemEventArgs e)
        {
            lock (_watcherLock)
            {
                if (_debounceTimer == null)
                {
                    _debounceTimer = new System.Threading.Timer(OnDebounceTimerElapsed, null, 150, System.Threading.Timeout.Infinite);
                }
                else
                {
                    try
                    {
                        _debounceTimer.Change(150, System.Threading.Timeout.Infinite);
                    }
                    catch (ObjectDisposedException)
                    {
                        _debounceTimer = new System.Threading.Timer(OnDebounceTimerElapsed, null, 150, System.Threading.Timeout.Infinite);
                    }
                }
            }
        }

        private void OnDebounceTimerElapsed(object? state)
        {
            var dq = DispatcherQueue;
            dq?.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Normal, () =>
            {
                Refresh();
            });
        }

        public void DisposeWatcher()
        {
            FileSystemWatcher? watcherToDispose;
            lock (_watcherLock)
            {
                if (_debounceTimer != null)
                {
                    try { _debounceTimer.Dispose(); } catch { }
                    _debounceTimer = null;
                }
                watcherToDispose = _watcher;
                _watcher = null;
            }

            if (watcherToDispose != null)
            {
                try
                {
                    watcherToDispose.EnableRaisingEvents = false;
                    watcherToDispose.Created -= OnFolderChanged;
                    watcherToDispose.Deleted -= OnFolderChanged;
                    watcherToDispose.Renamed -= OnFolderChanged;
                    watcherToDispose.Changed -= OnFolderChanged;
                    watcherToDispose.Error -= OnWatcherError;
                    watcherToDispose.Dispose();
                }
                catch { }
            }
        }

        public void Dispose()
        {
            _isDisposed = true;
            System.Threading.Interlocked.Increment(ref _watcherGeneration);
            System.Threading.Interlocked.Increment(ref _loadGeneration);
            CancelSubfolderSearch();
            QuickAccessService.PinnedItemsChanged -= OnQuickAccessPinnedChanged;
            DisposeWatcher();
            foreach (var item in _allItems)
            {
                if (item.AllowThumbnail && !item.IsDirectory)
                {
                    item.Icon = null;
                }
            }
            _allItems.Clear();
            if (_allItems.Capacity > 1024)
            {
                _allItems.TrimExcess();
            }
            Items.Clear();
            Items.TrimExcess();
            _backStack.Clear();
            _forwardStack.Clear();
            _folderLastSelectedItem.Clear();
            _folderLastSelectedOrder.Clear();
            Breadcrumbs.Clear();
        }
    }
}
