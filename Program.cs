// Program.cs - Window Keeper (tray app)
// IMPORTANT: Remove any "namespace ..." wrapper around this file if Visual Studio added one.
// Also ensure there is ONLY ONE .cs file containing these classes in your project folder,
// or the SDK will compile both and you'll get tons of duplicate errors.

using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows.Forms;

using Timer = System.Windows.Forms.Timer;

internal static class Program
{
    // ---- DPI awareness (Per-Monitor V2, no manifest required) ----
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetProcessDpiAwarenessContext(IntPtr dpiContext);

    // -4 = DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2
    private static readonly IntPtr DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2 = new IntPtr(-4);

    [STAThread]
    private static void Main()
    {
        // ✅ Force true per-monitor DPI awareness (must happen before any UI is created)
        try
        {
            SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
        }
        catch
        {
            // Ignore — should exist on Win10+, but don't crash if unavailable
        }

        // WinForms rendering/scaling mode
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);

        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.Run(new TrayAppContext());
    }
}

internal sealed class TrayAppContext : ApplicationContext
{
    private readonly NotifyIcon _tray;
    private readonly Timer _timer;

    private AppSettings _settings;
    private IntPtr _lockedHwnd = IntPtr.Zero;

    private readonly Icon _iconLocked;
    private readonly Icon _iconNotFound;

    private ToolStripMenuItem? _strictBeginItem;
    private ToolStripMenuItem? _strictEndItem;
    private ToolStripMenuItem? _restoreIfMinItem;

    private const int PollMs = 10_000;

    public TrayAppContext()
    {
        _settings = AppSettings.Load();
        if (_settings.LockedHwnd != 0)
            _lockedHwnd = new IntPtr(_settings.LockedHwnd);

        var menu = new ContextMenuStrip();

        menu.Items.Add("Pick window (crosshair)...", null, (_, __) => PickWindowWithCrosshair());
        menu.Items.Add("Update desired position from current window location", null, (_, __) => UpdateDesiredFromCurrent());
        menu.Items.Add(new ToolStripSeparator());

        _strictBeginItem = new ToolStripMenuItem(
            "Begin strict lock (pin to this exact window instance)",
            null,
            (_, __) => BeginStrictLock()
        );

        _strictEndItem = new ToolStripMenuItem(
            "End strict lock (allow rediscovery if window restarts)",
            null,
            (_, __) => EndStrictLock()
        );

        var strictHelpItem = new ToolStripMenuItem(
            "What is strict lock?\n" +
            "• ON: Only moves the exact same window instance (HWND). If it closes/restarts, nothing moves.\n" +
            "• OFF: If the window restarts/recreates, it will be re-found by signature and kept in place."
        )
        { Enabled = false };

        menu.Items.Add(_strictBeginItem);
        menu.Items.Add(_strictEndItem);
        menu.Items.Add(strictHelpItem);

        menu.Items.Add(new ToolStripSeparator());

        _restoreIfMinItem = new ToolStripMenuItem("Restore if minimized")
        {
            CheckOnClick = true,
            Checked = _settings.RestoreIfMinimized
        };
        _restoreIfMinItem.CheckedChanged += (_, __) =>
        {
            _settings.RestoreIfMinimized = _restoreIfMinItem.Checked;
            _settings.Save();
        };
        menu.Items.Add(_restoreIfMinItem);

        menu.Items.Add(new ToolStripSeparator());

        menu.Items.Add("Stop / Clear selected window (disable enforcement)", null, (_, __) => StopAndClearSelection());

        menu.Items.Add(new ToolStripSeparator());

        menu.Items.Add("Restart as Administrator", null, (_, __) => RestartAsAdministrator());
        menu.Items.Add("Run now", null, (_, __) => EnforceOnce());
        menu.Items.Add("Exit", null, (_, __) => ExitApp());

        menu.Opening += (_, __) =>
        {
            if (_strictBeginItem != null)
            {
                _strictBeginItem.Enabled = _settings.TargetSignature != null;
                _strictBeginItem.Checked = _settings.StrictHwndLock;
            }

            if (_strictEndItem != null)
                _strictEndItem.Enabled = _settings.StrictHwndLock;

            if (_restoreIfMinItem != null)
                _restoreIfMinItem.Checked = _settings.RestoreIfMinimized;
        };

        _iconLocked = CreatePadlockIcon16(isOpen: false);
        _iconNotFound = CreatePadlockIcon16(isOpen: true);

        _tray = new NotifyIcon
        {
            Text = "Window Keeper",
            Icon = _iconNotFound,
            ContextMenuStrip = menu,
            Visible = true
        };

        _timer = new Timer { Interval = PollMs };
        _timer.Tick += (_, __) => EnforceOnce();
        _timer.Start();

        EnforceOnce();
    }

    private void ExitApp()
    {
        _timer.Stop();
        _tray.Visible = false;

        _tray.Dispose();
        _iconLocked.Dispose();
        _iconNotFound.Dispose();

        Application.Exit();
    }

    private void RestartAsAdministrator()
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = Application.ExecutablePath,
                UseShellExecute = true,
                Verb = "runas"
            };
            Process.Start(psi);
            ExitApp();
        }
        catch
        {
            // user cancelled UAC
        }
    }

    private void StopAndClearSelection()
    {
        _lockedHwnd = IntPtr.Zero;

        _settings.LockedHwnd = 0;
        _settings.TargetSignature = null;
        _settings.DesiredRect = null;
        _settings.TargetMonitorIndex = 0;
        _settings.DesiredIsMaximized = false;
        _settings.StrictHwndLock = false;

        _settings.Save();

        SetTrayLocked(false);
        _tray.ShowBalloonTip(1500, "Stopped", "No window selected. Enforcement disabled.", ToolTipIcon.Info);
    }

    private void BeginStrictLock()
    {
        if (_settings.TargetSignature is null)
        {
            MessageBox.Show("Pick a window first.", "Window Keeper");
            return;
        }

        // Temporarily allow rediscovery to get the current HWND, then pin it.
        bool wasStrict = _settings.StrictHwndLock;
        _settings.StrictHwndLock = false;
        var hWnd = GetBestTargetHwnd();
        _settings.StrictHwndLock = wasStrict;

        if (hWnd == IntPtr.Zero)
        {
            MessageBox.Show("Could not find the selected window right now.", "Window Keeper");
            SetTrayLocked(false);
            return;
        }

        _lockedHwnd = hWnd;
        _settings.LockedHwnd = hWnd.ToInt64();
        _settings.StrictHwndLock = true;
        _settings.Save();

        _tray.ShowBalloonTip(
            2500,
            "Strict lock enabled",
            "Pinned to this exact window instance (HWND).\nIf it closes/restarts, Window Keeper will NOT reattach until you end strict lock or pick again.",
            ToolTipIcon.Info);

        EnforceOnce();
    }

    private void EndStrictLock()
    {
        _settings.StrictHwndLock = false;
        _settings.Save();

        _tray.ShowBalloonTip(
            2500,
            "Strict lock disabled",
            "Rediscovery enabled.\nIf the window handle changes (app restarts/recreates), Window Keeper will re-find it by signature.",
            ToolTipIcon.Info);

        EnforceOnce();
    }

    private void PickWindowWithCrosshair()
    {
        using var picker = new CrosshairOverlayPickerForm();
        if (picker.ShowDialog() != DialogResult.OK)
            return;

        var picked = picker.SelectedHwnd;
        if (picked == IntPtr.Zero)
            return;

        _lockedHwnd = picked;
        _settings.LockedHwnd = picked.ToInt64();
        _settings.TargetSignature = BuildSignatureFromWindow(picked);

        var screen = Screen.FromHandle(picked);
        _settings.TargetMonitorIndex = Array.IndexOf(Screen.AllScreens, screen);
        if (_settings.TargetMonitorIndex < 0) _settings.TargetMonitorIndex = 0;

        bool isMax = IsZoomed(picked);
        _settings.DesiredIsMaximized = isMax;

        if (!isMax)
        {
            if (!GetWindowRect(picked, out RECT r))
            {
                MessageBox.Show("Selected window, but failed to read its position/size.", "Window Keeper");
                SetTrayLocked(false);
                return;
            }
            _settings.DesiredRect = new Rectangle(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top);
        }
        else
        {
            _settings.DesiredRect = null;
        }

        // New pick defaults back to normal mode
        _settings.StrictHwndLock = false;

        _settings.Save();

        bool targetElevated = TryIsProcessElevatedForWindow(picked, out bool elevated) && elevated;
        bool meElevated = IsCurrentProcessElevated();

        if (targetElevated && !meElevated)
        {
            SetTrayLocked(false);
            MessageBox.Show(
                "You selected a window that is running as Administrator.\n\n" +
                "This app is NOT running elevated, so Windows will block it from moving that window.\n\n" +
                "Use the tray menu: 'Restart as Administrator'.",
                "Window is elevated",
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
        }
        else
        {
            SetTrayLocked(true);
            _tray.ShowBalloonTip(
                2000,
                "Selected",
                isMax
                    ? $"Window selected.\nSaved: Maximized on monitor {_settings.TargetMonitorIndex}."
                    : $"Window selected.\nSaved position + monitor ({_settings.TargetMonitorIndex}).",
                ToolTipIcon.Info);
        }

        EnforceOnce();
    }

    private void UpdateDesiredFromCurrent()
    {
        var hWnd = GetBestTargetHwnd();
        if (hWnd == IntPtr.Zero)
        {
            MessageBox.Show("Could not find the selected window.\nPick a window first.", "Window Keeper");
            SetTrayLocked(false);
            return;
        }

        var screen = Screen.FromHandle(hWnd);
        _settings.TargetMonitorIndex = Array.IndexOf(Screen.AllScreens, screen);
        if (_settings.TargetMonitorIndex < 0) _settings.TargetMonitorIndex = 0;

        bool isMax = IsZoomed(hWnd);
        _settings.DesiredIsMaximized = isMax;

        if (!isMax)
        {
            if (!GetWindowRect(hWnd, out RECT r))
            {
                MessageBox.Show("Failed to read window rectangle.", "Window Keeper");
                SetTrayLocked(false);
                return;
            }
            _settings.DesiredRect = new Rectangle(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top);
        }
        else
        {
            _settings.DesiredRect = null;
        }

        _lockedHwnd = hWnd;
        _settings.LockedHwnd = hWnd.ToInt64();
        _settings.TargetSignature = BuildSignatureFromWindow(hWnd);

        _settings.Save();

        SetTrayLocked(true);
        _tray.ShowBalloonTip(
            1500,
            "Updated",
            isMax
                ? $"Saved: Maximized on monitor {_settings.TargetMonitorIndex}."
                : $"Saved: Position/size on monitor {_settings.TargetMonitorIndex}.",
            ToolTipIcon.Info);

        EnforceOnce();
    }

    private void EnforceOnce()
    {
        if (_settings.TargetSignature is null)
        {
            SetTrayLocked(false);
            return;
        }

        var hWnd = GetBestTargetHwnd();
        if (hWnd == IntPtr.Zero)
        {
            SetTrayLocked(false);
            return;
        }

        var screens = Screen.AllScreens;
        var targetIdx = Math.Clamp(_settings.TargetMonitorIndex, 0, screens.Length - 1);
        var targetBounds = screens[targetIdx].Bounds;

        // If minimized: optionally restore, else leave it alone (but still "tracked")
        if (IsIconic(hWnd))
        {
            if (_settings.RestoreIfMinimized)
            {
                ShowWindow(hWnd, SW_RESTORE);
                // continue enforcing after restoring
            }
            else
            {
                SetTrayLocked(true);
                return;
            }
        }

        // ---- Maximized target behavior ----
        if (_settings.DesiredIsMaximized)
        {
            bool isMaxNow = IsZoomed(hWnd);

            var currentScreen = Screen.FromHandle(hWnd);
            bool onTargetMonitor =
                string.Equals(currentScreen.DeviceName, screens[targetIdx].DeviceName, StringComparison.OrdinalIgnoreCase);

            // Already correct: do nothing (prevents blinking)
            if (isMaxNow && onTargetMonitor)
            {
                SetTrayLocked(true);
                return;
            }

            bool ok = true;

            // Need to move monitors
            if (!onTargetMonitor)
            {
                if (isMaxNow)
                    ShowWindow(hWnd, SW_RESTORE);

                int x = targetBounds.Left + 50;
                int y = targetBounds.Top + 50;

                ok = SetWindowPos(
                    hWnd,
                    IntPtr.Zero,
                    x,
                    y,
                    0,
                    0,
                    SWP_NOZORDER | SWP_NOACTIVATE | SWP_NOSIZE | SWP_SHOWWINDOW
                );

                // Only maximize if not already maximized after the move
                if (!IsZoomed(hWnd))
                    ShowWindow(hWnd, SW_MAXIMIZE);

                SetTrayLocked(ok);
                return;
            }

            // Correct monitor but not maximized
            if (!isMaxNow)
                ShowWindow(hWnd, SW_MAXIMIZE);

            SetTrayLocked(true);
            return;
        }

        // ---- Normal (restored) target behavior ----
        if (_settings.DesiredRect is null)
        {
            SetTrayLocked(false);
            return;
        }

        var desired = _settings.DesiredRect.Value;
        var clamped = ClampRectToMonitor(desired, targetBounds);

        if (!GetWindowRect(hWnd, out RECT cur))
        {
            SetTrayLocked(false);
            return;
        }

        var curRect = new Rectangle(cur.Left, cur.Top, cur.Right - cur.Left, cur.Bottom - cur.Top);

        if (RectClose(curRect, clamped, tolerancePx: 3))
        {
            SetTrayLocked(true);
            return;
        }

        if (IsZoomed(hWnd))
            ShowWindow(hWnd, SW_RESTORE);

        bool moved = SetWindowPos(
            hWnd,
            IntPtr.Zero,
            clamped.X,
            clamped.Y,
            clamped.Width,
            clamped.Height,
            SWP_NOZORDER | SWP_NOACTIVATE | SWP_SHOWWINDOW
        );

        SetTrayLocked(moved);
    }

    private void SetTrayLocked(bool locked)
    {
        _tray.Icon = locked ? _iconLocked : _iconNotFound;

        string mode = _settings.StrictHwndLock ? "Strict" : "Normal";
        string desiredState = _settings.DesiredIsMaximized ? "Maximized" : "Position";
        string restoreMin = _settings.RestoreIfMinimized ? "RestoreMin=On" : "RestoreMin=Off";

        _tray.Text = locked
            ? $"Window Keeper ({mode} • {desiredState} • {restoreMin})"
            : $"Window Keeper ({mode} • {desiredState} • {restoreMin}: cannot find/move)";
    }

    // ---------------- Discovery ----------------

    private IntPtr GetBestTargetHwnd()
    {
        var sig = _settings.TargetSignature;
        if (sig is null)
            return IntPtr.Zero;

        if (_lockedHwnd == IntPtr.Zero && _settings.LockedHwnd != 0)
            _lockedHwnd = new IntPtr(_settings.LockedHwnd);

        // STRICT MODE: only accept the pinned HWND
        if (_settings.StrictHwndLock)
        {
            if (_lockedHwnd != IntPtr.Zero && IsWindow(_lockedHwnd) && WindowMatchesSignature(_lockedHwnd, sig))
                return _lockedHwnd;

            return IntPtr.Zero;
        }

        // NORMAL MODE: prefer existing HWND
        if (_lockedHwnd != IntPtr.Zero && IsWindow(_lockedHwnd))
        {
            if (WindowMatchesSignature(_lockedHwnd, sig))
                return _lockedHwnd;
        }

        // Rediscover by signature (works even when minimized)
        var found = FindWindowBySignature(sig);
        if (found != IntPtr.Zero)
        {
            _lockedHwnd = found;
            _settings.LockedHwnd = found.ToInt64();
            _settings.TargetSignature = BuildSignatureFromWindow(found);
            _settings.Save();
        }

        return found;
    }

    private static TargetSignature BuildSignatureFromWindow(IntPtr hWnd)
    {
        GetWindowThreadProcessId(hWnd, out uint pid);

        string processName = "";
        try { processName = Process.GetProcessById((int)pid).ProcessName; } catch { }

        return new TargetSignature
        {
            Title = GetWindowTextSafe(hWnd),
            ClassName = GetClassNameSafe(hWnd),
            ProcessName = processName
        };
    }

    private static bool WindowMatchesSignature(IntPtr hWnd, TargetSignature sig)
    {
        // IMPORTANT: minimized windows often report IsWindowVisible=false, so allow IsIconic
        bool isMin = IsIconic(hWnd);
        if (!IsWindowVisible(hWnd) && !isMin) return false;

        var title = GetWindowTextSafe(hWnd);
        var cls = GetClassNameSafe(hWnd);

        GetWindowThreadProcessId(hWnd, out uint pid);

        string proc = "";
        try { proc = Process.GetProcessById((int)pid).ProcessName; } catch { }

        if (!string.IsNullOrWhiteSpace(sig.ProcessName) &&
            !proc.Equals(sig.ProcessName, StringComparison.OrdinalIgnoreCase))
            return false;

        if (!string.IsNullOrWhiteSpace(sig.ClassName) &&
            !cls.Equals(sig.ClassName, StringComparison.Ordinal))
            return false;

        // Soft title match
        if (!string.IsNullOrWhiteSpace(sig.Title))
        {
            var a = title.Trim();
            var b = sig.Title.Trim();
            if (!a.Contains(b, StringComparison.OrdinalIgnoreCase) &&
                !b.Contains(a, StringComparison.OrdinalIgnoreCase))
                return false;
        }

        // Size filters: DO NOT apply to minimized windows (their rect can be tiny/off-screen)
        if (!isMin)
        {
            if (!GetWindowRect(hWnd, out RECT r)) return false;
            int w = r.Right - r.Left;
            int h = r.Bottom - r.Top;
            if (w < 200 || h < 150) return false;
        }

        return true;
    }

    private static IntPtr FindWindowBySignature(TargetSignature sig)
    {
        IntPtr best = IntPtr.Zero;
        long bestArea = -1;

        EnumWindows((hWnd, _) =>
        {
            bool isMin = IsIconic(hWnd);

            // Skip windows that are neither visible nor minimized
            if (!IsWindowVisible(hWnd) && !isMin) return true;

            if (GetWindow(hWnd, GW_OWNER) != IntPtr.Zero) return true;

            uint exStyle = (uint)GetWindowLongPtr(hWnd, GWL_EXSTYLE).ToInt64();
            if ((exStyle & WS_EX_TOOLWINDOW) != 0) return true;

            if (!WindowMatchesSignature(hWnd, sig)) return true;

            int w, h;

            if (!isMin)
            {
                if (!GetWindowRect(hWnd, out RECT r)) return true;
                w = r.Right - r.Left;
                h = r.Bottom - r.Top;
                if (w < 200 || h < 150) return true;
            }
            else
            {
                // For minimized windows, use restored size from WINDOWPLACEMENT (more stable)
                var wp = new WINDOWPLACEMENT { length = Marshal.SizeOf<WINDOWPLACEMENT>() };
                if (!GetWindowPlacement(hWnd, ref wp))
                {
                    w = 1; h = 1;
                }
                else
                {
                    w = wp.rcNormalPosition.Right - wp.rcNormalPosition.Left;
                    h = wp.rcNormalPosition.Bottom - wp.rcNormalPosition.Top;
                    if (w <= 0 || h <= 0) { w = 1; h = 1; }
                }
            }

            long area = (long)w * (long)h;
            if (area > bestArea)
            {
                bestArea = area;
                best = hWnd;
            }

            return true;
        }, IntPtr.Zero);

        return best;
    }

    private static string GetWindowTextSafe(IntPtr hWnd)
    {
        int len = GetWindowTextLength(hWnd);
        if (len <= 0) return "";
        var sb = new StringBuilder(len + 1);
        GetWindowText(hWnd, sb, sb.Capacity);
        return sb.ToString();
    }

    private static string GetClassNameSafe(IntPtr hWnd)
    {
        var sb = new StringBuilder(256);
        int len = GetClassName(hWnd, sb, sb.Capacity);
        return len > 0 ? sb.ToString() : "";
    }

    // ---------------- Geometry helpers ----------------

    private static bool RectClose(Rectangle a, Rectangle b, int tolerancePx)
    {
        static int d(int x, int y) => Math.Abs(x - y);
        return d(a.X, b.X) <= tolerancePx &&
               d(a.Y, b.Y) <= tolerancePx &&
               d(a.Width, b.Width) <= tolerancePx &&
               d(a.Height, b.Height) <= tolerancePx;
    }

    private static Rectangle ClampRectToMonitor(Rectangle r, Rectangle monitorBounds)
    {
        int x = r.X, y = r.Y;

        if (r.Right < monitorBounds.Left || r.Left > monitorBounds.Right ||
            r.Bottom < monitorBounds.Top || r.Top > monitorBounds.Bottom)
        {
            x = monitorBounds.Left + 20;
            y = monitorBounds.Top + 20;
        }

        x = Math.Min(Math.Max(x, monitorBounds.Left), monitorBounds.Right - Math.Max(50, r.Width));
        y = Math.Min(Math.Max(y, monitorBounds.Top), monitorBounds.Bottom - Math.Max(50, r.Height));

        return new Rectangle(x, y, r.Width, r.Height);
    }

    // ---------------- Elevation checks ----------------

    private static bool IsCurrentProcessElevated()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            return TryIsTokenElevated(identity.Token, out bool elevated) && elevated;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryIsProcessElevatedForWindow(IntPtr hWnd, out bool elevated)
    {
        elevated = false;

        try
        {
            GetWindowThreadProcessId(hWnd, out uint pid);
            if (pid == 0) return false;

            IntPtr hProcess = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (hProcess == IntPtr.Zero)
                return false;

            try
            {
                if (!OpenProcessToken(hProcess, TOKEN_QUERY, out IntPtr hToken))
                    return false;

                try
                {
                    return TryIsTokenElevated(hToken, out elevated);
                }
                finally
                {
                    CloseHandle(hToken);
                }
            }
            finally
            {
                CloseHandle(hProcess);
            }
        }
        catch
        {
            return false;
        }
    }

    private static bool TryIsTokenElevated(IntPtr tokenHandle, out bool elevated)
    {
        elevated = false;
        int size = Marshal.SizeOf<TOKEN_ELEVATION>();
        IntPtr p = Marshal.AllocHGlobal(size);
        try
        {
            if (!GetTokenInformation(tokenHandle, TOKEN_INFORMATION_CLASS.TokenElevation, p, size, out _))
                return false;

            var te = Marshal.PtrToStructure<TOKEN_ELEVATION>(p);
            elevated = te.TokenIsElevated != 0;
            return true;
        }
        finally
        {
            Marshal.FreeHGlobal(p);
        }
    }

    // ---------------- Tray icon generation ----------------

    private static Icon CreatePadlockIcon16(bool isOpen)
    {
        const int size = 16;

        using var bmp = new Bitmap(size, size);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Color.Transparent);

        using var blue = new SolidBrush(Color.FromArgb(0, 120, 215));
        using var outline = new Pen(Color.FromArgb(0, 90, 170), 1);

        var body = new Rectangle(3, 7, 10, 8);
        g.FillRoundedRectangle(blue, body, radius: 2);
        g.DrawRoundedRectangle(outline, body, radius: 2);

        using var shacklePen = new Pen(Color.FromArgb(0, 90, 170), 2);
        if (!isOpen)
            g.DrawArc(shacklePen, 4, 1, 8, 8, 200, 140);
        else
            g.DrawArc(shacklePen, 6, 1, 8, 8, 220, 140);

        using var hole = new SolidBrush(Color.FromArgb(240, 240, 240));
        g.FillEllipse(hole, 7, 10, 2, 2);
        g.FillRectangle(hole, 7, 12, 2, 2);

        IntPtr hIcon = bmp.GetHicon();
        try
        {
            using var tmp = Icon.FromHandle(hIcon);
            return (Icon)tmp.Clone();
        }
        finally
        {
            DestroyIcon(hIcon);
        }
    }

    // ---------------- Settings ----------------

    private sealed class AppSettings
    {
        public Rectangle? DesiredRect { get; set; }
        public bool DesiredIsMaximized { get; set; } = false;
        public int TargetMonitorIndex { get; set; } = 0;

        public long LockedHwnd { get; set; } = 0;
        public bool StrictHwndLock { get; set; } = false;
        public bool RestoreIfMinimized { get; set; } = false;

        public TargetSignature? TargetSignature { get; set; }

        private static string SettingsPath =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "WindowKeeper", "settings.json");

        public void Save()
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
            File.WriteAllText(SettingsPath, JsonSerializer.Serialize(this, new JsonSerializerOptions
            {
                WriteIndented = true,
                Converters = { new JsonStringEnumConverter() }
            }));
        }

        public static AppSettings Load()
        {
            try
            {
                if (File.Exists(SettingsPath))
                    return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(SettingsPath)) ?? new AppSettings();
            }
            catch { }
            return new AppSettings();
        }
    }

    private sealed class TargetSignature
    {
        public string Title { get; set; } = "";
        public string ClassName { get; set; } = "";
        public string ProcessName { get; set; } = "";
    }

    // ---------------- Win32 ----------------

    private const int SW_RESTORE = 9;
    private const int SW_MAXIMIZE = 3;

    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_SHOWWINDOW = 0x0040;

    private const int GWL_EXSTYLE = -20;
    private const uint WS_EX_TOOLWINDOW = 0x00000080;
    private const uint GW_OWNER = 4;

    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    private const uint TOKEN_QUERY = 0x0008;

    private enum TOKEN_INFORMATION_CLASS
    {
        TokenElevation = 20
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TOKEN_ELEVATION
    {
        public int TokenIsElevated;
    }

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WINDOWPLACEMENT
    {
        public int length;
        public int flags;
        public int showCmd;
        public POINT ptMinPosition;
        public POINT ptMaxPosition;
        public RECT rcNormalPosition;
    }

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int GetWindowTextLength(IntPtr hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsZoomed(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(
        IntPtr hWnd,
        IntPtr hWndInsertAfter,
        int X,
        int Y,
        int cx,
        int cy,
        uint uFlags);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    private static extern bool GetWindowPlacement(IntPtr hWnd, ref WINDOWPLACEMENT lpwndpl);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr ProcessHandle, uint DesiredAccess, out IntPtr TokenHandle);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(
        IntPtr TokenHandle,
        TOKEN_INFORMATION_CLASS TokenInformationClass,
        IntPtr TokenInformation,
        int TokenInformationLength,
        out int ReturnLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);
}

// Crosshair overlay picker (transparent click-through + global mouse hook)
internal sealed class CrosshairOverlayPickerForm : Form
{
    private readonly Label _label;
    private readonly Timer _timer;

    private IntPtr _currentHwnd = IntPtr.Zero;
    private Rectangle _lastFrame = Rectangle.Empty;

    public IntPtr SelectedHwnd { get; private set; } = IntPtr.Zero;

    private IntPtr _mouseHook = IntPtr.Zero;
    private LowLevelMouseProc? _mouseProc;

    public CrosshairOverlayPickerForm()
    {
        Bounds = SystemInformation.VirtualScreen;

        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;

        BackColor = Color.Magenta;
        TransparencyKey = Color.Magenta;

        Cursor = Cursors.Cross;
        KeyPreview = true;

        _label = new Label
        {
            AutoSize = false,
            Width = 720,
            Height = 84,
            Left = 12,
            Top = 12,
            BackColor = Color.FromArgb(235, 235, 235),
            ForeColor = Color.Black,
            Padding = new Padding(8),
            Font = new Font("Segoe UI", 9f),
            Text = "Crosshair active.\nHover a window to preview.\nLEFT-click to select • Right-click or Esc to cancel"
        };
        Controls.Add(_label);

        KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Escape) Cancel();
        };

        _timer = new Timer { Interval = 40 };
        _timer.Tick += (_, __) => Tick();

        Shown += (_, __) =>
        {
            _timer.Start();
            InstallMouseHook();
            Activate();
        };

        FormClosed += (_, __) =>
        {
            _timer.Stop();
            UninstallMouseHook();
            ClearHighlight();
        };
    }

    protected override CreateParams CreateParams
    {
        get
        {
            const int WS_EX_TOOLWINDOW = 0x00000080;
            const int WS_EX_LAYERED = 0x00080000;
            const int WS_EX_TRANSPARENT = 0x00000020;

            var cp = base.CreateParams;
            cp.ExStyle |= WS_EX_TOOLWINDOW | WS_EX_LAYERED | WS_EX_TRANSPARENT;
            return cp;
        }
    }

    private void Cancel()
    {
        ClearHighlight();
        DialogResult = DialogResult.Cancel;
        Close();
    }

    private void Tick()
    {
        var hWnd = GetTopLevelWindowUnderCursor();
        if (hWnd == IntPtr.Zero || hWnd == Handle)
            return;

        if (hWnd != _currentHwnd)
        {
            _currentHwnd = hWnd;
            HighlightWindow(_currentHwnd);

            string title = GetWindowTextSafe(_currentHwnd);
            if (string.IsNullOrWhiteSpace(title)) title = "(no title)";

            _label.Text =
                "Crosshair active.\n" +
                $"Hovering: {title}\n" +
                "LEFT-click to select • Right-click or Esc to cancel";
            _label.Refresh();
        }
    }

    private IntPtr GetTopLevelWindowUnderCursor()
    {
        GetCursorPos(out POINT pt);

        IntPtr hWnd = WindowFromPoint(pt);
        if (hWnd == IntPtr.Zero) return IntPtr.Zero;

        hWnd = GetAncestor(hWnd, GA_ROOT);

        if (!IsWindowVisible(hWnd) && !IsIconic(hWnd)) return IntPtr.Zero;
        if (GetWindow(hWnd, GW_OWNER) != IntPtr.Zero) return IntPtr.Zero;

        return hWnd;
    }

    private void HighlightWindow(IntPtr hWnd)
    {
        ClearHighlight();
        if (!GetWindowRect(hWnd, out RECT r)) return;

        _lastFrame = Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);
        ControlPaint.DrawReversibleFrame(_lastFrame, Color.Red, FrameStyle.Thick);
    }

    private void ClearHighlight()
    {
        if (_lastFrame != Rectangle.Empty)
        {
            ControlPaint.DrawReversibleFrame(_lastFrame, Color.Red, FrameStyle.Thick);
            _lastFrame = Rectangle.Empty;
        }
    }

    private void InstallMouseHook()
    {
        if (_mouseHook != IntPtr.Zero) return;

        _mouseProc = MouseHookCallback;

        using var curProc = Process.GetCurrentProcess();
        using var curMod = curProc.MainModule!;
        IntPtr hMod = GetModuleHandle(curMod.ModuleName!);

        _mouseHook = SetWindowsHookEx(WH_MOUSE_LL, _mouseProc, hMod, 0);
    }

    private void UninstallMouseHook()
    {
        if (_mouseHook == IntPtr.Zero) return;

        UnhookWindowsHookEx(_mouseHook);
        _mouseHook = IntPtr.Zero;
        _mouseProc = null;
    }

    private IntPtr MouseHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            int msg = wParam.ToInt32();

            if (msg == WM_RBUTTONDOWN)
            {
                BeginInvoke(new Action(Cancel));
                return (IntPtr)1;
            }

            if (msg == WM_LBUTTONDOWN)
            {
                var hWnd = GetTopLevelWindowUnderCursor();
                if (hWnd != IntPtr.Zero)
                {
                    BeginInvoke(new Action(() =>
                    {
                        SelectedHwnd = hWnd;
                        ClearHighlight();
                        DialogResult = DialogResult.OK;
                        Close();
                    }));
                    return (IntPtr)1;
                }
            }
        }

        return CallNextHookEx(_mouseHook, nCode, wParam, lParam);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    private const uint GA_ROOT = 2;
    private const uint GW_OWNER = 4;

    private const int WH_MOUSE_LL = 14;
    private const int WM_LBUTTONDOWN = 0x0201;
    private const int WM_RBUTTONDOWN = 0x0204;

    private delegate IntPtr LowLevelMouseProc(int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(POINT Point);

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr hwnd, uint gaFlags);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int GetWindowTextLength(IntPtr hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelMouseProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern IntPtr GetModuleHandle(string lpModuleName);

    private static string GetWindowTextSafe(IntPtr hWnd)
    {
        int len = GetWindowTextLength(hWnd);
        if (len <= 0) return "";
        var sb = new StringBuilder(len + 1);
        GetWindowText(hWnd, sb, sb.Capacity);
        return sb.ToString();
    }
}

// Drawing helpers
internal static class GraphicsExtensions
{
    public static void FillRoundedRectangle(this Graphics g, Brush brush, Rectangle rect, int radius)
    {
        using var path = RoundedRect(rect, radius);
        g.FillPath(brush, path);
    }

    public static void DrawRoundedRectangle(this Graphics g, Pen pen, Rectangle rect, int radius)
    {
        using var path = RoundedRect(rect, radius);
        g.DrawPath(pen, path);
    }

    private static GraphicsPath RoundedRect(Rectangle bounds, int radius)
    {
        int d = radius * 2;
        var path = new GraphicsPath();
        path.AddArc(bounds.Left, bounds.Top, d, d, 180, 90);
        path.AddArc(bounds.Right - d, bounds.Top, d, d, 270, 90);
        path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
        path.AddArc(bounds.Left, bounds.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }
}
