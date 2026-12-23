using System.Windows;
using FinTally.App.Helpers;
using FinTally.App.ViewModels;
using Wpf.Ui.Controls;

namespace FinTally.App.Views;

public partial class PurchaseImportPreviewWindow : FluentWindow
{
    public PurchaseImportPreviewWindow(PurchaseImportPreviewViewModel viewModel)
    {
        InitializeComponent();
        WindowBoundsHelper.ApplyWorkAreaSafeBounds(this);
        DataContext = viewModel;
    }

    private void ConfirmButton_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
        Close();
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
