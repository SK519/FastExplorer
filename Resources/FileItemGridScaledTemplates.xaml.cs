using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;

namespace FastExplorer.Resources
{
    public sealed partial class FileItemGridScaledTemplates : ResourceDictionary
    {
        public FileItemGridScaledTemplates()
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
