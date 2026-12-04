# Release Branchline

Each release uses one Git commit and the same version on macOS, Windows x64, and Windows ARM64.

1. Make the change on each platform it affects. Run its tests and review the Windows smoke screenshots when the interface changes.
2. Set the next version in `VERSION` and merge to `main`. Create and push a matching tag on that commit. Regular commits can keep the current release version.
3. Run **Release packages** in GitHub Actions for that tag with **Create a GitHub draft release** enabled. From a terminal, use `gh workflow run release.yml --ref "v$(cat VERSION)" -f create_draft=true`.
4. Review the logs, release notes, and artifacts. Publish the release from GitHub after checking the draft.

To build candidates without creating a draft, run the workflow on a branch with the draft option off. App and packaging changes on `windows-preview` also run this build. Download all three packages and the manifest from the workflow run.

The workflow builds and verifies the universal `Branchline.dmg` on macOS. It extracts and opens both Windows ZIPs on native x64 and ARM64 runners, with Git, terminal, and update checks. Release assets retain stable names so existing download links continue to work.

## In-app update manifest

`Branchline-update.json` contains the release `version` and an `assets` object keyed by `macos`, `win-x64`, and `win-arm64`. Each entry contains the GitHub asset `name` and its lowercase hexadecimal `sha256`. Keep the manifest and the three archives together. When an archive changes before publication, regenerate its manifest using `python3 Scripts/make-release-manifest.py DIRECTORY` from the tagged checkout.

The workflow keeps the existing ad-hoc macOS signing and produces unsigned Windows ZIPs. For Homebrew, update the version and macOS package checksum in `Casks/branchline.rb` after publication. Homebrew-managed installations can continue updating through the cask.
