cask "branchline" do
  version "1.0.22"
  sha256 "61cf3616f3dcfdac7c7c9e8d451e7ad34d39658de4fd7b6009d2a0aeb53b1e60"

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
