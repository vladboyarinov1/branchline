# Install Branchline on macOS

Branchline is a free, MIT-licensed Git GUI for macOS 14 (Sonoma) or later. The same installer works on Apple Silicon and Intel Macs.

## Homebrew

Use the tap in the Branchline repository.

```sh
brew tap vladboyarinov1/branchline https://github.com/vladboyarinov1/branchline
brew install --cask vladboyarinov1/branchline/branchline
```

The cask downloads a specific release from GitHub and checks its SHA-256 before copying Branchline into Applications. For a Homebrew-managed install, use `brew update` followed by `brew upgrade --cask vladboyarinov1/branchline/branchline` to update.

## Download the DMG

Open the [latest DMG](https://github.com/vladboyarinov1/branchline/releases/latest/download/Branchline.dmg) and drag Branchline into Applications. To update a manual install, quit Branchline and replace the old copy with the new one. Project settings and commit drafts are stored separately.

The GitHub build is ad-hoc signed and has no Apple notarization. macOS may ask you to approve the first launch. You can also [build from source](../README.md#build-from-source).

## Open your first repository

Branchline uses Git from Apple's Command Line Tools (`xcode-select --install`) or Homebrew, along with your existing Git configuration, hooks, and credential helpers. Press `⌘O` to open a repository or click **Open Demo** to try a sample project. See the [user guide](usage.md) for Git workflows and shortcuts.
