using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FastExplorer.Helpers;
using FastExplorer.Models;
using FastExplorer.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;

namespace FastExplorer
{
    public sealed partial class MainWindow
    {
        #region Context Menu Population & Opening Events

        private ActiveShellMenuSession? _activeShellSession;
        private static Style? _cachedContextMenuItemButtonStyle;

        // コンテキストメニュー事前読み込みキャッシュ & 非同期ロード世代管理
        private readonly object _shellPrefetchLock = new();
        private string? _prefetchedShellKey;
        private List<ExtractedShellItem>? _prefetchedShellItems;
        private long _prefetchedShellTimestamp;
        private System.Threading.CancellationTokenSource? _shellPrefetchCts;
        private System.Threading.CancellationTokenSource? _shellMenuLoadCts;
        private int _contextMenuGeneration;
        private bool _isItemContextMenuOpen;

        private static string BuildShellPrefetchKey(IReadOnlyList<string> paths)
        {
            if (paths.Count == 1) return paths[0];
            return string.Join("|", paths);
        }

        /// <summary>
        /// 選択アイテム変更時にアイドル後（180ms デバウンス）バックグラウンド STA スレッドで
        /// OS シェル拡張メニュー項目を事前読み込みし、右クリック時の 0ms 即時表示を実現する。
        /// </summary>
        private void ScheduleShellMenuPrefetch(IReadOnlyList<FileItem> selectedItems)
        {
            try
            {
                _shellPrefetchCts?.Cancel();
                _shellPrefetchCts?.Dispose();
                _shellPrefetchCts = null;

                if (selectedItems == null || selectedItems.Count == 0 || selectedItems.Count > 16)
                    return;

                var paths = new List<string>(selectedItems.Count);
                foreach (var item in selectedItems)
                {
                    string p = item.FullPath;
                    if (string.IsNullOrEmpty(p) ||
                        p.Equals("Home", StringComparison.OrdinalIgnoreCase) ||
                        p.Equals("ThisPC", StringComparison.OrdinalIgnoreCase) ||
                        p.StartsWith("shell:", StringComparison.OrdinalIgnoreCase) ||
                        p.StartsWith("::", StringComparison.OrdinalIgnoreCase) ||
                        p.StartsWith(@"\\wsl", StringComparison.OrdinalIgnoreCase))
                    {
                        return;
                    }
                    paths.Add(p);
                }

                if (paths.Count == 0) return;

                string key = BuildShellPrefetchKey(paths);
                lock (_shellPrefetchLock)
                {
                    if (string.Equals(_prefetchedShellKey, key, StringComparison.OrdinalIgnoreCase) &&
                        _prefetchedShellItems != null &&
                        System.Diagnostics.Stopwatch.GetElapsedTime(_prefetchedShellTimestamp).TotalSeconds < 25)
                    {
                        return;
                    }
                }

                var cts = new System.Threading.CancellationTokenSource();
                _shellPrefetchCts = cts;
                var token = cts.Token;
                var hwnd = WindowHandle;

                _ = System.Threading.Tasks.Task.Run(async () =>
                {
                    try
                    {
                        await System.Threading.Tasks.Task.Delay(180, token);
                        if (token.IsCancellationRequested) return;

                        var items = await ActiveShellMenuSession.ExtractItemsOnStaAsync(hwnd, paths, token);
                        if (token.IsCancellationRequested) return;

                        lock (_shellPrefetchLock)
                        {
                            _prefetchedShellKey = key;
                            _prefetchedShellItems = items;
                            _prefetchedShellTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
                        }
                    }
                    catch (OperationCanceledException) { }
                    catch { }
                }, token);
            }
            catch { }
        }

        private void ClearShellPrefetchCache()
        {
            lock (_shellPrefetchLock)
            {
                _prefetchedShellKey = null;
                _prefetchedShellItems = null;
                _prefetchedShellTimestamp = 0;
            }
        }

        private bool TryGetPrefetchedShellItems(IReadOnlyList<string> paths, out List<ExtractedShellItem> items)
        {
            string key = BuildShellPrefetchKey(paths);
            lock (_shellPrefetchLock)
            {
                if (string.Equals(_prefetchedShellKey, key, StringComparison.OrdinalIgnoreCase) &&
                    _prefetchedShellItems != null &&
                    System.Diagnostics.Stopwatch.GetElapsedTime(_prefetchedShellTimestamp).TotalSeconds < 30)
                {
                    items = _prefetchedShellItems;
                    return true;
                }
            }
            items = new List<ExtractedShellItem>();
            return false;
        }

        private void ItemContextMenu_Closed(object? sender, object e)
        {
            _isItemContextMenuOpen = false;
            System.Threading.Interlocked.Increment(ref _contextMenuGeneration);
            _shellMenuLoadCts?.Cancel();
            _shellMenuLoadCts?.Dispose();
            _shellMenuLoadCts = null;

            UninstallMouseHook();
            CancelSubmenuOpen();
            HideActiveSubmenu();
            _activeShellSession?.Dispose();
            _activeShellSession = null;
            this.DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                _contextTargetItemsOverride = null;
            });
        }

        private void ItemContextMenu_Opening(object? sender, object e)
        {
            try
            {
                InstallMouseHook();
                EnsureWindowSubclass();
                HideActiveSubmenu();

                var selectedItems = GetContextTargetItems();
                if (selectedItems.Count == 0) return;

                var targetItem = selectedItems.Count == 1 ? selectedItems[0] : null;
                bool isSingle = selectedItems.Count == 1;
                bool isFile = isSingle && !selectedItems[0].IsDirectory;
                bool isDirectory = isSingle && selectedItems[0].IsDirectory;
                bool isZip = isFile && selectedItems[0].Extension.Equals(".zip", StringComparison.OrdinalIgnoreCase);

                var shellConfig = ConfigService.Current.ShellMenu;
                if (HeaderBtnPaste != null)
                {
                    try { HeaderBtnPaste.IsEnabled = FileOperationService.CanPaste(); } catch { HeaderBtnPaste.IsEnabled = false; }
                }

                // 「その他のオプションを表示 (Shift+右クリック)」の描画幅を基準に動的にメニュー幅を計算・適用
                if (ContextMenuRootPanel != null)
                {
                    ContextMenuRootPanel.Width = CalculateStandardContextMenuWidth();
                }

                ContextMenuItemsPanel.Children.Clear();

                Style? itemStyle = _cachedContextMenuItemButtonStyle;
                if (itemStyle == null)
                {
                    try
                    {
                        if (Application.Current.Resources.TryGetValue("ContextMenuItemButtonStyle", out var styleObj))
                        {
                            _cachedContextMenuItemButtonStyle = styleObj as Style;
                            itemStyle = _cachedContextMenuItemButtonStyle;
                        }
                    }
                    catch { }
                }

                // ==========================================
                // エリア 1: 標準機能項目 (上部)
                // ==========================================
                var standardItems = new List<FrameworkElement>();
                bool isHomeView = CurrentTab?.CurrentPath.Equals("Home", StringComparison.OrdinalIgnoreCase) == true;
                bool isRecycleBin = RecycleBinService.IsRecycleBinPath(CurrentTab?.CurrentPath);
                bool isInsideArchive = ArchiveService.IsArchiveOrSubPath(CurrentTab?.CurrentPath, out _, out _);

                if (isRecycleBin)
                {
                    // ごみ箱内アイテム専用コンテキストメニュー
                    standardItems.Add(CreateContextButton("\uE777", "元に戻す", ContextMenuRestore_Click, itemStyle));
                    standardItems.Add(CreateContextButton("\uE74D", "完全に削除", ContextMenuDelete_Click, itemStyle));
                    standardItems.Add(CreateContextButton("\uE90F", "プロパティ", ContextMenuProperties_Click, itemStyle));

                    foreach (var item in standardItems)
                    {
                        ContextMenuItemsPanel.Children.Add(item);
                    }
                    return;
                }

                // 開く (フォルダー、またはアーカイブ内部以外の通常ファイル)
                if (isDirectory || (!isInsideArchive && isFile) || (!isInsideArchive && selectedItems.Count > 0))
                {
                    standardItems.Add(CreateContextButton("\uE8E5", "開く", ContextMenuOpen_Click, itemStyle));
                }

                // 新しいタブで開く (フォルダー・アーカイブ・shell: 仮想フォルダー、複数選択対応)
                if (!isInsideArchive)
                {
                    var newTabTargets = selectedItems.Where(CanOpenInNewTab).ToList();
                    if (newTabTargets.Count == 1)
                    {
                        standardItems.Add(CreateContextButton("\uE737", "新しいタブで開く", ContextMenuOpenNewTab_Click, itemStyle));
                    }
                    else if (newTabTargets.Count > 1)
                    {
                        standardItems.Add(CreateContextButton("\uE737", $"新しいタブで開く ({newTabTargets.Count})", ContextMenuOpenNewTab_Click, itemStyle));
                    }
                }

                // プログラムから開く
                if (isFile && shellConfig.ShowOpenWith && !isInsideArchive && targetItem != null && !string.IsNullOrEmpty(targetItem.FullPath))
                {
                    var targetPathsList = selectedItems.Select(x => x.FullPath).Where(p => !string.IsNullOrEmpty(p)).ToList();
                    var openWithFlyout = CreateOpenWithSubFlyout(1, targetItem.FullPath, targetPathsList, itemStyle);
                    standardItems.Add(CreateContextSubmenuButton("\uE7AC", "プログラムから開く", openWithFlyout, itemStyle));
                }

                // テキストで編集
                if (isFile && shellConfig.ShowEditWithEditor && !isInsideArchive)
                {
                    standardItems.Add(CreateContextButton("\uE70F", "テキストで編集", ContextMenuEdit_Click, itemStyle));
                }

                // ターミナルで開く
                if (shellConfig.ShowOpenInTerminal && !isInsideArchive && !string.IsNullOrEmpty(targetItem?.FullPath) && !targetItem.FullPath.Equals("Home", StringComparison.OrdinalIgnoreCase) && !targetItem.FullPath.Equals("ThisPC", StringComparison.OrdinalIgnoreCase))
                {
                    standardItems.Add(CreateContextButton("\uE756", "ターミナルで開く", ContextMenuTerminal_Click, itemStyle));
                }

                // パスのコピー
                if (shellConfig.ShowCopyPath && !string.IsNullOrEmpty(targetItem?.FullPath) && !targetItem.FullPath.Equals("Home", StringComparison.OrdinalIgnoreCase) && !targetItem.FullPath.Equals("ThisPC", StringComparison.OrdinalIgnoreCase))
                {
                    standardItems.Add(CreateContextButton("\uE8C8", "パスのコピー", ContextMenuCopyPath_Click, itemStyle));
                }

                // クイック アクセスにピン留め / 解除
                if (targetItem != null && targetItem.IsDirectory && !string.IsNullOrEmpty(targetItem.FullPath))
                {
                    bool isPinned = false;
                    try { isPinned = QuickAccessService.IsPinned(targetItem.FullPath); } catch { }
                    if (isPinned)
                    {
                        standardItems.Add(CreateContextButton("\uE77A", "クイック アクセスからピン留めを外す", ContextMenuUnpinQuickAccess_Click, itemStyle));
                    }
                    else
                    {
                        standardItems.Add(CreateContextButton("\uE718", "クイック アクセスにピン留め", ContextMenuPinQuickAccess_Click, itemStyle));
                    }
                }

                // ファイルの場所を開く (Home 画面、ショートカット所持アイテム、またはサブフォルダー検索結果)
                bool isShortcutFile = targetItem != null && targetItem.Extension.Equals(".lnk", StringComparison.OrdinalIgnoreCase);
                bool isSubfolderSearchResult = !string.IsNullOrEmpty(CurrentTab?.FilterText) &&
                                               targetItem != null &&
                                               !string.IsNullOrEmpty(targetItem.FullPath) &&
                                               !string.IsNullOrEmpty(CurrentTab?.CurrentPath) &&
                                               !string.Equals(System.IO.Path.GetDirectoryName(targetItem.FullPath.TrimEnd('\\', '/')), CurrentTab?.CurrentPath?.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);

                if ((isHomeView || !string.IsNullOrEmpty(targetItem?.ShortcutPath) || isShortcutFile || isSubfolderSearchResult) &&
                    !string.IsNullOrEmpty(targetItem?.FullPath) &&
                    !targetItem.FullPath.Equals("Home", StringComparison.OrdinalIgnoreCase) &&
                    !targetItem.FullPath.Equals("ThisPC", StringComparison.OrdinalIgnoreCase))
                {
                    standardItems.Add(CreateContextButton("\uED25", "ファイルの場所を開く", ContextMenuOpenFileLocation_Click, itemStyle));
                }

                // 最近使用した項目から削除 (Home または ショートカット所持アイテム)
                if (isHomeView || !string.IsNullOrEmpty(targetItem?.ShortcutPath))
                {
                    standardItems.Add(CreateContextButton("\uE74D", "最近使用した項目から削除", ContextMenuRemoveFromRecent_Click, itemStyle));
                }

                // アーカイブファイルの判定
                bool isArchive = isFile && ArchiveService.IsSupportedArchive(targetItem?.FullPath);
                bool areAllArchives = selectedItems.Count > 1 &&
                                      selectedItems.All(i => !string.IsNullOrEmpty(i.FullPath) && ArchiveService.IsSupportedArchive(i.FullPath));

                // 展開 (解凍) 項目 (ZIP / 7-Zip / RAR / TAR / GZ 等のアーカイブファイル選択時)
                if ((isArchive || areAllArchives) && !string.IsNullOrEmpty(targetItem?.FullPath) && !targetItem.FullPath.Equals("Home", StringComparison.OrdinalIgnoreCase) && !targetItem.FullPath.Equals("ThisPC", StringComparison.OrdinalIgnoreCase))
                {
                    standardItems.Add(CreateContextButton("\uE896", "ここに展開", ContextMenuExtractHere_Click, itemStyle));
                    if (areAllArchives)
                    {
                        standardItems.Add(CreateContextButton("\uE838", "それぞれのフォルダーに展開", ContextMenuExtractToFolder_Click, itemStyle));
                    }
                    else
                    {
                        string folderName = ArchiveService.GetArchiveBaseName(targetItem.FullPath);
                        standardItems.Add(CreateContextButton("\uE838", $"\"{folderName}\" に展開", ContextMenuExtractToFolder_Click, itemStyle));
                    }
                }

                // 圧縮項目 (複数選択、またはアーカイブ以外の単一項目選択時)
                bool canCompress = selectedItems.Count > 0 &&
                                   !isHomeView &&
                                   selectedItems.All(i => !string.IsNullOrEmpty(i.FullPath) &&
                                                          !i.FullPath.Equals("Home", StringComparison.OrdinalIgnoreCase) &&
                                                          !i.FullPath.Equals("ThisPC", StringComparison.OrdinalIgnoreCase));

                if (shellConfig.ShowZipOptions && canCompress && (!isSingle || !isArchive))
                {
                    standardItems.Add(CreateContextButton("\uE8F1", "ZIP ファイルに圧縮", ContextMenuCompressZip_Click, itemStyle));
                    standardItems.Add(CreateContextButton("\uF126", "7z ファイルに圧縮", ContextMenuCompress7z_Click, itemStyle));

                    var compSubFlyout = CreateCompressionSubFlyout(1, itemStyle);
                    standardItems.Add(CreateContextSubmenuButton("\uE8F1", "圧縮オプション", compSubFlyout, itemStyle));
                }

                foreach (var item in standardItems)
                {
                    ContextMenuItemsPanel.Children.Add(item);
                }

                // ==========================================
                // エリア 2: 動的 OS シェルメニュー抽出 & 統合 (中央部)
                // 事前読み込みキャッシュがあれば 0ms で即時挿入、未キャッシュ時は専用 STA スレッドで非同期ロード
                // ==========================================
                _isItemContextMenuOpen = true;
                int menuGen = System.Threading.Interlocked.Increment(ref _contextMenuGeneration);
                _shellMenuLoadCts?.Cancel();
                _shellMenuLoadCts?.Dispose();
                _shellMenuLoadCts = null;
                _activeShellSession?.Dispose();
                _activeShellSession = null;

                int shellInsertIndex = ContextMenuItemsPanel.Children.Count;

                // ==========================================
                // エリア 3: 最下部固定項目 (その他のオプションを表示) を先に配置して 0ms 表示
                // ==========================================
                if (shellConfig.ShowOsStandardOption)
                {
                    if (ContextMenuItemsPanel.Children.Count > 0)
                    {
                        ContextMenuItemsPanel.Children.Add(CreateContextMenuSeparator());
                    }

                    var osBtn = CreateContextButton("\uE712", "その他のオプションを表示 (Shift+右クリック)", ContextMenuOsStandard_Click, itemStyle);
                    ContextMenuItemsPanel.Children.Add(osBtn);
                }

                // UI スレッド上で 9P/ネットワーク越し File.Exists を走らせないよう文字列フィルタのみで高速抽出
                var targetPaths = selectedItems
                    .Select(x => x.FullPath)
                    .Where(p => !string.IsNullOrEmpty(p) &&
                                !p.Equals("Home", StringComparison.OrdinalIgnoreCase) &&
                                !p.Equals("ThisPC", StringComparison.OrdinalIgnoreCase) &&
                                !p.StartsWith("shell:", StringComparison.OrdinalIgnoreCase) &&
                                !p.StartsWith("::", StringComparison.OrdinalIgnoreCase))
                    .ToList();

                if (targetPaths.Count > 0)
                {
                    if (TryGetPrefetchedShellItems(targetPaths, out var cachedShellItems))
                    {
                        InsertExtractedShellItemsToMenu(cachedShellItems, targetPaths, shellConfig, itemStyle, shellInsertIndex);
                    }
                    else
                    {
                        var cts = new System.Threading.CancellationTokenSource();
                        _shellMenuLoadCts = cts;
                        var token = cts.Token;
                        var hwnd = WindowHandle;

                        _ = System.Threading.Tasks.Task.Run(async () =>
                        {
                            try
                            {
                                var extracted = await ActiveShellMenuSession.ExtractItemsOnStaAsync(hwnd, targetPaths, token);
                                if (token.IsCancellationRequested || extracted.Count == 0) return;

                                // キャッシュにも保存（同じアイテムをすぐ再度右クリックしたときに 0ms ヒット）
                                string key = BuildShellPrefetchKey(targetPaths);
                                lock (_shellPrefetchLock)
                                {
                                    _prefetchedShellKey = key;
                                    _prefetchedShellItems = extracted;
                                    _prefetchedShellTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
                                }

                                this.DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Normal, () =>
                                {
                                    if (!_isItemContextMenuOpen ||
                                        menuGen != System.Threading.Volatile.Read(ref _contextMenuGeneration) ||
                                        token.IsCancellationRequested)
                                    {
                                        return;
                                    }

                                    InsertExtractedShellItemsToMenu(extracted, targetPaths, shellConfig, itemStyle, shellInsertIndex);
                                });
                            }
                            catch { }
                        }, token);
                    }
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[ItemContextMenu_Opening] Fatal error: {ex}");
            }
        }

        private void InsertExtractedShellItemsToMenu(
            List<ExtractedShellItem> extractedItems,
            List<string> targetPaths,
            ShellMenuConfig shellConfig,
            Style? itemStyle,
            int insertIndex)
        {
            if (extractedItems == null || extractedItems.Count == 0 || ContextMenuItemsPanel == null) return;

            var orderedItems = SortExtractedItems(extractedItems, shellConfig.MenuOrder);
            if (orderedItems.Count == 0) return;

            int idx = Math.Clamp(insertIndex, 0, ContextMenuItemsPanel.Children.Count);
            if (idx > 0)
            {
                ContextMenuItemsPanel.Children.Insert(idx++, CreateContextMenuSeparator());
            }

            foreach (var shellItem in orderedItems)
            {
                var capturedItem = shellItem;
                if (capturedItem.IsSubmenu && capturedItem.Children.Count > 0)
                {
                    var subFlyout = CreateShellSubFlyout(1, capturedItem, targetPaths, itemStyle);
                    var subBtn = CreateContextSubmenuButton(capturedItem.Glyph, capturedItem.CleanText, subFlyout, itemStyle);
                    ContextMenuItemsPanel.Children.Insert(idx++, subBtn);
                }
                else
                {
                    var btn = CreateContextButton(capturedItem.Glyph, capturedItem.CleanText, (s, args) =>
                    {
                        ItemContextMenu.Hide();
                        ShellContextMenuService.InvokeShellCommand(WindowHandle, targetPaths, capturedItem);
                    }, itemStyle);
                    ContextMenuItemsPanel.Children.Insert(idx++, btn);
                }
            }
        }

        private void BackgroundContextMenu_Opening(object? sender, object e)
        {
            try
            {
                bool isRecycleBin = RecycleBinService.IsRecycleBinPath(CurrentTab?.CurrentPath);

                if (MenuBgPaste != null)
                {
                    try { MenuBgPaste.IsEnabled = !isRecycleBin && FileOperationService.CanPaste(); } catch { MenuBgPaste.IsEnabled = false; }
                    MenuBgPaste.Visibility = isRecycleBin ? Visibility.Collapsed : Visibility.Visible;
                }
                if (MenuBgNewSubItem != null)
                {
                    MenuBgNewSubItem.Visibility = isRecycleBin ? Visibility.Collapsed : Visibility.Visible;
                    if (!isRecycleBin)
                    {
                        PopulateNewMenu(MenuBgNewSubItem.Items, isToolbarFlyout: false);
                    }
                }

                // ごみ箱背景用「ごみ箱を空にする」アイテムの動的挿入
                if (sender is MenuFlyout flyout)
                {
                    var existingEmpty = flyout.Items.FirstOrDefault(i => (i.Tag as string) == "RecycleBinEmpty");
                    if (isRecycleBin)
                    {
                        if (existingEmpty == null)
                        {
                            var emptyItem = new MenuFlyoutItem
                            {
                                Text = "ごみ箱を空にする",
                                Icon = new FontIcon { Glyph = "\uE74D" },
                                Tag = "RecycleBinEmpty"
                            };
                            emptyItem.Click += ContextMenuEmptyRecycleBin_Click;
                            flyout.Items.Insert(0, emptyItem);
                        }
                    }
                    else if (existingEmpty != null)
                    {
                        flyout.Items.Remove(existingEmpty);
                    }
                }

                UpdateViewMenuCheckStates();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[BackgroundContextMenu_Opening] Error: {ex}");
            }
        }

        private void NewItemFlyout_Opening(object? sender, object e)
        {
            if (sender is MenuFlyout flyout)
            {
                PopulateNewMenu(flyout.Items, isToolbarFlyout: true);
            }
        }

        private void PopulateNewMenu(IList<MenuFlyoutItemBase> targetList, bool isToolbarFlyout)
        {
            targetList.Clear();

            var folderItem = new MenuFlyoutItem
            {
                Text = "フォルダー (Ctrl+Shift+N)",
                Icon = new FontIcon { Glyph = "\uE8B7" }
            };
            folderItem.Click += ContextMenuNewFolder_Click;
            targetList.Add(folderItem);

            var textItem = new MenuFlyoutItem
            {
                Text = "テキスト ドキュメント"
            };
            textItem.Click += ContextMenuNewTextFile_Click;
            SetMenuItemExtensionIcon(textItem, ".txt", "\uE7C3");
            targetList.Add(textItem);

            var templates = ShellNewService.GetShellNewTemplates();
            var extraTemplates = templates.Where(t => !t.Extension.Equals(".txt", StringComparison.OrdinalIgnoreCase)).ToList();

            if (extraTemplates.Count > 0)
            {
                targetList.Add(new MenuFlyoutSeparator());

                foreach (var template in extraTemplates)
                {
                    var captured = template;
                    var item = new MenuFlyoutItem
                    {
                        Text = captured.DisplayName
                    };
                    item.Click += (s, args) => CreateNewFileFromTemplate(captured);
                    SetMenuItemExtensionIcon(item, captured.Extension, captured.Glyph);
                    targetList.Add(item);
                }
            }
        }

        private void SetMenuItemExtensionIcon(MenuFlyoutItem menuItem, string extension, string fallbackGlyph)
        {
            try
            {
                var imgSrc = IconThumbnailService.GetOrCreateExtensionImageSource(extension);
                if (imgSrc != null)
                {
                    menuItem.Icon = new ImageIcon { Source = imgSrc };
                    return;
                }

                menuItem.Icon = new FontIcon { Glyph = fallbackGlyph };
            }
            catch { }
        }

        #endregion
    }
}
