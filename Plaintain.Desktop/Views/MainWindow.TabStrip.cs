using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Plaintain.Components.Theming;

namespace Plaintain.Desktop.Views;

/// <summary>
/// The tab strip: one item per open document, shown once there are two. Tabs share the width evenly until
/// each would fall below <see cref="MinTabWidth"/>; past that the row keeps that width and scrolls sideways,
/// with the tab in front kept in view. Click selects, middle-click closes, right-click opens a menu, and
/// dragging a tab along the strip moves it.
/// </summary>
public sealed partial class MainWindow
{
    private const double MinTabWidth = 150;

    // How far the pointer has to travel before a press on a tab becomes a drag.
    private const double DragThreshold = 6;

    private readonly UniformGrid _tabRow = new() { Rows = 1, HorizontalAlignment = HorizontalAlignment.Left };

    private readonly ScrollViewer _tabScroller = new()
    {
        HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
        VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
    };

    private readonly Border _tabStrip = new()
    {
        IsVisible = false,
        Background = Tokens.Active.SurfaceInset,
        BorderBrush = Tokens.Active.SurfaceBorder,
        BorderThickness = new Thickness(0, 0, 0, 1),
    };

    private string? _tabStripSignature;

    // The tab under a left press, and where the press landed; a drag starts once the pointer moves far enough.
    private DocumentTab? _pressedTab;
    private Point _pressPoint;
    private bool _dragging;

    /// <summary>Wire the strip's parts together; called once from the constructor, before it is docked.</summary>
    private void BuildTabStrip()
    {
        _tabScroller.Content = _tabRow;
        _tabStrip.Child = _tabScroller;
        _tabScroller.SizeChanged += (_, _) => SizeTabRow();

        // A vertical wheel scrolls the row sideways, since the row has nowhere to go up or down.
        _tabScroller.AddHandler(PointerWheelChangedEvent, (_, e) =>
        {
            double delta = Math.Abs(e.Delta.X) > Math.Abs(e.Delta.Y) ? e.Delta.X : e.Delta.Y;
            _tabScroller.Offset = _tabScroller.Offset.WithX(_tabScroller.Offset.X - (delta * 50));
            e.Handled = true;
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);

        // Drag tracking lives on the strip, not the item, because reordering rebuilds the items under the pointer.
        _tabStrip.PointerMoved += OnTabStripPointerMoved;
        _tabStrip.PointerReleased += (_, _) => EndTabDrag();
        _tabStrip.PointerCaptureLost += (_, _) => EndTabDrag();
    }

    /// <summary>Rebuild the strip's items from the tabs. A handful of controls, so rebuilding is cheaper than diffing.</summary>
    private void RefreshTabStrip()
    {
        _tabStrip.IsVisible = _tabs.Count > 1;
        if (!_tabStrip.IsVisible)
        {
            _tabRow.Children.Clear();
            _tabStripSignature = null;
            return;
        }

        // Rebuild only when the set of tabs or a label changed; this runs on every keystroke.
        string signature = string.Join('\n', _tabs.Select(t => $"{t.GetHashCode()}|{t == _active}|{t.View.IsDirty}|{t.DisplayName}"));
        if (signature == _tabStripSignature && _tabRow.Children.Count == _tabs.Count)
        {
            return;
        }

        _tabStripSignature = signature;
        _tabRow.Children.Clear();
        foreach (var tab in _tabs)
        {
            _tabRow.Children.Add(BuildTabItem(tab));
        }

        SizeTabRow();
        Dispatcher.UIThread.Post(BringActiveTabIntoView, DispatcherPriority.Loaded);
    }

    /// <summary>The row fills the strip, or runs past it once every tab would otherwise be narrower than the minimum.</summary>
    private void SizeTabRow() => _tabRow.Width = TabRowWidth(_tabScroller.Bounds.Width, _tabs.Count);

    /// <summary>The width the tab row takes in a strip <paramref name="viewport"/> wide holding <paramref name="count"/> tabs.</summary>
    internal static double TabRowWidth(double viewport, int count) => Math.Max(viewport, count * MinTabWidth);

    private void BringActiveTabIntoView()
    {
        int index = _tabs.IndexOf(_active);
        if (!_tabStrip.IsVisible || index < 0 || _tabs.Count == 0)
        {
            return;
        }

        double width = _tabRow.Width / _tabs.Count;
        double left = index * width;
        double right = left + width;
        double viewport = _tabScroller.Bounds.Width;
        double x = _tabScroller.Offset.X;
        if (left < x)
        {
            x = left;
        }
        else if (right > x + viewport)
        {
            x = right - viewport;
        }

        _tabScroller.Offset = _tabScroller.Offset.WithX(Math.Max(0, x));
    }

    private Border BuildTabItem(DocumentTab tab)
    {
        var palette = Tokens.Active;
        bool active = tab == _active;

        var close = new Button
        {
            Content = "×",
            FontSize = 16,
            Width = 22,
            Height = 22,
            Padding = new Thickness(0),
            MinHeight = 0,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(4),
            Foreground = palette.MutedText,
            VerticalAlignment = VerticalAlignment.Center,
            Focusable = false,
        };
        ToolTip.SetTip(close, "Close Tab");
        close.Click += (_, e) =>
        {
            e.Handled = true;
            _ = CloseTabAsync(tab);
        };
        DockPanel.SetDock(close, Dock.Right);

        var label = new TextBlock
        {
            Text = (tab.View.IsDirty ? "● " : string.Empty) + tab.DisplayName,
            FontSize = 13,
            Foreground = active ? palette.Text : palette.MutedText,
            TextTrimming = TextTrimming.CharacterEllipsis,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 4, 0),
        };
        ToolTip.SetTip(label, tab.Path ?? "Untitled");

        var item = new Border
        {
            Background = active ? palette.Surface : Brushes.Transparent,
            BorderBrush = palette.SurfaceBorder,
            BorderThickness = new Thickness(0, 0, 1, 0),
            Padding = new Thickness(14, 7, 6, 7),
            Child = new DockPanel { Children = { close, label } },
            ContextMenu = BuildTabMenu(tab),
            Tag = tab,
        };

        // Left press selects (and may start a drag); middle click closes, as in a browser.
        item.PointerPressed += (_, e) =>
        {
            var point = e.GetCurrentPoint(item).Properties;
            if (point.IsMiddleButtonPressed)
            {
                e.Handled = true;
                _ = CloseTabAsync(tab);
            }
            else if (point.IsLeftButtonPressed && !_overlay.IsOpen)
            {
                _pressedTab = tab;
                _pressPoint = e.GetPosition(_tabRow);
                _dragging = false;
                e.Pointer.Capture(_tabStrip);
                if (tab != _active)
                {
                    SelectTab(tab);
                }
            }
        };

        return item;
    }

    private void OnTabStripPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_pressedTab is not { } tab || !_tabs.Contains(tab))
        {
            return;
        }

        var at = e.GetPosition(_tabRow);
        if (!_dragging && Math.Abs(at.X - _pressPoint.X) < DragThreshold)
        {
            return;
        }

        _dragging = true;
        double width = _tabRow.Bounds.Width / Math.Max(1, _tabs.Count);
        int to = Math.Clamp((int)(at.X / width), 0, _tabs.Count - 1);
        MoveTab(_tabs.IndexOf(tab), to);
    }

    private void EndTabDrag()
    {
        _pressedTab = null;
        _dragging = false;
    }

    private ContextMenu BuildTabMenu(DocumentTab tab)
    {
        bool hasFile = tab.Path is not null;
        var closeOthers = new MenuItem { Header = "Close Other Tabs", IsEnabled = _tabs.Count > 1 };
        closeOthers.Click += (_, _) => _ = CloseOtherTabsAsync(tab);
        var close = new MenuItem { Header = "Close Tab", InputGesture = CloseTabGesture };
        close.Click += (_, _) => _ = CloseTabAsync(tab);
        var copyPath = new MenuItem { Header = "Copy Path", IsEnabled = hasFile };
        copyPath.Click += (_, _) => _ = CopyPathAsync(tab);
        var reveal = new MenuItem { Header = OperatingSystem.IsMacOS() ? "Reveal in Finder" : "Show in Folder", IsEnabled = hasFile };
        reveal.Click += (_, _) => RevealInFileManager(tab);

        return new ContextMenu { Items = { close, closeOthers, new Separator(), copyPath, reveal } };
    }

    private async Task CopyPathAsync(DocumentTab tab)
    {
        if (tab.Path is not { } path || Clipboard is not { } clipboard)
        {
            return;
        }

        try
        {
            await clipboard.SetTextAsync(path);
        }
        catch (Exception)
        {
            // A clipboard write failure isn't worth an error dialog.
        }
    }

    /// <summary>Show the tab's file selected in Finder, Explorer, or (on Linux) its folder in the file manager.</summary>
    private static void RevealInFileManager(DocumentTab tab)
    {
        if (tab.Path is not { } path)
        {
            return;
        }

        try
        {
            if (OperatingSystem.IsMacOS())
            {
                Process.Start(new ProcessStartInfo("open", ["-R", path]) { UseShellExecute = false })?.Dispose();
            }
            else if (OperatingSystem.IsWindows())
            {
                Process.Start(new ProcessStartInfo("explorer.exe", ["/select," + path]) { UseShellExecute = false })?.Dispose();
            }
            else if (System.IO.Path.GetDirectoryName(path) is { } folder)
            {
                Process.Start(new ProcessStartInfo("xdg-open", [folder]) { UseShellExecute = false })?.Dispose();
            }
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            // No file manager to hand it to; nothing useful to say about it.
        }
    }
}
