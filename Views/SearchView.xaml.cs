using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace SoundRay.Views;

public partial class SearchView : UserControl
{
    public SearchView() => InitializeComponent();

    /// <summary>Arama kutusuna odaklanır ve imleci metnin sonuna alır (Ctrl+F).</summary>
    public void FocusSearchInput()
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            SearchBox.Focus();
            Keyboard.Focus(SearchBox);
            SearchBox.Select(SearchBox.Text.Length, 0);
        }), DispatcherPriority.Input);
    }
}
