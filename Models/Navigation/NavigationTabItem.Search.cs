using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FastExplorer.Core;
using FastExplorer.Models;
using FastExplorer.Services;

namespace FastExplorer
{
    public partial class NavigationTabItem
    {
        private void StartSubfolderSearch(string searchKeyword, string rootPath, int debounceMs = 0)
        {
            CancelSubfolderSearch();
            var cts = new CancellationTokenSource();
            _searchCts = cts;
            var token = cts.Token;
            var filterSnapshot = BuildSearchFilterOptions();
            string querySnapshot = searchKeyword ?? string.Empty;
            IsSearchingSubfolders = true;

            var initialDirs = new List<string>();
            var existingUiPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            lock (_allItems)
            {
                foreach (var item in Items)
                {
                    if (!string.IsNullOrEmpty(item.FullPath))
                    {
                        existingUiPaths.Add(item.FullPath);
                    }
                }
                foreach (var item in _allItems)
                {
                    if (item.IsDirectory && !item.IsReparsePoint && !string.IsNullOrEmpty(item.FullPath))
                    {
                        initialDirs.Add(item.FullPath);
                    }
                }
            }

            UpdateStatusText();

            Task.Run(async () =>
            {
                try
                {
                    if (debounceMs > 0)
                    {
                        await Task.Delay(debounceMs, token);
                    }
                    if (token.IsCancellationRequested) return;

                    // 1. アーカイブ内部の仮想検索
                    if (ArchiveService.IsArchiveOrSubPath(rootPath, out string archiveFile, out string internalSubPath))
                    {
                        RunArchiveSearch(archiveFile, internalSubPath, querySnapshot, filterSnapshot, existingUiPaths, token);
                        return;
                    }

                    bool showHidden = ConfigService.Current.Ui.ShowHiddenFiles;
                    bool isThisPcOrHome = rootPath.Equals("ThisPC", StringComparison.OrdinalIgnoreCase) ||
                                          rootPath.Equals("Home", StringComparison.OrdinalIgnoreCase);

                    var searchRoots = new List<string>();
                    if (isThisPcOrHome)
                    {
                        foreach (var drive in DriveInfo.GetDrives())
                        {
                            try
                            {
                                if (drive.IsReady && drive.DriveType == DriveType.Fixed)
                                {
                                    searchRoots.Add(drive.RootDirectory.FullName);
                                }
                            }
                            catch { }
                        }
                    }
                    else if (Directory.Exists(rootPath))
                    {
                        searchRoots.Add(rootPath);
                    }

                    if (searchRoots.Count == 0) return;

                    var parsedQuery = SearchQuery.Parse(querySnapshot, filterSnapshot);
                    bool skipRootDirect = !isThisPcOrHome && !parsedQuery.HasContentTerms && filterSnapshot.IncludeSubfolders;

                    var nativeOpts = new NativeSearchOptionsDto
                    {
                        Roots = searchRoots,
                        Query = querySnapshot,
                        ShowHidden = showHidden,
                        IncludeSubfolders = filterSnapshot.IncludeSubfolders,
                        SkipRootDirect = skipRootDirect,
                        CaseSensitive = filterSnapshot.CaseSensitive,
                        SearchContent = filterSnapshot.SearchContent,
                        MaxContentBytes = 4 * 1024 * 1024,
                        KindFilter = string.IsNullOrWhiteSpace(filterSnapshot.KindFilter) ? null : filterSnapshot.KindFilter,
                        DateFilter = string.IsNullOrWhiteSpace(filterSnapshot.DateFilter) ? null : filterSnapshot.DateFilter,
                        SizeFilter = string.IsNullOrWhiteSpace(filterSnapshot.SizeFilter) ? null : filterSnapshot.SizeFilter
                    };

                    if (NativeArchiveInterop.SearchAdvanced(
                            nativeOpts,
                            hits =>
                            {
                                if (token.IsCancellationRequested) return;
                                var converted = new List<FileItem>(hits.Count);
                                foreach (var h in hits)
                                {
                                    bool isHidden = (h.Attributes & Win32Interop.FILE_ATTRIBUTE_HIDDEN) != 0;
                                    bool isSystem = (h.Attributes & Win32Interop.FILE_ATTRIBUTE_SYSTEM) != 0;
                                    bool isReadOnly = (h.Attributes & Win32Interop.FILE_ATTRIBUTE_READONLY) != 0;
                                    bool isReparse = (h.Attributes & Win32Interop.FILE_ATTRIBUTE_REPARSE_POINT) != 0;

                                    string fileType;
                                    string glyphIcon;
                                    if (h.IsDirectory)
                                    {
                                        fileType = "フォルダ";
                                        glyphIcon = "\uE8B7";
                                    }
                                    else
                                    {
                                        NativeFileScanner.GetFileInfoForExtension(Path.GetExtension(h.Name.AsSpan()), out fileType, out glyphIcon);
                                    }

                                    converted.Add(new FileItem
                                    {
                                        Name = h.Name,
                                        FullPath = h.FullPath,
                                        IsDirectory = h.IsDirectory,
                                        IsReparsePoint = isReparse,
                                        HasCustomFolderAttribute = h.IsDirectory && (isReadOnly || isSystem),
                                        SizeInBytes = h.IsDirectory ? 0 : h.Size,
                                        DateModified = h.LastModifiedTime,
                                        FileType = fileType,
                                        IsHidden = isHidden,
                                        IsReadOnly = isReadOnly,
                                        GlyphIcon = glyphIcon,
                                        IsSearchResultMode = true,
                                        ParentFolderDisplay = FormatParentFolderDisplay(h.FullPath, isThisPcOrHome ? null : rootPath)
                                    });
                                }

                                if (converted.Count > 0)
                                {
                                    EnqueueBatchToUI(converted, querySnapshot, existingUiPaths, token);
                                }
                            },
                            token))
                    {
                        return;
                    }

                    // フォールバック (fast_archive.dll 不在時)
                    if (isThisPcOrHome) return;

                    var visitedDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { rootPath };
                    var dirQueue = new Queue<string>(initialDirs);
                    var batch = new List<FileItem>(64);
                    var stopwatch = System.Diagnostics.Stopwatch.StartNew();

                    while (dirQueue.Count > 0)
                    {
                        if (token.IsCancellationRequested) return;

                        string currentDir = dirQueue.Dequeue();
                        if (!visitedDirs.Add(currentDir)) continue;

                        List<FileItem> scanned;
                        try
                        {
                            scanned = NativeFileScanner.ScanDirectory(currentDir, showHidden);
                        }
                        catch
                        {
                            continue;
                        }

                        foreach (var item in scanned)
                        {
                            if (token.IsCancellationRequested) return;

                            if (filterSnapshot.IncludeSubfolders &&
                                item.IsDirectory && !item.IsReparsePoint && !string.IsNullOrEmpty(item.FullPath))
                            {
                                string dirName = item.Name;
                                if (!dirName.Equals("$Recycle.Bin", StringComparison.OrdinalIgnoreCase) &&
                                    !dirName.Equals("System Volume Information", StringComparison.OrdinalIgnoreCase))
                                {
                                    dirQueue.Enqueue(item.FullPath);
                                }
                            }

                            if (parsedQuery.Matches(item))
                            {
                                item.IsSearchResultMode = true;
                                item.ParentFolderDisplay = FormatParentFolderDisplay(item.FullPath, rootPath);
                                batch.Add(item);

                                if (batch.Count >= 30 || (batch.Count > 0 && stopwatch.ElapsedMilliseconds >= 150))
                                {
                                    var currentBatch = batch;
                                    batch = new List<FileItem>(64);
                                    stopwatch.Restart();
                                    EnqueueBatchToUI(currentBatch, querySnapshot, existingUiPaths, token);
                                }
                            }
                        }
                    }

                    if (batch.Count > 0 && !token.IsCancellationRequested)
                    {
                        EnqueueBatchToUI(batch, querySnapshot, existingUiPaths, token);
                    }
                }
                catch (OperationCanceledException)
                {
                    // 検索キャンセル時は静かに終了
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[SubfolderSearch] Exception: {ex.Message}");
                }
                finally
                {
                    if (!token.IsCancellationRequested)
                    {
                        DispatcherQueue?.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
                        {
                            if (!token.IsCancellationRequested && _searchCts == cts)
                            {
                                IsSearchingSubfolders = false;
                                UpdateStatusText();
                            }
                        });
                    }
                }
            }, token);
        }

        private void RunArchiveSearch(
            string archiveFile,
            string internalSubPath,
            string querySnapshot,
            SearchFilterOptions filterSnapshot,
            HashSet<string> existingUiPaths,
            CancellationToken token)
        {
            var nativeEntries = NativeArchiveInterop.ListEntries(archiveFile);
            if (nativeEntries == null || token.IsCancellationRequested) return;

            var query = SearchQuery.Parse(querySnapshot, filterSnapshot);
            string normalizedPrefix = string.IsNullOrEmpty(internalSubPath)
                ? string.Empty
                : internalSubPath.Replace('\\', '/').Trim('/') + "/";

            var batch = new List<FileItem>(64);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var entry in nativeEntries)
            {
                if (token.IsCancellationRequested) return;
                if (string.IsNullOrEmpty(entry.Key)) continue;

                string key = entry.Key.Replace('\\', '/').TrimStart('/');
                if (!string.IsNullOrEmpty(normalizedPrefix))
                {
                    if (!key.StartsWith(normalizedPrefix, StringComparison.OrdinalIgnoreCase))
                        continue;
                }

                string trimmedKey = key.TrimEnd('/');
                if (string.IsNullOrEmpty(trimmedKey)) continue;
                int lastSlash = trimmedKey.LastIndexOf('/');
                string name = lastSlash >= 0 ? trimmedKey[(lastSlash + 1)..] : trimmedKey;
                string parentRel = lastSlash >= 0 ? trimmedKey[..lastSlash] : string.Empty;
                string fullVirtualPath = Path.Combine(archiveFile, trimmedKey.Replace('/', '\\'));

                if (!seen.Add(fullVirtualPath)) continue;

                string fileType;
                string glyphIcon;
                if (entry.IsDirectory)
                {
                    fileType = "フォルダー";
                    glyphIcon = "\uE8B7";
                }
                else
                {
                    NativeFileScanner.GetFileInfoForExtension(Path.GetExtension(name.AsSpan()), out fileType, out glyphIcon);
                }

                var item = new FileItem
                {
                    Name = name,
                    FullPath = fullVirtualPath,
                    IsDirectory = entry.IsDirectory,
                    SizeInBytes = entry.IsDirectory ? 0 : entry.Size,
                    DateModified = entry.LastModifiedTime ?? DateTime.MinValue,
                    FileType = fileType,
                    GlyphIcon = glyphIcon,
                    IsSearchResultMode = true,
                    ParentFolderDisplay = string.IsNullOrEmpty(parentRel) ? Path.GetFileName(archiveFile) : parentRel.Replace('/', '\\')
                };

                if (query.Matches(item))
                {
                    batch.Add(item);
                    if (batch.Count >= 50)
                    {
                        var toSend = batch;
                        batch = new List<FileItem>(64);
                        EnqueueBatchToUI(toSend, querySnapshot, existingUiPaths, token);
                    }
                }
            }

            if (batch.Count > 0 && !token.IsCancellationRequested)
            {
                EnqueueBatchToUI(batch, querySnapshot, existingUiPaths, token);
            }
        }

        private static string FormatParentFolderDisplay(string fullPath, string? rootPath)
        {
            string? parentDir = Path.GetDirectoryName(fullPath);
            if (string.IsNullOrEmpty(parentDir)) return string.Empty;

            if (!string.IsNullOrEmpty(rootPath))
            {
                try
                {
                    string normRoot = rootPath.TrimEnd('\\', '/');
                    if (parentDir.Equals(normRoot, StringComparison.OrdinalIgnoreCase))
                    {
                        return ".";
                    }
                    if (parentDir.StartsWith(normRoot + "\\", StringComparison.OrdinalIgnoreCase))
                    {
                        return parentDir[(normRoot.Length + 1)..];
                    }
                }
                catch { }
            }
            return parentDir;
        }

        private void EnqueueBatchToUI(List<FileItem> batch, string searchKeyword, HashSet<string> existingSet, CancellationToken token)
        {
            DispatcherQueue?.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Normal, () =>
            {
                if (token.IsCancellationRequested || !string.Equals(_filterText, searchKeyword, StringComparison.Ordinal))
                {
                    return;
                }

                bool isGrid = ViewMode is FolderViewMode.SmallIcons or FolderViewMode.MediumIcons or FolderViewMode.LargeIcons or FolderViewMode.ExtraLargeIcons;
                bool allowThumb = IconThumbnailService.IsImageOrientedMode(_viewMode);

                var toAdd = new List<FileItem>(batch.Count);

                foreach (var item in batch)
                {
                    if (existingSet.Add(item.FullPath))
                    {
                        item.IsCut = FileOperationService.IsPathCut(item.FullPath);
                        item.AllowThumbnail = allowThumb;
                        IconThumbnailService.Instance.ApplyImmediateDefaultIcon(item);
                        ApplySizeToItem(item, CustomSize, isGrid, ViewMode);
                        item.ApplyDetailsScale(_viewScale);
                        toAdd.Add(item);
                    }
                }

                if (toAdd.Count > 0)
                {
                    int existingCount = Items.Count;
                    Items.AddRange(toAdd);
                    int prefetchBudget = Math.Max(0, 48 - existingCount);
                    int limit = Math.Min(toAdd.Count, prefetchBudget);
                    for (int i = 0; i < limit; i++)
                    {
                        IconThumbnailService.Instance.Enqueue(toAdd[i]);
                    }
                }

                UpdateStatusText();
            });
        }
    }
}
