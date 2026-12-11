# windows-utils

Small, single-file Windows utilities. Each is one C# source file compiled with the C# compiler that
ships with Windows, so there's no SDK to install and nothing to download.

| Utility                       | What it does                                                                                                           |
| ----------------------------- | ---------------------------------------------------------------------------------------------------------------------- |
| [SideBlackout](#sideblackout) | `Ctrl+Alt+B` blacks out every monitor except the primary one, and back.                                                |
| [GameAffinity](#gameaffinity) | When a game runs, pins it to the 3D V-Cache CCD and moves background work (WSL, browsers, dev tools) to the other CCD. |

## Build

```powershell
.\build.ps1
```

This compiles every utility into an `.exe` next to its source. Requires Windows 10/11 with .NET
Framework 4.x, which is built in.

## SideBlackout

A tiny background app that registers a global hotkey. Press **Ctrl+Alt+B** to cover every
non-primary monitor with a black window, and press it again to bring them back. Windows stay where
they are, and focus isn't taken from the app you're using.

- **Ctrl+Alt+B** toggles the blackout.
- **Double-click** the black area, or click it and press **Esc**, to restore.
- **Ctrl+Alt+Shift+B** quits the app.

```powershell
.\side-blackout\install.ps1             # adds it to your Startup folder and starts it
.\side-blackout\install.ps1 -Uninstall
```

The monitors stay powered on. On an LCD the backlight still glows behind the black.

## GameAffinity

For dual-CCD Ryzen X3D CPUs such as the 7950X3D and 9950X3D. It does what you'd otherwise do by hand
in Task Manager every time you launch a game:

- **Detects games** from the NVIDIA app's game list, and picks up changes to that list automatically.
- **Pins the game** to the CCD with the 3D V-Cache. The CCD is detected from the L3 cache sizes, not
  assumed.
- **Moves background processes** to the other CCD: WSL2's VM (`vmmemWSL`), Docker, browsers, IDEs,
  Node, Python, Claude, Ollama and so on. Processes that start mid-game are moved too.
- **Restores** every process's original affinity when the game exits.
- **Shows a status widget** with game mode on or off, the game's name, and per-CCD load. Drag it
  anywhere and it remembers the position. Right-click it for the config, the log, and Exit.

```powershell
.\game-affinity\install.ps1             # run as admin: registers an elevated logon task
.\game-affinity\install.ps1 -Uninstall
```

It runs elevated because Windows only lets an admin process change the affinity of `vmmemWSL`. The
scheduled task means you approve UAC once at install, not on every login.

### Configuration

The app creates `config.json` next to `GameAffinity.exe` on first run. Saved edits apply within a
few seconds.

- `excludeNvidiaApps`: entries in the NVIDIA app list that aren't games (by display name).
- `extraGames`: games the NVIDIA app doesn't know about, as exe names or full paths.
- `backgroundProcesses`: process names to move to the non-cache CCD during game mode.

`log.txt` records every game mode change and any process that couldn't be moved.

### Notes

- Games with kernel anti-cheat may refuse the affinity change. The widget then says "couldn't pin",
  and background processes are still moved.
- On X3D chips, AMD's chipset driver with Game Mode already tries to steer games to the cache CCD.
  GameAffinity makes it explicit and also gets background load out of the way.

## License

[MIT](LICENSE)
