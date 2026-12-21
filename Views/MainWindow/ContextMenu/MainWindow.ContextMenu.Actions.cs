using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using FastExplorer.Core;
using FastExplorer.Helpers;
using FastExplorer.Models;
using FastExplorer.Services;
using FastExplorer.Views.Properties;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;

namespace FastExplorer
{
    public sealed partial class MainWindow
    {
        #region Context Menu Actions & Event Handlers

        public enum ArchiveFormat
        {
            Zip,
            SevenZip,
            Tar,
            TarGz
        }

        private async void CreateNewFileFromTemplate(ShellNewTemplate template)
        {
            try
            {
                if (CurrentTab == null || CurrentTab.CurrentPath.Equals("ThisPC", StringComparison.OrdinalIgnoreCase)) return;

                string? createdPath = await ShellNewService.CreateFileFromTemplateAsync(CurrentTab.CurrentPath, template, WindowHandle);
                if (createdPath != null)
                {
                    CurrentTab.Refresh();
                    SelectAndRenameCreatedPath(createdPath);
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[ContextMenu] CreateNewFileFromTemplate error: {ex.Message}");
            }
        }

        private void SelectAndRenameCreatedPath(string createdPath)
        {
            this.DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                var item = CurrentTab?.Items.FirstOrDefault(i => i.FullPath.Equals(createdPath, StringComparison.OrdinalIgnoreCase));
                if (item != null)
                {
                    ActiveListControl.SelectedItem = item;
                    BeginRename(item);
                }
            });
        }

        private static void LaunchDirectProcess(string exePath, IReadOnlyList<string> filePaths)
        {
            try
            {
                // ファイルパスをスペース区切りでクォートして渡す
                var quotedPaths = string.Join(" ", filePaths.Select(p => $"\"{p}\""));
                var psi = new System.Diagnostics.ProcessStartInfo
                {
                    FileName = exePath,
                    Arguments = quotedPaths,
                    UseShellExecute = false
                };
                System.Diagnostics.Process.Start(psi);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[LaunchDirectProcess] Error: {ex.Message}");
            }
        }


        private List<FileItem> GetContextTargetItems()
        {
            if (_contextTargetItemsOverride != null && _contextTargetItemsOverride.Count > 0)
            {
                return _contextTargetItemsOverride;
            }
            return GetCurrentlySelectedItems();
        }

        private FileItem? GetContextTargetItem()
        {
            var items = GetContextTargetItems();
            return items.Count > 0 ? items[0] : null;
        }

        private List<string> GetSelectedPaths()
        {
            return GetContextTargetItems().Select(i => i.FullPath).Where(p => !string.IsNullOrEmpty(p)).ToList();
        }

        private void ContextMenuOpen_Click(object sender, RoutedEventArgs e)
        {
            var item = GetContextTargetItem();
            ItemContextMenu.Hide();
            OpenSelectedItem();
        }

        internal static bool CanOpenInNewTab(FileItem? item)
        {
            if (item == null || string.IsNullOrEmpty(item.FullPath)) return false;
            return item.IsDirectory
                || ArchiveService.IsSupportedArchive(item.FullPath)
                || item.FullPath.StartsWith("shell:", StringComparison.OrdinalIgnoreCase);
        }

        private void ContextMenuOpenNewTab_Click(object sender, RoutedEventArgs e)
        {
            var targets = GetContextTargetItems().Where(CanOpenInNewTab).ToList();
            ItemContextMenu.Hide();
            foreach (var item in targets)
            {
                CreateNewTab(item.FullPath);
            }
        }

        private void ContextMenuOpenWith_Click(object sender, RoutedEventArgs e)
        {
            var item = GetContextTargetItem();
            ItemContextMenu.Hide();
            if (item != null && !item.IsDirectory)
            {
                FileOperationService.OpenWithDialog(item.FullPath);
            }
        }

        private void ContextMenuEdit_Click(object sender, RoutedEventArgs e)
        {
            var item = GetContextTargetItem();
            ItemContextMenu.Hide();
            if (item == null || item.IsDirectory) return;

            var editor = ConfigService.Current.Editor;
            try
            {
                string args = string.Join(" ", editor.Args.Select(a => a.Replace("{filePath}", QuoteArgument(item.FullPath))));
                Process.Start(new ProcessStartInfo
                {
                    FileName = editor.Path,
                    Arguments = args,
                    UseShellExecute = true
                });
            }
            catch
            {
                Process.Start(new ProcessStartInfo("notepad.exe", QuoteArgument(item.FullPath)) { UseShellExecute = true });
            }
        }

        private static string QuoteArgument(string path)
        {
            if (string.IsNullOrEmpty(path)) return "\"\"";
            if (path.EndsWith('\\'))
            {
                return $"\"{path}\\\"";
            }
            return $"\"{path}\"";
        }

        private void ContextMenuTerminal_Click(object sender, RoutedEventArgs e)
        {
            var targetItem = GetContextTargetItem();
            ItemContextMenu.Hide();
            string targetDir = CurrentTab?.CurrentPath ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (targetItem is { IsDirectory: true } dirItem)
            {
                targetDir = dirItem.FullPath;
            }

            if (targetDir.Equals("ThisPC", StringComparison.OrdinalIgnoreCase))
            {
                targetDir = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            }

            var terminal = ConfigService.Current.Terminal;
            try
            {
                string args = string.Join(" ", terminal.Args.Select(a => a.Replace("{dirPath}", QuoteArgument(targetDir))));
                Process.Start(new ProcessStartInfo
                {
                    FileName = terminal.Path,
                    Arguments = args,
                    UseShellExecute = true
                });
            }
            catch
            {
                Process.Start(new ProcessStartInfo("powershell.exe")
                {
                    WorkingDirectory = targetDir,
                    UseShellExecute = true
                });
            }
        }

        private void ContextMenuCut_Click(object sender, RoutedEventArgs e)
        {
            var paths = GetSelectedPaths();
            ItemContextMenu.Hide();
            if (paths.Count > 0)
            {
                FileOperationService.CutFiles(paths);
            }
        }

        private void ContextMenuCopy_Click(object sender, RoutedEventArgs e)
        {
            var paths = GetSelectedPaths();
            ItemContextMenu.Hide();
            if (paths.Count > 0)
            {
                FileOperationService.CopyFiles(paths);
            }
        }

        private void ContextMenuCopyPath_Click(object sender, RoutedEventArgs e)
        {
            var paths = GetSelectedPaths();
            ItemContextMenu.Hide();
            if (paths.Count == 0) return;

            var package = new DataPackage();
            package.SetText(string.Join(Environment.NewLine, paths));
            Clipboard.SetContent(package);
        }

        private async void ContextMenuPaste_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (CurrentTab == null || CurrentTab.CurrentPath.Equals("ThisPC", StringComparison.OrdinalIgnoreCase)) return;

                bool success = await PerformPasteWithDialogAsync(CurrentTab.CurrentPath);
                if (success)
                {
                    CurrentTab.Refresh();
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[ContextMenu] ContextMenuPaste_Click error: {ex.Message}");
            }
        }

        private async Task PerformCompressAsync(ArchiveFormat format, ArchiveCompressionLevel level)
        {
            var paths = GetSelectedPaths();
            ItemContextMenu.Hide();
            CloseAllSubmenus();
            if (CurrentTab == null || CurrentTab.CurrentPath.Equals("ThisPC", StringComparison.OrdinalIgnoreCase)) return;
            if (paths.Count == 0) return;

            string? resultPath = await PerformCompressWithDialogAsync(paths, CurrentTab.CurrentPath, format, level);
            if (resultPath != null)
            {
                CurrentTab.Refresh();
            }
        }

        private async void ContextMenuCompressZip_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var shellConfig = ConfigService.Current.ShellMenu;
                await PerformCompressAsync(ArchiveFormat.Zip, shellConfig.DefaultZipLevel);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[ContextMenu] CompressZip error: {ex.Message}");
            }
        }

        private async void ContextMenuCompress7z_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var shellConfig = ConfigService.Current.ShellMenu;
                await PerformCompressAsync(ArchiveFormat.SevenZip, shellConfig.DefaultSevenZipLevel);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[ContextMenu] Compress7z error: {ex.Message}");
            }
        }

        private async void ContextMenuCompressTar_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var shellConfig = ConfigService.Current.ShellMenu;
                await PerformCompressAsync(ArchiveFormat.Tar, ArchiveCompressionLevel.Store);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[ContextMenu] CompressTar error: {ex.Message}");
            }
        }

        private async void ContextMenuCompressTarGz_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var shellConfig = ConfigService.Current.ShellMenu;
                await PerformCompressAsync(ArchiveFormat.TarGz, ArchiveCompressionLevel.Normal);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[ContextMenu] CompressTarGz error: {ex.Message}");
            }
        }

        private async void ContextMenuExtractHere_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var paths = GetSelectedPaths().Where(ArchiveService.IsSupportedArchive).ToList();
                if (paths.Count == 0)
                {
                    var item = GetContextTargetItem();
                    if (item != null && ArchiveService.IsSupportedArchive(item.FullPath))
                    {
                        paths.Add(item.FullPath);
                    }
                }

                ItemContextMenu.Hide();
                CloseAllSubmenus();
                if (CurrentTab == null || paths.Count == 0 || CurrentTab.CurrentPath.Equals("ThisPC", StringComparison.OrdinalIgnoreCase)) return;

                foreach (var path in paths)
                {
                    bool success = await PerformExtractWithDialogAsync(path, CurrentTab.CurrentPath, createSubFolder: false);
                    if (!success) break; // ユーザーがキャンセルした場合は後続のアーカイブ展開も中止
                }

                CurrentTab.Refresh();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[ContextMenu] ExtractHere error: {ex.Message}");
            }
        }

        private async void ContextMenuExtractToFolder_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var paths = GetSelectedPaths().Where(ArchiveService.IsSupportedArchive).ToList();
                if (paths.Count == 0)
                {
                    var item = GetContextTargetItem();
                    if (item != null && ArchiveService.IsSupportedArchive(item.FullPath))
                    {
                        paths.Add(item.FullPath);
                    }
                }

                ItemContextMenu.Hide();
                CloseAllSubmenus();
                if (CurrentTab == null || paths.Count == 0 || CurrentTab.CurrentPath.Equals("ThisPC", StringComparison.OrdinalIgnoreCase)) return;

                foreach (var path in paths)
                {
                    bool success = await PerformExtractWithDialogAsync(path, CurrentTab.CurrentPath, createSubFolder: true);
                    if (!success) break; // ユーザーがキャンセルした場合は後続のアーカイブ展開も中止
                }

                CurrentTab.Refresh();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[ContextMenu] ExtractToFolder error: {ex.Message}");
            }
        }

        private async void ContextMenuExtractZip_Click(object sender, RoutedEventArgs e)
        {
            ContextMenuExtractToFolder_Click(sender, e);
        }

        private async void ContextMenuNewFolder_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (CurrentTab == null || CurrentTab.CurrentPath.Equals("ThisPC", StringComparison.OrdinalIgnoreCase)) return;

                string? folderPath = await FileOperationService.CreateNewFolderAsync(CurrentTab.CurrentPath);
                if (folderPath != null)
                {
                    CurrentTab.Refresh();
                    SelectAndRenameCreatedPath(folderPath);
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[ContextMenu] NewFolder error: {ex.Message}");
            }
        }

        private async void ContextMenuNewTextFile_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (CurrentTab == null || CurrentTab.CurrentPath.Equals("ThisPC", StringComparison.OrdinalIgnoreCase)) return;

                string? filePath = await FileOperationService.CreateNewTextFileAsync(CurrentTab.CurrentPath);
                if (filePath != null)
                {
                    CurrentTab.Refresh();
                    SelectAndRenameCreatedPath(filePath);
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[ContextMenu] NewTextFile error: {ex.Message}");
            }
        }

        private void MenuToggleHidden_Click(object sender, RoutedEventArgs e)
        {
            ToggleShowHiddenFiles();
        }

        private void ContextMenuTogglePreview_Click(object sender, RoutedEventArgs e)
        {
            ItemContextMenu.Hide();
            IsPreviewPaneVisible = true;
            UpdatePreviewPane();
        }

        #endregion
    }
}
