using Shell32;
using SHDocVw;
using System;
using System.Linq;
using System.Windows;
using System.Threading;
using System.Diagnostics;
using System.Threading.Tasks;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using ExplorerTabUtility.Helpers;
using ExplorerTabUtility.Interop;
using ExplorerTabUtility.Managers;
using ExplorerTabUtility.Models;
using ExplorerTabUtility.WinAPI;
using ExplorerTabUtility.UI.Views;

namespace ExplorerTabUtility.Hooks;

using WindowEntry = DualKeyEntry<InternetExplorer, nint?, WindowInfo>;

public class ExplorerWatcher : IHook
{
    private static bool _instanceRunning;
    private static Guid _shellBrowserGuid = typeof(IShellBrowser).GUID;

    private ShellWindows _shellWindows = null!;
    private ShellPathComparer _shellPathComparer = null!;
    private StaTaskScheduler _staTaskScheduler = null!;
    private nint _mainWindowHandle;
    private volatile bool _isRestoring;
    private readonly ConcurrentDictionary<nint, byte> _processedHWnds = new();
    private readonly DualKeyDictionary<InternetExplorer, nint?, WindowInfo> _windowEntryDict = [];
    private readonly List<WindowRecord> _closedWindows = new();
    private readonly object _windowEntryDictLock = new(), _closedWindowsLock = new(), _processLock = new();
    private readonly SemaphoreSlim _toOpenWindowsLock = new(1);
    private readonly ProcessWatcher _processWatcher;
    private int _mainExplorerProcessId;
    private int _shellObjectsInitialized;
    private Timer? _explorerCheckTimer;

    private nint _eventObjectShowHookId, _eventForegroundHookId;
    private WinEventDelegate? _winEventHookCallback;
    // Explorer windows that already had a SHOW (UI thread only); only a window's first SHOW may be hidden.
    // ponytail: never pruned until explorer restarts (one nint per window); a reused HWND just skips the early hide.
    private readonly HashSet<nint> _shownHWnds = [];
    // Last non-Explorer foreground window and its event time (UI thread only), to hand focus back while restoring
    private nint _userForeground;
    private uint _userForegroundAt;
    private DShellWindowsEvents_WindowRegisteredEventHandler? _windowRegisteredHandler;

    private string _defaultLocation = null!;
    private bool _reuseTabs = true;
    private bool _isForcingTabs;
    public bool IsHookActive => _isForcingTabs;
    public event Action? OnShellInitialized;

    public ExplorerWatcher()
    {
        if (_instanceRunning)
            throw new InvalidOperationException("Only one instance of ExplorerWatcher is allowed at a time.");
        _instanceRunning = true;

        _processWatcher = new ProcessWatcher("explorer");
        _processWatcher.ProcessTerminated += OnExplorerProcessTerminated;
        StartExplorerProcessCheck();
    }

    public void StartHook()
    {
        if (_isForcingTabs) return;
        _isForcingTabs = true;
    }

    public void StopHook()
    {
        if (!_isForcingTabs) return;
        _isForcingTabs = false;
    }
    public void SetReuseTabs(bool reuseTabs) => _reuseTabs = reuseTabs;

    public void ClearClosedWindows()
    {
        lock (_closedWindowsLock)
            _closedWindows.Clear();
    }

    public IReadOnlyCollection<WindowRecord> GetWindows()
    {
        var result = new List<WindowRecord>();
        
        // Add open windows
        lock (_windowEntryDictLock)
            result.AddRange(
                _windowEntryDict.Keys.Select(ie => new WindowRecord(GetLocation(ie), new IntPtr(ie.HWND), GetSelectedItems(ie), ie.LocationName)));
        
        // Add closed windows in reverse order (last closed on top)
        lock (_closedWindowsLock)
            result.AddRange(_closedWindows.AsEnumerable().Reverse());
        
        return result.GroupBy(w => w.Location).Select(g => g.First()).ToList();
    }

    public async Task SwitchTo(string location, nint windowHandle = 0, string[]? selectedItems = null, bool asTab = true, bool duplicate = false)
    {
        var windowToOpen = new WindowRecord(location, windowHandle, selectedItems);
        if (!asTab)
        {
            await OpenNewWindowWithSelection(windowToOpen);
            return;
        }

        await OpenTabNavigateWithSelection(windowToOpen, windowHandle, duplicate, true);
    }
    
    public nint SearchForTab(string targetPath)
    {
        nint targetPidl = 0;
        try
        {
            targetPidl = _shellPathComparer.GetPidlFromPath(targetPath);
            if (targetPidl == 0) return 0;

            foreach (var (window, windowInfo, tabHandle) in _windowEntryDict)
            {
                // Make sure it is not the newly created window
                // Skip dead tabs too: an entry whose OnQuit never fired would match a closed tab
                if (!Helper.IsTimeUp(windowInfo.CreatedAt, 2_000) || !tabHandle.HasValue || !Helper.IsFileExplorerTab(tabHandle.Value))
                    continue;

                var comparePath = windowInfo.Location ?? GetLocation(window);

                if (_shellPathComparer.IsEquivalent(targetPath, comparePath, targetPidl))
                    return tabHandle.Value;
            }

            return 0;
        }
        catch
        {
            return 0;
        }
        finally
        {
            if (targetPidl != 0)
                Marshal.FreeCoTaskMem(targetPidl);
        }
    }
    /// <summary>
    /// Activates the window, unless we are restoring previous windows;
    /// restore runs in the background (even minimized) without stealing focus.
    /// </summary>
    private void BringToForeground(nint windowHandle)
    {
        if (_isRestoring) return;

        WinApi.RestoreWindowToForeground(windowHandle);
    }
    public async Task SelectTabByHandle(nint windowHandle, nint tabHandle)
    {
        var tabs = Helper.GetAllExplorerTabs(windowHandle).ToArray();
        if (tabs.Length == 0) return;

        var activeTab = tabs[0];
        for (var i = 0; i < tabs.Length; i++)
        {
            if (activeTab == tabHandle) break;

            SelectTabByIndex(windowHandle, i);

            // ReSharper disable once AccessToModifiedClosure
            activeTab = await Helper.DoUntilConditionAsync(
                () => WinApi.FindWindowEx(windowHandle, 0, "ShellTabWindowClass", null),
                h => h != activeTab);
        }
    }
    public void SelectLastTab(nint windowHandle)
    {
        var count = Helper.GetAllExplorerTabs(windowHandle).Count();
        SelectTabByIndex(windowHandle, count - 1);
    }
    public void SelectTabByIndex(nint windowHandle, int index)
    {
        // Send 0xA221 magic command (CTRL + 1...n)
        WinApi.SendMessage(windowHandle, WinApi.WM_COMMAND, 0xA221, index + 1);
    }
    public async Task RequestToOpenNewTab(nint windowHandle, bool bringToFront = false, bool lockToOpenWindows = true)
    {
        if (bringToFront && windowHandle == 0)
            windowHandle = GetMainWindowHWnd(0);

        if (windowHandle == 0)
        {
            await OpenNewWindowWithSelection(new WindowRecord(string.Empty), lockToOpenWindows);
            return;
        }

        var tabHandle = WinApi.FindWindowEx(windowHandle, 0, "ShellTabWindowClass", null);
        if (tabHandle == 0) return;

        // Send 0xA21B magic command (CTRL + T)
        WinApi.PostMessage(tabHandle, WinApi.WM_COMMAND, 0xA21B, 0);

        if (bringToFront)
            WinApi.RestoreWindowToForeground(windowHandle);
    }
    public async Task Open(string? location, bool asTab, nint windowHandle, int delay = 0)
    {
        if (delay > 0)
            await Task.Delay(delay);

        var normalizedPath = Helper.NormalizeLocation(location ?? string.Empty);
        
        if (normalizedPath.StartsWith("http", StringComparison.OrdinalIgnoreCase) ||
            normalizedPath.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ||
            System.IO.File.Exists(normalizedPath))
        {
            try
            {
                Helper.BypassWinForegroundRestrictions();
                Process.Start(new ProcessStartInfo(normalizedPath) { UseShellExecute = true });
                return;
            }
            catch
            {
                //
            }
        }
        
        if (!asTab)
        {
            await OpenNewWindowWithSelection(new WindowRecord(normalizedPath));
            return;
        }

        if (string.IsNullOrWhiteSpace(normalizedPath) && !_reuseTabs)
        {
            await RequestToOpenNewTab(windowHandle, bringToFront: true);
            return;
        }

        if (_windowEntryDict.Count > 0)
        {
            OpenNewTab(windowHandle, normalizedPath);
            return;
        }

        await OpenNewWindowWithSelection(new WindowRecord(normalizedPath));
    }
    public void OpenNewTab(nint windowHandle, string location)
    {
        _ = OpenTabNavigateWithSelection(new WindowRecord(location, windowHandle), windowHandle);
    }
    public async Task DuplicateActiveTab(nint windowHandle, bool asTab)
    {
        var activeTabHandle = GetActiveTabHandle(windowHandle);
        if (activeTabHandle == 0) return;

        var window = GetWindowByTabHandle(activeTabHandle);
        if (window == null) return;

        var location = _windowEntryDict[window].Value.Location ?? GetLocation(window);
        var selectedItems = GetSelectedItems(window);
        var windowRecord = new WindowRecord(location, windowHandle, selectedItems);

        if (!asTab)
        {
            await OpenNewWindowWithSelection(windowRecord);
            return;
        }

        await OpenTabNavigateWithSelection(windowRecord, windowHandle, isDuplicate: true);
    }
    public async Task ReopenClosedTab(bool asTab, nint windowHandle = 0)
    {
        WindowRecord? closedWindow;
        lock (_closedWindowsLock)
        {
            closedWindow = _closedWindows.LastOrDefault(w => w.Location != _defaultLocation);
            if (closedWindow == null) return;
            _closedWindows.Remove(closedWindow);
        }

        if (!asTab)
        {
            closedWindow.CreatedAt = Environment.TickCount;
            await OpenNewWindowWithSelection(closedWindow);
            return;
        }

        await OpenTabNavigateWithSelection(closedWindow, windowHandle);
    }
    public async Task DetachCurrentTab(nint windowHandle)
    {
        if (Helper.GetAllExplorerTabs(windowHandle).Take(2).Count() < 2)
            return;

        var activeTabHandle = GetActiveTabHandle(windowHandle);
        if (activeTabHandle == 0) return;

        var window = GetWindowByTabHandle(activeTabHandle);
        if (window == null) return;

        var location = _windowEntryDict[window].Value.Location ?? GetLocation(window);
        var selectedItems = GetSelectedItems(window);
        var windowRecord = new WindowRecord(location, windowHandle, selectedItems);

        // Send 0xA021 magic command (CTRL + W)
        WinApi.SendMessage(activeTabHandle, WinApi.WM_COMMAND, 0xA021, 1);

        await OpenNewWindowWithSelection(windowRecord);
    }
    public void SetTargetWindow(nint windowHandle)
    {
        if (Helper.IsFileExplorerWindow(windowHandle))
            _mainWindowHandle = windowHandle;
    }
    public void NavigateBackForward(nint windowHandle, bool isForward)
    {
        var activeTabHandle = GetActiveTabHandle(windowHandle);
        if (activeTabHandle == 0) return;

        var window = GetWindowByTabHandle(activeTabHandle);
        try
        {
            if (isForward) window?.GoForward();
            else window?.GoBack();
        }
        catch
        {
            // Will throw if there is no further history
        }
    }

    private void PreventWindowHiding(nint hWnd)
    {
        if (_processedHWnds.TryAdd(hWnd, 0))
        {
            // Schedule removal after a short delay
            _ = Task.Delay(7_000).ContinueWith(t => _processedHWnds.TryRemove(hWnd, out _), TaskScheduler.Default);
        }
    }
    private void OnWindowEvent(nint hWinEventHook, uint eventType, nint hWnd, int idObject, int idChild, uint dwEventThread, uint dWmsEventTime)
    {
        if (idObject != 0 || idChild != 0) return;
        if (!WinApi.IsWindowHasClassName(hWnd, "CabinetWClass"))
        {
            // A tab switch also reports Explorer's ShellTabWindowClass as foreground
            if (eventType == WinApi.EVENT_SYSTEM_FOREGROUND && !Helper.IsFileExplorerTab(hWnd))
                (_userForeground, _userForegroundAt) = (hWnd, dWmsEventTime);
            return;
        }

        if (eventType == WinApi.EVENT_SYSTEM_FOREGROUND)
        {
            // Restore's tab commands (new tab, tab switch) make Explorer activate itself whenever it holds foreground
            // rights, e.g. right after the user left it via Alt+Tab or the taskbar. Leaving a window takes input,
            // so with no input since the user's window came up this switch is not theirs: hand focus back.
            // ponytail: Explorer keeps those rights, so each later tab command can flash it again (1-2 frames).
            if (_isRestoring && _userForeground != 0 && (int)(WinApi.GetLastInputTime() - _userForegroundAt) <= 0)
                WinApi.RestoreWindowToForeground(_userForeground);

            // A new folder window gets FOREGROUND ~160ms before its SHOW, while still invisible. The out-of-context SHOW
            // arrives once it is already on screen (a frame or the open animation shows), so hide it here already.
            if (_isForcingTabs && !WinApi.IsWindowVisible(hWnd) && !_shownHWnds.Contains(hWnd) && !_processedHWnds.ContainsKey(hWnd))
                HideNewWindow(hWnd);
            return;
        }

        // SHOW: fallback for windows shown without an early FOREGROUND (Explorer's preloaded Home window)
        // A re-shown window (tiling WM, AHK, our own keep-theme show) is not new: hiding it would leave it invisible
        if (!_shownHWnds.Add(hWnd) || !_isForcingTabs) return;

        // Check if the hWnd was processed by OnShellWindowRegistered
        if (_processedHWnds.TryRemove(hWnd, out _)) return;

        HideNewWindow(hWnd);
    }
    private void HideNewWindow(nint hWnd)
    {
        // Count real windows, not COM entries: stale entries would hide every new window (upstream #133/#137)
        if (Helper.GetAnotherExplorerWindow(hWnd) == 0 || Helper.IsCtrlShiftDown()) return;
        Helper.HideWindow(hWnd, SettingsManager.HaveThemeIssue);

        // Safety net: if OnShellWindowRegistered never takes over (missed COM event, registration timeout)
        // the window would stay invisible forever. By now converted windows are closed and handled ones uncached.
        _ = Task.Delay(10_000).ContinueWith(_ =>
        {
            if (!Helper.IsFileExplorerWindow(hWnd) || !Helper.ShowWindow(hWnd, removeCache: true)) return;
            Log.Write($"HideNewWindow: window {hWnd} was never handled, showing it again");
        }, TaskScheduler.Default);
    }
    private InternetExplorer? GetRecentlyCreatedWindow(out WindowInfo? windowInfo)
    {
        // When a new window is registered, it's typically the last in the collection
        var count = _shellWindows.Count;
        for (var i = count - 1; i >= 0; i--)
        {
            if (_shellWindows.Item(i) is not InternetExplorer window) continue;

            lock (_windowEntryDictLock)
            {
                if (_windowEntryDict.Keys.Contains(window)) continue;
                if (window.GetProperty("seenBefore") is not null) continue;
                window.PutProperty("seenBefore", true);

                windowInfo = new WindowInfo();
                _windowEntryDict.Add(window, windowInfo);

                if (_windowEntryDict.Count == 1)
                {
                    _mainWindowHandle = new IntPtr(window.HWND);

                    if (SettingsManager.RestorePreviousWindows && _closedWindows.Any(w => w.Restore))
                        _ = RestorePreviousWindows();
                }
                
                return window;
            }
        }

        windowInfo = null;
        return null;
    }
    private async void OnShellWindowRegistered(int __)
    {
        var showAgain = true;
        nint hWnd = 0;
        try
        {
            var shouldOpenAsWindow = Helper.IsCtrlShiftDown();

            WindowInfo windowInfo = null!;
            var window = await Helper.DoUntilNotDefaultAsync(() => GetRecentlyCreatedWindow(out windowInfo!), 2_500, 70);
            if (window == null) return;

            _ = GetTabHandle(window);

            hWnd = new IntPtr(window.HWND);
            
            if (shouldOpenAsWindow)
            {
                PreventWindowHiding(hWnd);
                HookWindowEvents(window, windowInfo);
                return;
            }
            
            var location = GetLocation(window);

            //Control Panel
            if (location.StartsWith("shell:::{26EE0668-A00A-44D7-9371-BEB064C98683}"))
            {
                PreventWindowHiding(hWnd);
                RemoveWindowAndUnhookEvents(window, windowInfo);
                return;
            }

            // Single-tab window and another real window exists to host it
            var mainWindow = GetMainWindowHWnd(hWnd);
            var shouldReopenAsTab = (_isForcingTabs || _reuseTabs) &&
                                    mainWindow != 0 && mainWindow != hWnd &&
                                    Helper.GetAllExplorerTabs(hWnd).Take(2).Count() == 1;

            if (shouldReopenAsTab)
                Helper.HideWindow(hWnd, SettingsManager.HaveThemeIssue);
            else
                PreventWindowHiding(hWnd);

            // Check if it is a detached tab
            var isRecentlyClosed = TryGetRecentlyClosedWindow(location, out var closedWindow);
            if (isRecentlyClosed)
                SelectItems(window, closedWindow!.SelectedItems);

            shouldReopenAsTab = shouldReopenAsTab && !isRecentlyClosed;

            if (shouldReopenAsTab)
            {
                var selectedItems = GetSelectedItems(window) ?? await Helper.DoUntilNotDefaultAsync(() => GetSelectedItems(window), 500, 50);

                bool converted;
                try { converted = await OpenTabNavigateWithSelection(new WindowRecord(location, hWnd, selectedItems), mainWindow); }
                catch { converted = false; }

                if (converted)
                {
                    showAgain = false;
                    window.Quit();
                    RemoveWindowAndUnhookEvents(window, windowInfo);
                    return;
                }

                // No tab was created: keep the window (finally shows it) instead of losing the folder
                Log.Write($"OnShellWindowRegistered: tab conversion failed for {location}, keeping window");
                PreventWindowHiding(hWnd);
                HookWindowEvents(window, windowInfo);
                return;
            }

            // OnQuit might fire after ShellWindowRegistered in case of reattached tab (and there were selected files)
            if (!isRecentlyClosed)
            {
                isRecentlyClosed = await Helper.DoUntilNotDefaultAsync(() => TryGetRecentlyClosedWindow(location, out closedWindow), 700, 50);
                if (isRecentlyClosed)
                    SelectItems(window, closedWindow!.SelectedItems);
            }

            HookWindowEvents(window, windowInfo);
        }
        catch {/**/}
        finally
        {
            if (showAgain)
            {
                await Helper.DoUntilNotDefaultAsync(() => Helper.ShowWindow(hWnd, removeCache: false), 1_500, 200);

                // OnWindowEvent might fire after ShellWindowRegistered and hide it again, keep the cache, wait a bit, then remove it.
                _ = Task.Delay(3000).ContinueWith(t => Helper.HiddenWindows.TryRemove(hWnd, out _), TaskScheduler.Default);
            }
        }
    }
    private void HookWindowEvents(InternetExplorer window, WindowInfo windowInfo)
    {
        // Create strongly-typed handlers so we can remove them later
        windowInfo.OnQuitHandler = () =>
        {
            var location = windowInfo.Location ?? GetLocation(window);
            var locationName = windowInfo.Name ?? window.LocationName;
            var windowRecord = new WindowRecord(location, new IntPtr(window.HWND), name: locationName);
            lock (_closedWindowsLock) _closedWindows.Add(windowRecord);

            // Home, This PC, etc
            if (location == _defaultLocation)
            {
                RemoveWindowAndUnhookEvents(window, windowInfo);
                return;
            }

            windowRecord.SelectedItems = GetSelectedItems(window);
            RemoveWindowAndUnhookEvents(window, windowInfo);
        };

        if (SettingsManager.RestorePreviousWindows)
            windowInfo.OnNavigateHandler = (object _, ref object _) =>
            {
                try
                {
                    windowInfo.Location = GetLocation(window);
                    windowInfo.Name = window.LocationName;
                }
                catch { /* COM object may be in a bad state during navigation */ }
            };

        try
        {
            // Subscribe
            window.OnQuit += windowInfo.OnQuitHandler;
            if (SettingsManager.RestorePreviousWindows)
            {
                windowInfo.Location = GetLocation(window);
                windowInfo.Name = window.LocationName;
                window.NavigateComplete2 += windowInfo.OnNavigateHandler;
            }

            // Make sure the window is still alive (User might have closed it immediately after opening it)
            _ = window.HWND;
        }
        catch
        {
            lock (_windowEntryDictLock)
                _windowEntryDict.Remove(window);
        }
    }
    private void RemoveWindowAndUnhookEvents(InternetExplorer window, WindowInfo windowInfo, bool useLock = true)
    {
        // Unsubscribe
        if (windowInfo.OnQuitHandler != null) window.OnQuit -= windowInfo.OnQuitHandler;
        if (windowInfo.OnNavigateHandler != null) window.NavigateComplete2 -= windowInfo.OnNavigateHandler;

        // Remove from dictionary
        if (useLock)
        {
            lock (_windowEntryDictLock)
                _windowEntryDict.Remove(window);
        }
        else
            _windowEntryDict.Remove(window);

        // Finally, release the COM reference for this InternetExplorer instance
        Marshal.ReleaseComObject(window);
    }

    private async Task RestorePreviousWindows()
    {
        Log.Write($"RestorePreviousWindows: prompting for {_closedWindows.Count(r => r.Restore)} window(s)");

        var result = await RunInStaThread(() => CustomMessageBox.Show(
            "Do you want to restore previously opened windows?",
            "Explorer Tab Utility",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question));

        Log.Write($"RestorePreviousWindows: user answered {result}");

        _isRestoring = true;
        try
        {
            var isFirstTab = true;
            nint firstTabHandle = 0;
            var tabCount = 0;
            foreach (var record in _closedWindows.Where(record => record.Restore).OrderBy(r => r.Order))
            {
                record.Restore = false;

                if (result != MessageBoxResult.Yes) continue;

                tabCount++;

                // Navigate the existing default tab instead of creating a new one
                if (isFirstTab)
                {
                    isFirstTab = false;

                    var activeTabHandle = GetActiveTabHandle(_mainWindowHandle);
                    firstTabHandle = activeTabHandle;
                    var window = activeTabHandle != 0
                        ? await Helper.DoUntilNotDefaultAsync(() => GetWindowByTabHandle(activeTabHandle), 2_000, 50)
                        : null;

                    if (window != null)
                    {
                        try
                        {
                            if (await NavigateAndWait(window, record.Location))
                                SelectItems(window, record.SelectedItems);
                        }
                        catch { /* navigation failed, keep restoring the rest */ }
                        continue;
                    }
                }

                await OpenTabNavigateWithSelection(record);
            }

            Log.Write($"RestorePreviousWindows: restored {tabCount} window(s)");

            // Focus the first restored tab
            if (firstTabHandle != 0 && tabCount > 1)
                await SelectTabByHandle(_mainWindowHandle, firstTabHandle);
        }
        finally
        {
            // The FOREGROUND event of the last tab command reaches the UI thread asynchronously: keep it covered
            await Task.Delay(500);
            _isRestoring = false;
        }
    }
    private async Task OpenNewWindowWithSelection(WindowRecord windowToOpen, bool duplicate = true, bool lockToOpenWindows = true)
    {
        if (lockToOpenWindows)
            await _toOpenWindowsLock.WaitAsync();

        try
        {
            lock (_closedWindowsLock)
                _closedWindows.Add(windowToOpen);

            var hasSelection = windowToOpen.SelectedItems?.Length > 0;

            nint[]? currentWindows = null;
            if (hasSelection)
                currentWindows = Helper.GetAllExplorerWindows().ToArray();

            Helper.BypassWinForegroundRestrictions();

            var location = string.IsNullOrWhiteSpace(windowToOpen.Location) ? _defaultLocation : windowToOpen.Location;
            await RunInStaThread(() =>
            {
                Shell? shell = null;
                try
                {
                    shell = new Shell();
                    shell.ShellExecute(location, "", "", duplicate ? "opennewwindow" : "open");
                }
                finally
                {
                    if (shell != null)
                        Marshal.ReleaseComObject(shell);
                }
            });

            if (!hasSelection) return;

            var newWindowHandle = await Helper.ListenForNewExplorerWindowAsync(currentWindows ?? []);
            if (newWindowHandle == 0) return;

            var window = _windowEntryDict.Keys.FirstOrDefault(w => w.HWND == newWindowHandle);
            if (window == null) return;

            SelectItems(window, windowToOpen.SelectedItems);
        }
        finally
        {
            if (lockToOpenWindows)
                _toOpenWindowsLock.Release();
        }
    }
    /// <returns>false when no tab could be created/navigated for the location.</returns>
    private async Task<bool> OpenTabNavigateWithSelection(WindowRecord windowToOpen, nint windowHandle = 0, bool isDuplicate = false, bool forceTabReuse = false)
    {
        await _toOpenWindowsLock.WaitAsync();
        try
        {
            if ((_reuseTabs || forceTabReuse) && !isDuplicate && _windowEntryDict.Count > 0)
            {
                var existingTab = SearchForTab(windowToOpen.Location);
                if (existingTab != 0)
                {
                    windowHandle = WinApi.GetParent(existingTab);
                    await SelectTabByHandle(windowHandle, existingTab);

                    var existingWindow = GetWindowByTabHandle(existingTab);
                    if (existingWindow != null)
                        SelectItems(existingWindow, windowToOpen.SelectedItems);

                    BringToForeground(windowHandle);
                    return true;
                }
            }

            // Get the main window
            var mainWindowHWnd = Helper.IsFileExplorerWindow(windowHandle)
                ? windowHandle
                : GetMainWindowHWnd(windowToOpen.Handle);

            if (mainWindowHWnd == 0)
            {
                await OpenNewWindowWithSelection(windowToOpen, lockToOpenWindows: false);
                return true;
            }

            // Store the current tabs
            var currentTabs = Helper.GetAllExplorerTabs(mainWindowHWnd).ToArray();

            // Request to open a new tab
            await RequestToOpenNewTab(mainWindowHWnd, lockToOpenWindows: false);

            // Wait for the new tab
            var newTabHandle = await Helper.ListenForNewExplorerTabAsync(mainWindowHWnd, currentTabs, 2_000);
            if (newTabHandle == 0) return false;

            // Get the window object
            var window = await Helper.DoUntilNotDefaultAsync(() => GetWindowByTabHandle(newTabHandle), 2_000, 50);
            if (window == null) return false;

            BringToForeground(mainWindowHWnd);

            bool completed;
            try { completed = await NavigateAndWait(window, windowToOpen.Location); }
            catch { return false; }

            if (completed)
                SelectItems(window, windowToOpen.SelectedItems);
            return true;
        }
        finally
        {
            _toOpenWindowsLock.Release();
        }
    }
    /// <summary>
    /// Navigates and waits (max 5s) for NavigateComplete2; returns whether it fired.
    /// The handler only signals, so follow-up COM work never runs inside Explorer's event callback (upstream #142).
    /// </summary>
    private async Task<bool> NavigateAndWait(InternetExplorer window, string location)
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        DWebBrowserEvents2_NavigateComplete2EventHandler handler = (object _, ref object _) => tcs.TrySetResult(true);
        window.NavigateComplete2 += handler;
        try
        {
            await Navigate(window, location);
            return await Task.WhenAny(tcs.Task, Task.Delay(5000)) == tcs.Task;
        }
        finally
        {
            // Also on timeout, otherwise a later navigation in this tab fires the stale handler
            try { window.NavigateComplete2 -= handler; } catch { /* tab may already be closed */ }
        }
    }
    private bool TryGetRecentlyClosedWindow(string location, out WindowRecord? closedWindow, int maxAge = 2_000)
    {
        nint targetPidl = 0;
        try
        {
            targetPidl = _shellPathComparer.GetPidlFromPath(location);
            lock (_closedWindowsLock)
            {
                for (var i = _closedWindows.Count - 1; i >= 0; i--)
                {
                    var record = _closedWindows[i];
                    if (Environment.TickCount - record.CreatedAt > maxAge) break;
                    if (!_shellPathComparer.IsEquivalent(location, record.Location, targetPidl)) continue;
                    _closedWindows.RemoveAt(i);
                    closedWindow = record;
                    return true;
                }
            }
            closedWindow = null;
            return false;
        }
        finally
        {
            if (targetPidl != 0)
                Marshal.FreeCoTaskMem(targetPidl);
        }
    }
    private nint GetMainWindowHWnd(nint otherThan)
    {
        if (Helper.IsFileExplorerWindow(_mainWindowHandle))
            return _mainWindowHandle;

        var allWindows = WinApi.FindAllWindowsEx("CabinetWClass");

        // Get another handle other than the newly created one. (In case if it is still alive.)
        _mainWindowHandle = allWindows
            .Where(h => h != otherThan)
            .Reverse() // To get the last one in the z-index (the oldest)
            .OrderByDescending(h => WinApi.FindAllWindowsEx("ShellTabWindowClass", h).Count()) // The one with the most tabs first
            .FirstOrDefault();

        if (_mainWindowHandle != 0) return _mainWindowHandle;

        return Helper.IsFileExplorerWindow(otherThan) ? otherThan : 0;
    }
    private Task<nint> GetTabHandle(InternetExplorer window)
    {
        if (_windowEntryDict.TryGetValue(window, out WindowEntry entry) && entry.OptionalKey is { } handle and > 0)
            return Task.FromResult(handle);

        // Schedule the operation on STA
        return RunInStaThread(() =>
        {
            // ReSharper disable once SuspiciousTypeConversion.Global
            if (window is not Interop.IServiceProvider sp) return 0;

            sp.QueryService(ref _shellBrowserGuid, ref _shellBrowserGuid, out var shellBrowser);
            if (shellBrowser == null) return 0;

            try
            {
                shellBrowser.GetWindow(out var hWnd);

                if (hWnd != 0)
                    _windowEntryDict.UpdateOptionalKey(window, hWnd);

                return hWnd;
            }
            finally
            {
                Marshal.ReleaseComObject(shellBrowser);
            }
        });
    }
    private static nint GetActiveTabHandle(nint windowHandle)
    {
        // Active tab always at the top of the z-index
        return WinApi.FindWindowEx(windowHandle, 0, "ShellTabWindowClass", null);
    }
    private InternetExplorer? GetWindowByTabHandle(nint tabHandle)
    {
        if (tabHandle == 0) return null;
        return _windowEntryDict.TryGetValue(tabHandle, out InternetExplorer? foundWindow) ? foundWindow : null;
    }
    private static string[]? GetSelectedItems(InternetExplorer window)
    {
        var selectedItems = (window.Document as ShellFolderView)!.SelectedItems();
        var count = selectedItems.Count;
        if (count == 0) return null;

        var result = new string[count];
        for (var i = 0; i < count; i++)
        {
            // Path, not Name: display names drop hidden extensions, so ParseName("file") misses "file.txt" (upstream #144)
            result[i] = selectedItems.Item(i).Path;
        }

        return result;
    }
    private static void SelectItems(InternetExplorer window, string[]? names)
    {
        if (names == null || names.Length == 0) return;

        if (window.Document is not ShellFolderView document) return;

        for (var i = 0; i < names.Length; i++)
        {
            // Full path -> leaf name; full name as fallback (drive roots, names saved by older versions)
            var name = names[i];
            var leaf = name.Substring(name.LastIndexOf('\\') + 1);
            object item = (leaf.Length > 0 ? document.Folder.ParseName(leaf) : null) ?? document.Folder.ParseName(name);
            if (item == null) continue;

            // First item: SVSI_SELECT | SVSI_DESELECTOTHERS | SVSI_ENSUREVISIBLE | SVSI_FOCUSED
            // Other items: SVSI_SELECT only
            var flags = i == 0 ? 0x1 | 0x4 | 0x8 | 0x10 : 0x1;
            document.SelectItem(ref item, flags);
        }
    }
    private static string GetLocation(InternetExplorer window)
    {
        var path = window.LocationURL;
        if (!string.IsNullOrWhiteSpace(path)) return Helper.NormalizeLocation(path);

        // Recycle Bin, This PC, etc
        path = ((window.Document as ShellFolderView)!.Folder as Folder2)!.Self.Path;
        return Helper.NormalizeLocation(path);
    }
    private async Task Navigate(InternetExplorer window, string path)
    {
        if (!path.Contains("#") && !path.Contains("%23"))
        {
            window.Navigate2(path);
            return;
        }

        var folder = await RunInStaThread(() =>
        {
            Shell? shell = null;
            Folder? folder;
            try
            {
                shell = new Shell();
                folder = shell.NameSpace(path);
            }
            finally
            {
                if (shell != null)
                    Marshal.ReleaseComObject(shell);
            }
            return folder;
        });

        try
        {
            window.Navigate2(folder);
        }
        finally
        {
            if (folder != null)
                Marshal.ReleaseComObject(folder);
        }
    }
    private Task RunInStaThread(Action action, TaskCreationOptions tco = default, CancellationToken ct = default)
    {
        return Task.Factory.StartNew(action, ct, tco, _staTaskScheduler);
    }
    private Task<T?> RunInStaThread<T>(Func<T?> action, TaskCreationOptions tco = default, CancellationToken ct = default)
    {
        return Task.Factory.StartNew(action, ct, tco, _staTaskScheduler);
    }
    
    private void StartExplorerProcessCheck() => _explorerCheckTimer = new Timer(CheckForMainExplorer, null, 0, 1000);
    private void CheckForMainExplorer(object? state)
    {
        var process = Helper.GetMainExplorerProcess();
        if (process == null) return;
        
        _explorerCheckTimer?.Dispose();
        _explorerCheckTimer = null;
        
        lock (_processLock)
        {
            if (_mainExplorerProcessId != 0) return;
            
            _mainExplorerProcessId = process.Id;
            InitializeShellObjects();
            OnShellInitialized?.Invoke();
        }
    }
    private void OnExplorerProcessTerminated(object? s, ProcessEventArgs e)
    {
        // Main explorer.exe process (_shellWindows must be restarted)
        lock (_processLock)
        {
            if (e.ProcessId == _mainExplorerProcessId)
            {
                Log.Write($"Main explorer process {e.ProcessId} terminated");
                _mainExplorerProcessId = 0;
                DisposeShellObjects();
                StartExplorerProcessCheck();
                return;
            }
        }
        
        // Other explorer.exe processes
        lock (_windowEntryDictLock)
        {
            if (_windowEntryDict.Count == 0) return;
            var crashCount = 0;
            for (var i = _windowEntryDict.Count - 1; i >= 0; i--)
            {
                var (window, info) = _windowEntryDict.ElementAt<WindowEntry>(i);
                try
                {
                    _ = window.HWND;
                }
                catch
                {
                    if (info.OnNavigateHandler != null && !string.IsNullOrEmpty(info.Location))
                    {
                        crashCount++;
                        lock (_closedWindowsLock)
                            _closedWindows.Add(new WindowRecord(info.Location!, name: info.Name ?? string.Empty) { Order = info.Order });
                    }

                    RemoveWindowAndUnhookEvents(window, info, useLock: false);
                }
            }
            if (crashCount > 0)
                Log.Write($"Explorer process {e.ProcessId} terminated: {crashCount} window(s) captured, {_windowEntryDict.Count} still tracked");

            if (!SettingsManager.RestorePreviousWindows || _windowEntryDict.Count > 0) return;
            lock (_closedWindowsLock)
            {
                for (var i = 1; i <= crashCount; i++)
                    _closedWindows[_closedWindows.Count - i].Restore = true;
            }
        }
    }

    private void InitializeShellObjects()
    {
        Interlocked.Exchange(ref _shellObjectsInitialized, 1);
        Log.Write("InitializeShellObjects: start");

        _shellPathComparer = new ShellPathComparer();
        _staTaskScheduler = new StaTaskScheduler();
        _shellWindows = new ShellWindows();

        _defaultLocation = Helper.GetDefaultExplorerLocation(_shellPathComparer);
        
        if (SettingsManager.ClosedWindows != null)
            lock (_closedWindowsLock) _closedWindows.AddRange(SettingsManager.ClosedWindows);

        Log.Write($"InitializeShellObjects: {_closedWindows.Count} record(s) in memory, {_closedWindows.Count(w => w.Restore)} flagged for restore");

        // Hook the global "WindowRegistered" event
        _windowRegisteredHandler = OnShellWindowRegistered;
        _shellWindows.WindowRegistered += _windowRegisteredHandler;

        // Hook the event handlers for already-open windows
        var hasOpen = false;
        var trackedHWnds = new List<nint>();
        var count = _shellWindows.Count;
        for (var i = 0; i < count; i++)
        {
            if (_shellWindows.Item(i) is not InternetExplorer window)
                continue;
            hasOpen = true;

            var windowInfo = new WindowInfo();
            _windowEntryDict.Add(window, windowInfo);
            window.PutProperty("seenBefore", true);
            trackedHWnds.Add(new IntPtr(window.HWND));

            _ = GetTabHandle(window);
            HookWindowEvents(window, windowInfo);
        }

        // Hook the global "OBJECT_SHOW" and "SYSTEM_FOREGROUND" events
        SetWindowEventHooks(trackedHWnds);

        Log.Write($"InitializeShellObjects: {_windowEntryDict.Count} explorer window(s) already open");

        if (!hasOpen) return;

        Log.Write("InitializeShellObjects: explorer windows already open, clearing all restore flags");
        lock (_closedWindowsLock)
            foreach (var window in _closedWindows) window.Restore = false;
    }
    /// <summary>
    /// Out-of-context WinEvent callbacks only reach a thread that pumps messages, and UnhookWinEvent must run on the
    /// installing thread. Init runs on a thread-pool timer thread (since upstream e45df24), where the hooks never fired
    /// (upstream #147), so they live on the UI thread. Dispatcher queue is FIFO, so unhook/hook keep their call order.
    /// </summary>
    /// <param name="trackedHWnds">Windows ETU already tracks (not new), or null to uninstall.</param>
    private void SetWindowEventHooks(IReadOnlyCollection<nint>? trackedHWnds) => Application.Current?.Dispatcher.BeginInvoke(() =>
    {
        WinApi.UnhookWinEvent(_eventObjectShowHookId);
        WinApi.UnhookWinEvent(_eventForegroundHookId);
        _shownHWnds.Clear();
        if (trackedHWnds == null) return;

        // Only tracked windows, not every CabinetWClass: Explorer keeps a hidden preloaded window that is not
        // registered yet, and its first SHOW (next Home/taskbar launch) must be hidden like any new window.
        _shownHWnds.UnionWith(trackedHWnds);
        _winEventHookCallback = OnWindowEvent;
        _eventObjectShowHookId = WinApi.SetWinEventHook(WinApi.EVENT_OBJECT_SHOW, WinApi.EVENT_OBJECT_SHOW, 0, _winEventHookCallback, 0, 0, 0);
        _eventForegroundHookId = WinApi.SetWinEventHook(WinApi.EVENT_SYSTEM_FOREGROUND, WinApi.EVENT_SYSTEM_FOREGROUND, 0, _winEventHookCallback, 0, 0, 0);
    });
    private void DisposeShellObjects()
    {
        // Explorer restart, SessionEnding and Application.Exit can all land here.
        // Without this guard the second pass persists an empty state and wipes the saved windows.
        if (Interlocked.Exchange(ref _shellObjectsInitialized, 0) == 0)
        {
            Log.Write("DisposeShellObjects: skipped, shell objects already disposed");
            return;
        }

        Log.Write("DisposeShellObjects: start");
        PersistWindows();

        // Unhook global event
        if (_windowRegisteredHandler != null)
        {
            _shellWindows.WindowRegistered -= _windowRegisteredHandler;
            _windowRegisteredHandler = null;
        }
        SetWindowEventHooks(null);

        // Unsubscribe from each InternetExplorer instance's events
        foreach (var (window, windowInfo) in _windowEntryDict)
        {
            // Unsubscribe
            if (windowInfo.OnQuitHandler != null) window.OnQuit -= windowInfo.OnQuitHandler;
            if (windowInfo.OnNavigateHandler != null) window.NavigateComplete2 -= windowInfo.OnNavigateHandler;

            // Release the COM object
            Marshal.ReleaseComObject(window);
        }
        _windowEntryDict.Clear();

        // Release the ShellWindows COM object
        Marshal.ReleaseComObject(_shellWindows);

        _shellPathComparer.Dispose();
        _staTaskScheduler.Dispose();
    }

    private void PersistWindows()
    {
        var stopwatch = Stopwatch.StartNew();
        var store = new List<WindowRecord>();
        lock (_closedWindowsLock)
        {
            if (SettingsManager.SaveClosedHistory) store.AddRange(_closedWindows);
            Log.Write($"PersistWindows: {_closedWindows.Count} closed record(s), history={SettingsManager.SaveClosedHistory}, restorePrevious={SettingsManager.RestorePreviousWindows}, openWindows={_windowEntryDict.Count}");
            _closedWindows.Clear();
        }

        // Save currently open windows (explorer crash / system restart, logoff / AppExit)
        if (SettingsManager.RestorePreviousWindows)
        {
            // Determine visual tab order BEFORE acquiring the dict lock.
            // ShellTabWindowClass windows all share the same screen rect (overlapping content panels),
            // so GetWindowRect.Left cannot distinguish them. Instead, select each tab by its visual
            // index and observe which handle becomes the Z-order first (active) tab.
            var visualOrder = new Dictionary<nint, int>();
            try
            {
                var globalOrder = 0;
                foreach (var windowHandle in Helper.GetAllExplorerWindows())
                {
                    var tabs = Helper.GetAllExplorerTabs(windowHandle).ToList();
                    if (tabs.Count == 0) continue;

                    if (tabs.Count == 1)
                    {
                        visualOrder[tabs[0]] = globalOrder++;
                        continue;
                    }

                    nint previousActive = 0;
                    for (var i = 0; i < tabs.Count; i++)
                    {
                        SelectTabByIndex(windowHandle, i);

                        // Poll until a different tab becomes Z-order first (max ~200ms per tab)
                        nint activeTab = 0;
                        for (var attempt = 0; attempt < 20; attempt++)
                        {
                            activeTab = WinApi.FindWindowEx(windowHandle, 0, "ShellTabWindowClass", null);
                            if (activeTab != 0 && activeTab != previousActive) break;
                            Thread.Sleep(10);
                        }

                        if (activeTab != 0)
                        {
                            visualOrder[activeTab] = globalOrder++;
                            previousActive = activeTab;
                        }
                    }
                }
            }
            catch (Exception ex) { Log.Write($"PersistWindows: visual order unavailable ({ex.Message})"); }

            Log.Write($"PersistWindows: visual order of {visualOrder.Count} tab(s) resolved in {stopwatch.ElapsedMilliseconds}ms");

            lock (_windowEntryDictLock)
            {
                // Build tab-handle → WindowInfo mapping for trackable windows
                var trackable = new Dictionary<nint, WindowInfo>();
                for (var i = 0; i < _windowEntryDict.Count; i++)
                {
                    var (_, info, tabHandle) = _windowEntryDict.ElementAt<WindowEntry>(i);
                    if (info.OnNavigateHandler == null || string.IsNullOrEmpty(info.Location)) continue;
                    if (tabHandle is > 0)
                        trackable[tabHandle.Value] = info;
                }

                var order = 0;
                // Use visual order when available, fall back to creation order
                foreach (var kv in trackable
                             .OrderBy(kv => visualOrder.TryGetValue(kv.Key, out var idx) ? idx : int.MaxValue)
                             .ThenBy(kv => kv.Value.Order))
                {
                    store.Add(new WindowRecord(kv.Value.Location!, name: kv.Value.Name!, restore: true) { Order = order++ });
                }
            }
        }

        // TakeLast 100
        var count = store.Count;
        SettingsManager.ClosedWindows = store.Skip(Math.Max(0, count - 100)).ToArray();
        Log.Write($"PersistWindows: done in {stopwatch.ElapsedMilliseconds}ms");
    }

    public void Dispose()
    {
        Log.Write("ExplorerWatcher.Dispose");
        DisposeShellObjects();
        _instanceRunning = false;
        _processWatcher.Dispose();
        GC.SuppressFinalize(this);
    }
}