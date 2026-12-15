using System;
using System.Collections.Generic;
using System.Threading;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Automation;

namespace FluentStart.Native;

/// <summary>
/// Finds the screen rectangles (physical pixels) of Start buttons on the primary and secondary taskbars via UI Automation
/// and caches them, so the mouse hook only needs cheap rectangle tests.
/// </summary>
internal sealed class StartButtonLocator
{
    public sealed record Box(int L, int T, int R, int B);

    private volatile Box[] _boxes = Array.Empty<Box>();
    private int _busy;
    private volatile bool _fullRequested;

    public Box[] Current => _boxes;
    public bool Found => _boxes.Length > 0;

    // The Start button's UIA element per taskbar window. Searching the whole taskbar tree (a cross-process UIA walk) is expensive;
    // re-reading one property of a known element is cheap, so the frequent poll only does that and the tree search runs rarely.
    // Only touched inside Refresh, which never runs concurrently (_busy).
    private readonly Dictionary<IntPtr, AutomationElement> _elements = new();

    // Last rectangle successfully read per taskbar window. A lookup that misses (taskbar busy or rebuilding its UI, a transient UIA error)
    // keeps the previous rectangle instead of wiping it: wiping it disabled the Start-button hook, so the click fell through to the native
    // Start menu until a later poll succeeded. An entry is dropped only when its taskbar window no longer exists.
    private readonly Dictionary<IntPtr, Box> _lastGood = new();

    private long _lastFullTick;
    private const long FullSearchEveryMs = 30_000;   // even the periodic poll re-searches every ~30 s, so a re-created button is never trusted for long

    /// <param name="full">True (default): search the taskbar tree. False: reuse the known button element and only re-read its rectangle
    /// (a full search still runs when one is overdue). A full request that arrives while a pass is running is not dropped: it runs next.</param>
    public Task Refresh(bool full = true)
    {
        if (full) _fullRequested = true;
        if (Interlocked.Exchange(ref _busy, 1) == 1) return Task.CompletedTask;
        return Task.Run(() =>
        {
            try
            {
                do
                {
                    bool doFull = _fullRequested || Environment.TickCount64 - _lastFullTick >= FullSearchEveryMs;
                    _fullRequested = false;
                    if (doFull) { _elements.Clear(); _lastFullTick = Environment.TickCount64; }
                    Scan();
                } while (_fullRequested);
            }
            catch (Exception ex) { Log.WarnOnce("locator", "Start button lookup failed", ex); }   // keep the last known rectangles
            finally
            {
                Interlocked.Exchange(ref _busy, 0);
                if (_fullRequested) _ = Refresh(false);   // a request slipped in between the last check and releasing the guard
            }
        });
    }

    private void Scan()
    {
        var present = new HashSet<IntPtr>();

        IntPtr tray = NativeMethods.FindWindow("Shell_TrayWnd", null);
        if (tray != IntPtr.Zero) Probe(tray, present);

        // Secondary-monitor taskbars. Whether they host a Start button at all is unverified.
        IntPtr sec = IntPtr.Zero;
        while ((sec = NativeMethods.FindWindowEx(IntPtr.Zero, sec, "Shell_SecondaryTrayWnd", null)) != IntPtr.Zero)
            Probe(sec, present);

        foreach (var gone in _lastGood.Keys.Where(h => !present.Contains(h)).ToList())
        {
            _lastGood.Remove(gone);
            _elements.Remove(gone);
        }
        _boxes = _lastGood.Values.ToArray();
    }

    private void Probe(IntPtr taskbarHwnd, HashSet<IntPtr> present)
    {
        present.Add(taskbarHwnd);
        try
        {
            var box = ReadBox(taskbarHwnd);
            if (box != null) _lastGood[taskbarHwnd] = box;
        }
        catch (Exception ex) { Log.WarnOnce("locator-probe", "Start button probe failed (keeping the last known position)", ex); }
    }

    /// <summary>
    /// Fallback when the exact AutomationId / Name lookups miss (a different Windows build, a localized Name, a taskbar tweak that renames the
    /// element): read every descendant's id and name in one cached pass and accept the ids and names a Start button is known to use.
    /// Deliberately not a position guess - taking the wrong button would swallow its clicks.
    /// </summary>
    private static AutomationElement? ScanForStartButton(AutomationElement root)
    {
        var req = new CacheRequest { TreeScope = TreeScope.Element };
        req.Add(AutomationElement.AutomationIdProperty);
        req.Add(AutomationElement.NameProperty);
        req.Add(AutomationElement.BoundingRectangleProperty);
        AutomationElementCollection all;
        using (req.Activate()) all = root.FindAll(TreeScope.Descendants, Condition.TrueCondition);
        foreach (AutomationElement e in all)
        {
            string id = e.Cached.AutomationId ?? "", name = e.Cached.Name ?? "";
            var rect = e.Cached.BoundingRectangle;
            if (rect.IsEmpty || rect.Width <= 0 || rect.Height <= 0) continue;
            if (id.EndsWith("StartButton", StringComparison.OrdinalIgnoreCase)
                || id.Equals("Start", StringComparison.OrdinalIgnoreCase)
                || name.Equals("Start", StringComparison.OrdinalIgnoreCase)
                || name.Equals("Start button", StringComparison.OrdinalIgnoreCase))
                return e;
        }
        return null;
    }

    private Box? ReadBox(IntPtr taskbarHwnd)
    {
        if (_elements.TryGetValue(taskbarHwnd, out var known))
        {
            try
            {
                var kr = known.Current.BoundingRectangle;
                // An empty rectangle (auto-hidden taskbar, a momentary layout pass) is not a reason to search the whole tree again on every
                // poll: report "no new position" and let the caller keep the last one. A vanished element throws below and is searched for.
                return !kr.IsEmpty && kr.Width > 0 && kr.Height > 0
                    ? new Box((int)kr.Left, (int)kr.Top, (int)kr.Right, (int)kr.Bottom)
                    : null;
            }
            catch (ElementNotAvailableException) { }   // taskbar rebuilt / Explorer restarted: fall through to a full search
            catch (Exception ex) { Log.WarnOnce("locator-cache", "Cached Start button element failed", ex); }
            _elements.Remove(taskbarHwnd);
        }

        var root = AutomationElement.FromHandle(taskbarHwnd);
        // Primary: AutomationId. Fallback: localized Name "Start" (English only). Neither is verified on a real system.
        var el = root.FindFirst(TreeScope.Descendants,
                     new PropertyCondition(AutomationElement.AutomationIdProperty, "StartButton"))
                 ?? root.FindFirst(TreeScope.Descendants,
                     new AndCondition(
                         new PropertyCondition(AutomationElement.NameProperty, "Start"),
                         new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button)));
        el ??= ScanForStartButton(root);
        if (el == null) return null;
        var r = el.Current.BoundingRectangle;
        if (r.IsEmpty || r.Width <= 0 || r.Height <= 0) return null;
        _elements[taskbarHwnd] = el;
        return new Box((int)r.Left, (int)r.Top, (int)r.Right, (int)r.Bottom);
    }
}
