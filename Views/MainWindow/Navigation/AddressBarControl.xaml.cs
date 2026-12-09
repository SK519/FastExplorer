using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Linq;
using FastExplorer.Models;
using FastExplorer.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace FastExplorer.Views.MainWindow.Navigation
{
    public sealed partial class AddressBarControl : UserControl
    {
        public static long LastAddressCommittedTimestamp { get; set; }

        private readonly ObservableCollection<TypedPathSuggestionItem> _suggestions = [];
        private readonly ObservableCollection<string> _searchHistorySuggestions = [];
        private TypedPathSuggestionItem? _selectedSuggestion;
        private bool _isNavigatingWithArrows;
        private bool _suppressSearchTextChanged;
        private bool _isDeletingSearchHistory;

        public event RoutedEventHandler? BackRequested;
        public event RoutedEventHandler? ForwardRequested;
        public event RoutedEventHandler? UpRequested;
        public event RoutedEventHandler? RefreshRequested;
        public event RoutedEventHandler? SettingsRequested;
        public event Action<string>? SearchFilterChanged;
        public event Action<string>? SearchSubmitted;
        public event Action? SearchFilterEscaped;
        public event Action? SearchStopRequested;
        public event Action<bool>? SearchBoxFocusChanged;
        public event Action? AddressInputRequested;
        public event Action<string>? AddressNavigateRequested;
        public event Action<BreadcrumbItem>? BreadcrumbItemClicked;
        public event Action<BreadcrumbItem>? BreadcrumbItemMiddleClicked;
        public event Action<Button, BreadcrumbItem>? BreadcrumbArrowClicked;
        public event DragEventHandler? BreadcrumbDragOver;
        public event DragEventHandler? BreadcrumbDrop;

        private bool _isDownloadingUpdate;

        public AddressBarControl()
        {
            this.InitializeComponent();
            AddressSuggestBox.ItemsSource = _suggestions;
            SearchFilterBox.ItemsSource = _searchHistorySuggestions;

            this.Loaded += (s, e) =>
            {
                ApplyUpdateInfo(FastExplorer.Services.Update.UpdateService.LastUpdateInfo);
                FastExplorer.Services.Update.UpdateService.UpdateStatusChanged += OnUpdateStatusChanged;
            };

            this.Unloaded += (s, e) =>
            {
                FastExplorer.Services.Update.UpdateService.UpdateStatusChanged -= OnUpdateStatusChanged;
            };
        }

        private void OnUpdateStatusChanged(FastExplorer.Services.Update.UpdateInfo info)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                ApplyUpdateInfo(info);
            });
        }

        public void ApplyUpdateInfo(FastExplorer.Services.Update.UpdateInfo? info)
        {
            if (UpdateAvailableButton == null) return;

            if (info != null && info.IsUpdateAvailable)
            {
                UpdateAvailableButton.Visibility = Visibility.Visible;
                if (!string.IsNullOrEmpty(FastExplorer.Services.Update.UpdateService.DownloadedInstallerPath) &&
                    System.IO.File.Exists(FastExplorer.Services.Update.UpdateService.DownloadedInstallerPath))
                {
                    UpdateAvailableButton.IsEnabled = true;
                    if (UpdateAvailableIcon != null) UpdateAvailableIcon.Glyph = "\uE777";
                    if (UpdateAvailableText != null) UpdateAvailableText.Text = "今すぐインストール";
                    ToolTipService.SetToolTip(UpdateAvailableButton, "アップデート準備完了。クリックしてインストールし再起動");
                }
                else if (!_isDownloadingUpdate)
                {
                    UpdateAvailableButton.IsEnabled = true;
                    if (UpdateAvailableIcon != null) UpdateAvailableIcon.Glyph = "\uE895";
                    if (UpdateAvailableText != null) UpdateAvailableText.Text = $"更新 (v{info.LatestVersion})";
                    ToolTipService.SetToolTip(UpdateAvailableButton, $"FastExplorer v{info.LatestVersion} (クリックしてダウンロード)");
                }
            }
            else
            {
                UpdateAvailableButton.Visibility = Visibility.Collapsed;
            }
        }

        public void UpdateNavigationButtons(bool canGoBack, bool canGoForward, bool canGoUp)
        {
            BackButton.IsEnabled = canGoBack;
            ForwardButton.IsEnabled = canGoForward;
            UpButton.IsEnabled = canGoUp;
        }

        public void SetBreadcrumbs(IEnumerable<BreadcrumbItem> items)
        {
            BreadcrumbItemsControl.ItemsSource = items;
        }

        public void SetSearchFilterText(string text)
        {
            string target = text ?? string.Empty;
            if (string.Equals(SearchFilterBox.Text, target, StringComparison.Ordinal)) return;
            _suppressSearchTextChanged = true;
            try
            {
                SearchFilterBox.Text = target;
            }
            finally
            {
                _suppressSearchTextChanged = false;
            }
        }

        public void SetSearchScopePlaceholder(string scopeName)
        {
            if (SearchFilterBox == null) return;
            SearchFilterBox.PlaceholderText = string.IsNullOrWhiteSpace(scopeName)
                ? "検索 (Ctrl+F)..."
                : $"{scopeName} の検索 (Ctrl+F)...";
        }

        public void SetSearchInProgress(bool isSearching)
        {
            if (SearchProgressRing != null)
            {
                SearchProgressRing.IsActive = isSearching;
            }
            if (SearchStatusPanel != null)
            {
                SearchStatusPanel.Visibility = isSearching ? Visibility.Visible : Visibility.Collapsed;
            }
        }

        public string GetSearchFilterText() => SearchFilterBox.Text;

        public void FocusSearchBox()
        {
            SearchFilterBox.Focus(FocusState.Programmatic);
            DispatcherQueue.TryEnqueue(() =>
            {
                var tb = Helpers.VisualTreeExtensions.FindDescendant<TextBox>(SearchFilterBox);
                tb?.SelectAll();
            });
        }

        public void SwitchToAddressInput(string currentPath)
        {
            _selectedSuggestion = null;
            _isNavigatingWithArrows = false;
            BreadcrumbContainer.Visibility = Visibility.Collapsed;
            HistoryDropDownButton.Visibility = Visibility.Collapsed;
            AddressSuggestBox.Visibility = Visibility.Visible;
            AddressSuggestBox.Text = currentPath;
            UpdateSuggestions(string.Empty);
            AddressSuggestBox.Focus(FocusState.Programmatic);

            DispatcherQueue.TryEnqueue(() =>
            {
                var textBox = Helpers.VisualTreeExtensions.FindDescendant<TextBox>(AddressSuggestBox);
                textBox?.SelectAll();
                AddressSuggestBox.IsSuggestionListOpen = true;
            });
        }

        public void SwitchToBreadcrumbs()
        {
            _selectedSuggestion = null;
            _isNavigatingWithArrows = false;
            AddressSuggestBox.Visibility = Visibility.Collapsed;
            BreadcrumbContainer.Visibility = Visibility.Visible;
            HistoryDropDownButton.Visibility = Visibility.Visible;
        }

        private void BackButton_Click(object sender, RoutedEventArgs e) => BackRequested?.Invoke(sender, e);
        private void ForwardButton_Click(object sender, RoutedEventArgs e) => ForwardRequested?.Invoke(sender, e);
        private void UpButton_Click(object sender, RoutedEventArgs e) => UpRequested?.Invoke(sender, e);
        private void RefreshButton_Click(object sender, RoutedEventArgs e) => RefreshRequested?.Invoke(sender, e);
        private void SettingsButton_Click(object sender, RoutedEventArgs e) => SettingsRequested?.Invoke(sender, e);

        private async void UpdateAvailableButton_Click(object sender, RoutedEventArgs e)
        {
            // 1. すでにダウンロード済みの場合は即座にインストール実行
            if (!string.IsNullOrEmpty(FastExplorer.Services.Update.UpdateService.DownloadedInstallerPath) &&
                System.IO.File.Exists(FastExplorer.Services.Update.UpdateService.DownloadedInstallerPath))
            {
                FastExplorer.Services.Update.UpdateService.LaunchInstallerAndExit();
                return;
            }

            var info = FastExplorer.Services.Update.UpdateService.LastUpdateInfo;
            string? downloadUrl = info?.DownloadUrl;
            if (string.IsNullOrEmpty(downloadUrl) && info != null && !string.IsNullOrEmpty(info.TagName))
            {
                downloadUrl = $"https://github.com/SK519/FastExplorer/releases/download/{info.TagName}/FastExplorer_Setup.exe";
            }

            if (string.IsNullOrEmpty(downloadUrl))
            {
                try
                {
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("https://github.com/SK519/FastExplorer/releases/latest") { UseShellExecute = true });
                }
                catch { }
                SettingsRequested?.Invoke(sender, e);
                return;
            }

            if (_isDownloadingUpdate) return;
            _isDownloadingUpdate = true;
            UpdateAvailableButton.IsEnabled = false;
            if (UpdateAvailableText != null) UpdateAvailableText.Text = "ダウンロード中...";
            ToolTipService.SetToolTip(UpdateAvailableButton, "ダウンロード中...");

            var service = new FastExplorer.Services.Update.UpdateService();
            var path = await service.DownloadUpdateAsync(downloadUrl, progress =>
            {
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (UpdateAvailableText != null) UpdateAvailableText.Text = $"ダウンロード中 {(int)progress}%";
                    ToolTipService.SetToolTip(UpdateAvailableButton, $"ダウンロード中 {(int)progress}%");
                });
            });

            _isDownloadingUpdate = false;
            UpdateAvailableButton.IsEnabled = true;

            if (!string.IsNullOrEmpty(path) && System.IO.File.Exists(path))
            {
                if (UpdateAvailableIcon != null) UpdateAvailableIcon.Glyph = "\uE777";
                if (UpdateAvailableText != null) UpdateAvailableText.Text = "今すぐインストール";
                ToolTipService.SetToolTip(UpdateAvailableButton, "ダウンロード完了。クリックしてインストールし再起動");
            }
            else
            {
                if (UpdateAvailableIcon != null) UpdateAvailableIcon.Glyph = "\uE895";
                if (UpdateAvailableText != null) UpdateAvailableText.Text = info != null ? $"再試行 (v{info.LatestVersion})" : "更新";
                ToolTipService.SetToolTip(UpdateAvailableButton, "ダウンロードに失敗しました。クリックして再試行");
            }
        }

        private void SearchFilterBox_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
        {
            if (_suppressSearchTextChanged) return;

            if (args.Reason == AutoSuggestionBoxTextChangeReason.UserInput)
            {
                UpdateSearchHistorySuggestions(sender.Text);
                SearchFilterChanged?.Invoke(sender.Text);
            }
            else if (args.Reason == AutoSuggestionBoxTextChangeReason.ProgrammaticChange && string.IsNullOrEmpty(sender.Text))
            {
                // クリアボタン (X) 押下時もフィルタ解除
                SearchFilterChanged?.Invoke(string.Empty);
            }
        }

        private void SearchFilterBox_QuerySubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
        {
            LastAddressCommittedTimestamp = Stopwatch.GetTimestamp();
            if (_isDeletingSearchHistory) return;

            string query = (args.ChosenSuggestion as string) ?? args.QueryText ?? sender.Text ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(query))
            {
                SearchHistoryService.AddQuery(query);
            }
            SearchSubmitted?.Invoke(query);
        }

        private void SearchFilterBox_SuggestionChosen(AutoSuggestBox sender, AutoSuggestBoxSuggestionChosenEventArgs args)
        {
            if (_isDeletingSearchHistory) return;
            if (args.SelectedItem is string chosen)
            {
                SetSearchFilterText(chosen);
                SearchFilterChanged?.Invoke(chosen);
            }
        }

        private void SearchFilterBox_GotFocus(object sender, RoutedEventArgs e)
        {
            UpdateSearchHistorySuggestions(SearchFilterBox.Text);
            if (_searchHistorySuggestions.Count > 0 && string.IsNullOrEmpty(SearchFilterBox.Text))
            {
                SearchFilterBox.IsSuggestionListOpen = true;
            }
            SearchBoxFocusChanged?.Invoke(true);
        }

        private void SearchFilterBox_LostFocus(object sender, RoutedEventArgs e)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (_isDeletingSearchHistory) return;

                if (this.XamlRoot != null)
                {
                    var focused = FocusManager.GetFocusedElement(this.XamlRoot) as DependencyObject;
                    if (focused != null &&
                        (focused == SearchFilterBox ||
                         Helpers.VisualTreeExtensions.FindParent<AutoSuggestBox>(focused) == SearchFilterBox ||
                         Helpers.VisualTreeExtensions.FindParent<FlyoutPresenter>(focused) != null ||
                         Helpers.VisualTreeExtensions.FindParent<MenuFlyoutPresenter>(focused) != null ||
                         Helpers.VisualTreeExtensions.FindParent<SearchFilterBarControl>(focused) != null))
                    {
                        return;
                    }
                }
                SearchBoxFocusChanged?.Invoke(false);
            });
        }

        private void SearchStopButton_Click(object sender, RoutedEventArgs e)
        {
            SearchStopRequested?.Invoke();
        }

        private void UpdateSearchHistorySuggestions(string? query)
        {
            var history = SearchHistoryService.GetHistory();
            _searchHistorySuggestions.Clear();
            if (history == null || history.Count == 0) return;

            string q = (query ?? string.Empty).Trim();
            foreach (var entry in history)
            {
                if (string.IsNullOrEmpty(q) || entry.Contains(q, StringComparison.OrdinalIgnoreCase))
                {
                    _searchHistorySuggestions.Add(entry);
                }
            }
        }

        private void DeleteSearchHistory_PointerPressed(object sender, PointerRoutedEventArgs e)
        {
            e.Handled = true;
            ExecuteDeleteSearchHistory(sender);
        }

        private void DeleteSearchHistory_Click(object sender, RoutedEventArgs e)
        {
            ExecuteDeleteSearchHistory(sender);
        }

        private void ExecuteDeleteSearchHistory(object sender)
        {
            if (sender is Button btn && btn.Tag is string query)
            {
                _isDeletingSearchHistory = true;
                try
                {
                    SearchHistoryService.RemoveQuery(query);
                    _searchHistorySuggestions.Remove(query);
                    SearchFilterBox.IsSuggestionListOpen = _searchHistorySuggestions.Count > 0;
                }
                finally
                {
                    DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
                    {
                        _isDeletingSearchHistory = false;
                    });
                }
            }
        }

        private void SearchFilterBox_KeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (e.Key == Windows.System.VirtualKey.Escape)
            {
                SetSearchFilterText(string.Empty);
                SearchFilterBox.IsSuggestionListOpen = false;
                SearchFilterEscaped?.Invoke();
                e.Handled = true;
            }
            else if (e.Key == Windows.System.VirtualKey.Enter)
            {
                LastAddressCommittedTimestamp = Stopwatch.GetTimestamp();
            }
        }

        private void BreadcrumbContainer_PointerPressed(object sender, PointerRoutedEventArgs e)
        {
            if (e.OriginalSource is DependencyObject dep)
            {
                if (Helpers.VisualTreeExtensions.FindParent<HyperlinkButton>(dep) != null ||
                    Helpers.VisualTreeExtensions.FindParent<Button>(dep) != null)
                {
                    return;
                }
            }
            if (AddressInputRequested != null)
            {
                AddressInputRequested.Invoke();
            }
            else
            {
                SwitchToAddressInput(AddressSuggestBox.Text);
            }
        }

        private void UpdateSuggestions(string? query)
        {
            var history = TypedPathsService.GetHistory();
            _suggestions.Clear();

            if (history != null && history.Count > 0)
            {
                if (string.IsNullOrWhiteSpace(query))
                {
                    foreach (var path in history)
                    {
                        _suggestions.Add(new TypedPathSuggestionItem(path));
                    }
                }
                else
                {
                    string q = query.Trim();
                    foreach (var path in history)
                    {
                        if (path.Contains(q, StringComparison.OrdinalIgnoreCase))
                        {
                            _suggestions.Add(new TypedPathSuggestionItem(path));
                        }
                    }
                }
            }

            if (_suggestions.Count > 0)
            {
                AddressSuggestBox.IsSuggestionListOpen = true;
            }
        }

        private void AddressSuggestBox_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
        {
            if (_isNavigatingWithArrows) return;

            if (args.Reason == AutoSuggestionBoxTextChangeReason.UserInput)
            {
                _selectedSuggestion = null;
                UpdateSuggestions(sender.Text);
                sender.IsSuggestionListOpen = true;
            }
        }

        private void AddressSuggestBox_SuggestionChosen(AutoSuggestBox sender, AutoSuggestBoxSuggestionChosenEventArgs args)
        {
            if (_isDeletingSuggestion) return;
            _selectedSuggestion = args.SelectedItem as TypedPathSuggestionItem;
        }

        private void AddressSuggestBox_QuerySubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
        {
            LastAddressCommittedTimestamp = Stopwatch.GetTimestamp();
            if (_isDeletingSuggestion) return;
            var chosenItem = (args.ChosenSuggestion as TypedPathSuggestionItem) ?? _selectedSuggestion;
            _selectedSuggestion = null;
            _isNavigatingWithArrows = false;
            string path = chosenItem?.Path ?? args.QueryText?.Trim() ?? string.Empty;
            SwitchToBreadcrumbs();
            if (!string.IsNullOrEmpty(path))
            {
                if (RecycleBinService.IsRecycleBinPath(path))
                {
                    path = RecycleBinService.RecycleBinUri;
                }
                AddressNavigateRequested?.Invoke(path);
            }
        }

        private void AddressSuggestBox_KeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (e.Key == VirtualKey.Escape)
            {
                _selectedSuggestion = null;
                _isNavigatingWithArrows = false;
                SwitchToBreadcrumbs();
                e.Handled = true;
            }
            else if (e.Key == VirtualKey.Enter)
            {
                LastAddressCommittedTimestamp = Stopwatch.GetTimestamp();
                e.Handled = true;
            }
            else if (e.Key == VirtualKey.Down || e.Key == VirtualKey.Up)
            {
                _isNavigatingWithArrows = true;
                if (e.Key == VirtualKey.Down && !AddressSuggestBox.IsSuggestionListOpen)
                {
                    AddressSuggestBox.IsSuggestionListOpen = true;
                }
            }
        }

        private void AddressSuggestBox_KeyUp(object sender, KeyRoutedEventArgs e)
        {
            if (e.Key == VirtualKey.Down || e.Key == VirtualKey.Up)
            {
                _isNavigatingWithArrows = false;
            }
        }

        private void AddressSuggestBox_GotFocus(object sender, RoutedEventArgs e)
        {
            UpdateSuggestions(string.Empty);
            DispatcherQueue.TryEnqueue(() =>
            {
                AddressSuggestBox.IsSuggestionListOpen = true;
            });
        }

        private bool _isDeletingSuggestion;

        private void AddressSuggestBox_LostFocus(object sender, RoutedEventArgs e)
        {
            _isNavigatingWithArrows = false;
            if (_isDeletingSuggestion) return;

            DispatcherQueue.TryEnqueue(() =>
            {
                if (_isDeletingSuggestion) return;

                var focused = FocusManager.GetFocusedElement(this.XamlRoot);
                if (focused is DependencyObject dep)
                {
                    if (Helpers.VisualTreeExtensions.FindParent<AutoSuggestBox>(dep) != null ||
                        Helpers.VisualTreeExtensions.FindParent<FlyoutPresenter>(dep) != null ||
                        Helpers.VisualTreeExtensions.FindParent<MenuFlyoutPresenter>(dep) != null ||
                        Helpers.VisualTreeExtensions.FindParent<ListViewItem>(dep) != null)
                    {
                        return;
                    }
                }
                _selectedSuggestion = null;
                SwitchToBreadcrumbs();
            });
        }

        private void DeleteSuggestion_PointerPressed(object sender, PointerRoutedEventArgs e)
        {
            e.Handled = true;
            ExecuteDeleteSuggestion(sender);
        }

        private void DeleteSuggestion_Click(object sender, RoutedEventArgs e)
        {
            ExecuteDeleteSuggestion(sender);
        }

        private void ExecuteDeleteSuggestion(object sender)
        {
            if (sender is Button btn && btn.DataContext is TypedPathSuggestionItem item)
            {
                _isDeletingSuggestion = true;
                if (_selectedSuggestion == item)
                {
                    _selectedSuggestion = null;
                }
                try
                {
                    TypedPathsService.RemovePath(item.Path);

                    var target = _suggestions.FirstOrDefault(s => s.Path.Equals(item.Path, StringComparison.OrdinalIgnoreCase));
                    if (target != null)
                    {
                        _suggestions.Remove(target);
                    }

                    if (_suggestions.Count > 0)
                    {
                        AddressSuggestBox.IsSuggestionListOpen = true;
                    }
                    else
                    {
                        AddressSuggestBox.IsSuggestionListOpen = false;
                    }
                }
                finally
                {
                    DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
                    {
                        if (_suggestions.Count > 0)
                        {
                            AddressSuggestBox.IsSuggestionListOpen = true;
                        }
                        _isDeletingSuggestion = false;
                    });
                }
            }
        }

        private void HistoryDropDownButton_Click(object sender, RoutedEventArgs e)
        {
            ShowHistoryFlyout();
        }

        public void ShowHistoryFlyout()
        {
            var history = TypedPathsService.GetHistory();
            var flyout = new MenuFlyout();

            if (history == null || history.Count == 0)
            {
                flyout.Items.Add(new MenuFlyoutItem
                {
                    Text = "(入力履歴はありません)",
                    IsEnabled = false
                });
            }
            else
            {
                foreach (var path in history)
                {
                    var item = new MenuFlyoutItem
                    {
                        Text = path,
                        Icon = new FontIcon { Glyph = "\uE8B7" }
                    };
                    string targetPath = path;
                    item.Click += (s, args) =>
                    {
                        SwitchToBreadcrumbs();
                        AddressNavigateRequested?.Invoke(targetPath);
                    };
                    flyout.Items.Add(item);
                }

                flyout.Items.Add(new MenuFlyoutSeparator());

                var clearItem = new MenuFlyoutItem
                {
                    Text = "履歴をクリア",
                    Icon = new FontIcon { Glyph = "\uE74D" }
                };
                clearItem.Click += (s, args) =>
                {
                    TypedPathsService.Clear();
                };
                flyout.Items.Add(clearItem);
            }

            flyout.ShowAt(HistoryDropDownButton);
        }

        private void BreadcrumbFolder_Click(object sender, RoutedEventArgs e)
        {
            if (sender is HyperlinkButton btn && btn.DataContext is BreadcrumbItem item)
            {
                BreadcrumbItemClicked?.Invoke(item);
            }
        }

        private void BreadcrumbFolder_PointerPressed(object sender, PointerRoutedEventArgs e)
        {
            var prop = e.GetCurrentPoint(sender as UIElement).Properties;
            if (prop.IsMiddleButtonPressed)
            {
                if (sender is HyperlinkButton btn && btn.DataContext is BreadcrumbItem item)
                {
                    BreadcrumbItemMiddleClicked?.Invoke(item);
                    e.Handled = true;
                }
            }
        }

        private void BreadcrumbArrow_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.DataContext is BreadcrumbItem item)
            {
                BreadcrumbArrowClicked?.Invoke(btn, item);
            }
        }

        private void Breadcrumb_DragOver(object sender, DragEventArgs e) => BreadcrumbDragOver?.Invoke(sender, e);
        private void Breadcrumb_Drop(object sender, DragEventArgs e) => BreadcrumbDrop?.Invoke(sender, e);
    }
}
