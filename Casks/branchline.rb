cask "branchline" do
  version "1.0.29"
  sha256 "9fcd9921a5294ed1efbb9a2dcbec98596e13cd3da1cc57f240dbef6991c5545f"

  url "https://github.com/vladboyarinov1/branchline/releases/download/v#{version}/Branchline.dmg"
  name "Branchline"
  desc "Native Git client for reviewing diffs, browsing history, and pushing commits"
  homepage "https://github.com/vladboyarinov1/branchline"

  depends_on macos: :sonoma

  app "Branchline.app"

  caveats <<~EOS
    The release is ad-hoc signed and has no Apple notarization.
    macOS may ask you to approve the app on its first launch.
  EOS
end
