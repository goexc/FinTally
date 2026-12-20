using System.Windows;
using FinTally.Application.Models;
using Wpf.Ui.Controls;

namespace FinTally.App.Views;

public partial class ManualPriceRuleDialog : FluentWindow
{
    public MaterialPriceRuleView? SelectedRule { get; private set; }

    public ManualPriceRuleDialog(string itemDescription, IReadOnlyList<MaterialPriceRuleView> candidates)
    {
        InitializeComponent();
        HeaderText.Text = itemDescription;
        RulesGrid.ItemsSource = candidates;
        if (candidates.Count > 0)
        {
            RulesGrid.SelectedIndex = 0;
        }
    }

    private void Confirm_Click(object sender, RoutedEventArgs e)
    {
        if (RulesGrid.SelectedItem is not MaterialPriceRuleView rule)
        {
            System.Windows.MessageBox.Show("请先选择一条适用的价格规则。", "提示", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Information);
            return;
        }

        SelectedRule = rule;
        DialogResult = true;
        Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
