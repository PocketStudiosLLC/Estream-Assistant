using System.Windows;
using EstreamAssistant.App.ViewModels;

namespace EstreamAssistant.App.Views;

/// <summary>The New item form. Closes with true once the item is in Pending changes.</summary>
public partial class NewItemWindow : Window
{
    public NewItemWindow(NewItemViewModel vm)
    {
        InitializeComponent();
        DataContext = vm;
        vm.Done += (_, _) => DialogResult = true;
    }

    /// <summary>
    /// Opening the list selects all the typed text, so the next key replaced it (hand-off 7: "CHIPS" became "hips").
    /// Put the caret back at the end once WPF has finished.
    /// </summary>
    private void Category_DropDownOpened(object? sender, EventArgs e) =>
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, () =>
        {
            if (CategoryBox.Template.FindName("PART_EditableTextBox", CategoryBox) is System.Windows.Controls.TextBox box)
            {
                box.SelectionLength = 0;
                box.CaretIndex = box.Text.Length;
            }
        });

    private void Category_FocusChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is false && DataContext is NewItemViewModel vm) vm.CommitCategoryText();
    }
}
