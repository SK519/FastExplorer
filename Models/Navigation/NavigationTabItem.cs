using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using FastExplorer.Core;
using FastExplorer.Models;
using FastExplorer.Services;

namespace FastExplorer
{
    public partial class NavigationTabItem : INotifyPropertyChanged, IDisposable
    {
        private string _header = "ホーム";
        private string _currentPath = string.Empty;
        private string _filterText = string.Empty;
        private bool _canGoBack;
        private bool _canGoForward;
        private bool _canGoUp;
        private bool _isLoading;
        private string _statusText = string.Empty;

        private SortColumn _currentSortColumn = SortColumn.Name;
        private bool _isSortAscending = true;
        private FolderViewMode _viewMode = FolderViewMode.Details;
        private ViewScaleLevel _viewScale = ViewScaleLevel.Normal;

        private sealed class NavigationHistoryEntry
        {
            public required string Path { get; init; }
            public bool IsSearchMode { get; init; }
            public string FilterText { get; init; } = string.Empty;
            public bool SearchIncludeSubfolders { get; init; } = true;
            public string SearchKindFilter { get; init; } = string.Empty;
            public string SearchDateFilter { get; init; } = string.Empty;
            public string SearchSizeFilter { get; init; } = string.Empty;
            public bool SearchContentEnabled { get; init; }
            public bool SearchCaseSensitive { get; init; }
            public List<FileItem>? CachedSearchResults { get; set; }
            public bool WasSearchCompleted { get; init; }
        }

        private readonly List<NavigationHistoryEntry> _backStack = [];
        private readonly List<NavigationHistoryEntry> _forwardStack = [];
        private FileSystemWatcher? _watcher;
        private System.Threading.Timer? _debounceTimer;
        private Microsoft.UI.Dispatching.DispatcherQueue? _dispatcherQueue;
        private System.Threading.CancellationTokenSource? _searchCts;
        private bool _isSearchingSubfolders;
        private bool _searchIncludeSubfolders = true;
        private string _searchKindFilter = string.Empty;
        private string _searchDateFilter = string.Empty;
        private string _searchSizeFilter = string.Empty;
        private bool _searchContentEnabled;
        private bool _searchCaseSensitive;

        public event Action<NavigationTabItem>? SearchStateChanged;

        public Microsoft.UI.Dispatching.DispatcherQueue? DispatcherQueue
        {
            get => _dispatcherQueue ??= Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
            set => _dispatcherQueue = value;
        }

        public BulkObservableCollection<FileItem> Items { get; } = [];
        public ObservableCollection<BreadcrumbItem> Breadcrumbs { get; } = [];
        private readonly List<FileItem> _allItems = [];
        private long _allItemsTotalBytes;

        public string? PendingSelectedItemName { get; set; }
        public event Action<NavigationTabItem, string>? ItemSelectionRequested;

        private const int MaxHistoryStackEntries = 100;
        private const int MaxCachedSearchSnapshots = 5;
        private const int MaxFolderSelectionHistoryEntries = 200;
        private readonly Dictionary<string, string> _folderLastSelectedItem = new(StringComparer.OrdinalIgnoreCase);
        private readonly Queue<string> _folderLastSelectedOrder = new();

        public void RecordSelectedItem(string folderPath, string itemName)
        {
            if (!string.IsNullOrEmpty(folderPath) && !string.IsNullOrEmpty(itemName))
            {
                if (!_folderLastSelectedItem.ContainsKey(folderPath))
                {
                    while (_folderLastSelectedItem.Count >= MaxFolderSelectionHistoryEntries && _folderLastSelectedOrder.Count > 0)
                    {
                        string oldest = _folderLastSelectedOrder.Dequeue();
                        _folderLastSelectedItem.Remove(oldest);
                    }
                    _folderLastSelectedOrder.Enqueue(folderPath);
                }
                _folderLastSelectedItem[folderPath] = itemName;
            }
        }

        private static void PushHistoryStack(List<NavigationHistoryEntry> stack, NavigationHistoryEntry entry)
        {
            while (stack.Count >= MaxHistoryStackEntries)
            {
                stack.RemoveAt(0);
            }
            stack.Add(entry);

            int snapshotCount = 0;
            for (int i = stack.Count - 1; i >= 0; i--)
            {
                if (stack[i].CachedSearchResults != null)
                {
                    snapshotCount++;
                    if (snapshotCount > MaxCachedSearchSnapshots)
                    {
                        stack[i].CachedSearchResults = null;
                    }
                }
            }
        }

        private NavigationHistoryEntry CreateCurrentHistoryEntry()
        {
            List<FileItem>? snapshot = null;
            if (IsSearchMode)
            {
                int cap = Math.Min(Items.Count, 5000);
                snapshot = new List<FileItem>(cap);
                for (int i = 0; i < cap; i++)
                {
                    var item = Items[i];
                    if (item.AllowThumbnail && !item.IsDirectory && !item.IsDrive)
                    {
                        IconThumbnailService.Instance.ResetToDefaultIcon(item);
                    }
                    snapshot.Add(item);
                }
            }

            return new NavigationHistoryEntry
            {
                Path = _currentPath,
                IsSearchMode = IsSearchMode,
                FilterText = _filterText,
                SearchIncludeSubfolders = _searchIncludeSubfolders,
                SearchKindFilter = _searchKindFilter,
                SearchDateFilter = _searchDateFilter,
                SearchSizeFilter = _searchSizeFilter,
                SearchContentEnabled = _searchContentEnabled,
                SearchCaseSensitive = _searchCaseSensitive,
                CachedSearchResults = snapshot,
                WasSearchCompleted = !_isSearchingSubfolders
            };
        }

        public string Header
        {
            get => _header;
            set => SetField(ref _header, value);
        }

        public string CurrentPath
        {
            get => _currentPath;
            set => SetField(ref _currentPath, value);
        }

        public string FilterText
        {
            get => _filterText;
            set
            {
                if (SetField(ref _filterText, value))
                {
                    OnPropertyChanged(nameof(IsSearchMode));
                    ApplyFilter(immediate: false);
                }
            }
        }

        public bool IsSearchMode =>
            !string.IsNullOrWhiteSpace(_filterText) ||
            !string.IsNullOrWhiteSpace(_searchKindFilter) ||
            !string.IsNullOrWhiteSpace(_searchDateFilter) ||
            !string.IsNullOrWhiteSpace(_searchSizeFilter);

        public bool IsSearchingSubfolders
        {
            get => _isSearchingSubfolders;
            private set
            {
                if (SetField(ref _isSearchingSubfolders, value))
                {
                    SearchStateChanged?.Invoke(this);
                }
            }
        }

        public bool SearchIncludeSubfolders
        {
            get => _searchIncludeSubfolders;
            set
            {
                if (SetField(ref _searchIncludeSubfolders, value))
                {
                    if (IsSearchMode) ApplyFilter(immediate: true);
                    SearchStateChanged?.Invoke(this);
                }
            }
        }

        public string SearchKindFilter
        {
            get => _searchKindFilter;
            set
            {
                string norm = value ?? string.Empty;
                if (SetField(ref _searchKindFilter, norm))
                {
                    OnPropertyChanged(nameof(IsSearchMode));
                    ApplyFilter(immediate: true);
                    SearchStateChanged?.Invoke(this);
                }
            }
        }

        public string SearchDateFilter
        {
            get => _searchDateFilter;
            set
            {
                string norm = value ?? string.Empty;
                if (SetField(ref _searchDateFilter, norm))
                {
                    OnPropertyChanged(nameof(IsSearchMode));
                    ApplyFilter(immediate: true);
                    SearchStateChanged?.Invoke(this);
                }
            }
        }

        public string SearchSizeFilter
        {
            get => _searchSizeFilter;
            set
            {
                string norm = value ?? string.Empty;
                if (SetField(ref _searchSizeFilter, norm))
                {
                    OnPropertyChanged(nameof(IsSearchMode));
                    ApplyFilter(immediate: true);
                    SearchStateChanged?.Invoke(this);
                }
            }
        }

        public bool SearchContentEnabled
        {
            get => _searchContentEnabled;
            set
            {
                if (SetField(ref _searchContentEnabled, value))
                {
                    if (IsSearchMode) ApplyFilter(immediate: true);
                    SearchStateChanged?.Invoke(this);
                }
            }
        }

        public bool SearchCaseSensitive
        {
            get => _searchCaseSensitive;
            set
            {
                if (SetField(ref _searchCaseSensitive, value))
                {
                    if (IsSearchMode) ApplyFilter(immediate: true);
                    SearchStateChanged?.Invoke(this);
                }
            }
        }

        public string SearchScopeDisplayName
        {
            get
            {
                if (string.IsNullOrEmpty(_currentPath) || _currentPath.Equals("Home", StringComparison.OrdinalIgnoreCase))
                    return "ホーム (PC全体)";
                if (_currentPath.Equals("ThisPC", StringComparison.OrdinalIgnoreCase))
                    return "PC";
                if (RecycleBinService.IsRecycleBinPath(_currentPath))
                    return "ごみ箱";
                if (ArchiveService.IsArchiveOrSubPath(_currentPath, out string archiveFile, out string sub))
                    return string.IsNullOrEmpty(sub) ? Path.GetFileName(archiveFile) : Path.GetFileName(sub.TrimEnd('/', '\\'));
                return string.IsNullOrEmpty(_header) ? _currentPath : _header;
            }
        }

        public SearchFilterOptions BuildSearchFilterOptions() => new()
        {
            KindFilter = _searchKindFilter,
            DateFilter = _searchDateFilter,
            SizeFilter = _searchSizeFilter,
            CaseSensitive = _searchCaseSensitive,
            SearchContent = _searchContentEnabled,
            IncludeSubfolders = _searchIncludeSubfolders
        };

        public bool CanGoBack
        {
            get => _canGoBack;
            private set => SetField(ref _canGoBack, value);
        }

        public bool CanGoForward
        {
            get => _canGoForward;
            private set => SetField(ref _canGoForward, value);
        }

        public bool CanGoUp
        {
            get => _canGoUp;
            private set => SetField(ref _canGoUp, value);
        }

        public bool IsLoading
        {
            get => _isLoading;
            set => SetField(ref _isLoading, value);
        }

        public string StatusText
        {
            get => _statusText;
            set => SetField(ref _statusText, value);
        }

        public SortColumn CurrentSortColumn
        {
            get => _currentSortColumn;
            set => SetField(ref _currentSortColumn, value);
        }

        public bool IsSortAscending
        {
            get => _isSortAscending;
            set => SetField(ref _isSortAscending, value);
        }

        public event Action<NavigationTabItem>? ViewModeChanged;

        public FolderViewMode ViewMode
        {
            get => _viewMode;
            set
            {
                if (SetField(ref _viewMode, value))
                {
                    ViewModeChanged?.Invoke(this);
                }
            }
        }

        public ViewScaleLevel ViewScale
        {
            get => _viewScale;
            set => SetField(ref _viewScale, value);
        }

        private int _customSize = 48;
        public int CustomSize
        {
            get => _customSize;
            set => SetField(ref _customSize, value);
        }

        public NavigationTabItem()
        {
            _dispatcherQueue = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();

            if (Enum.TryParse<FolderViewMode>(ConfigService.Current.Ui.DefaultViewMode, true, out var defaultMode))
            {
                _viewMode = defaultMode;
            }

            QuickAccessService.PinnedItemsChanged += OnQuickAccessPinnedChanged;
        }

        public void Reload()
        {
            SetupWatcher(CurrentPath);
            LoadItems();
        }

        private void OnQuickAccessPinnedChanged()
        {
            if (CurrentPath.Equals("Home", StringComparison.OrdinalIgnoreCase))
            {
                DispatcherQueue?.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Normal, () =>
                {
                    Refresh();
                });
            }
        }

        public event Action<NavigationTabItem>? Navigated;

        public void NavigateTo(string path, bool recordHistory = true)
        {
            if (string.IsNullOrWhiteSpace(path)) return;

            string normalizedPath;

            if (path.Equals("Home", StringComparison.OrdinalIgnoreCase))
            {
                normalizedPath = "Home";
                Header = "ホーム";
            }
            else if (path.Equals("ThisPC", StringComparison.OrdinalIgnoreCase) || path.Equals("PC", StringComparison.OrdinalIgnoreCase))
            {
                normalizedPath = "ThisPC";
                Header = "PC";
            }
            else if (RecycleBinService.IsRecycleBinPath(path))
            {
                normalizedPath = RecycleBinService.RecycleBinUri;
                Header = "ごみ箱";
            }
            else if (path.Equals("shell:NetworkPlacesFolder", StringComparison.OrdinalIgnoreCase) || path.Equals("Network", StringComparison.OrdinalIgnoreCase))
            {
                normalizedPath = "shell:NetworkPlacesFolder";
                Header = "ネットワーク";
            }
            else if (path.StartsWith("shell:", StringComparison.OrdinalIgnoreCase) || path.StartsWith("::", StringComparison.OrdinalIgnoreCase))
            {
                normalizedPath = path;
                Header = path;
            }
            else if (path.StartsWith(@"\\wsl", StringComparison.OrdinalIgnoreCase))
            {
                normalizedPath = path.TrimEnd('\\');
                var parts = normalizedPath.Split('\\', StringSplitOptions.RemoveEmptyEntries);
                Header = parts.Length > 0 ? parts[^1] : "Linux";
            }
            else if (Services.ArchiveService.IsArchiveOrSubPath(path, out string archiveFile, out string internalSubPath))
            {
                normalizedPath = path;
                if (string.IsNullOrEmpty(internalSubPath))
                {
                    Header = Path.GetFileName(archiveFile);
                }
                else
                {
                    string subName = Path.GetFileName(internalSubPath.Replace('/', '\\'));
                    Header = string.IsNullOrEmpty(subName) ? Path.GetFileName(archiveFile) : subName;
                }
            }
            else
            {
                try
                {
                    normalizedPath = Path.GetFullPath(path);
                    var dirInfo = new DirectoryInfo(normalizedPath);
                    Header = string.IsNullOrEmpty(dirInfo.Name) ? normalizedPath : dirInfo.Name;
                }
                catch
                {
                    normalizedPath = path;
                    Header = path;
                }
            }

            if (!string.IsNullOrEmpty(_currentPath))
            {
                var selected = Items.FirstOrDefault(i => i.IsSelected);
                if (selected != null)
                {
                    RecordSelectedItem(_currentPath, selected.Name);
                }
            }

            if (recordHistory && !string.IsNullOrEmpty(_currentPath) && (IsSearchMode || !_currentPath.Equals(normalizedPath, StringComparison.OrdinalIgnoreCase)))
            {
                PushHistoryStack(_backStack, CreateCurrentHistoryEntry());
                _forwardStack.Clear();
            }

            ResolveFolderViewSetting(normalizedPath);
            ResetSearchStateWithoutApply();
            CurrentPath = normalizedPath;
            OnPropertyChanged(nameof(SearchScopeDisplayName));
            UpdateBreadcrumbs(normalizedPath);
            UpdateNavigationState();
            SetupWatcher(normalizedPath);
            LoadItems();
            Navigated?.Invoke(this);
        }

        public void ResolveFolderViewSetting(string path)
        {
            if (string.IsNullOrEmpty(path)) return;

            string normPath = FastExplorer.Helpers.PathHelper.NormalizeFolderPath(path);
            if (ConfigService.Current.FolderViewSettings.TryGetValue(normPath, out var setting) ||
                ConfigService.Current.FolderViewSettings.TryGetValue(path, out setting))
            {
                if (Enum.TryParse<FolderViewMode>(setting.ViewMode, true, out var mode))
                {
                    _viewMode = mode;
                }
                _viewScale = (ViewScaleLevel)Math.Clamp(setting.ViewScale, 0, 3);
                _customSize = setting.CustomSize > 0 ? setting.CustomSize : 48;
                return;
            }

            // PC (ThisPC) の場合はタイル表示（デバイスとドライブ）を初期値に
            if (path.Equals("ThisPC", StringComparison.OrdinalIgnoreCase))
            {
                _viewMode = FolderViewMode.Tiles;
                _viewScale = ViewScaleLevel.Normal;
                _customSize = 48;
                return;
            }

            // 親フォルダーの個別設定が存在する場合はそれを継承
            string? parent = Path.GetDirectoryName(normPath);
            while (!string.IsNullOrEmpty(parent))
            {
                string parentNorm = FastExplorer.Helpers.PathHelper.NormalizeFolderPath(parent);
                if (ConfigService.Current.FolderViewSettings.TryGetValue(parentNorm, out var parentSetting) ||
                    ConfigService.Current.FolderViewSettings.TryGetValue(parent, out parentSetting))
                {
                    if (Enum.TryParse<FolderViewMode>(parentSetting.ViewMode, true, out var mode))
                    {
                        _viewMode = mode;
                    }
                    _viewScale = (ViewScaleLevel)Math.Clamp(parentSetting.ViewScale, 0, 3);
                    _customSize = parentSetting.CustomSize > 0 ? parentSetting.CustomSize : 48;
                    return;
                }
                parent = Path.GetDirectoryName(parent);
            }

            // 画像フォルダー（パスやフォルダー名にピクチャ・写真・イラスト等が含まれる）の場合は大アイコンを初期値に
            if (FastExplorer.Helpers.FolderTypeHelper.IsImageFolderByPath(path))
            {
                _viewMode = FolderViewMode.LargeIcons;
                _viewScale = ViewScaleLevel.Normal;
                _customSize = 80;
                return;
            }

            // 移動前のパスが存在する場合（タブ内でのナビゲーション中）は、現在の表示モードとスケールを維持
            if (!string.IsNullOrEmpty(_currentPath))
            {
                return;
            }

            // 初回起動・新規タブ時は全体デフォルト設定
            if (Enum.TryParse<FolderViewMode>(ConfigService.Current.Ui.DefaultViewMode, true, out var defaultMode))
            {
                _viewMode = defaultMode;
            }
            _viewScale = ViewScaleLevel.Normal;
            _customSize = 48;
        }

        public void SortBy(SortColumn column)
        {
            if (CurrentSortColumn == column)
            {
                IsSortAscending = !IsSortAscending;
            }
            else
            {
                CurrentSortColumn = column;
                IsSortAscending = true;
            }

            if (IsSearchMode)
            {
                var list = Items.ToList();
                SortItemList(list);
                Items.ReplaceAll(list);
            }
            else
            {
                ApplyFilter(immediate: true);
            }
        }

        private void ResetSearchStateWithoutApply()
        {
            CancelSubfolderSearch();
            bool wasSearch = IsSearchMode;
            _filterText = string.Empty;
            _searchKindFilter = string.Empty;
            _searchDateFilter = string.Empty;
            _searchSizeFilter = string.Empty;
            if (wasSearch)
            {
                OnPropertyChanged(nameof(FilterText));
                OnPropertyChanged(nameof(IsSearchMode));
                OnPropertyChanged(nameof(SearchKindFilter));
                OnPropertyChanged(nameof(SearchDateFilter));
                OnPropertyChanged(nameof(SearchSizeFilter));
                SearchStateChanged?.Invoke(this);
            }
        }

        private void RestoreSearchHistoryEntry(NavigationHistoryEntry entry)
        {
            CancelSubfolderSearch();

            string path = entry.Path;
            if (string.IsNullOrEmpty(path)) return;

            if (path.Equals("Home", StringComparison.OrdinalIgnoreCase))
            {
                Header = "ホーム";
            }
            else if (path.Equals("ThisPC", StringComparison.OrdinalIgnoreCase))
            {
                Header = "PC";
            }
            else if (RecycleBinService.IsRecycleBinPath(path))
            {
                Header = "ごみ箱";
            }
            else if (path.Equals("shell:NetworkPlacesFolder", StringComparison.OrdinalIgnoreCase))
            {
                Header = "ネットワーク";
            }
            else if (Services.ArchiveService.IsArchiveOrSubPath(path, out string archiveFile, out string internalSubPath))
            {
                Header = string.IsNullOrEmpty(internalSubPath)
                    ? Path.GetFileName(archiveFile)
                    : (Path.GetFileName(internalSubPath.Replace('/', '\\')) is { Length: > 0 } subName ? subName : Path.GetFileName(archiveFile));
            }
            else
            {
                try
                {
                    var dirInfo = new DirectoryInfo(path);
                    Header = string.IsNullOrEmpty(dirInfo.Name) ? path : dirInfo.Name;
                }
                catch
                {
                    Header = path;
                }
            }

            ResolveFolderViewSetting(path);
            CurrentPath = path;

            _filterText = entry.FilterText;
            _searchIncludeSubfolders = entry.SearchIncludeSubfolders;
            _searchKindFilter = entry.SearchKindFilter;
            _searchDateFilter = entry.SearchDateFilter;
            _searchSizeFilter = entry.SearchSizeFilter;
            _searchContentEnabled = entry.SearchContentEnabled;
            _searchCaseSensitive = entry.SearchCaseSensitive;

            OnPropertyChanged(nameof(FilterText));
            OnPropertyChanged(nameof(IsSearchMode));
            OnPropertyChanged(nameof(SearchIncludeSubfolders));
            OnPropertyChanged(nameof(SearchKindFilter));
            OnPropertyChanged(nameof(SearchDateFilter));
            OnPropertyChanged(nameof(SearchSizeFilter));
            OnPropertyChanged(nameof(SearchContentEnabled));
            OnPropertyChanged(nameof(SearchCaseSensitive));
            OnPropertyChanged(nameof(SearchScopeDisplayName));

            UpdateBreadcrumbs(path);
            UpdateNavigationState();
            SetupWatcher(path);

            if (entry.CachedSearchResults != null && entry.CachedSearchResults.Count > 0)
            {
                bool isGrid = ViewMode is FolderViewMode.SmallIcons or FolderViewMode.MediumIcons or FolderViewMode.LargeIcons or FolderViewMode.ExtraLargeIcons;
                foreach (var item in entry.CachedSearchResults)
                {
                    item.IsSearchResultMode = true;
                    item.IsCut = FileOperationService.IsPathCut(item.FullPath);
                    ApplySizeToItem(item, CustomSize, isGrid, ViewMode);
                    item.ApplyDetailsScale(_viewScale);
                }

                Items.ReplaceAll(entry.CachedSearchResults);
                UpdateStatusText();

                if (!string.IsNullOrEmpty(PendingSelectedItemName))
                {
                    string selName = PendingSelectedItemName;
                    PendingSelectedItemName = null;
                    ItemSelectionRequested?.Invoke(this, selName);
                }

                LoadBaseItemsInBackground(path);

                if (!entry.WasSearchCompleted && ShouldRunDeepSearch())
                {
                    StartSubfolderSearch(_filterText, path, debounceMs: 0);
                }
            }
            else
            {
                LoadItems();
                ApplyFilter(immediate: true);
            }

            SearchStateChanged?.Invoke(this);
            Navigated?.Invoke(this);
        }

        public void ClearSearch()
        {
            bool hadState = IsSearchMode || _isSearchingSubfolders;
            ResetSearchStateWithoutApply();
            if (hadState)
            {
                UpdateBreadcrumbs(_currentPath);
                UpdateNavigationState();
                SyncFilteredItems();
                SearchStateChanged?.Invoke(this);
            }
        }

        public void StopSearch()
        {
            CancelSubfolderSearch();
            UpdateStatusText();
        }

        public void ApplyFilter(bool immediate = false)
        {
            // 直下のアイテムを即座にフィルタ＆ソートして画面に反映 (0ms 即答性)
            SyncFilteredItems();
            UpdateBreadcrumbs(_currentPath);
            UpdateNavigationState();

            // 以前のサブフォルダー検索があればキャンセル
            CancelSubfolderSearch();

            if (IsSearchMode && ShouldRunDeepSearch())
            {
                StartSubfolderSearch(_filterText, _currentPath, immediate ? 0 : 250);
            }
            SearchStateChanged?.Invoke(this);
        }

        private bool ShouldRunDeepSearch()
        {
            if (string.IsNullOrEmpty(_currentPath)) return false;
            if (_currentPath.Equals("ThisPC", StringComparison.OrdinalIgnoreCase) ||
                _currentPath.Equals("Home", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            if (ArchiveService.IsArchiveOrSubPath(_currentPath, out _, out _))
            {
                return true;
            }
            if ((_searchIncludeSubfolders || _searchContentEnabled) &&
                !RecycleBinService.IsRecycleBinPath(_currentPath) &&
                !_currentPath.StartsWith("shell:", StringComparison.OrdinalIgnoreCase) &&
                !_currentPath.StartsWith("::", StringComparison.Ordinal) &&
                !_currentPath.Equals("Network", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            return false;
        }

        public void CancelSubfolderSearch()
        {
            if (_searchCts != null)
            {
                try
                {
                    _searchCts.Cancel();
                    _searchCts.Dispose();
                }
                catch { }
                _searchCts = null;
            }
            IsSearchingSubfolders = false;
        }

        public void ReleaseOffscreenThumbnails()
        {
            foreach (var item in Items)
            {
                if (item.AllowThumbnail && !item.IsDirectory && !item.IsDrive)
                {
                    IconThumbnailService.Instance.ResetToDefaultIcon(item);
                }
            }
        }

        public void RecalculateTotalBytes()
        {
            long total = 0;
            foreach (var item in _allItems)
            {
                if (!item.IsDirectory)
                {
                    total += item.SizeInBytes;
                }
            }
            _allItemsTotalBytes = total;
        }

        public void UpdateStatusText(int selectedCount = 0, long selectedBytes = 0)
        {
            int totalCount = !IsSearchMode ? _allItems.Count : Items.Count;

            if (selectedCount > 0)
            {
                StatusText = $"{totalCount} 個の項目 | {selectedCount} 個を選択 ({FileItem.FormatFileSize(selectedBytes)})";
            }
            else
            {
                if (_isSearchingSubfolders)
                {
                    StatusText = $"{totalCount} 個の項目 (検索中...)";
                }
                else if (IsSearchMode)
                {
                    StatusText = $"{totalCount} 個の項目 (検索完了)";
                }
                else
                {
                    StatusText = $"{totalCount} 個の項目 ({FileItem.FormatFileSize(_allItemsTotalBytes)})";
                }
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        private static readonly ConcurrentDictionary<string, PropertyChangedEventArgs> _eventArgsCache = new();

        protected void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        {
            if (PropertyChanged != null && propertyName != null)
            {
                var args = _eventArgsCache.GetOrAdd(propertyName, static name => new PropertyChangedEventArgs(name));
                PropertyChanged(this, args);
            }
        }

        protected bool SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
        {
            if (EqualityComparer<T>.Default.Equals(field, value)) return false;
            field = value;
            OnPropertyChanged(propertyName);
            return true;
        }
    }
}
