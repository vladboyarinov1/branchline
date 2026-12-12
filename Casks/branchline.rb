cask "branchline" do
  version "1.0.25"
  sha256 "b829e4fa6bdb8d599771c8aa84fcd759cb628e87b5f8ded3ba398077b34ad02e"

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
