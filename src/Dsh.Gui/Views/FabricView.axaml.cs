using Avalonia;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Dsh.Gui.ViewModels;

namespace Dsh.Gui.Views;

public sealed partial class FabricView : UserControl
{
    private FabricViewModel? _observedViewModel;
    private readonly List<Visual> _visibilityAncestors = [];

    public FabricView()
    {
        InitializeComponent();
        AttachedToVisualTree += OnAttached;
        DetachedFromVisualTree += OnDetached;
        DataContextChanged += (_, _) => UpdateObservation();
    }

    private void OnAttached(object? sender, VisualTreeAttachmentEventArgs args)
    {
        foreach (var visual in this.GetVisualAncestors().Prepend(this))
        {
            _visibilityAncestors.Add(visual);
            visual.PropertyChanged += OnVisualPropertyChanged;
        }
        UpdateObservation();
    }

    private void OnDetached(object? sender, VisualTreeAttachmentEventArgs args)
    {
        foreach (var visual in _visibilityAncestors)
            visual.PropertyChanged -= OnVisualPropertyChanged;
        _visibilityAncestors.Clear();
        Observe(null);
    }

    private void OnVisualPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs args)
    {
        if (args.Property == IsVisibleProperty)
            UpdateObservation();
    }

    private void UpdateObservation() =>
        Observe(IsEffectivelyVisible && this.IsAttachedToVisualTree() ? DataContext as FabricViewModel : null);

    private void Observe(FabricViewModel? viewModel)
    {
        if (ReferenceEquals(_observedViewModel, viewModel))
            return;
        _observedViewModel?.SetObservationActive(false);
        _observedViewModel = viewModel;
        viewModel?.SetObservationActive(true);
    }

    private void OnZoomInClick(object? sender, RoutedEventArgs e)
        => TopologyCanvas.Zoom += 0.16;

    private void OnZoomOutClick(object? sender, RoutedEventArgs e)
        => TopologyCanvas.Zoom -= 0.16;

    private void OnResetViewClick(object? sender, RoutedEventArgs e)
        => TopologyCanvas.ResetView();

    private void OnCopyEndpointClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is FabricViewModel vm && !string.IsNullOrWhiteSpace(vm.Endpoint))
            _ = CopyToClipboardAsync(vm.Endpoint, vm, "已复制本机 Endpoint ID。");
    }

    private void OnCopySelectedEndpointClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is FabricViewModel vm && !string.IsNullOrWhiteSpace(vm.SelectedDetail.EndpointId))
            _ = CopyToClipboardAsync(vm.SelectedDetail.EndpointId, vm, "已复制选中节点 Endpoint ID。");
    }

    private void OnCopyIssuedInviteClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is FabricViewModel vm && !string.IsNullOrWhiteSpace(vm.IssuedInvitationCode))
            _ = CopyToClipboardAsync(vm.IssuedInvitationCode, vm, "已复制 fabric-inv1. 邀请码。");
    }

    private async Task CopyToClipboardAsync(string text, FabricViewModel vm, string notice)
    {
        if (TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard)
            return;
        try
        {
            await clipboard.SetTextAsync(text);
            vm.Status = notice;
        }
        catch (Exception)
        {
        }
    }
}
