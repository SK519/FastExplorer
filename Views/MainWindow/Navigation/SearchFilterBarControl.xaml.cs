using System;
using FastExplorer.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace FastExplorer.Views.MainWindow.Navigation
{
    public sealed partial class SearchFilterBarControl : UserControl
    {
        private bool _isSyncing;
        private int _openFlyoutCount;
        private bool _hasFocus;

        public bool IsInteracting => _openFlyoutCount > 0 || _hasFocus;

        public void ResetInteractionState()
        {
            _openFlyoutCount = 0;
            _hasFocus = false;
        }

        public event Action? InteractionChanged;
        public event Action<bool>? IncludeSubfoldersChanged;
        public event Action<string>? KindFilterChanged;
        public event Action<string>? DateFilterChanged;
        public event Action<string>? SizeFilterChanged;
        public event Action<bool>? SearchContentChanged;
        public event Action<bool>? CaseSensitiveChanged;
        public event Action<bool>? ShowHiddenChanged;
        public event Action? StopSearchRequested;
        public event Action? CloseSearchRequested;

        public SearchFilterBarControl()
        {
            this.InitializeComponent();
            this.GotFocus += SearchFilterBarControl_GotFocus;
            this.LostFocus += SearchFilterBarControl_LostFocus;
        }

        private void SearchFilterBarControl_GotFocus(object sender, RoutedEventArgs e)
        {
            if (!_hasFocus)
            {
                _hasFocus = true;
                InteractionChanged?.Invoke();
            }
        }

        private void SearchFilterBarControl_LostFocus(object sender, RoutedEventArgs e)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (this.XamlRoot != null)
                {
                    var focused = FocusManager.GetFocusedElement(this.XamlRoot) as DependencyObject;
                    if (focused != null &&
                        (focused == this ||
                         Helpers.VisualTreeExtensions.FindParent<SearchFilterBarControl>(focused) == this ||
                         Helpers.VisualTreeExtensions.FindParent<FlyoutPresenter>(focused) != null ||
                         Helpers.VisualTreeExtensions.FindParent<MenuFlyoutPresenter>(focused) != null))
                    {
                        if (!_hasFocus)
                        {
                            _hasFocus = true;
                            InteractionChanged?.Invoke();
                        }
                        return;
                    }
                }
                if (_hasFocus)
                {
                    _hasFocus = false;
                    InteractionChanged?.Invoke();
                }
            });
        }

        private void FilterFlyout_Opening(object? sender, object e)
        {
            _openFlyoutCount++;
            InteractionChanged?.Invoke();
        }

        private void FilterFlyout_Closed(object? sender, object e)
        {
            _openFlyoutCount = Math.Max(0, _openFlyoutCount - 1);
            InteractionChanged?.Invoke();
        }

        public void SyncFromTab(NavigationTabItem tab)
        {
            _isSyncing = true;
            try
            {
                TxtScope.Text = tab.SearchIncludeSubfolders ? "すべてのサブフォルダー" : "現在のフォルダーのみ";
                TxtKind.Text = tab.SearchKindFilter switch
                {
                    "folder" => "種類: フォルダー",
                    "image" => "種類: 画像",
                    "video" => "種類: 動画",
                    "audio" => "種類: 音声",
                    "document" => "種類: ドキュメント",
                    "archive" => "種類: アーカイブ",
                    "executable" => "種類: アプリ",
                    _ => "種類: すべて"
                };
                TxtDate.Text = tab.SearchDateFilter switch
                {
                    "today" => "更新日: 今日",
                    "yesterday" => "更新日: 昨日",
                    "week" => "更新日: 今週",
                    "month" => "更新日: 今月",
                    "year" => "更新日: 今年",
                    _ => "更新日: すべて"
                };
                TxtSize.Text = tab.SearchSizeFilter switch
                {
                    "empty" => "サイズ: 空",
                    "tiny" => "サイズ: 極小",
                    "small" => "サイズ: 小",
                    "medium" => "サイズ: 中",
                    "large" => "サイズ: 大",
                    "huge" => "サイズ: 特大",
                    _ => "サイズ: すべて"
                };

                OptSearchContent.IsChecked = tab.SearchContentEnabled;
                OptCaseSensitive.IsChecked = tab.SearchCaseSensitive;
                OptShowHidden.IsChecked = ConfigService.Current.Ui.ShowHiddenFiles;
                BtnStopSearch.Visibility = tab.IsSearchingSubfolders ? Visibility.Visible : Visibility.Collapsed;
            }
            finally
            {
                _isSyncing = false;
            }
        }

        private void ScopeItem_Click(object sender, RoutedEventArgs e)
        {
            if (_isSyncing || sender is not MenuFlyoutItem item) return;
            bool includeSub = string.Equals(item.Tag as string, "subfolders", StringComparison.OrdinalIgnoreCase);
            IncludeSubfoldersChanged?.Invoke(includeSub);
        }

        private void KindItem_Click(object sender, RoutedEventArgs e)
        {
            if (_isSyncing || sender is not MenuFlyoutItem item) return;
            KindFilterChanged?.Invoke(item.Tag as string ?? string.Empty);
        }

        private void DateItem_Click(object sender, RoutedEventArgs e)
        {
            if (_isSyncing || sender is not MenuFlyoutItem item) return;
            DateFilterChanged?.Invoke(item.Tag as string ?? string.Empty);
        }

        private void SizeItem_Click(object sender, RoutedEventArgs e)
        {
            if (_isSyncing || sender is not MenuFlyoutItem item) return;
            SizeFilterChanged?.Invoke(item.Tag as string ?? string.Empty);
        }

        private void OptSearchContent_Click(object sender, RoutedEventArgs e)
        {
            if (_isSyncing) return;
            SearchContentChanged?.Invoke(OptSearchContent.IsChecked);
        }

        private void OptCaseSensitive_Click(object sender, RoutedEventArgs e)
        {
            if (_isSyncing) return;
            CaseSensitiveChanged?.Invoke(OptCaseSensitive.IsChecked);
        }

        private void OptShowHidden_Click(object sender, RoutedEventArgs e)
        {
            if (_isSyncing) return;
            ShowHiddenChanged?.Invoke(OptShowHidden.IsChecked);
        }

        private void BtnStopSearch_Click(object sender, RoutedEventArgs e)
        {
            StopSearchRequested?.Invoke();
        }

        private void BtnCloseSearch_Click(object sender, RoutedEventArgs e)
        {
            CloseSearchRequested?.Invoke();
        }
    }
}
