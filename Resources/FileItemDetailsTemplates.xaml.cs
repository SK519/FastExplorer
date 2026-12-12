using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;

namespace FastExplorer.Resources
{
    internal static class TemplateEventRouter
    {
        public static MainWindow? FindWindow(object sender)
        {
            if (sender is FrameworkElement fe && fe.XamlRoot != null)
            {
                foreach (var w in App.OpenWindows)
                {
                    if (ReferenceEquals(w.Content?.XamlRoot, fe.XamlRoot))
                    {
                        return w;
                    }
                }
            }
            return App.CurrentWindow as MainWindow;
        }
    }

    public sealed partial class FileItemDetailsTemplates : ResourceDictionary
    {
        public FileItemDetailsTemplates()
        {
            InitializeComponent();
        }

        private void RenameBox_Loaded(object sender, RoutedEventArgs e) =>
            TemplateEventRouter.FindWindow(sender)?.RenameBox_Loaded(sender, e);

        private void RenameBox_KeyDown(object sender, KeyRoutedEventArgs e) =>
            TemplateEventRouter.FindWindow(sender)?.RenameBox_KeyDown(sender, e);

        private void RenameBox_LostFocus(object sender, RoutedEventArgs e) =>
            TemplateEventRouter.FindWindow(sender)?.RenameBox_LostFocus(sender, e);
    }
}
