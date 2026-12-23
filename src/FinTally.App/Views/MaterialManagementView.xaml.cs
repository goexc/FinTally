using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using FinTally.App.ViewModels;

namespace FinTally.App.Views;

public partial class MaterialManagementView : UserControl
{
    public MaterialManagementView()
    {
        InitializeComponent();
    }

    private void PriceRulesGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        // 仅当双击落在有效数据行上时触发打开走势图，避免误触列头或空白区域；兼容 Run 等 ContentElement
        DependencyObject? source = e.OriginalSource as DependencyObject;
        while (source is not null && source is not DataGridRow)
        {
            source = source is Visual or Visual3D
                ? VisualTreeHelper.GetParent(source)
                : LogicalTreeHelper.GetParent(source);
        }

        if (source is DataGridRow && DataContext is MaterialManagementViewModel vm && vm.SelectedRule is not null)
        {
            vm.OpenPriceTrendCommand.Execute(null);
            e.Handled = true;
        }
    }
}
