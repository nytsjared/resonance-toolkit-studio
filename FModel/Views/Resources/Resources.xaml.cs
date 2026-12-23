using System.Windows;
using System.Windows.Controls;

namespace FModel.Views.Resources;

public partial class Resources
{
    private void OnPreviewSiblingSelected(object sender, SelectionChangedEventArgs e)
    {
        if (Application.Current.MainWindow is MainWindow mainWindow)
        {
            mainWindow.OnPreviewSiblingSelected(sender, e);
        }
    }
}