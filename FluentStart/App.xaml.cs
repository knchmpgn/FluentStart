using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using FluentStart.Native;
using Microsoft.Win32;

namespace FluentStart;

public partial class App : Application
{
    // No dotted/black keyboard-focus rectangle on any control. Must run before the first control is created, and must never be
    // able to stop the app from starting: a failure here only means the default focus rectangle stays.
    static App()
    {
        try
        {
            FrameworkElement.FocusVisualStyleProperty.OverrideMetadata(typeof(System.Windows.Controls.Control), new FrameworkPropertyMetadata((Style?)null));
        }
        catch (Exception ex)
        {
            Log.Warn("Could not disable the keyboard focus rectangle globally", ex);
        }
    }

    private static readonly string[] HighContrastKeys =
        { "Brush.Text", "Brush.TextSecondary", "Brush.Hover", "Brush.TileHover", "Brush.TileHoverInnerStroke", "Brush.Pressed", "Brush.Overlay", "Brush.Stroke", "Brush.WindowBg",
          "Brush.Flyout", "Brush.Control", "Brush.ControlHover", "Brush.ControlStroke", "Brush.ScrollThumb", "Brush.Divider" };

    private Mutex? _mutex;
    private Settings _settings = new();
    private StartModel _model = null!;
    private MainWindow _win = null!;
    private SettingsWindow? _settingsWin;
    private InputHooks? _hooks;
    private readonly StartButtonLocator _locator = new();
    private Tray? _tray;
    private DispatcherTimer? _locatorTimer, _watchTimer;
    private readonly List<FileSystemWatcher> _watchers = new();
    private DateTime _lastCatalog = DateTime.MinValue;
    private bool _dark = true;

    protected override void OnStartup(StartupEventArgs e)
    {
        bool created;
        try { _mutex = new Mutex(true, @"Local\FluentStart.Singleton", out created); }
        catch (UnauthorizedAccessException) { created = false; }   // the name is owned by an elevated instance (e.g. the logon task): FluentStart is already running
        if (!created)
        {
            // Not the running instance: say so in the log so this exit is never mistaken for the real one quitting.
            Log.Info($"Another FluentStart is already running; this launch (pid={Environment.ProcessId}) exits.");
            Shutdown();
            return;
        }

        // Fully portable: settings and data live next to the exe and never fall back to %AppData%. Say so instead of silently splitting them.
        if (Storage.WriteError != null)
        {
            MessageBox.Show(Storage.WriteError, "FluentStart", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
            return;
        }
        base.OnStartup(e);

        DispatcherUnhandledException += (_, a) =>
        {
            Log.Warn("Unhandled UI exception", a.Exception);
            a.Handled = true;
            if (_tray != null) return;   // started fine: keep running

            // Startup did not finish (no tray icon yet): say so instead of leaving an invisible, useless process behind.
            MessageBox.Show("FluentStart could not start:\n\n" + a.Exception.Message + "\n\nDetails were written to " +
                            Path.Combine(Storage.DataDir, "log.txt"), "FluentStart", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        };
        AppDomain.CurrentDomain.UnhandledException += (_, a) => Log.Warn($"Unhandled exception (terminating={a.IsTerminating}): " + a.ExceptionObject);
        TaskScheduler.UnobservedTaskException += (_, a) => { Log.Warn("Unobserved task exception", a.Exception); a.SetObserved(); };
        SessionEnding += (_, a) => Log.Info("Session ending: " + a.ReasonSessionEnding);

        bool dumpTaskbar = e.Args.Contains("--dump-taskbar", StringComparer.OrdinalIgnoreCase);
        bool dumpApps = e.Args.Contains("--dump-apps", StringComparer.OrdinalIgnoreCase);
        bool dumpEverything = e.Args.Contains("--dump-everything", StringComparer.OrdinalIgnoreCase);
        string? menuArg = e.Args.FirstOrDefault(x => x.StartsWith("--dump-appmenu", StringComparison.OrdinalIgnoreCase));
        if (dumpTaskbar || dumpApps || dumpEverything || menuArg != null)
        {
            string? filter = menuArg != null && menuArg.Contains('=') ? menuArg[(menuArg.IndexOf('=') + 1)..] : null;
            _ = RunDiagnosticsAsync(dumpTaskbar, dumpApps, dumpEverything, menuArg != null, filter);
            return;
        }

        bool noHooks = e.Args.Contains("--no-hooks", StringComparer.OrdinalIgnoreCase);
        bool safe = e.Args.Contains("--safe", StringComparer.OrdinalIgnoreCase);
        Log.Info($"Starting (pid={Environment.ProcessId}, elevated={IsElevated()}, noHooks={noHooks}, safe={safe})");

        _settings = safe ? new Settings { Persist = false } : (Storage.Load<Settings>("settings.json") ?? new Settings());
        _model = new StartModel(_settings);
        ApplyTheme();

        _win = new MainWindow(_model, _settings);
        _win.PrepareHandle(_dark);
        _win.MenuShowing += () =>
        {
            // Native enumeration is cheap, so refresh sooner (catches Store-app installs/uninstalls the .lnk watcher can't see).
            _ = RefreshStartButtonAsync(full: false);
            const double maxAgeMinutes = 0.5;
            if ((DateTime.UtcNow - _lastCatalog).TotalMinutes > maxAgeMinutes) _ = RefreshCatalogAsync();
        };
        _win.SettingsRequested += OpenSettings;
        _win.TaskbarCreated += async () =>
        {
            await RefreshStartButtonAsync();
            await Task.Delay(2000);
            await RefreshStartButtonAsync();
        };

        var cache = AppCatalog.LoadCache();
        if (cache != null) _model.ApplyCatalog(cache);
        _ = RefreshCatalogAsync();
        WatchStartMenuFolders();

        // First lookup runs in the background (it used to block the UI thread for the whole UI Automation search). The Start-button hook stays off
        // until the button is found (EnableStartButton below), so nothing is swallowed before its position is known.
        _ = RefreshStartButtonAsync();
        string? hookWarning = null;
        // The cheap poll only re-reads one property of the known button element. It has to be frequent: with a centered taskbar the Start button
        // moves whenever an app opens or closes, and a click on a stale rectangle falls through to the native Start menu.
        _locatorTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _locatorTimer.Tick += (_, _) => _ = RefreshStartButtonAsync(full: false);
        _locatorTimer.Start();

        // A miss on the very first lookup is normal when FluentStart starts together with Explorer (the taskbar's UI is not built yet);
        // the poll above picks the button up within seconds. Only warn if it is still missing after a grace period, and log what the
        // taskbar actually exposes so the cause can be read from log.txt.
        if (_settings.EnableStartButton && !_locator.Found)
        {
            var graceTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(12) };
            graceTimer.Tick += async (_, _) =>
            {
                graceTimer.Stop();
                if (_locator.Found) return;
                await RefreshStartButtonAsync();   // one last full search
                if (_locator.Found) return;
                _ = Task.Run(Diagnostics.DumpTaskbar);
                MessageBox.Show("FluentStart could not verify the taskbar Start button. It will leave the native Start button working until the button can be located.\n\nWhat the taskbar exposes was written to " +
                                Path.Combine(Storage.DataDir, "log.txt"), "FluentStart", MessageBoxButton.OK, MessageBoxImage.Warning);
            };
            graceTimer.Start();
        }

        if (!noHooks)
        {
            _hooks = new InputHooks(_locator)
            {
                EnableWinKey = _settings.EnableWinKey,
                EnableStartButton = _settings.EnableStartButton && _locator.Found
            };
            _hooks.Trigger += () => Dispatcher.BeginInvoke(new Action(_win.Toggle));   // runs on the hook thread
            _hooks.SearchTrigger += () => Dispatcher.BeginInvoke(new Action(() => { _win.SearchOnShow = true; _win.Toggle(); }));
            _hooks.GlobalMouseDown += (x, y) => Dispatcher.BeginInvoke(new Action(() => _win.HandleGlobalMouseDown(x, y)));
            if (!_hooks.Start())
            {
                Log.Warn("Input hooks are not active");
                _hooks.Dispose();
                _hooks = null;
                hookWarning = "FluentStart could not install its system input hooks. Windows key and taskbar Start interception are disabled, so the native Start menu remains available.";
            }
        }

        _tray = new Tray(_settings,
            settingsChanged: OnSettingsChanged,
            showStart: () => _win.Toggle(),
            hideStart: _win.HideMenu,
            openSettings: OpenSettings,
            refreshApps: () => _ = RefreshCatalogAsync(),
            clearIcons: IconCache.Clear,
            exit: ExitApp,
            status: () => (_hooks?.Installed == true ? "Hooks: on" : "Hooks: off")
                          + " | " + (_locator.Found ? "Start button: found" : "Start button: not found"));

        if (hookWarning != null)
            Dispatcher.BeginInvoke(new Action(() => MessageBox.Show(hookWarning, "FluentStart", MessageBoxButton.OK, MessageBoxImage.Warning)));

        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
    }

    private int _prefPending;

    // Windows raises several UserPreferenceChanged events for one change (an accent colour switch sends a burst). Re-applying the
    // whole theme for each was wasted work, so a burst is collapsed into one pass that runs once the UI thread is idle.
    private void OnUserPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e)
    {
        if (Interlocked.Exchange(ref _prefPending, 1) == 1) return;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            Interlocked.Exchange(ref _prefPending, 0);   // reset first: an event arriving during the pass schedules the next one
            ApplyTheme();
            _win.ApplyAppearance(_dark);
            _win.ApplyFonts();
        }));
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e) => _ = RefreshStartButtonAsync();

    private async Task RefreshStartButtonAsync(bool full = true)
    {
        await _locator.Refresh(full);
        if (_hooks != null)
            _hooks.EnableStartButton = _settings.EnableStartButton && _locator.Found;
    }

    // ---------- diagnostics ----------

    private async Task RunDiagnosticsAsync(bool taskbar, bool apps, bool everything, bool appMenu, string? menuFilter)
    {
        try
        {
            if (taskbar) await Task.Run(Diagnostics.DumpTaskbar);
            if (apps) await Diagnostics.DumpAppsAsync();
            if (everything) await Diagnostics.DumpEverythingAsync();
            if (appMenu) await Diagnostics.DumpAppMenusAsync(menuFilter);
        }
        finally
        {
            MessageBox.Show("Diagnostics written to:\n" + Path.Combine(Storage.DataDir, "log.txt"), "FluentStart");
            Shutdown();
        }
    }

    // ---------- catalog ----------

    private bool _catalogBusy, _catalogAgain;

    /// <summary>
    /// One scan at a time (UI thread only). A request that arrives mid-scan - e.g. the menu opened during the startup scan, or a
    /// shortcut changed while scanning - is not run in parallel; it re-runs once the current scan is done, so no change is missed.
    /// </summary>
    private async Task RefreshCatalogAsync()
    {
        if (_catalogBusy) { _catalogAgain = true; return; }
        _catalogBusy = true;
        try
        {
            do
            {
                _catalogAgain = false;
                try
                {
                    var items = await AppCatalog.QueryAsync(true);
                    if (items.Count > 0) { _model.ApplyCatalog(items); _lastCatalog = DateTime.UtcNow; }
                }
                catch (Exception ex) { Log.Warn("Catalog refresh failed", ex); }
            } while (_catalogAgain);
        }
        finally { _catalogBusy = false; }
    }

    /// <summary>Refresh the app list shortly after Start-menu shortcuts are added/removed (debounced).</summary>
    private void WatchStartMenuFolders()
    {
        _watchTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _watchTimer.Tick += (_, _) => { _watchTimer.Stop(); _ = RefreshCatalogAsync(); };

        void Kick() => Dispatcher.BeginInvoke(new Action(() => { _watchTimer.Stop(); _watchTimer.Start(); }));

        foreach (var folder in new[]
                 {
                     Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms),
                     Environment.GetFolderPath(Environment.SpecialFolder.Programs)
                 })
        {
            try
            {
                if (!Directory.Exists(folder)) continue;

                // One watcher per root (was three, one per extension - each with its own handle and buffer receiving every event).
                // FileName-only: nothing here cares about content/timestamp changes.
                var w = new FileSystemWatcher(folder)
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.FileName,
                    EnableRaisingEvents = true
                };
                w.Created += (_, e) => { if (IsShortcutFile(e.Name)) Kick(); };
                w.Deleted += (_, e) => { if (IsShortcutFile(e.Name)) Kick(); };
                w.Renamed += (_, e) => { if (IsShortcutFile(e.Name) || IsShortcutFile(e.OldName)) Kick(); };
                w.Error += (_, _) => Kick();   // buffer overflow (big installer): events were lost, so just rescan
                _watchers.Add(w);
            }
            catch (Exception ex) { Log.Warn("Watcher failed: " + folder, ex); }
        }
    }

    private static bool IsShortcutFile(string? name)
    {
        string ext = Path.GetExtension(name ?? "");
        return ext.Equals(".lnk", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".url", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".appref-ms", StringComparison.OrdinalIgnoreCase);
    }

    // ---------- settings / theme ----------

    private void OpenSettings()
    {
        if (_settingsWin != null) { _settingsWin.Activate(); return; }
        _settingsWin = new SettingsWindow(_model, _settings, OnSettingsChanged,
            clearIcons: IconCache.Clear,
            resetRenames: _model.ClearRenames,
            resetTiles: _model.ClearTiles,
            export: _model.Export,
            import: _model.Import);
        _settingsWin.Closed += (_, _) => _settingsWin = null;
        _settingsWin.Show();
    }

    private void OnSettingsChanged()
    {
        ApplyTheme();
        _model.TileColumns = _settings.TileColumns;
        _model.UseIconColors = !SystemParameters.HighContrast;
        _model.ShowTileNames = _settings.ShowTileNames;
        _win.ApplyAppearance(_dark);
        _settingsWin?.ReapplyAppearance();
        _settingsWin?.SyncTheme(_dark);
        _win.ApplyViewSettings();
        _win.ApplyFonts();
        _settingsWin?.ApplyFonts();
        _model.RefreshView();   // hidden-app visibility, sections
        _tray?.ApplyVisibility();   // "Hide tray icon" used to take effect only after a restart
        if (_hooks != null)
        {
            _hooks.EnableWinKey = _settings.EnableWinKey;
            _hooks.EnableStartButton = _settings.EnableStartButton && _locator.Found;
        }
        // (RefreshView() above already republished the sections; a second RefreshSections() rebuilt the whole list again.)
    }

    private void ApplyTheme()
    {
        _dark = _settings.Theme switch
        {
            ThemeChoice.Light => false,
            ThemeChoice.Dark => true,
            _ => SystemUsesDark()
        };
        Appearance.Dark = _dark;
        Appearance.Backdrop = _settings.Backdrop;

        ThemeMode = _dark ? ThemeMode.Dark : ThemeMode.Light;   // Fluent control styles (.NET 9, experimental)
        ApplyThemeDictionaries(_dark);

        foreach (var k in HighContrastKeys) Resources.Remove(k);

        // Every accent-colored element uses the system accent (and its WinUI shades), never a fixed color.
        var accent = AccentPalette.Read();
        var fill = AccentPalette.Fill(accent, _dark);          // controls: Light2 on dark, Dark1 on light (WinUI "AccentFillColorDefault")
        Resources["Brush.Accent"] = Frozen(fill);
        Resources["Brush.AccentHover"] = Frozen(Color.FromArgb(0xE6, fill.R, fill.G, fill.B));
        Resources["Brush.AccentPressed"] = Frozen(Color.FromArgb(0xCC, fill.R, fill.G, fill.B));
        Resources["Brush.OnAccent"] = Frozen(AccentPalette.On(fill));
        Resources["Brush.AccentTile"] = Frozen(accent.Accent);   // tiles use the raw accent, as the Windows 10 Start did

        if (SystemParameters.HighContrast)
        {
            Resources["Brush.Text"] = SystemColors.WindowTextBrush;
            Resources["Brush.TextSecondary"] = SystemColors.GrayTextBrush;
            Resources["Brush.Hover"] = SystemColors.ControlLightBrush;
            Resources["Brush.TileHover"] = SystemColors.WindowBrush;
            Resources["Brush.TileHoverInnerStroke"] = SystemColors.WindowTextBrush;
            Resources["Brush.Pressed"] = SystemColors.ControlDarkBrush;
            Resources["Brush.Overlay"] = SystemColors.WindowBrush;
            Resources["Brush.Stroke"] = SystemColors.WindowTextBrush;
            Resources["Brush.WindowBg"] = SystemColors.WindowBrush;
            Resources["Brush.Flyout"] = SystemColors.WindowBrush;
            Resources["Brush.Control"] = SystemColors.ControlLightBrush;
            Resources["Brush.ControlHover"] = SystemColors.ControlBrush;
            Resources["Brush.ControlStroke"] = SystemColors.WindowTextBrush;
            Resources["Brush.ScrollThumb"] = SystemColors.WindowTextBrush;
            Resources["Brush.Divider"] = SystemColors.WindowTextBrush;
            Resources["Brush.Accent"] = SystemColors.HighlightBrush;
            Resources["Brush.AccentHover"] = SystemColors.HighlightBrush;
            Resources["Brush.AccentPressed"] = SystemColors.HighlightBrush;
            Resources["Brush.OnAccent"] = SystemColors.HighlightTextBrush;
            Resources["Brush.AccentTile"] = SystemColors.HighlightBrush;
        }

        // Default tile label = black or white, whichever contrasts more with the accent tile. Tiles with their own colour (from the icon or
        // picked in the menu) set their label per tile in MainWindow.xaml.
        Resources["Brush.TileLabel"] = SystemParameters.HighContrast ? SystemColors.HighlightTextBrush
            : Frozen(TileColors.OnColor(accent.Accent));
    }

    /// <summary>
    /// Swaps the Dark/Light token dictionary. Found by source, never by index: setting <c>ThemeMode</c> makes WPF insert its own
    /// dictionaries into <c>MergedDictionaries</c>, which shifts indexes - replacing "index 0" then replaced the wrong dictionary and
    /// left the startup (dark) tokens active, giving light text on light surfaces. FluentStart's control styles are re-attached last so
    /// they win over any built-in theme styles.
    /// </summary>
    private void ApplyThemeDictionaries(bool dark)
    {
        var merged = Resources.MergedDictionaries;
        static bool Is(ResourceDictionary d, string file) =>
            d.Source?.OriginalString.EndsWith(file, StringComparison.OrdinalIgnoreCase) == true;

        foreach (var d in merged.Where(d => Is(d, "Themes/Dark.xaml") || Is(d, "Themes/Light.xaml")).ToList()) merged.Remove(d);

        var styles = merged.FirstOrDefault(d => Is(d, "Themes/Fluent.xaml"));
        if (styles != null) merged.Remove(styles);
        else styles = new ResourceDictionary { Source = new Uri("pack://application:,,,/Themes/Fluent.xaml") };

        merged.Add(new ResourceDictionary { Source = new Uri($"pack://application:,,,/Themes/{(dark ? "Dark" : "Light")}.xaml") });
        merged.Add(styles);

        // Self-check (written to data/log.txt): the active text token must contrast with the selected theme.
        if (TryFindResource("Brush.Text") is SolidColorBrush text)
        {
            double lum = AccentPalette.Luminance(text.Color);
            Log.Info($"Theme applied: dark={dark}, Brush.Text={text.Color}, dictionaries={merged.Count}");
            if (dark ? lum < 0.5 : lum > 0.5) Log.Warn("Theme tokens do not match the selected theme (text token has the wrong brightness)");
        }
    }

    private static SolidColorBrush Frozen(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    /// <summary>
    /// "Auto" follows the Windows (system) mode, which is what the taskbar and native Start use (SystemUsesLightTheme),
    /// falling back to the apps mode if that value is missing.
    /// </summary>
    private static bool SystemUsesDark()
    {
        const string key = @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
        if (Registry.GetValue(key, "SystemUsesLightTheme", null) is int sys) return sys == 0;
        return Registry.GetValue(key, "AppsUseLightTheme", 1) is int apps && apps == 0;
    }

    // ---------- exit ----------

    private void ExitApp()
    {
        _model.FlushUsage();
        _settingsWin?.Close();
        _win.AllowClose = true;
        _win.Close();
        Shutdown();
    }

    /// <summary>Get current dark mode state for syncing settings window.</summary>
    public bool GetDarkMode() => _dark;

    private static bool IsElevated()
    {
        try
        {
            using var id = System.Security.Principal.WindowsIdentity.GetCurrent();
            return new System.Security.Principal.WindowsPrincipal(id).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
        }
        catch { return false; }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (_tray != null) Log.Info($"Exiting (pid={Environment.ProcessId}, code={e.ApplicationExitCode})");   // only the fully started instance
        _hooks?.Dispose();
        _hooks = null;
        _tray?.Dispose();
        _tray = null;
        _locatorTimer?.Stop();
        _watchTimer?.Stop();
        foreach (var watcher in _watchers) watcher.Dispose();
        _watchers.Clear();
        SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
        SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        _mutex?.Dispose();
        base.OnExit(e);
    }
}
