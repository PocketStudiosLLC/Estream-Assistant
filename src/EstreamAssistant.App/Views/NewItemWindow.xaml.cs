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

    private void Category_FocusChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is false && DataContext is NewItemViewModel vm) vm.CommitCategoryText();
    }
}
