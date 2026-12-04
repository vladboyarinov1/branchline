# Install Branchline

## macOS

The universal installer works on Apple Silicon and Intel with macOS 14 (Sonoma) or later.

## Homebrew

Use the tap in the Branchline repository.

```sh
brew tap vladboyarinov1/branchline https://github.com/vladboyarinov1/branchline
brew install --cask vladboyarinov1/branchline/branchline
```

The cask downloads a specific release from GitHub and checks its SHA-256 before copying Branchline into Applications. For a Homebrew-managed install, use `brew update` followed by `brew upgrade --cask vladboyarinov1/branchline/branchline` to update.

## Download the DMG

Open the [latest DMG](https://github.com/vladboyarinov1/branchline/releases/latest/download/Branchline.dmg) and drag Branchline into Applications.

The GitHub build is ad-hoc signed and has no Apple notarization. macOS may ask you to approve the first launch. You can also [build from source](../README.md#build-from-source).

## Windows

1. Install [Git for Windows](https://git-scm.com/install/windows) and the [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/en-us/download/dotnet/10.0) for your PC's architecture.
2. Download [Windows x64](https://github.com/vladboyarinov1/branchline/releases/latest/download/Branchline-Windows-x64.zip) for an Intel or AMD PC, or [Windows ARM64](https://github.com/vladboyarinov1/branchline/releases/latest/download/Branchline-Windows-arm64.zip) for a Windows on Arm PC.
3. Extract the ZIP to a writable folder and run `Branchline.exe` from that folder.

## Updates

If your copy predates in-app updates, install the latest build once using the directions above. When a newer version is available, click the download button above Terminal. Branchline checks the package before installing it and reopens your workspace. Project settings and commit drafts are stored separately.

For a Homebrew-managed install, use the [cask upgrade command](#homebrew).

## Open your first repository

On macOS, install Git through Apple's Command Line Tools (`xcode-select --install`) or Homebrew. Once Git is installed, Branchline uses your existing configuration, hooks, and credential helpers on either platform. Press `⌘O` on Mac or `Ctrl+O` on Windows to open a repository, or click **Open Demo** to try a sample project. See the [macOS user guide](usage.md) or [Windows guide](../Windows/README.md) for shortcuts.
