using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using OpenLogi.App.ViewModels;

namespace OpenLogi.App.Controls;

/// <summary>
/// The application-profile line at the top of the Buttons tab. The view model owns
/// the tiles and the selection; this owns only how the line scrolls: the two arrows
/// (shown while the tiles don't fit), wheel scrolling, and keeping the selected
/// tile in view.
/// </summary>
public partial class ProfileStrip : UserControl
{
    /// <summary>One arrow click moves by one tile (40 wide + 4 gap).</summary>
    private const double TileStep = 44;

    private readonly ScrollViewer _scroller;
    private readonly ItemsControl _tiles;
    private readonly StackPanel _arrows;
    private readonly RepeatButton _left;
    private readonly RepeatButton _right;
    private MainWindowViewModel? _vm;

    public ProfileStrip()
    {
        InitializeComponent();
        // The x:Name'd parts of ProfileStrip.axaml.
        _scroller = Scroller;
        _tiles = Tiles;
        _arrows = Arrows;
        _left = ScrollLeft;
        _right = ScrollRight;

        _scroller.ScrollChanged += (_, _) => UpdateArrows();
        _scroller.SizeChanged += (_, _) => UpdateArrows();
        // Tunnel: the wheel scrolls the strip sideways before the page's own
        // (vertical) scroll viewer takes it.
        _scroller.AddHandler(PointerWheelChangedEvent, OnWheel, RoutingStrategies.Tunnel);
        DataContextChanged += OnDataContextChanged;
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (_vm is not null) _vm.PropertyChanged -= OnViewModelChanged;
        _vm = DataContext as MainWindowViewModel;
        if (_vm is not null) _vm.PropertyChanged += OnViewModelChanged;
    }

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(MainWindowViewModel.SelectedAppProfile)) return;
        var selected = _vm?.SelectedAppProfile;
        if (selected is null) return;
        // After layout: a just-added tile has no container yet.
        Dispatcher.UIThread.Post(() =>
        {
            _tiles.ContainerFromItem(selected)?.BringIntoView();
            UpdateArrows();
        }, DispatcherPriority.Background);
    }

    /// <summary>The arrows show only while the tiles overflow; each is disabled at its own end.</summary>
    private void UpdateArrows()
    {
        var max = MaxOffset();
        _arrows.IsVisible = max > 0.5;
        _left.IsEnabled = _scroller.Offset.X > 0.5;
        _right.IsEnabled = _scroller.Offset.X < max - 0.5;
    }

    private double MaxOffset() =>
        Math.Max(0, _scroller.Extent.Width - _scroller.Viewport.Width);

    private void ScrollBy(double delta)
    {
        var x = Math.Clamp(_scroller.Offset.X + delta, 0, MaxOffset());
        _scroller.Offset = new Vector(x, 0);
    }

    private void OnScrollLeft(object? sender, RoutedEventArgs e) => ScrollBy(-TileStep);
    private void OnScrollRight(object? sender, RoutedEventArgs e) => ScrollBy(TileStep);

    private void OnWheel(object? sender, PointerWheelEventArgs e)
    {
        if (MaxOffset() <= 0.5) return; // everything fits: let the page scroll
        ScrollBy(-(e.Delta.Y != 0 ? e.Delta.Y : e.Delta.X) * TileStep);
        e.Handled = true;
    }
}
