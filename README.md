# Branchline

A free, lightweight Git GUI for macOS and Windows. Review diffs, browse commit history, and commit and push changes from one window.

I built Branchline for the part of coding that comes after the edits. Whether you wrote them yourself or an agent did, you can see exactly what changed, pick what goes into the commit, and check what you're about to push. The Git panels and shortcuts will feel familiar if you've used WebStorm.

[**Download for macOS**](https://github.com/vladboyarinov1/branchline/releases/latest/download/Branchline.dmg) · [Project website](https://vladboyarinov1.github.io/branchline/) · [Watch the demo](https://github.com/vladboyarinov1/branchline/releases/download/v1.0.21/Branchline-demo.mp4)

[Windows builds and instructions](Windows/README.md)

macOS 14 or later · Apple Silicon and Intel

[Install with Homebrew](docs/installation.md#homebrew) · [Plain-text project guide](llms.txt)

![Branchline showing changed files, a side-by-side TypeScript diff, and the commit graph for the sample Signalboard repository](docs/branchline-signalboard.png)

## Small by design

The download is under 10 MB. Branchline loads history in pages and opens diffs on demand. On an Apple Silicon Mac, version 1.0.20 used about 53 MiB of physical memory at idle with the sample repository open and the terminal closed.

## What you can do

- Review a side-by-side or unified diff and select files to include in a commit.
- Browse branches and tags, search commit history, and see which commits are ahead or behind.
- Fetch updates, apply them to the current branch, and preview outgoing commits before pushing.
- Keep multiple repositories open in tabs. Each project has its own terminal sessions.
- Browse and edit text files, or run a script from the project's `package.json` with the Play button.

Branchline uses the Git installed on your Mac, including your existing Git configuration, hooks, and SSH or HTTPS credential helpers.

## Get started

1. Open the DMG and drag Branchline into Applications.
2. Open a Git repository with `⌘O`, drag a folder into the window, or click **Open Demo** to try Branchline with a sample repository.
3. Use `⌘0` for Commit, `⌘1` for Project, `⌘9` for Git Log, and `⌥F12` for Terminal.

Git is available through Apple's Command Line Tools (`xcode-select --install`) or Homebrew.

See the [user guide](docs/usage.md) for shortcuts and Git workflows, or follow the [guide to reviewing changes from Claude Code, Codex, and Cursor](https://vladboyarinov1.github.io/branchline/review-codex-changes/).

The download is ad-hoc signed. Since it has no Apple notarization, macOS may show a security warning on first launch. You can also build from source.

## Build from source

[![Tests](https://github.com/vladboyarinov1/branchline/actions/workflows/tests.yml/badge.svg?branch=main)](https://github.com/vladboyarinov1/branchline/actions/workflows/tests.yml)

Requires Xcode 27 or later (Swift 6.4).

```sh
./Scripts/package.sh ./dist --dmg
```

Add `--arch native` to build for the current Mac only. The terminal uses [SwiftTerm](https://github.com/migueldeicaza/SwiftTerm). The code font is [JetBrains Mono](https://www.jetbrains.com/lp/mono/).

## Feedback

[Report a bug](https://github.com/vladboyarinov1/branchline/issues/new?template=bug-report.yml) or [suggest a feature](https://github.com/vladboyarinov1/branchline/issues/new?template=feature-request.yml).

## License

Created and maintained by **Vlad Boyarinov**. Branchline is available under the [MIT License](LICENSE).
