# Bob Activity Widget

A small Windows-only WPF window showing Bob's current activity. It receives status snapshots from the main Bob process over a local Windows named pipe; it does not open a network port.

## Build

From the repository root:

```powershell
dotnet build .\Bob.StatusWidget\Bob.StatusWidget.csproj
```

## Run with Bob

Build the widget, then set `BOB_STATUS_WIDGET_PATH` to the full path of `Bob.StatusWidget.exe` before starting Bob. Bob will launch the widget automatically. The widget reconnects if Bob restarts.

Example for a Debug build:

```powershell
$env:BOB_STATUS_WIDGET_PATH = (Resolve-Path .\Bob.StatusWidget\bin\Debug\net11.0-windows\Bob.StatusWidget.exe).Path
```

The window is always on top and deliberately does not activate or take keyboard focus. It can be moved, resized, or minimised normally.

The pipe name defaults to `BobActivityStatus`. The widget shows state, activity, target application, detail, last action, and elapsed time.
