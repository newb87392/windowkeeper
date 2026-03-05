# Window Keeper

Window Keeper is a lightweight Windows tray application that keeps a specific window locked to a monitor and position. It was originally designed to keep **Blue Iris** fixed in **full screen on a specific monitor**, but it works with most standard Windows applications.

The program runs silently in the system tray and periodically checks the target window. If the window moves, resizes, switches monitors, or loses its maximized state, Window Keeper restores it to the desired location.

---

# Primary Use Case

This tool was originally built for **Blue Iris**, a popular video surveillance application.

Many users run Blue Iris on a dedicated monitor for live camera viewing. However:

- Windows updates
- monitor changes
- remote sessions
- accidental dragging
- application restarts

can cause the Blue Iris window to move to the wrong monitor or lose fullscreen.

Window Keeper solves this by:

- Detecting the Blue Iris window
- Ensuring it stays on the selected monitor
- Restoring it to **maximized/fullscreen**
- Automatically re-finding the window if Blue Iris restarts

---

# Features

### Window Locking
Lock a window to:

- a specific monitor
- a specific position and size
- or a maximized/fullscreen state

### Automatic Recovery
If the application restarts and creates a new window handle, Window Keeper can automatically rediscover it using:

- process name
- window class
- window title

### Strict Lock Mode
Two locking modes exist:

**Normal Mode**
- If the program restarts or recreates its window, Window Keeper will find the new window automatically.

**Strict Lock Mode**
- Window Keeper will only control the exact window instance originally selected.
- If that window closes, enforcement stops.

### Admin Elevation Support
Some applications (including Blue Iris) run as Administrator.

Windows prevents non-admin programs from moving admin windows.  
If this happens, Window Keeper allows you to restart itself as Administrator directly from the tray menu.

### Minimized Window Handling
Optional setting:

**Restore if minimized**

When enabled, Window Keeper will restore the window if it becomes minimized.

### Tray-Based UI
All controls are available through the system tray icon.

No taskbar window is required.

---

# How It Works

Every 10 seconds the program:

1. Locates the target window
2. Verifies it is on the correct monitor
3. Checks its size and position
4. Corrects any deviation

If the window is supposed to be maximized, it ensures the window is maximized on the correct monitor.

If the window is supposed to be restored, it enforces the exact saved rectangle.

---

# Usage

## 1. Start the program
Run the executable.  
An icon will appear in the system tray.

## 2. Select a window
Right click the tray icon and choose:

```
Pick window (crosshair)...
```

Then click the window you want to control.

## 3. The program saves
- the monitor
- the window position
- the window size or maximized state

Window Keeper will begin enforcing the position automatically.

---

# Tray Menu Options

### Pick window (crosshair)
Select the window to control.

### Update desired position from current window location
Save the current window size/position as the desired state.

### Begin strict lock
Lock to the exact window instance.

### End strict lock
Allow rediscovery if the application restarts.

### Restore if minimized
Automatically restore minimized windows.

### Stop / Clear selected window
Disable enforcement and clear the saved window.

### Restart as Administrator
Restart the program with elevated privileges.

Useful when controlling admin applications like **Blue Iris**.

### Run now
Immediately enforce window position.

### Exit
Close Window Keeper.

---

# Configuration Storage

Settings are stored in:

```
%APPDATA%\WindowKeeper\settings.json
```

Saved information includes:

- window signature
- desired monitor
- window rectangle
- maximized state
- strict lock state

---

# Limitations

### Administrator Windows
Windows security prevents non-admin programs from moving admin windows.

If the target application runs as Administrator, Window Keeper must also run as Administrator.

### Some GPU / Game Windows
Certain hardware accelerated or game windows may ignore repositioning commands.

### UWP / Store Apps
Some UWP windows cannot be repositioned reliably.

---

# Requirements

- Windows 10 or later
- .NET (built with .NET WinForms)

---

# Why This Exists

Blue Iris users often dedicate a monitor to camera viewing.  
Unfortunately Windows sometimes moves or resizes the window unexpectedly.

Window Keeper was written to **force Blue Iris to stay maximized on a chosen monitor** no matter what.
