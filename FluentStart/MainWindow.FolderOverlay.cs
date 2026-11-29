using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace FluentStart;

/// <summary>
/// Folder tiles work like the Windows 10 Start menu's: clicking one opens a section directly under the folder's row, which pushes the
/// tiles below it down. The section looks like any other group (a name header and a tile grid); its tiles are ordinary tiles that can be
/// rearranged, resized, recoloured and dragged in and out. Several folders can be open at once; click the folder tile again (or the chevron
/// in the section header) to close it. Double-click the name in the header (or use Rename in the folder's menu) to rename the folder.
/// The layout itself is done by <see cref="TilePanel"/> (see its section handling); this file opens, closes and animates the sections.
/// </summary>
public partial class MainWindow
{
    private void ToggleFolder(TileModel folder)
    {
        if (!folder.IsFolderTile) return;
        if (folder.IsOpen && !IsClosing(folder)) CloseFolder(folder, animate: true);
        else OpenFolder(folder, animate: true);
    }

    private readonly HashSet<TileModel> _closingFolders = new();
    private bool IsClosing(TileModel folder) => _closingFolders.Contains(folder);

    /// <summary>The section's element in the tile pane (null when the folder is closed or not on screen).</summary>
    private FrameworkElement? FindSection(TileModel folder)
    {
        var panels = new List<TilePanel>();
        CollectChildren(TilesScroll, panels);
        foreach (var panel in panels)
            foreach (UIElement child in panel.Children)
                if (child is ContentPresenter { Content: TileGroup g } cp && ReferenceEquals(g, folder.Items)) return cp;
        return null;
    }

    private void OpenFolder(TileModel folder, bool animate, bool beginRename = false)
    {
        _closingFolders.Remove(folder);
        bool wasOpen = folder.IsOpen;
        folder.IsOpen = true;                 // adds the section to the group's tile panel
        TilesScroll.UpdateLayout();           // creates it now, so its first frame is the collapsed one
        var section = FindSection(folder);
        if (section != null)
        {
            if (animate && Motion.Enabled && !wasOpen)
            {
                TilePanel.SetSectionProgress(section, 0);
                Motion.Run(section, TilePanel.SectionProgressProperty, 1, Motion.Normal, Motion.Enter, done: () => RevealSection(section));
            }
            else RevealSection(section);
        }
        if (beginRename) BeginGroupRename(folder.Items!);
    }

    /// <summary>Scrolls just enough to show the whole section (or as much as fits).</summary>
    private void RevealSection(FrameworkElement section)
    {
        if (!section.IsVisible || TilesScroll.ViewportHeight <= 0) return;
        try
        {
            var r = section.TransformToVisual(TilesScroll).TransformBounds(new Rect(0, 0, section.ActualWidth, section.ActualHeight));
            double overflow = r.Bottom - TilesScroll.ViewportHeight + 8;
            if (overflow > 0) TilesScroll.ScrollToVerticalOffset(TilesScroll.VerticalOffset + Math.Min(overflow, Math.Max(0, r.Top - 4)));
        }
        catch (InvalidOperationException) { }
    }

    private void CloseFolder(TileModel folder, bool animate)
    {
        if (!folder.IsOpen) return;
        if (folder.Items is { IsEditing: true } g) g.IsEditing = false;   // abandon a rename in progress
        var section = animate && Motion.Enabled ? FindSection(folder) : null;
        if (section == null)
        {
            _closingFolders.Remove(folder);
            folder.IsOpen = false;
            return;
        }
        _closingFolders.Add(folder);
        Motion.Run(section, TilePanel.SectionProgressProperty, 0, Motion.Fast, Motion.Exit, done: () =>
        {
            if (!_closingFolders.Remove(folder)) return;   // reopened meanwhile
            folder.IsOpen = false;
        });
    }

    private void CloseAllFoldersNow()
    {
        _closingFolders.Clear();
        _model.CloseAllFolders();
    }

    // ---------- the section's header ----------

    private void FolderHeader_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2 && ((FrameworkElement)sender).DataContext is TileGroup { IsFolderGroup: true } g)
        {
            e.Handled = true;
            BeginGroupRename(g);
        }
    }

    private void FolderHeader_RightClick(object sender, MouseButtonEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is not TileGroup { OwnerFolder: { } folder }) return;
        e.Handled = true;
        ShowFlyoutAtCursor(BuildFolderTileMenu(folder));
    }

    private List<FlyoutItem> BuildFolderTileMenu(TileModel tile)
    {
        return new List<FlyoutItem>
        {
            new()
            {
                Text = "Resize", Glyph = "\uE740",
                Children = System.Enum.GetValues<TileSize>().Select(size => new FlyoutItem
                {
                    Text = size.ToString(), IsChecked = tile.Size == size, Click = () => _model.Resize(tile, size)
                }).ToList()
            },
            BuildColorMenu(tile),
            // Renames in the section's header (deferred like BeginRename, so the closing menu does not steal focus back).
            new() { Text = "Rename", Glyph = "\uE8AC", Click = () => Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, new Action(() => OpenFolder(tile, animate: true, beginRename: true))) },
            FlyoutItem.Separator(),
            new() { Text = "Ungroup", Glyph = "\uE711", Click = () => _model.Ungroup(tile) },
            new() { Text = "Unpin folder", Glyph = "\uE77A", Click = () => _model.UnpinFolder(tile) }
        };
    }

    // ---------- helpers shared with the drag code ----------

    /// <summary>The tile's button inside the tile pane (null when it is not on screen).</summary>
    private FrameworkElement? FindTileButton(TileModel tile)
    {
        var panels = new List<TilePanel>();
        CollectChildren(TilesScroll, panels);
        foreach (var panel in panels)
            foreach (UIElement child in panel.Children)
                if (child is ContentPresenter { Content: TileModel m } cp && ReferenceEquals(m, tile)
                    && VisualTreeHelper.GetChildrenCount(cp) > 0 && VisualTreeHelper.GetChild(cp, 0) is FrameworkElement inner)
                    return inner;
        return null;
    }

    /// <summary>A short "pop" on a tile once the layout has settled: confirms a folder was made or joined.</summary>
    private void PopTile(TileModel? tile)
    {
        if (tile == null || !Motion.Enabled) return;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (FindTileButton(tile) is not { } el || !ReferenceEquals(el.RenderTransform, Transform.Identity)) return;
            var scale = new ScaleTransform(0.8, 0.8);
            el.RenderTransformOrigin = new Point(0.5, 0.5);
            el.RenderTransform = scale;
            Motion.Run(scale, ScaleTransform.ScaleYProperty, 1, Motion.Normal, Motion.Enter);
            Motion.Run(scale, ScaleTransform.ScaleXProperty, 1, Motion.Normal, Motion.Enter,
                done: () => { if (ReferenceEquals(el.RenderTransform, scale)) el.RenderTransform = Transform.Identity; });
        }));
    }
}
