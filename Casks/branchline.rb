cask "branchline" do
  version "1.0.28"
  sha256 "35269d248604804c59c12adbe436b72c66e406ce782ac2187e51ac6a64dd4e56"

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
