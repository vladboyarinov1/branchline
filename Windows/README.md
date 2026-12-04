# Branchline for Windows

Windows preview of Branchline. The workspace follows the macOS app with repository tabs, Projects, Commit, side-by-side and unified diffs, and the shared Git Log and Terminal dock.

## Run the preview

1. Install Git for Windows and the .NET 10 Desktop Runtime for your machine's architecture.
2. Extract the x64 or ARM64 ZIP and run `Branchline.exe`.
3. Open an existing repository with Ctrl+O or choose Open Demo. The demo uses a local Git remote.

The builds are framework-dependent and the preview ZIP is unsigned. The macOS DMG is published separately.

| Keys | Action |
| --- | --- |
| Ctrl+O / Ctrl+W | Open repositories / close active tab |
| Ctrl+Tab / Ctrl+Shift+Tab | Next / previous repository tab |
| Ctrl+0 / Ctrl+1 / Ctrl+9 | Commit / Project / Git Log |
| Alt+F12 | Terminal |
| Ctrl+K | Focus commit message |
| Ctrl+Alt+K / Ctrl+Shift+K | Commit and Push / Push preview |
| Ctrl+T / F5 | Update from fetched upstream / refresh |
| Ctrl+D / F7 / Shift+F7 | Focus diff / next or previous change |
| Ctrl+Shift+Left / Right | Previous or next changed file |
| Ctrl+F / Ctrl+S | Search Git Log / save file |
| Ctrl+Delete / Ctrl+Z | Delete and restore a working file from the Commit file list |

Selecting a branch in Git Log browses its history. Use the branch menu to check out a local branch. Fetch and Push can be cancelled. The Play button lists npm scripts from a project's root `package.json` and runs the selected script in the terminal. It needs Node.js and npm on PATH. The Terminal dock runs a native shell through ConPTY with a bounded text transcript. It currently has a separate command field and does not render full-screen terminal apps.

## Build and test

```powershell
dotnet run --project Windows/Branchline.Core.Tests -c Release
dotnet run --project Windows/Branchline.Terminal.Tests -c Release
dotnet publish Windows/Branchline.Windows -c Release -r win-x64 --self-contained false
```

The Git integration suite uses disposable repositories and a local bare remote. The Windows preview workflow tests x64 and ARM64, opens the packaged WPF app against a small project and a 649-commit project, and captures a screenshot and a report for each. Working set and private bytes are measurements of the Branchline process in CI.
