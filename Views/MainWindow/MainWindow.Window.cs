using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using FastExplorer.Core;
using FastExplorer.Helpers;
using FastExplorer.Services;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace FastExplorer
{
    public sealed partial class MainWindow
    {
        #region Window Setup & TitleBar

        private Windows.Foundation.Point _windowDragStartPos;
        private bool _isWindowDragPending;

        private void TitleBar_PointerPressed(object sender, PointerRoutedEventArgs e)
        {
            var prop = e.GetCurrentPoint(sender as UIElement).Properties;
            if (prop.IsLeftButtonPressed)
            {
                _isWindowDragPending = true;
                _windowDragStartPos = e.GetCurrentPoint(null).Position;
                if (sender is UIElement el)
                {
                    el.CapturePointer(e.Pointer);
                }
            }
        }

        private void TitleBar_PointerMoved(object sender, PointerRoutedEventArgs e)
        {
            if (!_isWindowDragPending) return;

            var prop = e.GetCurrentPoint(sender as UIElement).Properties;
            if (!prop.IsLeftButtonPressed)
            {
                _isWindowDragPending = false;
                if (sender is UIElement el)
                {
                    el.ReleasePointerCapture(e.Pointer);
                }
                return;
            }

            var currentPos = e.GetCurrentPoint(null).Position;
            double dx = currentPos.X - _windowDragStartPos.X;
            double dy = currentPos.Y - _windowDragStartPos.Y;

            // 4px 以上動かした場合のみウィンドウドラッグを開始 (単押しクリックでは絶対に追従しない)
            if (Math.Abs(dx) > 4 || Math.Abs(dy) > 4)
            {
                _isWindowDragPending = false;
                if (sender is UIElement el)
                {
                    try { el.ReleasePointerCapture(e.Pointer); } catch { }
                }
                Win32Interop.ReleaseCapture();

                // 最大化状態の場合は、まず元に戻して（Restore）マウス位置にウィンドウを移動してからドラッグ開始
                if (AppWindow.Presenter is OverlappedPresenter presenter && presenter.State == OverlappedPresenterState.Maximized)
                {
                    presenter.Restore();
                    if (Win32Interop.GetCursorPos(out var screenPt))
                    {
                        var size = AppWindow.Size;
                        int newX = Math.Max(0, screenPt.X - size.Width / 3);
                        int newY = Math.Max(0, screenPt.Y - 20);
                        AppWindow.Move(new Windows.Graphics.PointInt32(newX, newY));
                    }
                }

                Win32Interop.SendMessage(WindowHandle, Win32Interop.WM_SYSCOMMAND, (nuint)0xF012, 0);
            }
        }

        private void TitleBar_PointerReleased(object sender, PointerRoutedEventArgs e)
        {
            _isWindowDragPending = false;
            if (sender is UIElement el)
            {
                try { el.ReleasePointerCapture(e.Pointer); } catch { }
            }
        }

        private void TitleBar_PointerCanceled(object sender, PointerRoutedEventArgs e)
        {
            _isWindowDragPending = false;
            if (sender is UIElement el)
            {
                try { el.ReleasePointerCapture(e.Pointer); } catch { }
            }
        }

        private void TitleBar_PointerCaptureLost(object sender, PointerRoutedEventArgs e)
        {
            _isWindowDragPending = false;
        }

        private void TitleBar_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
        {
            try
            {
                if (AppWindow.Presenter is OverlappedPresenter presenter)
                {
                    if (presenter.State == OverlappedPresenterState.Maximized)
                    {
                        presenter.Restore();
                    }
                    else
                    {
                        presenter.Maximize();
                    }
                }
            }
            catch
            {
                // ignored
            }
        }

        private void SetupTitleBarTheme()
        {
            try
            {
                string theme = ConfigService.Current.Ui.Theme;
                bool isDark = theme switch
                {
                    "light" => false,
                    "dark" => true,
                    _ => Application.Current.RequestedTheme == ApplicationTheme.Dark
                };

                if (AppWindow.TitleBar != null)
                {
                    AppWindow.TitleBar.ExtendsContentIntoTitleBar = true;
                    AppWindow.TitleBar.ButtonBackgroundColor = Windows.UI.Color.FromArgb(0, 0, 0, 0);
                    AppWindow.TitleBar.ButtonInactiveBackgroundColor = Windows.UI.Color.FromArgb(0, 0, 0, 0);

                    if (isDark)
                    {
                        AppWindow.TitleBar.ButtonForegroundColor = Windows.UI.Color.FromArgb(255, 240, 240, 240);
                        AppWindow.TitleBar.ButtonHoverForegroundColor = Windows.UI.Color.FromArgb(255, 255, 255, 255);
                        AppWindow.TitleBar.ButtonHoverBackgroundColor = Windows.UI.Color.FromArgb(30, 255, 255, 255);
                        AppWindow.TitleBar.ButtonPressedBackgroundColor = Windows.UI.Color.FromArgb(50, 255, 255, 255);
                        AppWindow.TitleBar.ButtonInactiveForegroundColor = Windows.UI.Color.FromArgb(128, 240, 240, 240);
                    }
                    else
                    {
                        AppWindow.TitleBar.ButtonForegroundColor = Windows.UI.Color.FromArgb(255, 30, 30, 30);
                        AppWindow.TitleBar.ButtonHoverForegroundColor = Windows.UI.Color.FromArgb(255, 0, 0, 0);
                        AppWindow.TitleBar.ButtonHoverBackgroundColor = Windows.UI.Color.FromArgb(20, 0, 0, 0);
                        AppWindow.TitleBar.ButtonPressedBackgroundColor = Windows.UI.Color.FromArgb(35, 0, 0, 0);
                        AppWindow.TitleBar.ButtonInactiveForegroundColor = Windows.UI.Color.FromArgb(128, 30, 30, 30);
                    }

                    // OS の自動ドラッグ領域を明示的にクリアして、単押し追従バグを防ぐ
                    AppWindow.TitleBar.SetDragRectangles([]);
                }

                // DWM / Win32 ノンクライアント領域の初期白線（フレーム境界）を即座に再計算・除去
                nint hWnd = WindowHandle;
                if (hWnd != nint.Zero)
                {
                    Win32Interop.ApplyImmersiveDarkMode(hWnd, isDark);
                    Win32Interop.SetWindowPos(
                        hWnd,
                        nint.Zero,
                        0, 0, 0, 0,
                        Win32Interop.SWP_NOMOVE | Win32Interop.SWP_NOSIZE | Win32Interop.SWP_NOZORDER | Win32Interop.SWP_FRAMECHANGED);
                }
            }
            catch
            {
                // ignored
            }
        }

        private static string? _cachedIconPath;
        private static nint _cachedIconBig;
        private static nint _cachedIconSmall;

        private void SetupWindowIcon()
        {
            try
            {
                if (_cachedIconPath == null)
                {
                    string baseDir = AppContext.BaseDirectory;
                    string iconPath = System.IO.Path.Combine(baseDir, "icon.ico");
                    if (!System.IO.File.Exists(iconPath))
                    {
                        string parentIcon = System.IO.Path.GetFullPath(System.IO.Path.Combine(baseDir, "..", "icon.ico"));
                        iconPath = System.IO.File.Exists(parentIcon) ? parentIcon : System.IO.Path.GetFullPath("icon.ico");
                    }
                    _cachedIconPath = System.IO.File.Exists(iconPath) ? iconPath : string.Empty;

                    if (!string.IsNullOrEmpty(_cachedIconPath))
                    {
                        _cachedIconBig = Win32Interop.LoadImageW(nint.Zero, _cachedIconPath, Win32Interop.IMAGE_ICON, 32, 32, Win32Interop.LR_LOADFROMFILE);
                        _cachedIconSmall = Win32Interop.LoadImageW(nint.Zero, _cachedIconPath, Win32Interop.IMAGE_ICON, 16, 16, Win32Interop.LR_LOADFROMFILE);
                    }
                }

                if (!string.IsNullOrEmpty(_cachedIconPath))
                {
                    AppWindow.SetIcon(_cachedIconPath);

                    nint hWnd = WindowHandle;
                    if (hWnd != nint.Zero)
                    {
                        if (_cachedIconBig != nint.Zero)
                        {
                            Win32Interop.SendMessage(hWnd, Win32Interop.WM_SETICON, (nuint)Win32Interop.ICON_BIG, _cachedIconBig);
                        }
                        if (_cachedIconSmall != nint.Zero)
                        {
                            Win32Interop.SendMessage(hWnd, Win32Interop.WM_SETICON, (nuint)Win32Interop.ICON_SMALL, _cachedIconSmall);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[WindowIcon] Error setting icon: {ex.Message}");
            }
        }

        private void RestoreWindowState()
        {
            try
            {
                var winState = ConfigService.Current.WindowState;
                if (winState.Width > 300 && winState.Height > 200)
                {
                    AppWindow.Resize(new Windows.Graphics.SizeInt32(winState.Width, winState.Height));
                }

                if (winState.X.HasValue && winState.Y.HasValue)
                {
                    AppWindow.Move(new Windows.Graphics.PointInt32(winState.X.Value, winState.Y.Value));
                }

                if (AppWindow.Presenter is OverlappedPresenter presenter)
                {
                    if (winState.IsMaximized)
                    {
                        presenter.Maximize();
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[WindowState] Error restoring: {ex.Message}");
            }
        }

        private bool ShouldHideInsteadOfClose() =>
            _isPrimaryWindow &&
            !App.IsExiting &&
            !Debugger.IsAttached &&
            ConfigService.Current.Startup.ResidentOnBoot &&
            App.OpenWindows.Count <= 1;

        private bool _isHidePending;

        private void MainWindow_AppWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
        {
            if (_isPrimaryWindow)
            {
                SaveWindowState();
            }

            if (ShouldHideInsteadOfClose())
            {
                args.Cancel = true;
                if (!_isHidePending)
                {
                    _isHidePending = true;
                    this.DispatcherQueue.TryEnqueue(() =>
                    {
                        if (_isHidePending && ShouldHideInsteadOfClose())
                        {
                            HideToBackground();
                        }
                        else
                        {
                            _isHidePending = false;
                        }
                    });
                }
            }
        }

        public void RequestWindowClose()
        {
            if (ShouldHideInsteadOfClose())
            {
                SaveWindowState();
                HideToBackground();
                return;
            }
            this.Close();
        }

        public void HideToBackground()
        {
            _isHidePending = false;
            if (IsHiddenInBackground) return;
            IsHiddenInBackground = true;

            CancelActiveRenaming();
            ResetTabHoverTimer();

            _shellPrefetchCts?.Cancel();
            _shellPrefetchCts?.Dispose();
            _shellPrefetchCts = null;

            _shellMenuLoadCts?.Cancel();
            _shellMenuLoadCts?.Dispose();
            _shellMenuLoadCts = null;

            ClearShellPrefetchCache();
            PreviewPane?.ClearPreview();

            if (FileListView != null) FileListView.ItemsSource = null;
            if (FileGridView != null) FileGridView.ItemsSource = null;

            _suppressSelectionChangedBind = true;
            try
            {
                MainTabView.TabItems.Clear();
            }
            finally
            {
                _suppressSelectionChangedBind = false;
            }

            foreach (var navTab in _tabs.ToList())
            {
                UnhookTabEvents(navTab);
                navTab.Dispose();
            }
            _tabs.Clear();
            _lastActiveTab = null;
            _appliedUiViewMode = null;
            _appliedUiViewScale = null;
            SettingsTabHostGrid.Children.Clear();

            Win32Interop.ResetNonClientCaptionHover(WindowHandle);
            AppWindow.Hide();
            TrimWorkingMemory(aggressive: true);
        }

        public void RestoreFromBackground(string? initialPath = null, string? selectItemName = null)
        {
            _isHidePending = false;
            bool wasHidden = IsHiddenInBackground;
            IsHiddenInBackground = false;

            if (AppWindow.Presenter is OverlappedPresenter presenter &&
                presenter.State == OverlappedPresenterState.Minimized)
            {
                presenter.Restore();
            }

            _lastActivatedRefreshTimestamp = Stopwatch.GetTimestamp();

            if (!string.IsNullOrEmpty(initialPath))
            {
                if (string.IsNullOrEmpty(selectItemName) || !TryFocusAndSelectInOpenTab(initialPath, selectItemName))
                {
                    CreateNewTab(initialPath, selectItemName);
                }
            }
            else if (TabCount == 0)
            {
                CreateNewTab(ConfigService.Current.Startup.DefaultPath, null);
            }

            if (wasHidden && !string.IsNullOrWhiteSpace(ConfigService.Current.Ui.BackgroundImagePath))
            {
                ApplyWallpaper(preferSyncDiskCache: true);
            }

            AppWindow.Show();
            Activate();
            Win32Interop.ForceForegroundWindow(WindowHandle);

            if (wasHidden)
            {
                SetupChildWindowSubclasses();
                SetupTitleBarTheme();
                Win32Interop.ResetNonClientCaptionHover(WindowHandle);
                this.DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
                {
                    if (!IsHiddenInBackground)
                    {
                        Win32Interop.ResetNonClientCaptionHover(WindowHandle);
                    }
                });
                RefreshSidebar();
            }
        }

        private void AttachMinimizeMemoryTrim()
        {
            try
            {
                AppWindow.Changed += (s, e) =>
                {
                    if (e.DidPresenterChange &&
                        AppWindow.Presenter is OverlappedPresenter p &&
                        p.State == OverlappedPresenterState.Minimized)
                    {
                        TrimWorkingMemory(aggressive: true);
                    }
                };
            }
            catch { }
        }

        private static void TrimWorkingMemory(bool aggressive = false)
        {
            IconThumbnailService.Instance.TrimCache(aggressive ? 150 : 300);
            if (!aggressive) return;

            NativeArchiveInterop.ClearListingCache();
            System.Threading.Tasks.Task.Run(() =>
            {
                try
                {
                    System.Runtime.GCSettings.LargeObjectHeapCompactionMode = System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
                    GC.Collect(2, GCCollectionMode.Optimized, blocking: false);
                    using var proc = Process.GetCurrentProcess();
                    Win32Interop.SetProcessWorkingSetSize(proc.Handle, (nint)(-1), (nint)(-1));
                }
                catch { }
            });
        }

        private void SaveWindowState()
        {
            try
            {
                if (AppWindow.Presenter is OverlappedPresenter presenter)
                {
                    if (presenter.State == OverlappedPresenterState.Maximized)
                    {
                        ConfigService.Current.WindowState.IsMaximized = true;
                    }
                    else
                    {
                        ConfigService.Current.WindowState.IsMaximized = false;
                        var size = AppWindow.Size;
                        var pos = AppWindow.Position;
                        if (size.Width > 300 && size.Height > 200)
                        {
                            ConfigService.Current.WindowState.Width = size.Width;
                            ConfigService.Current.WindowState.Height = size.Height;
                            ConfigService.Current.WindowState.X = pos.X;
                            ConfigService.Current.WindowState.Y = pos.Y;
                        }
                    }
                    ConfigService.Save();
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[WindowState] Error saving: {ex.Message}");
            }
        }

        public async void ShowErrorDialog(string title, string message)
        {
            try
            {
                var dialog = new ContentDialog
                {
                    Title = title,
                    Content = message,
                    CloseButtonText = "OK",
                    XamlRoot = this.Content.XamlRoot
                };
                await dialog.ShowAsync();
            }
            catch
            {
                // ignored
            }
        }

        public nint WindowHandle => WinRT.Interop.WindowNative.GetWindowHandle(this);

        private void SettingsButton_Click(object sender, RoutedEventArgs e)
        {
            OpenSettingsTab();
        }

        private void SetupGlobalKeyboardAccelerators()
        {
            if (this.Content is UIElement root)
            {
                root.AddHandler(UIElement.KeyDownEvent, new KeyEventHandler(Root_KeyDown), true);
            }
        }

        private void Root_KeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (e.Key == Windows.System.VirtualKey.Escape)
            {
                CancelActiveRenaming();
            }

            var focusedElement = (this.Content?.XamlRoot != null)
                ? FocusManager.GetFocusedElement(this.Content.XamlRoot) as DependencyObject
                : null;

            // テキスト入力・サジェスト入力中、またはリネーム中の場合はグローバルキーハンドラを完全に抑止
            if (focusedElement is TextBox ||
                focusedElement is AutoSuggestBox ||
                focusedElement is PasswordBox ||
                focusedElement is ComboBox ||
                (focusedElement != null && Helpers.VisualTreeExtensions.FindParent<TextBox>(focusedElement) != null) ||
                (focusedElement != null && Helpers.VisualTreeExtensions.FindParent<AutoSuggestBox>(focusedElement) != null) ||
                CurrentTab?.Items?.Any(x => x.IsRenaming) == true ||
                _isRenameImeComposing)
            {
                return;
            }

            // Enter キーは WinUI 3 の ListViewBase が内部で消費して選択トグルしてしまうため、
            // Handled 判定より前に捕捉して選択されている項目を開く
            if (e.Key == Windows.System.VirtualKey.Enter)
            {
                // リネーム確定直後、アドレスバー確定直後、またはIME変換確定直後はファイル起動を完全に抑止
                if (CurrentTab?.Items?.Any(x => x.IsRenaming) == true ||
                    _isRenameImeComposing ||
                    Stopwatch.GetElapsedTime(_lastRenameCommittedTimestamp).TotalMilliseconds < 500 ||
                    Stopwatch.GetElapsedTime(FastExplorer.Views.MainWindow.Navigation.AddressBarControl.LastAddressCommittedTimestamp).TotalMilliseconds < 500 ||
                    Stopwatch.GetElapsedTime(_lastImeCompositionEndedTimestamp).TotalMilliseconds < 350)
                {
                    e.Handled = true;
                    return;
                }

                // 根本ガード: フォーカスがファイルリスト（ActiveListControl）またはその項目内にない場合はファイルを開かない
                bool isFocusInFileList = false;
                if (ActiveListControl != null && focusedElement != null)
                {
                    isFocusInFileList = (focusedElement == ActiveListControl) ||
                                        Helpers.VisualTreeExtensions.FindParent<ListViewBase>(focusedElement) == ActiveListControl;
                }

                if (!isFocusInFileList)
                {
                    // サイドバー、ツールバー、タブバー等の外部フォーカス時のEnterはファイル起動に貫通させない
                    return;
                }

                if (IsAltPressed())
                {
                    ContextMenuProperties_Click(this, e);
                }
                else
                {
                    OpenSelectedItems();
                }
                e.Handled = true;
                return;
            }

            if (e.Handled)
            {
                return;
            }

            FileListView_KeyDown(sender, e);
        }

        private Win32Interop.SUBCLASSPROC? _mainWindowSubclassProc;
        private Win32Interop.SUBCLASSPROC? _inputSiteSubclassProc;
        private readonly System.Collections.Generic.HashSet<nint> _subclassedChildHwnds = [];
        private TouchpadSwipeDetector? _touchpadSwipeDetector;

        private void SetupMainWindowSubclass()
        {
            if (WindowHandle == 0) return;
            if (_mainWindowSubclassProc == null)
            {
                _mainWindowSubclassProc = MainWindowWndProc;
                Win32Interop.SetWindowSubclass(WindowHandle, _mainWindowSubclassProc, 100, 0);

                SystemIntegrationService.WinEHotKeyPressed -= OnWinEHotKeyPressed;
                SystemIntegrationService.WinEHotKeyPressed += OnWinEHotKeyPressed;
            }

            if (_touchpadSwipeDetector == null)
            {
                _touchpadSwipeDetector = new TouchpadSwipeDetector();
                _touchpadSwipeDetector.Register(WindowHandle);
            }

            SetupChildWindowSubclasses();
        }

        private void SetupChildWindowSubclasses()
        {
            if (WindowHandle == 0) return;
            _inputSiteSubclassProc ??= ChildInputWndProc;

            Win32Interop.EnumChildWindows(WindowHandle, (childHwnd, _) =>
            {
                if (_subclassedChildHwnds.Contains(childHwnd)) return true;

                var classBuf = new char[256];
                int len = Win32Interop.GetClassNameW(childHwnd, classBuf, classBuf.Length);
                if (len <= 0) return true;

                string className = new string(classBuf, 0, len);
                if (className == "InputSiteWindowClass" ||
                    className == "Microsoft.UI.Content.DesktopChildSiteBridge")
                {
                    if (Win32Interop.SetWindowSubclass(childHwnd, _inputSiteSubclassProc, 102, 0))
                    {
                        _subclassedChildHwnds.Add(childHwnd);
                    }
                }
                return true;
            }, nint.Zero);
        }

        private void RemoveMainWindowSubclass()
        {
            _touchpadSwipeDetector?.Dispose();
            _touchpadSwipeDetector = null;

            if (_inputSiteSubclassProc != null && _subclassedChildHwnds.Count > 0)
            {
                foreach (var childHwnd in _subclassedChildHwnds)
                {
                    try
                    {
                        Win32Interop.RemoveWindowSubclass(childHwnd, _inputSiteSubclassProc, 102);
                    }
                    catch { }
                }
                _subclassedChildHwnds.Clear();
                _inputSiteSubclassProc = null;
            }

            if (_mainWindowSubclassProc != null && WindowHandle != 0)
            {
                try
                {
                    Win32Interop.RemoveWindowSubclass(WindowHandle, _mainWindowSubclassProc, 100);
                }
                catch { }
                _mainWindowSubclassProc = null;
            }
        }

        private nint ChildInputWndProc(nint hWnd, uint uMsg, nuint wParam, nint lParam, nuint uIdSubclass, nuint dwRefData)
        {
            if (uMsg == Win32Interop.WM_MOUSEHWHEEL)
            {
                EnqueueHorizontalWheelNavigation(wParam);
            }
            return Win32Interop.DefSubclassProc(hWnd, uMsg, wParam, lParam);
        }

        private void OnWinEHotKeyPressed()
        {
            this.DispatcherQueue.TryEnqueue(() =>
            {
                RestoreFromBackground(null, null);
            });
        }

        private const uint WM_ACTIVATE = 0x0006;
        private const uint WM_QUERYENDSESSION = 0x0011;
        private const uint WM_ENDSESSION = 0x0016;

        #region Two-Finger Horizontal Swipe Navigation

        private const int HorizontalSwipeThreshold = 80;
        private const double HorizontalSwipeGestureGapMs = 250;
        private const double HorizontalSwipeCooldownMs = 400;
        private const double RawSwipeWheelSuppressMs = 700;

        private int _horizontalSwipeAccumulatedDelta;
        private long _lastHorizontalSwipeEventTimestamp;
        private long _lastHorizontalSwipeNavTimestamp;
        private long _lastRawSwipeTimestamp;
        private bool _horizontalSwipeFiredInGesture;

        private void InitializeHorizontalSwipeNavigation()
        {
            if (MainContentHostGrid == null) return;
            MainContentHostGrid.AddHandler(
                UIElement.PointerWheelChangedEvent,
                new Microsoft.UI.Xaml.Input.PointerEventHandler(MainContentHostGrid_PointerWheelChanged),
                true);
        }

        private void ExecuteTouchpadSwipeNavigation(TouchpadSwipeDirection direction)
        {
            if (direction == TouchpadSwipeDirection.None || IsHiddenInBackground || CurrentTab == null) return;
            if (SettingsTabHostGrid?.Visibility == Visibility.Visible) return;
            if (_isItemContextMenuOpen || _isMarqueeSelecting) return;
            if (IsCtrlPressed() || IsShiftPressed() || IsAltPressed()) return;
            if (CurrentTab.Items != null && CurrentTab.Items.Any(i => i.IsRenaming)) return;

            long now = Stopwatch.GetTimestamp();
            if (_lastHorizontalSwipeNavTimestamp != 0 &&
                Stopwatch.GetElapsedTime(_lastHorizontalSwipeNavTimestamp, now).TotalMilliseconds < HorizontalSwipeCooldownMs)
            {
                return;
            }

            if (direction == TouchpadSwipeDirection.Right)
            {
                if (CurrentTab.CanGoBack)
                {
                    _lastHorizontalSwipeNavTimestamp = now;
                    _lastRawSwipeTimestamp = now;
                    CurrentTab.GoBack();
                    UpdateToolbarState();
                }
            }
            else if (direction == TouchpadSwipeDirection.Left)
            {
                if (CurrentTab.CanGoForward)
                {
                    _lastHorizontalSwipeNavTimestamp = now;
                    _lastRawSwipeTimestamp = now;
                    CurrentTab.GoForward();
                    UpdateToolbarState();
                }
            }
        }

        private void MainContentHostGrid_PointerWheelChanged(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
        {
            if (sender is not UIElement host) return;
            var properties = e.GetCurrentPoint(host).Properties;
            if (!properties.IsHorizontalMouseWheel) return;

            int delta = properties.MouseWheelDelta;
            if (delta == 0) return;

            if (e.OriginalSource is DependencyObject dep)
            {
                if (dep.FindParent<Microsoft.UI.Xaml.Controls.TextBox>() != null ||
                    dep.FindParent<Microsoft.UI.Xaml.Controls.AutoSuggestBox>() != null ||
                    dep.FindParent<Microsoft.UI.Xaml.Controls.ComboBox>() != null)
                {
                    return;
                }
            }

            if (TryHandleHorizontalSwipeNavigation(delta))
            {
                e.Handled = true;
            }
        }

        private bool TryHandleHorizontalSwipeNavigation(int delta)
        {
            if (delta == 0 || CurrentTab == null) return false;
            if (SettingsTabHostGrid?.Visibility == Visibility.Visible) return false;
            if (_isItemContextMenuOpen || _isMarqueeSelecting) return false;
            if (IsCtrlPressed() || IsShiftPressed() || IsAltPressed()) return false;

            long now = Stopwatch.GetTimestamp();

            // 3本指以上の接触や、1本静止＋1本移動など非スワイプ操作中はホイール経路でも誤発火させない
            if (_touchpadSwipeDetector?.ShouldSuppressWheelNavigation() == true)
            {
                return false;
            }

            // HID Raw Input で直前に 2 本指スワイプを処理済みなら二重発火を防止
            if (_lastRawSwipeTimestamp != 0 &&
                Stopwatch.GetElapsedTime(_lastRawSwipeTimestamp, now).TotalMilliseconds < RawSwipeWheelSuppressMs)
            {
                return false;
            }

            if (_lastHorizontalSwipeEventTimestamp == 0 ||
                Stopwatch.GetElapsedTime(_lastHorizontalSwipeEventTimestamp, now).TotalMilliseconds > HorizontalSwipeGestureGapMs)
            {
                _horizontalSwipeAccumulatedDelta = 0;
                _horizontalSwipeFiredInGesture = false;
            }
            _lastHorizontalSwipeEventTimestamp = now;

            if (_horizontalSwipeFiredInGesture)
            {
                return false;
            }

            if (_lastHorizontalSwipeNavTimestamp != 0 &&
                Stopwatch.GetElapsedTime(_lastHorizontalSwipeNavTimestamp, now).TotalMilliseconds < HorizontalSwipeCooldownMs)
            {
                return false;
            }

            if ((_horizontalSwipeAccumulatedDelta > 0 && delta < 0) ||
                (_horizontalSwipeAccumulatedDelta < 0 && delta > 0))
            {
                _horizontalSwipeAccumulatedDelta = 0;
            }

            _horizontalSwipeAccumulatedDelta += delta;

            if (Math.Abs(_horizontalSwipeAccumulatedDelta) < HorizontalSwipeThreshold)
            {
                return false;
            }

            int direction = _horizontalSwipeAccumulatedDelta;
            _horizontalSwipeAccumulatedDelta = 0;

            if (direction < 0)
            {
                if (CurrentTab.CanGoBack)
                {
                    _horizontalSwipeFiredInGesture = true;
                    _lastHorizontalSwipeNavTimestamp = now;
                    CurrentTab.GoBack();
                    UpdateToolbarState();
                    return true;
                }
            }
            else if (direction > 0)
            {
                if (CurrentTab.CanGoForward)
                {
                    _horizontalSwipeFiredInGesture = true;
                    _lastHorizontalSwipeNavTimestamp = now;
                    CurrentTab.GoForward();
                    UpdateToolbarState();
                    return true;
                }
            }

            return false;
        }

        private void EnqueueHorizontalWheelNavigation(nuint wParam)
        {
            short delta = (short)((wParam >> 16) & 0xFFFF);
            if (delta == 0) return;

            this.DispatcherQueue.TryEnqueue(() =>
            {
                if (IsHiddenInBackground || MainContentHostGrid == null) return;
                if (!Win32Interop.GetCursorPos(out var cursorPos)) return;
                if (!TryGetElementScreenRect(MainContentHostGrid, out var rect)) return;
                if (cursorPos.X < rect.Left || cursorPos.X > rect.Right ||
                    cursorPos.Y < rect.Top || cursorPos.Y > rect.Bottom)
                {
                    return;
                }
                if (CurrentTab?.Items != null && CurrentTab.Items.Any(i => i.IsRenaming)) return;

                TryHandleHorizontalSwipeNavigation(delta);
            });
        }

        #endregion

        private nint MainWindowWndProc(nint hWnd, uint uMsg, nuint wParam, nint lParam, nuint uIdSubclass, nuint dwRefData)
        {
            if (uMsg == WM_QUERYENDSESSION)
            {
                return (nint)1;
            }
            else if (uMsg == WM_ACTIVATE && (wParam & 0xFFFF) == 0)
            {
                _touchpadSwipeDetector?.ResetState();
            }
            else if (uMsg == WM_ENDSESSION && wParam != 0)
            {
                this.DispatcherQueue.TryEnqueue(() =>
                {
                    if (_isPrimaryWindow) SaveWindowState();
                    App.RequestFullExit();
                });
                return nint.Zero;
            }
            else if (uMsg == TouchpadSwipeDetector.WM_INPUT)
            {
                var swipeDir = _touchpadSwipeDetector?.ProcessWmInput(lParam) ?? TouchpadSwipeDirection.None;
                if (swipeDir != TouchpadSwipeDirection.None)
                {
                    _lastRawSwipeTimestamp = Stopwatch.GetTimestamp();
                    this.DispatcherQueue.TryEnqueue(() => ExecuteTouchpadSwipeNavigation(swipeDir));
                }
            }
            else if (uMsg == Win32Interop.WM_MOUSEHWHEEL)
            {
                EnqueueHorizontalWheelNavigation(wParam);
            }
            else if (uMsg == Win32Interop.WM_XBUTTONUP)
            {
                int button = (int)((wParam >> 16) & 0xFFFF);
                if (button == Win32Interop.XBUTTON1) // 戻る (Back)
                {
                    this.DispatcherQueue.TryEnqueue(() =>
                    {
                        CurrentTab?.GoBack();
                        UpdateToolbarState();
                    });
                    return (nint)1;
                }
                else if (button == Win32Interop.XBUTTON2) // 進む (Forward)
                {
                    this.DispatcherQueue.TryEnqueue(() =>
                    {
                        CurrentTab?.GoForward();
                        UpdateToolbarState();
                    });
                    return (nint)1;
                }
            }
            else if (uMsg == Win32Interop.WM_APPCOMMAND)
            {
                short cmd = (short)(((nint)lParam >> 16) & 0xFFF);
                if (cmd == Win32Interop.APPCOMMAND_BROWSER_BACKWARD)
                {
                    this.DispatcherQueue.TryEnqueue(() =>
                    {
                        CurrentTab?.GoBack();
                        UpdateToolbarState();
                    });
                    return (nint)1;
                }
                else if (cmd == Win32Interop.APPCOMMAND_BROWSER_FORWARD)
                {
                    this.DispatcherQueue.TryEnqueue(() =>
                    {
                        CurrentTab?.GoForward();
                        UpdateToolbarState();
                    });
                    return (nint)1;
                }
            }
            else if (uMsg == Win32Interop.WM_HOTKEY)
            {
                int hotkeyId = (int)wParam;
                if (hotkeyId == SystemIntegrationService.WIN_E_HOTKEY_ID)
                {
                    this.DispatcherQueue.TryEnqueue(() =>
                    {
                        Win32Interop.SetForegroundWindow(WindowHandle);
                        this.Activate();
                        CreateNewTab(ConfigService.Current.Startup.DefaultPath);
                    });
                    return (nint)1;
                }
            }
            else if (uMsg == Win32Interop.WM_POWERBROADCAST)
            {
                if (wParam == Win32Interop.PBT_APMSUSPEND)
                {
                    NetworkLocationService.Instance.NotifyPowerSuspend();
                    if (ConfigService.Current.Ui.DisableWallpaperOutsideHome)
                    {
                        this.DispatcherQueue.TryEnqueue(() =>
                        {
                            ClearWallpaperVisuals(clearStaticCache: false);
                        });
                    }
                }
                else if (wParam == Win32Interop.PBT_APMRESUMEAUTOMATIC || wParam == Win32Interop.PBT_APMRESUMESUSPEND)
                {
                    NetworkLocationService.Instance.NotifyPowerResume();
                }
            }

            return Win32Interop.DefSubclassProc(hWnd, uMsg, wParam, lParam);
        }

        #endregion
    }
}
