using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Windows.Data;
using System.Windows.Threading;

namespace FluentStart;

// Items: the app ids of a folder saved by older versions (all Small); Children: the folder's tiles with their own sizes, colours and positions.
public sealed record TileData(string Id, TileSize Size, string? Color = null, string? Name = null, List<string>? Items = null, int? X = null, int? Y = null, bool Accent = false, List<TileData>? Children = null);
public sealed record GroupData(string Name, List<TileData> Tiles);
public sealed record UsageEntry(int Count, DateTime Last);
public sealed record Bundle(Dictionary<string, string> Renames, List<GroupData> Groups, List<string>? Hidden = null);

/// <summary>
/// Orders rows like the native list: "Most used"/"Recently added" first, then everything alphabetical with each folder
/// followed by its (expanded) children. While searching: best match first.
/// </summary>
internal sealed class RowComparer : IComparer
{
    private readonly bool _search;
    public RowComparer(bool search) { _search = search; }

    private static int Cmp(string a, string b) => string.Compare(a, b, StringComparison.CurrentCultureIgnoreCase);

    public int Compare(object? x, object? y)
    {
        var a = (ListRow)x!;
        var b = (ListRow)y!;

        if (_search)
        {
            int s = b.SearchScore.CompareTo(a.SearchScore);
            return s != 0 ? s : Cmp(a.SortName, b.SortName);
        }

        int rank = a.Rank.CompareTo(b.Rank);
        if (rank != 0) return rank;
        if (a.Rank < 2)
        {
            int order = a.SortOrder.CompareTo(b.SortOrder);
            return order != 0 ? order : Cmp(a.SortName, b.SortName);
        }

        var pa = a.SortChain;
        var pb = b.SortChain;
        for (int i = 0; i < Math.Min(pa.Length, pb.Length); i++)
        {
            int c = Cmp(pa[i], pb[i]);
            if (c != 0) return c;
        }
        int len = pa.Length.CompareTo(pb.Length);   // a folder comes before its children
        return len != 0 ? len : string.CompareOrdinal(a.App.Id, b.App.Id);
    }
}

public sealed class StartModel : Observable
{
    public const string MostUsed = "Most used";
    public const string RecentlyAdded = "Recently added";

    private readonly Settings _settings;
    private readonly Dictionary<string, string> _renames;
    private readonly Dictionary<string, UsageEntry> _usage;
    private readonly Dictionary<string, DateTime> _firstSeen;
    private readonly HashSet<string> _hidden;
    private readonly Dictionary<string, AppEntry> _byId = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ListRow> _mainRows = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ListRow> _folderRows = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<ListRow> _sectionRows = new();
    private readonly List<ListRow> _structRows = new();   // folder + app rows (everything except the Most used / Recently added shortcuts)
    private bool _seeded;
    private readonly DispatcherTimer _usageSaveTimer;
    private bool _usageDirty;
    private string _search = "";
    private int _tileColumns = 6;
    private bool _useIconColors;

    /// <summary>Real apps only (folders are separate rows with synthetic entries).</summary>
    public ObservableCollection<AppEntry> Apps { get; } = new();
    public RangeObservableCollection<ListRow> Rows { get; } = new();
    public ObservableCollection<TileGroup> Groups { get; } = new();
    public ICollectionView AppsView { get; }

    /// <summary>Tile grid width in small cells (even, 6-16).</summary>
    public int TileColumns
    {
        get => _tileColumns;
        set => Set(ref _tileColumns, TileLayout.Normalize(value));
    }

    /// <summary>When true, tiles use <see cref="AppEntry.TileBrush"/> instead of the system accent.</summary>
    public bool UseIconColors
    {
        get => _useIconColors;
        set => Set(ref _useIconColors, value);
    }

    /// <summary>Show each app's name on its tile (off = icon only).</summary>
    public bool ShowTileNames
    {
        get => _showTileNames;
        set
        {
            if (!Set(ref _showTileNames, value)) return;
            TileModel.NamesVisible = value;
            foreach (var tile in AllTiles()) tile.RefreshLabel();
        }
    }
    private bool _showTileNames = true;

    public bool IsSearching => !string.IsNullOrWhiteSpace(_search);

    /// <summary>True while searching with no matches (drives the empty-state text).</summary>
    public bool NoResults => IsSearching && AppsView.IsEmpty;

    public string SearchText
    {
        get => _search;
        set
        {
            string v = value ?? "";
            if (v == _search) return;
            bool was = IsSearching;
            _search = v;
            ApplySearchScores();
            if (IsSearching != was)
            {
                foreach (var r in Rows) r.FlatMode = IsSearching;
                ConfigureView(IsSearching);
            }
            else AppsView.Refresh();
            Raise(nameof(NoResults));
        }
    }

    public StartModel(Settings settings)
    {
        _settings = settings;
        _renames = new(Storage.Load<Dictionary<string, string>>("renames.json") ?? new(), StringComparer.OrdinalIgnoreCase);
        _usage = new(Storage.Load<Dictionary<string, UsageEntry>>("usage.json") ?? new(), StringComparer.OrdinalIgnoreCase);
        _hidden = new(Storage.Load<List<string>>("hidden.json") ?? new(), StringComparer.OrdinalIgnoreCase);
        var fs = Storage.Load<Dictionary<string, DateTime>>("firstseen.json");
        _seeded = fs != null;
        _firstSeen = new(fs ?? new(), StringComparer.OrdinalIgnoreCase);

        AppsView = CollectionViewSource.GetDefaultView(Rows);
        ConfigureView(false);
        AppsView.Filter = Match;

        var data = Storage.Load<List<GroupData>>("tiles.json");
        if (data != null)
            foreach (var g in data)
            {
                var grp = new TileGroup(g.Name);
                foreach (var t in g.Tiles) grp.Tiles.Add(TileFromData(t));
                Groups.Add(grp);
            }
        if (Groups.Count == 0) Groups.Add(new TileGroup("Pinned"));

        TileColumns = settings.TileColumns;
        // Migrate tiles that were saved without explicit positions (older files) into a packed layout.
        foreach (var g in AllGroups().ToList()) PackMissingPositions(g);
        UseIconColors = !System.Windows.SystemParameters.HighContrast;
        ShowTileNames = settings.ShowTileNames;

        _usageSaveTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _usageSaveTimer.Tick += (_, _) =>
        {
            _usageSaveTimer.Stop();
            if (_usageDirty)
            {
                _usageDirty = false;
                Storage.Save("usage.json", _usage);
                RefreshSections();
            }
        };
    }

    // ---------- list view (sorting / grouping / search) ----------

    private void ConfigureView(bool searching)
    {
        using (AppsView.DeferRefresh())
        {
            AppsView.GroupDescriptions.Clear();
            if (AppsView is ListCollectionView lcv) lcv.CustomSort = new RowComparer(searching);
            if (!searching) AppsView.GroupDescriptions.Add(new PropertyGroupDescription(nameof(ListRow.Group)));
        }
    }

    private bool Match(object o)
    {
        if (o is not ListRow r) return false;
        bool showHidden = _settings.ShowHiddenApps;
        if (IsSearching) return r.IsMain && r.SearchScore > 0 && (showHidden || !r.App.IsHidden);   // flat, ranked, folders hidden
        if (!r.IsTreeVisible) return false;                                                         // collapsed folders hide their children
        if (r.IsFolder) return showHidden || HasVisibleApp(r);                                      // folders whose apps are all hidden disappear
        return showHidden || !r.App.IsHidden;
    }

    private static bool HasVisibleApp(ListRow folder) =>
        folder.Children.Any(c => c.IsFolder ? HasVisibleApp(c) : !c.App.IsHidden);

    private void ApplySearchScores()
    {
        string q = _search.Trim();
        foreach (var r in Rows)
            r.SearchScore = r.IsMain && q.Length > 0 ? SearchScorer.Score(q, r.App.DisplayName, r.App.OriginalName) : 0;
    }

    // ---------- folders ----------

    public void ToggleFolder(ListRow folder)
    {
        if (!folder.IsFolder) return;
        folder.IsExpanded = !folder.IsExpanded;
        if (folder.App.IsFolder) folder.App.Icon = ShellIcons.GetFolderIcon(28, folder.IsExpanded);
        AppsView.Refresh();
    }

    public void CollapseAll()
    {
        bool any = false;
        foreach (var f in _folderRows.Values)
            if (f.IsExpanded) { f.IsExpanded = false; any = true; }
        if (any) AppsView.Refresh();
    }

    /// <summary>Recreates the folder + app rows from <see cref="Apps"/> (keeps which folders were expanded) and republishes the list once.</summary>
    private void RebuildRows()
    {
        var expanded = new HashSet<string>(_folderRows.Where(kv => kv.Value.IsExpanded).Select(kv => kv.Key), StringComparer.OrdinalIgnoreCase);

        foreach (var old in _structRows) old.Detach();
        _structRows.Clear();
        _mainRows.Clear();
        _folderRows.Clear();

        foreach (var app in Apps)
        {
            ListRow? parent = !string.IsNullOrEmpty(app.FolderPath) ? EnsureFolder(app.FolderPath!) : null;   // Start-menu folders are always shown as expandable rows
            var row = new ListRow(app, null, 0, parent) { FlatMode = IsSearching };
            _mainRows[app.Id] = row;
            _structRows.Add(row);
        }
        foreach (var kv in _folderRows)
            if (expanded.Contains(kv.Key)) kv.Value.IsExpanded = true;

        BuildSections();
        PublishRows();
    }

    /// <summary>One Reset notification instead of hundreds of Add/Remove calls.</summary>
    private void PublishRows()
    {
        Rows.ReplaceAll(_sectionRows.Concat(_structRows));
        if (IsSearching) ApplySearchScores();
        Raise(nameof(NoResults));
    }

    private ListRow EnsureFolder(string path)
    {
        if (_folderRows.TryGetValue(path, out var existing)) return existing;

        int cut = path.LastIndexOf('\\');
        ListRow? parent = cut > 0 ? EnsureFolder(path[..cut]) : null;
        string name = cut >= 0 ? path[(cut + 1)..] : path;

        var entry = new AppEntry("folder:" + path, name, isFolder: true);
        entry.Icon = ShellIcons.GetFolderIcon(28);
        var row = new ListRow(entry, null, 0, parent, isFolder: true) { FlatMode = IsSearching };
        _folderRows[path] = row;
        _structRows.Add(row);
        return row;
    }

    // ---------- catalog ----------

    private int _lastSignature;

    internal void ApplyCatalog(IEnumerable<AppCatalog.Item> items)
    {
        var list = items.ToList();

        // The catalog is re-read often (every time the menu opens after 30 s); skip all work when nothing changed.
        var hash = new HashCode();
        foreach (var it in list) { hash.Add(it.Id); hash.Add(it.Name); hash.Add(it.Path); hash.Add(it.Folder); }
        int signature = hash.ToHashCode();
        if (signature == _lastSignature && Apps.Count > 0) return;
        _lastSignature = signature;

        bool seed = !_seeded && list.Count > 0;
        bool firstSeenChanged = false;
        bool structure = false;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var it in list)
        {
            seen.Add(it.Id);
            if (_byId.TryGetValue(it.Id, out var existing))
            {
                existing.UpdateOriginal(it.Name);
                existing.Path = it.Path;
                if (!string.Equals(existing.FolderPath, it.Folder, StringComparison.Ordinal))
                {
                    existing.FolderPath = it.Folder;
                    structure = true;
                }
            }
            else
            {
                var n = new AppEntry(it.Id, it.Name) { Path = it.Path, FolderPath = it.Folder, IsHidden = _hidden.Contains(it.Id) };
                if (_renames.TryGetValue(it.Id, out var c)) n.CustomName = c;
                Apps.Add(n);
                _byId[it.Id] = n;
                structure = true;
            }
            if (!_firstSeen.ContainsKey(it.Id))
            {
                _firstSeen[it.Id] = seed ? DateTime.UtcNow.AddYears(-1) : DateTime.UtcNow;
                firstSeenChanged = true;
            }
        }
        if (seed) _seeded = true;

        for (int i = Apps.Count - 1; i >= 0; i--)
        {
            var a = Apps[i];
            if (seen.Contains(a.Id)) continue;
            Apps.RemoveAt(i);
            _byId.Remove(a.Id);
            structure = true;
        }

        if (structure) RebuildRows();
        ResolveTiles();

        if (firstSeenChanged) Storage.Save("firstseen.json", _firstSeen);
        if (!structure) RefreshSections();
    }

    /// <summary>Gives tiles without a saved position (older files) a packed one.</summary>
    private void PackMissingPositions(TileGroup g)
    {
        if (!g.Tiles.Any(t => t.Column < 0 || t.Row < 0)) return;
        var sizes = g.Tiles.Select(t => TilePacker.CellSize(t.Size)).ToList();
        var positions = TilePacker.Pack(sizes, TileColumns, out _);
        for (int i = 0; i < g.Tiles.Count && i < positions.Count; i++)
        {
            g.Tiles[i].Column = positions[i].X;
            g.Tiles[i].Row = positions[i].Y;
        }
        foreach (var t in g.Tiles) if (t.Column < 0) t.Column = 0;
        foreach (var t in g.Tiles) if (t.Row < 0) t.Row = 0;
    }

    /// <summary>Links tiles to their apps (null if not installed) and refreshes IsPinned flags.</summary>
    private void ResolveTiles()
    {
        var pinned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in AllTiles().ToList())
        {
            if (t.IsFolderTile) { EnsureFolderApp(t); continue; }
            t.App = _byId.TryGetValue(t.AppId, out var a) ? a : null;
            pinned.Add(t.AppId);
        }
        foreach (var a in Apps) a.IsPinned = pinned.Contains(a.Id);
    }

    // ---------- folder tiles ----------
    // A folder tile owns a TileGroup (TileModel.Items): its apps are ordinary tiles in a grid of their own, Small by default and resizable.
    // The Start menu's groups and those folder grids are handled by the same code wherever possible (see AllGroups / GroupOf).

    private readonly HashSet<string> _hookedFolderIcons = new();

    public AppEntry? FindApp(string id) => _byId.TryGetValue(id, out var a) ? a : null;

    /// <summary>Every tile grid: the groups, then the grid inside each folder tile.</summary>
    private IEnumerable<TileGroup> AllGroups()
    {
        foreach (var g in Groups)
        {
            yield return g;
            foreach (var t in g.Tiles)
                if (t.IsFolderTile) yield return t.Items!;
        }
    }

    /// <summary>Every tile, including folder tiles and the tiles inside them.</summary>
    private IEnumerable<TileModel> AllTiles() => AllGroups().SelectMany(g => g.Tiles);

    /// <summary>The tile grid (group or folder grid) that holds the tile.</summary>
    internal TileGroup? GroupOf(TileModel tile) => AllGroups().FirstOrDefault(g => g.Tiles.Contains(tile));

    /// <summary>The ordinary (non-folder) tile for the app, wherever it is, including inside a folder.</summary>
    internal TileModel? FindTile(string appId) => TileOfApp(appId);

    private TileModel? TileOfApp(string appId) =>
        AllTiles().FirstOrDefault(t => !t.IsFolderTile && string.Equals(t.AppId, appId, StringComparison.OrdinalIgnoreCase));

    /// <summary>The folder tile that contains the app, if any.</summary>
    public TileModel? FolderOf(string appId) =>
        Groups.SelectMany(g => g.Tiles).FirstOrDefault(t => t.IsFolderTile && t.Items!.Tiles.Any(c => string.Equals(c.AppId, appId, StringComparison.OrdinalIgnoreCase)));

    public IEnumerable<TileModel> FolderTiles => Groups.SelectMany(g => g.Tiles).Where(t => t.IsFolderTile);

    /// <summary>Closes every open folder (they start closed each time the menu opens).</summary>
    public void CloseAllFolders() { foreach (var f in FolderTiles) { f.IsOpen = false; f.Items!.IsEditing = false; } }

    private static List<(int Column, int Row, int W, int H)> Occupied(TileGroup group, TileModel? except = null) =>
        group.Tiles.Where(t => !ReferenceEquals(t, except))
                   .Select(t => (t.Column, t.Row, TilePacker.CellSize(t.Size).W, TilePacker.CellSize(t.Size).H)).ToList();

    /// <summary>Gives a folder tile its stand-in app (name + icon) and keeps the icon in step with its apps' icons.</summary>
    private void EnsureFolderApp(TileModel tile)
    {
        tile.App ??= new AppEntry(tile.AppId, string.IsNullOrWhiteSpace(tile.FolderName) ? "Folder" : tile.FolderName, isFolder: true);
        foreach (var id in tile.ChildIds)
        {
            if (!_byId.TryGetValue(id, out var child) || !_hookedFolderIcons.Add(tile.AppId + "|" + id)) continue;
            var captured = tile;
            child.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(AppEntry.Icon))
                    System.Windows.Application.Current?.Dispatcher.BeginInvoke(new Action(() => RefreshFolderIcon(captured)));
            };
        }
        RefreshFolderIcon(tile);
    }

    public void RefreshFolderIcon(TileModel tile)
    {
        if (tile.App == null || tile.Items == null) return;
        var icons = new List<System.Windows.Media.ImageSource?>();
        foreach (var child in tile.Items.Tiles.OrderBy(t => t.Row).ThenBy(t => t.Column))
            if (_byId.TryGetValue(child.AppId, out var app)) { icons.Add(app.Icon); if (icons.Count == 9) break; }   // reading Icon starts loading it
        tile.App.Icon = FolderIcons.Compose(icons);
    }

    /// <summary>
    /// A tile left or entered a folder: with fewer than two tiles left the folder dissolves (the last tile takes its place),
    /// otherwise its icon is refreshed.
    /// </summary>
    private void AfterFolderChanged(TileModel folder)
    {
        var group = GroupOf(folder);
        if (group == null) return;
        if (folder.Items!.Tiles.Count >= 2) { RefreshFolderIcon(folder); return; }

        int index = group.Tiles.IndexOf(folder);
        var (fc, fr) = (folder.Column, folder.Row);
        folder.IsOpen = false;
        var last = folder.Items.Tiles.FirstOrDefault();
        if (last != null) folder.Items.Tiles.Remove(last);
        group.Tiles.RemoveAt(index);
        if (last == null) return;

        last.Size = folder.Size;
        var (w, h) = TilePacker.CellSize(last.Size);
        var occupied = Occupied(group);
        var (cx, cy) = TilePacker.Fits(occupied, fc, fr, w, h, TileColumns) ? (fc, fr) : TilePacker.FindPosition(occupied, w, h, TileColumns);
        last.Column = cx;
        last.Row = cy;
        group.Tiles.Insert(Math.Min(index, group.Tiles.Count), last);
    }

    /// <summary>Takes the tile out of whichever grid holds it (dissolving its folder if that leaves fewer than two tiles).</summary>
    private void DetachTile(TileModel tile)
    {
        var g = GroupOf(tile);
        if (g == null) return;
        g.Tiles.Remove(tile);
        if (g.OwnerFolder is { } folder) AfterFolderChanged(folder);
    }

    /// <summary>
    /// Drops a tile or an app onto a tile: onto an ordinary tile it creates a folder of the two (in the target's place), onto a folder
    /// tile it joins it. Folders do not nest. Tiles inside a folder are Small. Returns the folder and whether it was just created.
    /// </summary>
    public (TileModel? Folder, bool Created) DropIntoTile(TileModel target, object payload)
    {
        var sourceTile = payload as TileModel;
        string? sourceId = sourceTile?.AppId ?? (payload as AppEntry)?.Id;
        if (sourceId == null || sourceTile?.IsFolderTile == true || payload is AppEntry { IsFolder: true }) return (null, false);
        if (sourceTile != null && ReferenceEquals(sourceTile, target)) return (null, false);
        if (!target.IsFolderTile && string.Equals(sourceId, target.AppId, StringComparison.OrdinalIgnoreCase)) return (null, false);

        var group = GroupOf(target);
        if (group == null || group.IsFolderGroup) return (null, false);   // folders do not nest

        var child = sourceTile ?? TileOfApp(sourceId);
        if (child != null && target.IsFolderTile && target.Items!.Tiles.Contains(child)) return (target, false);   // dropped back where it already is
        if (child != null) DetachTile(child);
        child ??= new TileModel(sourceId, TileSize.Small) { App = FindApp(sourceId) };
        child.Size = TileSize.Small;

        TileModel folder;
        bool created = false;
        if (target.IsFolderTile)
        {
            folder = target;
            var (x, y) = TilePacker.FindPosition(Occupied(folder.Items!), 1, 1, TileColumns);
            child.Column = x;
            child.Row = y;
            folder.Items!.Tiles.Add(child);
        }
        else
        {
            int index = group.Tiles.IndexOf(target);
            if (index < 0) return (null, false);
            folder = new TileModel("folder:" + Guid.NewGuid().ToString("N"), target.Size)
            {
                CustomColor = target.CustomColor, UseAccent = target.UseAccent, Column = target.Column, Row = target.Row
            };
            folder.InitFolder();
            target.Size = TileSize.Small;
            target.Column = 0; target.Row = 0;
            child.Column = 1; child.Row = 0;
            folder.Items!.Tiles.Add(target);
            folder.Items.Tiles.Add(child);
            group.Tiles[index] = folder;
            created = true;
        }
        ResolveTiles();
        RefreshFolderIcon(folder);
        SaveTilesInternal();
        return (folder, created);
    }

    /// <summary>Takes an app out of a folder; with <paramref name="keepAsTile"/> it comes back as a Small tile beside the folder.</summary>
    public void RemoveFromFolder(TileModel folder, string appId, bool keepAsTile = true)
    {
        var child = folder.Items?.Tiles.FirstOrDefault(t => string.Equals(t.AppId, appId, StringComparison.OrdinalIgnoreCase));
        var group = GroupOf(folder);
        if (child == null || group == null) return;

        folder.Items!.Tiles.Remove(child);
        if (keepAsTile)
        {
            child.Size = TileSize.Small;
            var (cx, cy) = TilePacker.FindPosition(Occupied(group), 1, 1, TileColumns);
            child.Column = cx;
            child.Row = cy;
            group.Tiles.Insert(group.Tiles.IndexOf(folder) + 1, child);
        }
        AfterFolderChanged(folder);
        ResolveTiles();
        SaveTilesInternal();
    }

    /// <summary>Replaces a folder tile with its tiles (sizes kept).</summary>
    public void Ungroup(TileModel folder)
    {
        var group = GroupOf(folder);
        if (group == null || folder.Items == null) return;
        int index = group.Tiles.IndexOf(folder);
        var (fc, fr) = (folder.Column, folder.Row);
        folder.IsOpen = false;
        group.Tiles.RemoveAt(index);
        int i = 0;
        foreach (var child in folder.Items.Tiles.OrderBy(t => t.Row).ThenBy(t => t.Column).ToList())
        {
            folder.Items.Tiles.Remove(child);
            var (w, h) = TilePacker.CellSize(child.Size);
            var occupied = Occupied(group);
            var (cx, cy) = TilePacker.FindPosition(occupied, w, h, TileColumns);
            if (i == 0 && TilePacker.Fits(occupied, fc, fr, w, h, TileColumns)) { cx = fc; cy = fr; }
            child.Column = cx;
            child.Row = cy;
            group.Tiles.Insert(Math.Min(index + i, group.Tiles.Count), child);
            i++;
        }
        ResolveTiles();
        SaveTilesInternal();
    }

    /// <summary>Removes a folder tile and unpins every app in it.</summary>
    public void UnpinFolder(TileModel folder)
    {
        folder.IsOpen = false;
        GroupOf(folder)?.Tiles.Remove(folder);
        PruneEmptyGroups();
        ResolveTiles();
        SaveTilesInternal();
    }

    /// <summary>Rebuilds the "Most used" / "Recently added" rows from usage + first-seen data and current settings.</summary>
    public void RefreshSections()
    {
        BuildSections();
        PublishRows();
    }

    private void BuildSections()
    {
        foreach (var old in _sectionRows) old.Detach();
        _sectionRows.Clear();

        int n = Math.Max(0, _settings.QuickItems);
        if (n == 0) return;

        bool Listed(string id) => _byId.TryGetValue(id, out var a) && (_settings.ShowHiddenApps || !a.IsHidden);

        if (_settings.ShowMostUsed)
        {
            int i = 0;
            foreach (var kv in _usage.Where(k => k.Value.Count > 0 && Listed(k.Key))
                                     .OrderByDescending(k => k.Value.Count).ThenByDescending(k => k.Value.Last).Take(n))
                AddSection(_byId[kv.Key], MostUsed, i++);
        }

        if (_settings.ShowRecentlyAdded)
        {
            DateTime cutoff = DateTime.UtcNow.AddDays(-7);
            int i = 0;
            foreach (var kv in _firstSeen.Where(k => k.Value > cutoff && Listed(k.Key))
                                         .OrderByDescending(k => k.Value).Take(n))
                AddSection(_byId[kv.Key], RecentlyAdded, i++);
        }
    }

    private void AddSection(AppEntry app, string section, int order)
    {
        _sectionRows.Add(new ListRow(app, section, order) { FlatMode = IsSearching });
    }

    // ---------- hide (overlay only; the shortcut/package is untouched) ----------

    public IEnumerable<AppEntry> HiddenApps => Apps.Where(a => a.IsHidden).OrderBy(a => a.DisplayName, StringComparer.CurrentCultureIgnoreCase);

    public void SetHidden(AppEntry app, bool hidden)
    {
        if (app.IsFolder) return;
        if (hidden) _hidden.Add(app.Id); else _hidden.Remove(app.Id);
        app.IsHidden = hidden;
        Storage.Save("hidden.json", _hidden.ToList());
        RefreshView();
    }

    public void ToggleHidden(AppEntry app) => SetHidden(app, !app.IsHidden);

    public void ClearHidden()
    {
        foreach (var a in Apps) a.IsHidden = false;
        _hidden.Clear();
        Storage.Save("hidden.json", _hidden.ToList());
        RefreshView();
    }

    /// <summary>Re-applies filters/sections after a settings change (e.g. "show hidden apps").</summary>
    public void RefreshView() => RefreshSections();   // republishing rows re-runs the filter, so hidden-app visibility updates too

    // ---------- rename ----------

    public void Rename(AppEntry app, string text)
    {
        if (app.IsFolder)
        {
            // a folder tile's stand-in app: the name is stored with the tile
            var folder = FolderTiles.FirstOrDefault(t => ReferenceEquals(t.App, app));
            if (folder == null) return;
            text = (text ?? "").Trim();
            folder.FolderName = text.Length == 0 ? "Folder" : text;
            app.CustomName = text.Length == 0 ? null : text;
            folder.Items!.Name = folder.FolderName;
            SaveTilesInternal();
            return;
        }
        text = (text ?? "").Trim();
        if (text.Length == 0 || text == app.OriginalName)
        {
            _renames.Remove(app.Id);
            app.CustomName = null;
        }
        else
        {
            _renames[app.Id] = text;
            app.CustomName = text;
        }
        Storage.Save("renames.json", _renames);
        AppsView.Refresh();
    }

    public void ClearRenames()
    {
        _renames.Clear();
        foreach (var a in Apps) a.CustomName = null;
        Storage.Save("renames.json", _renames);
        AppsView.Refresh();
    }

    public void ClearMostUsed()
    {
        _usage.Clear();
        Storage.Save("usage.json", _usage);
        RefreshSections();
    }

    public void ClearRecentlyAdded()
    {
        // Do not empty the dictionary: ApplyCatalog stamps every app without an entry as "first seen now",
        // so an empty map makes the whole catalog reappear under "Recently added" (immediately on the next
        // catalog change, and on every restart). Backdate the current apps instead, as the initial seed does.
        var old = DateTime.UtcNow.AddYears(-1);
        foreach (var id in _byId.Keys) _firstSeen[id] = old;
        Storage.Save("firstseen.json", _firstSeen);
        RefreshSections();
    }

    // ---------- tiles ----------

    public void Pin(AppEntry app) => PinAt(app, Groups[0], int.MaxValue);

    public void PinAt(AppEntry app, TileGroup group, int index, int column = -1, int row = -1)
    {
        if (app.IsFolder) return;
        if (app.IsPinned)
        {
            var existing = TileOfApp(app.Id);   // also finds it inside a folder
            if (existing != null)
            {
                var occ = Occupied(group, existing);
                var (cx, cy) = (column >= 0 && row >= 0)
                    ? TilePacker.FindPositionNear(occ, TilePacker.CellSize(existing.Size).W, TilePacker.CellSize(existing.Size).H, TileColumns, column, row)
                    : TilePacker.FindPosition(occ, TilePacker.CellSize(existing.Size).W, TilePacker.CellSize(existing.Size).H, TileColumns);
                MoveTile(existing, group, cx, cy);
                return;
            }
        }
        index = Math.Clamp(index, 0, group.Tiles.Count);
        var occupied = Occupied(group);
        var (x, y) = (column >= 0 && row >= 0)
            ? TilePacker.FindPositionNear(occupied, TilePacker.CellSize(TileSize.Small).W, TilePacker.CellSize(TileSize.Small).H, TileColumns, column, row)
            : TilePacker.FindPosition(occupied, TilePacker.CellSize(TileSize.Small).W, TilePacker.CellSize(TileSize.Small).H, TileColumns);
        var tile = new TileModel(app.Id, TileSize.Small) { App = app, Column = x, Row = y };
        group.Tiles.Insert(index, tile);
        app.IsPinned = true;
        if (group.OwnerFolder is { } owner) RefreshFolderIcon(owner);
        SaveTilesInternal();
    }

    public void MoveTile(TileModel tile, TileGroup target, int column, int row)
    {
        var src = GroupOf(tile);
        if (src == null) return;
        if (tile.IsFolderTile && target.IsFolderGroup) return;   // folders do not nest

        if (!ReferenceEquals(src, target))
        {
            if (target.IsFolderGroup) tile.Size = TileSize.Small;   // tiles entering a folder start Small
            src.Tiles.Remove(tile);
            target.Tiles.Add(tile);
        }
        var (w, h) = TilePacker.CellSize(tile.Size);
        tile.Column = Math.Clamp(column, 0, Math.Max(0, TileColumns - w));
        tile.Row = Math.Max(0, row);
        if (!ReferenceEquals(src, target) && src.OwnerFolder is { } from) AfterFolderChanged(from);
        if (target.OwnerFolder is { } into && GroupOf(into) != null) RefreshFolderIcon(into);
        ResolveTiles();
        PruneEmptyGroups();
        SaveTilesInternal();
    }

    public TileGroup AddGroup(string name)
    {
        var g = new TileGroup(name);
        Groups.Add(g);
        return g;
    }

    public void RenameGroup(TileGroup group, string name)
    {
        name = (name ?? "").Trim();
        if (name.Length == 0) return;
        if (group.OwnerFolder?.App is { } folderApp) { Rename(folderApp, name); return; }   // a folder's section header is the folder's name
        group.Name = name;
        SaveTilesInternal();
    }

    public void SaveTiles() => Storage.Save("tiles.json", SnapshotGroups());

    public void RemoveGroup(TileGroup group)
    {
        foreach (var t in group.Tiles.ToList())
        {
            if (t.App != null) t.App.IsPinned = false;
            group.Tiles.Remove(t);
        }
        if (Groups.Count == 1) Groups.Add(new TileGroup("Pinned"));
        Groups.Remove(group);
        ResolveTiles();
        SaveTilesInternal();
    }

    /// <summary>Removes empty groups except the first (which is the default pin target).</summary>
    public void PruneEmptyGroups()
    {
        for (int i = Groups.Count - 1; i >= 1; i--)
            if (Groups[i].Tiles.Count == 0) Groups.RemoveAt(i);
    }

    public void Unpin(string id)
    {
        foreach (var g in AllGroups().ToList())
            for (int i = g.Tiles.Count - 1; i >= 0; i--)
            {
                if (i >= g.Tiles.Count || g.Tiles[i].IsFolderTile || !string.Equals(g.Tiles[i].AppId, id, StringComparison.OrdinalIgnoreCase)) continue;
                g.Tiles.RemoveAt(i);
                if (g.OwnerFolder is { } folder) AfterFolderChanged(folder);
            }
        if (_byId.TryGetValue(id, out var a)) a.IsPinned = false;
        PruneEmptyGroups();
        SaveTilesInternal();
    }

    public void Resize(TileModel tile, TileSize size) { tile.Size = size; SaveTilesInternal(); }

    /// <summary>Sets the tile's background colour ("#RRGGBB"), or null to go back to the default.</summary>
    public void SetTileColor(TileModel tile, string? hex) { tile.UseAccent = false; tile.CustomColor = hex; SaveTilesInternal(); }

    public void SetTileAccent(TileModel tile) { tile.CustomColor = null; tile.UseAccent = true; SaveTilesInternal(); }

    public void ClearTiles()
    {
        foreach (var a in Apps) a.IsPinned = false;
        Groups.Clear();
        Groups.Add(new TileGroup("Pinned"));
        SaveTilesInternal();
    }

    public void CancelEdits()
    {
        foreach (var a in Apps) a.IsEditing = false;
        foreach (var g in Groups) g.IsEditing = false;
    }

    private List<GroupData> SnapshotGroups() =>
        Groups.Select(g => new GroupData(g.Name, g.Tiles.Select(TileToData).ToList())).ToList();

    private static TileData TileToData(TileModel t) =>
        new(t.AppId, t.Size, t.CustomColor, t.IsFolderTile ? t.FolderName : null, null, t.Column, t.Row, t.UseAccent,
            t.IsFolderTile ? t.Items!.Tiles.Select(TileToData).ToList() : null);

    private static TileModel TileFromData(TileData t)
    {
        var tile = new TileModel(t.Id, t.Size) { CustomColor = t.Color };
        if (t.Children != null || t.Items != null)
        {
            tile.FolderName = string.IsNullOrWhiteSpace(t.Name) ? "Folder" : t.Name!;
            tile.InitFolder();
            if (t.Children != null) foreach (var c in t.Children) tile.Items!.Tiles.Add(TileFromData(c));
            else foreach (var id in t.Items!) tile.Items!.Tiles.Add(new TileModel(id, TileSize.Small));   // older files: positions are packed after loading
        }
        tile.Column = t.X ?? -1;
        tile.Row = t.Y ?? -1;
        tile.UseAccent = t.Accent;
        return tile;
    }

    public void SaveTilesInternal() => Storage.Save("tiles.json", SnapshotGroups());

    // ---------- export / import (renames + tile layout) ----------

    public bool Export(string path) =>
        Storage.SaveTo(path, new Bundle(new Dictionary<string, string>(_renames), SnapshotGroups(), _hidden.ToList()));

    /// <summary>Merges renames from the file and replaces the tile layout with the file's.</summary>
    public bool Import(string path)
    {
        var b = Storage.LoadFrom<Bundle>(path);
        if (b == null) return false;

        if (b.Renames != null)
            foreach (var kv in b.Renames) _renames[kv.Key] = kv.Value;
        foreach (var a in Apps) a.CustomName = _renames.TryGetValue(a.Id, out var c) ? c : null;
        Storage.Save("renames.json", _renames);

        if (b.Hidden != null)
        {
            foreach (var id in b.Hidden) _hidden.Add(id);
            foreach (var a in Apps) a.IsHidden = _hidden.Contains(a.Id);
            Storage.Save("hidden.json", _hidden.ToList());
        }

        Groups.Clear();
        foreach (var g in b.Groups ?? new List<GroupData>())
        {
            var grp = new TileGroup(g.Name);
            foreach (var t in g.Tiles ?? new List<TileData>()) grp.Tiles.Add(TileFromData(t));
            Groups.Add(grp);
        }
        if (Groups.Count == 0) Groups.Add(new TileGroup("Pinned"));
        foreach (var g in AllGroups().ToList()) PackMissingPositions(g);

        ResolveTiles();
        SaveTilesInternal();
        AppsView.Refresh();
        return true;
    }

    // ---------- launch ----------

    public void Launch(AppEntry a)
    {
        if (a.IsFolder) return;
        RecordUsage(a);
        try
        {
            // The same activation path the native Start uses: the AppsFolder item (works for Store apps, desktop apps and AutoGenerated entries).
            Process.Start(new ProcessStartInfo("explorer.exe", "shell:AppsFolder\\" + a.Id) { UseShellExecute = true });
        }
        catch (Exception ex) { Log.Warn("Launch failed: " + a.Id, ex); }
    }

    public int UsageCount(string id) => _usage.TryGetValue(id, out var u) ? u.Count : 0;

    internal void RecordUsage(AppEntry a)
    {
        var cur = _usage.TryGetValue(a.Id, out var u) ? u : new UsageEntry(0, DateTime.MinValue);
        _usage[a.Id] = new UsageEntry(cur.Count + 1, DateTime.UtcNow);
        _usageDirty = true;
        _usageSaveTimer.Stop();
        _usageSaveTimer.Start();
    }

    /// <summary>Flush pending usage saves immediately (call on shutdown).</summary>
    public void FlushUsage()
    {
        _usageSaveTimer.Stop();
        if (_usageDirty)
        {
            _usageDirty = false;
            Storage.Save("usage.json", _usage);
            RefreshSections();
        }
    }
}
