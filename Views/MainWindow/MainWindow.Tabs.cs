using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using FastExplorer.Core;
using FastExplorer.Helpers;
using FastExplorer.Models;
using FastExplorer.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer.DragDrop;

namespace FastExplorer
{
    public sealed partial class MainWindow
    {
        #region Tab Management

        public void CreateNewTab(string? initialPath = null, string? selectItemName = null)
        {
            string path = string.IsNullOrEmpty(initialPath)
                ? ConfigService.Current.Startup.DefaultPath
                : initialPath;

            var tab = new NavigationTabItem
            {
                DispatcherQueue = this.DispatcherQueue,
                PendingSelectedItemName = selectItemName
            };

            var tabViewItem = new TabViewItem
            {
                Header = tab.Header,
                IconSource = IconThumbnailService.GetIconSourceForNavigationPath(path)
            };

            AttachTab(tabViewItem, tab, bindUi: false);
            tab.NavigateTo(path);
        }

        private TabViewItem? _lastPressedTabViewItem;
        private const int MaxRecentlyClosedTabs = 50;
        private readonly LinkedList<string> _recentlyClosedTabs = new();

        public void RestoreRecentlyClosedTab()
        {
            if (_recentlyClosedTabs.Last != null)
            {
                string path = _recentlyClosedTabs.Last.Value;
                _recentlyClosedTabs.RemoveLast();
                if (!string.IsNullOrEmpty(path))
                {
                    CreateNewTab(path);
                }
            }
        }

        public void AttachTab(TabViewItem tabViewItem, NavigationTabItem? navTab = null, int insertIndex = -1, bool bindUi = true)
        {
            if (navTab == null && tabViewItem.DataContext is NavigationTabItem dataTab)
            {
                navTab = dataTab;
            }

            tabViewItem.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((s, e) =>
            {
                if (s is TabViewItem tvi)
                {
                    var ptr = e.GetCurrentPoint(tvi);
                    if (ptr.Properties.IsMiddleButtonPressed)
                    {
                        CloseTab(tvi);
                        e.Handled = true;
                        return;
                    }

                    _lastPressedTabViewItem = tvi;
                }
            }), true);

            AttachTabContextMenu(tabViewItem);

            if (navTab != null)
            {
                navTab.DispatcherQueue = this.DispatcherQueue;
                tabViewItem.DataContext = navTab;
                HookTabEvents(navTab, tabViewItem);

                if (insertIndex >= 0 && insertIndex < _tabs.Count)
                {
                    _tabs.Insert(insertIndex, navTab);
                }
                else
                {
                    _tabs.Add(navTab);
                }
            }
            else if (tabViewItem.Tag as string == "SettingsTab")
            {
                if (tabViewItem.DataContext == null)
                {
                    tabViewItem.DataContext = new Views.Settings.SettingsControl();
                }
            }

            if (insertIndex >= 0 && insertIndex < MainTabView.TabItems.Count)
            {
                MainTabView.TabItems.Insert(insertIndex, tabViewItem);
            }
            else
            {
                MainTabView.TabItems.Add(tabViewItem);
            }

            SyncTabsOrder();
            if (!bindUi)
            {
                _suppressSelectionChangedBind = true;
                try
                {
                    MainTabView.SelectedItem = tabViewItem;
                }
                finally
                {
                    _suppressSelectionChangedBind = false;
                }
                if (navTab != null)
                {
                    _lastActiveTab = navTab;
                    ExplorerContentGrid.Visibility = Microsoft.UI.Xaml.Visibility.Visible;
                    SettingsTabHostGrid.Visibility = Microsoft.UI.Xaml.Visibility.Collapsed;
                }
            }
            else
            {
                MainTabView.SelectedItem = tabViewItem;
                BindCurrentTabToUi();
            }
        }

        private static string NormalizeDirectoryKey(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return string.Empty;
            string trimmed = path.Trim().Replace('/', '\\').TrimEnd('\\');
            if (trimmed.Length == 2 && char.IsLetter(trimmed[0]) && trimmed[1] == ':')
            {
                return trimmed + "\\";
            }
            return trimmed;
        }

        public bool TryFocusAndSelectInOpenTab(string targetPath, string selectItemName)
        {
            string targetKey = NormalizeDirectoryKey(targetPath);
            if (string.IsNullOrEmpty(targetKey)) return false;

            foreach (var tabViewItem in MainTabView.TabItems.OfType<TabViewItem>())
            {
                if (tabViewItem.DataContext is not NavigationTabItem navTab) continue;
                if (!string.Equals(NormalizeDirectoryKey(navTab.CurrentPath), targetKey, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                MainTabView.SelectedItem = tabViewItem;
                BindCurrentTabToUi();

                if (!string.IsNullOrEmpty(selectItemName))
                {
                    var match = navTab.Items.FirstOrDefault(i =>
                        i.Name.Equals(selectItemName, StringComparison.OrdinalIgnoreCase) ||
                        (!string.IsNullOrEmpty(i.ShortcutPath) && Path.GetFileName(i.ShortcutPath).Equals(selectItemName, StringComparison.OrdinalIgnoreCase)));

                    if (match != null)
                    {
                        SelectSingleItem(match);
                        var list = ActiveListControl;
                        if (list != null)
                        {
                            list.UpdateLayout();
                            list.ScrollIntoView(match);
                        }
                        UpdateSelectionVisuals();
                        UpdatePreviewPane();
                    }
                    else
                    {
                        navTab.PendingSelectedItemName = selectItemName;
                        navTab.NavigateTo(navTab.CurrentPath, false);
                    }
                }
                return true;
            }
            return false;
        }

        private static void NotifyWatcherActiveFolders()
        {
            var paths = App.OpenWindows
                .SelectMany(w => w._tabs)
                .Select(t => t.CurrentPath)
                .Where(p => !string.IsNullOrWhiteSpace(p));
            SystemIntegrationService.SyncActiveFoldersToWatcher(paths);
        }

        private void SyncTabsOrder()
        {
            _tabs.Clear();
            foreach (var item in MainTabView.TabItems.OfType<TabViewItem>())
            {
                if (item.DataContext is NavigationTabItem navTab)
                {
                    _tabs.Add(navTab);
                }
            }
            NotifyWatcherActiveFolders();
        }

        private sealed class TabEventHandlers
        {
            public required PropertyChangedEventHandler PropertyChanged;
            public required Action<NavigationTabItem> Navigated;
            public required Action<NavigationTabItem> ViewModeChanged;
            public required Action<NavigationTabItem, string> ItemSelectionRequested;
            public required Action<NavigationTabItem> SearchStateChanged;
        }

        private readonly Dictionary<NavigationTabItem, TabEventHandlers> _tabEventHandlers = [];

        private void UnhookTabEvents(NavigationTabItem tab)
        {
            if (_tabEventHandlers.Remove(tab, out var handlers))
            {
                tab.PropertyChanged -= handlers.PropertyChanged;
                tab.Navigated -= handlers.Navigated;
                tab.ViewModeChanged -= handlers.ViewModeChanged;
                tab.ItemSelectionRequested -= handlers.ItemSelectionRequested;
                tab.SearchStateChanged -= handlers.SearchStateChanged;
            }
        }

        private void HookTabEvents(NavigationTabItem tab, TabViewItem tabViewItem)
        {
            UnhookTabEvents(tab);

            PropertyChangedEventHandler propHandler = (s, e) =>
            {
                if (e.PropertyName == nameof(NavigationTabItem.Header))
                {
                    tabViewItem.Header = tab.Header;
                    return;
                }
                if (s != CurrentTab) return;

                if (e.PropertyName == nameof(NavigationTabItem.StatusText))
                {
                    if (StatusBar != null) StatusBar.StatusText = tab.StatusText;
                }
                else if (e.PropertyName is nameof(NavigationTabItem.CanGoBack) or nameof(NavigationTabItem.CanGoForward) or nameof(NavigationTabItem.CanGoUp))
                {
                    AddressBar?.UpdateNavigationButtons(tab.CanGoBack, tab.CanGoForward, tab.CanGoUp);
                }
            };

            Action<NavigationTabItem> navigatedHandler = (navTab) =>
            {
                tabViewItem.IconSource = IconThumbnailService.GetIconSourceForNavigationPath(navTab.CurrentPath);
                NotifyWatcherActiveFolders();

                if (CurrentTab == navTab)
                {
                    AddressBar?.SwitchToBreadcrumbs();
                    AddressBar?.SetBreadcrumbs(navTab.Breadcrumbs);
                    AddressBar?.SetSearchFilterText(navTab.FilterText);
                    ApplyViewMode(navTab.ViewMode, navTab.ViewScale, saveConfig: false);
                    SyncSearchUiForTab(navTab);
                    UpdateToolbarState();
                    UpdateSelectionVisuals();
                    UpdatePreviewPane();
                }
            };

            Action<NavigationTabItem> viewModeHandler = (navTab) =>
            {
                if (CurrentTab == navTab)
                {
                    ApplyViewMode(navTab.ViewMode, navTab.ViewScale, saveConfig: false);
                }
            };

            Action<NavigationTabItem, string> selectionHandler = (navTab, selectName) =>
            {
                if (CurrentTab == navTab && !string.IsNullOrEmpty(selectName))
                {
                    this.DispatcherQueue.TryEnqueue(() =>
                    {
                        var targetItem = navTab.Items.FirstOrDefault(i => 
                            i.Name.Equals(selectName, StringComparison.OrdinalIgnoreCase) ||
                            (!string.IsNullOrEmpty(i.ShortcutPath) && Path.GetFileName(i.ShortcutPath).Equals(selectName, StringComparison.OrdinalIgnoreCase)))
                            ?? navTab.Items.FirstOrDefault(i =>
                                Path.GetFileNameWithoutExtension(i.Name).Equals(Path.GetFileNameWithoutExtension(selectName), StringComparison.OrdinalIgnoreCase) ||
                                (i.IsDrive && i.FullPath.StartsWith(selectName, StringComparison.OrdinalIgnoreCase)));
                        if (targetItem != null)
                        {
                            SelectSingleItem(targetItem);

                            var list = ActiveListControl;
                            if (list != null)
                            {
                                list.UpdateLayout();
                                list.ScrollIntoView(targetItem);
                                this.DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
                                {
                                    list.UpdateLayout();
                                    list.ScrollIntoView(targetItem);
                                });
                            }

                            UpdateSelectionVisuals();
                            UpdatePreviewPane();
                        }
                    });
                }
            };

            Action<NavigationTabItem> searchStateHandler = (navTab) =>
            {
                if (CurrentTab == navTab)
                {
                    this.DispatcherQueue.TryEnqueue(() =>
                    {
                        if (CurrentTab == navTab)
                        {
                            SyncSearchUiForTab(navTab);
                        }
                    });
                }
            };

            tab.PropertyChanged += propHandler;
            tab.Navigated += navigatedHandler;
            tab.ViewModeChanged += viewModeHandler;
            tab.ItemSelectionRequested += selectionHandler;
            tab.SearchStateChanged += searchStateHandler;

            _tabEventHandlers[tab] = new TabEventHandlers
            {
                PropertyChanged = propHandler,
                Navigated = navigatedHandler,
                ViewModeChanged = viewModeHandler,
                ItemSelectionRequested = selectionHandler,
                SearchStateChanged = searchStateHandler
            };
        }

        private void SyncSearchUiForTab(NavigationTabItem tab)
        {
            AddressBar?.SetSearchScopePlaceholder(tab.SearchScopeDisplayName);
            AddressBar?.SetSearchInProgress(tab.IsSearchingSubfolders);
            bool showBar = tab.IsSearchMode || _isSearchBoxFocused || (SearchFilterBar?.IsInteracting == true);
            if (showBar)
            {
                EnsureSearchFilterBarLoaded();
            }
            if (SearchFilterBar != null)
            {
                SearchFilterBar.SyncFromTab(tab);
                SearchFilterBar.Visibility = showBar
                    ? Microsoft.UI.Xaml.Visibility.Visible
                    : Microsoft.UI.Xaml.Visibility.Collapsed;
            }
            if (FileListHeader != null)
            {
                bool showFolderCol = tab.IsSearchMode && !RecycleBinService.IsRecycleBinPath(tab.CurrentPath);
                FileListHeader.UpdateHeaderForSearchMode(showFolderCol);
            }
            UpdateHomeViewVisibility();
        }

        public void DetachTab(TabViewItem tabViewItem, bool disposeModel = false)
        {
            if (tabViewItem.Tag as string == "SettingsTab")
            {
                SettingsTabHostGrid.Children.Clear();
            }

            int index = MainTabView.TabItems.IndexOf(tabViewItem);
            if (index >= 0)
            {
                MainTabView.TabItems.RemoveAt(index);
            }

            if (tabViewItem.DataContext is NavigationTabItem navTab)
            {
                if (ReferenceEquals(_lastActiveTab, navTab))
                {
                    _lastActiveTab = null;
                }
                UnhookTabEvents(navTab);
                _tabs.Remove(navTab);
                if (disposeModel)
                {
                    navTab.Dispose();
                    IconThumbnailService.Instance.TrimCache(300);
                }
            }

            SyncTabsOrder();

            if (MainTabView.TabItems.Count == 0)
            {
                RequestWindowClose();
                return;
            }

            if (MainTabView.SelectedItem == null && MainTabView.TabItems.Count > 0)
            {
                int newIndex = Math.Min(index, MainTabView.TabItems.Count - 1);
                MainTabView.SelectedIndex = Math.Max(0, newIndex);
            }

            BindCurrentTabToUi();
        }

        public void OpenSettingsTab(string? section = null)
        {
            try
            {
                foreach (var item in MainTabView.TabItems.OfType<TabViewItem>())
                {
                    if (item.Tag as string == "SettingsTab")
                    {
                        MainTabView.SelectedItem = item;
                        BindCurrentTabToUi();
                        if (item.DataContext is Views.Settings.SettingsControl sc)
                        {
                            sc.ReloadSettings();
                            if (!string.IsNullOrEmpty(section))
                            {
                                sc.NavigateToSection(section);
                            }
                        }
                        return;
                    }
                }

                var settingsControl = new Views.Settings.SettingsControl();
                if (!string.IsNullOrEmpty(section))
                {
                    settingsControl.NavigateToSection(section);
                }

                var settingsTabItem = new TabViewItem
                {
                    Header = "設定",
                    IconSource = new FontIconSource { Glyph = "\uE713" },
                    Tag = "SettingsTab",
                    DataContext = settingsControl
                };

                MainTabView.TabItems.Add(settingsTabItem);
                MainTabView.SelectedItem = settingsTabItem;
                BindCurrentTabToUi();
            }
            catch (Exception ex)
            {
                try
                {
                    string localFolder = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FastExplorer");
                    System.IO.Directory.CreateDirectory(localFolder);
                    string crashLog = System.IO.Path.Combine(localFolder, "crash.log");
                    System.IO.File.AppendAllText(crashLog, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] OpenSettingsTab Exception: {ex}\r\n\r\n");
                }
                catch { }
                System.Diagnostics.Debug.WriteLine($"[OpenSettingsTab] Exception: {ex}");
            }
        }

        private void CloseTab(TabViewItem tabViewItem)
        {
            if (tabViewItem.DataContext is NavigationTabItem navTab && !string.IsNullOrEmpty(navTab.CurrentPath))
            {
                while (_recentlyClosedTabs.Count >= MaxRecentlyClosedTabs)
                {
                    _recentlyClosedTabs.RemoveFirst();
                }
                _recentlyClosedTabs.AddLast(navTab.CurrentPath);
            }

            if (MainTabView.TabItems.Count <= 1)
            {
                RequestWindowClose();
                return;
            }

            DetachTab(tabViewItem, disposeModel: true);
        }

        private void MainTabView_AddTabButtonClick(TabView sender, object args)
        {
            CreateNewTab();
        }

        private void MainTabView_TabCloseRequested(TabView sender, TabViewTabCloseRequestedEventArgs args)
        {
            if (args.Item is TabViewItem tabItem)
            {
                CloseTab(tabItem);
            }
        }

        private bool _suppressSelectionChangedBind;

        private void MainTabView_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressSelectionChangedBind) return;
            BindCurrentTabToUi();
        }

        private NavigationTabItem? _lastActiveTab;

        private void BindCurrentTabToUi()
        {
            CancelActiveRenaming();
            if (MainTabView.SelectedItem is TabViewItem tabViewItem)
            {
                if (tabViewItem.Tag as string == "SettingsTab")
                {
                    if (_lastActiveTab != null)
                    {
                        _lastActiveTab.ReleaseOffscreenThumbnails();
                        _lastActiveTab = null;
                    }
                    ExplorerContentGrid.Visibility = Microsoft.UI.Xaml.Visibility.Collapsed;
                    SettingsTabHostGrid.Visibility = Microsoft.UI.Xaml.Visibility.Visible;
                    if (tabViewItem.DataContext is Microsoft.UI.Xaml.UIElement settingsElement)
                    {
                        if (!SettingsTabHostGrid.Children.Contains(settingsElement))
                        {
                            SettingsTabHostGrid.Children.Clear();
                            SettingsTabHostGrid.Children.Add(settingsElement);
                        }
                    }
                    try
                    {
                        if (tabViewItem.DataContext is Views.Settings.SettingsControl sc)
                        {
                            sc.ReloadSettings();
                        }
                    }
                    catch { }

                    AddressBar?.SwitchToBreadcrumbs();
                    AddressBar?.SetBreadcrumbs(new[] { new BreadcrumbItem { Label = "設定", FullPath = "FastExplorer://Settings", Glyph = "\uE713" } });
                    AddressBar?.SetSearchFilterText(string.Empty);
                    AddressBar?.SetSearchScopePlaceholder(string.Empty);
                    AddressBar?.SetSearchInProgress(false);
                    if (SearchFilterBar != null) SearchFilterBar.Visibility = Microsoft.UI.Xaml.Visibility.Collapsed;
                    if (StatusBar != null) StatusBar.StatusText = "設定";
                    AddressBar?.UpdateNavigationButtons(false, false, false);
                    return;
                }

                ExplorerContentGrid.Visibility = Microsoft.UI.Xaml.Visibility.Visible;
                SettingsTabHostGrid.Visibility = Microsoft.UI.Xaml.Visibility.Collapsed;

                if (tabViewItem.DataContext is NavigationTabItem tab)
                {
                    if (_lastActiveTab != null && !ReferenceEquals(_lastActiveTab, tab))
                    {
                        _lastActiveTab.ReleaseOffscreenThumbnails();
                    }
                    _lastActiveTab = tab;

                    // 非表示側コントロールの二重仮想化・レイアウト負荷と XAML クラッシュを防ぐため、
                    // ItemsSource の紐付けは ApplyViewMode 内で可視コントロールにのみ行う
                    AddressBar?.SwitchToBreadcrumbs();
                    AddressBar?.SetBreadcrumbs(tab.Breadcrumbs);
                    AddressBar?.SetSearchFilterText(tab.FilterText);
                    _appliedUiViewMode = null;
                    ApplyViewMode(tab.ViewMode, tab.ViewScale, saveConfig: false);
                    SyncSearchUiForTab(tab);
                    UpdateCutVisuals();
                    UpdateToolbarState();
                    UpdateSelectionVisuals();
                    UpdatePreviewPane();
                }
            }
        }

        private void UpdateToolbarState()
        {
            if (CurrentTab == null) return;
            AddressBar?.UpdateNavigationButtons(CurrentTab.CanGoBack, CurrentTab.CanGoForward, CurrentTab.CanGoUp);
            if (StatusBar != null) StatusBar.StatusText = CurrentTab.StatusText;
            UpdateActionToolbarButtons();
        }

        private MenuFlyout? _sharedTabContextMenu;
        private MenuFlyoutItem? _tabMenuCloseOthers;
        private MenuFlyoutItem? _tabMenuCloseRight;
        private MenuFlyoutItem? _tabMenuReopenClosed;
        private TabViewItem? _contextMenuTargetTab;

        private void EnsureSharedTabContextMenu()
        {
            if (_sharedTabContextMenu != null) return;

            var menu = new MenuFlyout();

            var menuNewTab = new MenuFlyoutItem { Text = "新しいタブ (Ctrl+T)", Icon = new FontIcon { Glyph = "\uE710" } };
            menuNewTab.Click += (s, e) => CreateNewTab();

            var menuDuplicate = new MenuFlyoutItem { Text = "タブを複製", Icon = new FontIcon { Glyph = "\uE8C8" } };
            menuDuplicate.Click += (s, e) =>
            {
                if (_contextMenuTargetTab?.DataContext is NavigationTabItem navTab)
                {
                    CreateNewTab(navTab.CurrentPath);
                }
            };

            _tabMenuCloseOthers = new MenuFlyoutItem { Text = "他のタブを閉じる", Icon = new FontIcon { Glyph = "\uE74D" } };
            _tabMenuCloseOthers.Click += (s, e) =>
            {
                if (_contextMenuTargetTab != null) CloseOtherTabs(_contextMenuTargetTab);
            };

            _tabMenuCloseRight = new MenuFlyoutItem { Text = "右側のタブを閉じる", Icon = new FontIcon { Glyph = "\uE74D" } };
            _tabMenuCloseRight.Click += (s, e) =>
            {
                if (_contextMenuTargetTab != null) CloseTabsToTheRight(_contextMenuTargetTab);
            };

            _tabMenuReopenClosed = new MenuFlyoutItem { Text = "閉じたタブを再度開く (Ctrl+Shift+T)", Icon = new FontIcon { Glyph = "\uE777" } };
            _tabMenuReopenClosed.Click += (s, e) => RestoreRecentlyClosedTab();

            var menuCopyPath = new MenuFlyoutItem { Text = "パスのコピー", Icon = new FontIcon { Glyph = "\uE8C8" } };
            menuCopyPath.Click += (s, e) =>
            {
                if (_contextMenuTargetTab?.DataContext is NavigationTabItem navTab && !string.IsNullOrEmpty(navTab.CurrentPath))
                {
                    var package = new Windows.ApplicationModel.DataTransfer.DataPackage();
                    package.SetText(navTab.CurrentPath);
                    Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(package);
                }
            };

            var menuClose = new MenuFlyoutItem { Text = "タブを閉じる (Ctrl+W)", Icon = new FontIcon { Glyph = "\uE711" } };
            menuClose.Click += (s, e) =>
            {
                if (_contextMenuTargetTab != null) CloseTab(_contextMenuTargetTab);
            };

            menu.Items.Add(menuNewTab);
            menu.Items.Add(menuDuplicate);
            menu.Items.Add(new MenuFlyoutSeparator());
            menu.Items.Add(_tabMenuCloseOthers);
            menu.Items.Add(_tabMenuCloseRight);
            menu.Items.Add(_tabMenuReopenClosed);
            menu.Items.Add(new MenuFlyoutSeparator());
            menu.Items.Add(menuCopyPath);
            menu.Items.Add(new MenuFlyoutSeparator());
            menu.Items.Add(menuClose);

            menu.Opening += (s, e) =>
            {
                int idx = _contextMenuTargetTab != null ? MainTabView.TabItems.IndexOf(_contextMenuTargetTab) : -1;
                if (_tabMenuCloseOthers != null) _tabMenuCloseOthers.IsEnabled = MainTabView.TabItems.Count > 1;
                if (_tabMenuCloseRight != null) _tabMenuCloseRight.IsEnabled = idx >= 0 && idx < MainTabView.TabItems.Count - 1;
                if (_tabMenuReopenClosed != null) _tabMenuReopenClosed.IsEnabled = _recentlyClosedTabs.Count > 0;
            };

            _sharedTabContextMenu = menu;
        }

        private void AttachTabContextMenu(TabViewItem tabViewItem)
        {
            tabViewItem.ContextRequested += (s, e) =>
            {
                if (s is not TabViewItem tvi) return;
                EnsureSharedTabContextMenu();
                _contextMenuTargetTab = tvi;
                e.Handled = true;
                if (e.TryGetPosition(tvi, out var pt))
                {
                    _sharedTabContextMenu!.ShowAt(tvi, new Microsoft.UI.Xaml.Controls.Primitives.FlyoutShowOptions { Position = pt });
                }
                else
                {
                    _sharedTabContextMenu!.ShowAt(tvi);
                }
            };
        }

        private void CloseOtherTabs(TabViewItem keepTab)
        {
            var tabsToClose = MainTabView.TabItems.OfType<TabViewItem>().Where(t => t != keepTab).ToList();
            foreach (var t in tabsToClose)
            {
                DetachTab(t, disposeModel: true);
            }
            MainTabView.SelectedItem = keepTab;
            BindCurrentTabToUi();
        }

        private void CloseTabsToTheRight(TabViewItem tabViewItem)
        {
            int idx = MainTabView.TabItems.IndexOf(tabViewItem);
            if (idx < 0) return;

            var tabsToClose = MainTabView.TabItems.OfType<TabViewItem>().Skip(idx + 1).ToList();
            foreach (var t in tabsToClose)
            {
                DetachTab(t, disposeModel: true);
            }
            MainTabView.SelectedItem = tabViewItem;
            BindCurrentTabToUi();
        }

        #endregion
    }
}
