using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Dsh.Gui.ViewModels;

namespace Dsh.Gui.Views;

public sealed partial class AgentMeshView : UserControl
{
    private AgentMeshViewModel? _observedViewModel;

    public AgentMeshView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => RebindViewModel();
    }

    private void RebindViewModel()
    {
        if (_observedViewModel is not null)
            _observedViewModel.PropertyChanged -= OnViewModelPropertyChanged;
        _observedViewModel = DataContext as AgentMeshViewModel;
        if (_observedViewModel is not null)
        {
            _observedViewModel.PropertyChanged += OnViewModelPropertyChanged;
            ApplyLayoutRows(_observedViewModel.LayoutMode);
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AgentMeshViewModel.LayoutMode) && _observedViewModel is not null)
            ApplyLayoutRows(_observedViewModel.LayoutMode);
    }

    private void ApplyLayoutRows(MeshWorkspaceLayout mode)
    {
        var rows = MainSplitGrid.RowDefinitions;
        if (rows.Count != 3)
            return;
        switch (mode)
        {
            case MeshWorkspaceLayout.StarMapFocus:
                rows[0].Height = new GridLength(1, GridUnitType.Star);
                rows[1].Height = new GridLength(0);
                rows[2].Height = new GridLength(0);
                break;
            case MeshWorkspaceLayout.ConsoleFocus:
                rows[0].Height = new GridLength(0);
                rows[1].Height = new GridLength(0);
                rows[2].Height = new GridLength(1, GridUnitType.Star);
                break;
            default:
                rows[0].Height = new GridLength(1.15, GridUnitType.Star);
                rows[1].Height = new GridLength(6);
                rows[2].Height = new GridLength(1.0, GridUnitType.Star);
                break;
        }
    }

    private void OnMeshZoomInClick(object? sender, RoutedEventArgs e)
        => MeshCanvas.Zoom += 0.16;

    private void OnMeshZoomOutClick(object? sender, RoutedEventArgs e)
        => MeshCanvas.Zoom -= 0.16;

    private void OnMeshResetViewClick(object? sender, RoutedEventArgs e)
        => MeshCanvas.ResetView();
}
