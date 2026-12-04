cask "branchline" do
  version "1.0.22"
  sha256 "d32caa7a7571b5da27d49914251050902f3170a147342a0b49d7542a4f1d7454"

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
