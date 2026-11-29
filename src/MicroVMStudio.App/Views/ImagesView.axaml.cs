using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Threading;
using MicroVMStudio.App.ViewModels;

namespace MicroVMStudio.App.Views;

public partial class ImagesView : UserControl
{
    private ImagesViewModel? _vm;

    public ImagesView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) =>
        {
            if (_vm is not null) _vm.PropertyChanged -= OnVmChanged;
            _vm = DataContext as ImagesViewModel;
            if (_vm is not null) _vm.PropertyChanged += OnVmChanged;
        };
    }

    /// Keeps the newest build output in view, like a terminal.
    private void OnVmChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ImagesViewModel.LogText))
        {
            Dispatcher.UIThread.Post(() => LogScroller.ScrollToEnd(), DispatcherPriority.Background);
        }
    }
}
