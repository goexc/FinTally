using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace FinTally.App.Helpers;

/// <summary>
/// 搜索类表单统一自动查询附加行为：
/// 1. 下拉菜单（ComboBox）切换子项自动触发；
/// 2. 日期菜单（DatePicker）更改或清空日期自动触发（含 SelectedDateChanged Direct 路由事件）；
/// 3. 复选框（CheckBox）或单选框（RadioButton）勾选/切换自动触发；
/// 4. 输入框（TextBox / DatePickerTextBox）按下回车自动触发（兼容中文输入法，且避免系统提示音）；
/// 5. 同一输入周期内的多次同步变更自动合并为单次查询，并支持在程序化加载/重置期间通过 IsSuppressed 抑制误触发。
/// </summary>
public static class SearchFormBehavior
{
    private static readonly SelectionChangedEventHandler SelectionChangedHandler = OnContainerSelectionChanged;
    private static readonly RoutedEventHandler ToggleChangedHandler = OnContainerToggleChanged;
    private static readonly KeyEventHandler PreviewKeyDownHandler = OnContainerPreviewKeyDown;
    private static readonly RoutedEventHandler ButtonClickHandler = OnContainerButtonClick;

    private static readonly DependencyProperty IsSubmitPendingProperty =
        DependencyProperty.RegisterAttached(
            "IsSubmitPending",
            typeof(bool),
            typeof(SearchFormBehavior),
            new PropertyMetadata(false));

    public static readonly DependencyProperty SubmitCommandProperty =
        DependencyProperty.RegisterAttached(
            "SubmitCommand",
            typeof(ICommand),
            typeof(SearchFormBehavior),
            new PropertyMetadata(null, OnSubmitCommandChanged));

    public static readonly DependencyProperty SubmitCommandParameterProperty =
        DependencyProperty.RegisterAttached(
            "SubmitCommandParameter",
            typeof(object),
            typeof(SearchFormBehavior),
            new PropertyMetadata(null));

    public static readonly DependencyProperty IsSuppressedProperty =
        DependencyProperty.RegisterAttached(
            "IsSuppressed",
            typeof(bool),
            typeof(SearchFormBehavior),
            new PropertyMetadata(false));

    public static readonly DependencyProperty IgnoreAutoSubmitProperty =
        DependencyProperty.RegisterAttached(
            "IgnoreAutoSubmit",
            typeof(bool),
            typeof(SearchFormBehavior),
            new PropertyMetadata(false));

    static SearchFormBehavior()
    {
        // DatePicker.SelectedDateChangedEvent 的路由策略为 Direct（不会向上冒泡），
        // 通过类级处理器统一监听并向上查找最近的 SearchFormBehavior 容器，避免漏触且无内存泄漏风险。
        EventManager.RegisterClassHandler(
            typeof(DatePicker),
            DatePicker.SelectedDateChangedEvent,
            new EventHandler<SelectionChangedEventArgs>(OnAnyDatePickerSelectedDateChanged));
    }

    public static ICommand? GetSubmitCommand(DependencyObject obj) =>
        (ICommand?)obj.GetValue(SubmitCommandProperty);

    public static void SetSubmitCommand(DependencyObject obj, ICommand? value) =>
        obj.SetValue(SubmitCommandProperty, value);

    public static object? GetSubmitCommandParameter(DependencyObject obj) =>
        obj.GetValue(SubmitCommandParameterProperty);

    public static void SetSubmitCommandParameter(DependencyObject obj, object? value) =>
        obj.SetValue(SubmitCommandParameterProperty, value);

    public static bool GetIsSuppressed(DependencyObject obj) =>
        (bool)obj.GetValue(IsSuppressedProperty);

    public static void SetIsSuppressed(DependencyObject obj, bool value) =>
        obj.SetValue(IsSuppressedProperty, value);

    public static bool GetIgnoreAutoSubmit(DependencyObject obj) =>
        (bool)obj.GetValue(IgnoreAutoSubmitProperty);

    public static void SetIgnoreAutoSubmit(DependencyObject obj, bool value) =>
        obj.SetValue(IgnoreAutoSubmitProperty, value);

    private static bool GetIsSubmitPending(DependencyObject obj) =>
        (bool)obj.GetValue(IsSubmitPendingProperty);

    private static void SetIsSubmitPending(DependencyObject obj, bool value) =>
        obj.SetValue(IsSubmitPendingProperty, value);

    private static void OnSubmitCommandChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement container)
        {
            return;
        }

        if (e.OldValue is not null && e.NewValue is null)
        {
            container.RemoveHandler(Selector.SelectionChangedEvent, SelectionChangedHandler);
            container.RemoveHandler(ToggleButton.CheckedEvent, ToggleChangedHandler);
            container.RemoveHandler(ToggleButton.UncheckedEvent, ToggleChangedHandler);
            container.RemoveHandler(ToggleButton.IndeterminateEvent, ToggleChangedHandler);
            container.RemoveHandler(UIElement.PreviewKeyDownEvent, PreviewKeyDownHandler);
            container.RemoveHandler(ButtonBase.ClickEvent, ButtonClickHandler);
            SetIsSubmitPending(container, false);
        }
        else if (e.OldValue is null && e.NewValue is not null)
        {
            container.AddHandler(Selector.SelectionChangedEvent, SelectionChangedHandler);
            container.AddHandler(ToggleButton.CheckedEvent, ToggleChangedHandler);
            container.AddHandler(ToggleButton.UncheckedEvent, ToggleChangedHandler);
            container.AddHandler(ToggleButton.IndeterminateEvent, ToggleChangedHandler);
            container.AddHandler(UIElement.PreviewKeyDownEvent, PreviewKeyDownHandler);
            container.AddHandler(ButtonBase.ClickEvent, ButtonClickHandler);
        }
    }

    private static void OnContainerSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is not FrameworkElement container
            || !container.IsLoaded
            || GetIsSuppressed(container))
        {
            return;
        }

        if (e.OriginalSource is not ComboBox comboBox)
        {
            return;
        }

        if (IsIgnored(comboBox, container))
        {
            return;
        }

        // 防止非可编辑 ComboBox 在集合清空/重建瞬间因 SelectedItem 置空误触发查询
        if (e.AddedItems.Count == 0 && !comboBox.IsEditable)
        {
            return;
        }

        RequestCoalescedSubmit(container);
    }

    private static void OnAnyDatePickerSelectedDateChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (sender is not DatePicker datePicker || !datePicker.IsLoaded)
        {
            return;
        }

        FrameworkElement? container = FindSubmitContainer(datePicker);
        if (container is null || !container.IsLoaded || GetIsSuppressed(container))
        {
            return;
        }

        RequestCoalescedSubmit(container);
    }

    private static void OnContainerToggleChanged(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement container
            || !container.IsLoaded
            || GetIsSuppressed(container))
        {
            return;
        }

        // 仅响应 CheckBox 与 RadioButton，排除 ComboBox 模板内部的下拉 ToggleButton
        if (e.OriginalSource is not (CheckBox or RadioButton))
        {
            return;
        }

        if (e.OriginalSource is DependencyObject source && IsIgnored(source, container))
        {
            return;
        }

        RequestCoalescedSubmit(container);
    }

    private static void OnContainerPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not FrameworkElement container
            || !container.IsLoaded
            || GetIsSuppressed(container))
        {
            return;
        }

        // 仅在纯回车键时触发；中文输入法候选确认时 e.Key 为 Key.ImeProcessed，天然不会误触发
        if (e.Key != Key.Enter || Keyboard.Modifiers != ModifierKeys.None)
        {
            return;
        }

        if (e.OriginalSource is DatePickerTextBox datePickerTextBox)
        {
            if (IsIgnored(datePickerTextBox, container))
            {
                return;
            }

            // 不吞掉事件，让 DatePicker 先把手动输入的日期文本解析并提交到 SelectedDate，
            // 再通过同一帧合并调度确保只查询一次（日期未变时回车也同样生效）。
            RequestCoalescedSubmit(container);
            return;
        }

        if (e.OriginalSource is TextBox textBox && !textBox.AcceptsReturn)
        {
            if (IsIgnored(textBox, container))
            {
                return;
            }

            // 若位于展开中的可编辑 ComboBox 内，先让回车完成下拉子项选中（随后由 SelectionChanged 触发）
            if (FindAncestor<ComboBox>(textBox, container) is { IsDropDownOpen: true })
            {
                return;
            }

            textBox.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
            e.Handled = true;
            RequestCoalescedSubmit(container);
        }
    }

    private static void OnContainerButtonClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement container)
        {
            return;
        }

        if (e.OriginalSource is Button button
            && FindAncestor<DatePicker>(button, container) is null)
        {
            // 点击表单内的「查询」「重置」等显式动作按钮时，取消尚未执行的延迟自动提交，避免重复查询
            SetIsSubmitPending(container, false);
        }
    }

    private static void RequestCoalescedSubmit(FrameworkElement container)
    {
        if (GetIsSubmitPending(container))
        {
            return;
        }

        SetIsSubmitPending(container, true);

        // DispatcherPriority.Input (5) 低于 DataBind (8)，保证全部双向绑定均已同步到 ViewModel 后再执行查询，
        // 且 DatePicker 同帧双事件或 RadioButton 切换（旧 Unchecked + 新 Checked）均自动合并为单次执行。
        container.Dispatcher.BeginInvoke(
            DispatcherPriority.Input,
            new Action(() =>
            {
                if (!GetIsSubmitPending(container))
                {
                    return;
                }

                SetIsSubmitPending(container, false);

                if (!container.IsLoaded || GetIsSuppressed(container))
                {
                    return;
                }

                ICommand? command = GetSubmitCommand(container);
                object? parameter = GetSubmitCommandParameter(container);
                if (command is not null && command.CanExecute(parameter))
                {
                    command.Execute(parameter);
                }
            }));
    }

    private static FrameworkElement? FindSubmitContainer(DependencyObject start)
    {
        DependencyObject? current = start;
        while (current is not null)
        {
            if (GetIgnoreAutoSubmit(current))
            {
                return null;
            }

            if (current is FrameworkElement element && GetSubmitCommand(element) is not null)
            {
                return element;
            }

            current = GetParentObject(current);
        }

        return null;
    }

    private static bool IsIgnored(DependencyObject start, DependencyObject stopAt)
    {
        DependencyObject? current = start;
        while (current is not null)
        {
            if (GetIgnoreAutoSubmit(current))
            {
                return true;
            }

            if (ReferenceEquals(current, stopAt))
            {
                return false;
            }

            current = GetParentObject(current);
        }

        return false;
    }

    private static T? FindAncestor<T>(DependencyObject start, DependencyObject stopAt) where T : DependencyObject
    {
        DependencyObject? current = start;
        while (current is not null)
        {
            if (current is T match)
            {
                return match;
            }

            if (ReferenceEquals(current, stopAt))
            {
                return null;
            }

            current = GetParentObject(current);
        }

        return null;
    }

    private static DependencyObject? GetParentObject(DependencyObject child)
    {
        if (child is Visual or System.Windows.Media.Media3D.Visual3D)
        {
            DependencyObject? visualParent = VisualTreeHelper.GetParent(child);
            if (visualParent is not null)
            {
                return visualParent;
            }
        }

        return LogicalTreeHelper.GetParent(child);
    }
}
