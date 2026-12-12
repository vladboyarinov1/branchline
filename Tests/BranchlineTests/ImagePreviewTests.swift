import Foundation
import XCTest
@testable import Branchline

final class ImagePreviewTests: XCTestCase {
    @MainActor func testPictures() async throws {
        let root = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        try FileManager.default.createDirectory(at: root, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: root) }
        let initGit = Process()
        initGit.executableURL = URL(fileURLWithPath: "/usr/bin/git")
        initGit.arguments = ["init", "-q", root.path]
        try initGit.run()
        initGit.waitUntilExit()
        let git = Git(root: root)
        let png = Data(base64Encoded: "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=")!
        let file = GitFile(path: "test [1].PNG")
        let url = root.appendingPathComponent(file.path)
        try png.write(to: url)
        try await git.stage([file])
        try FileManager.default.removeItem(at: url)
        let pair = await ImagePair.load(FileFocus(file: file, context: .unstaged), git: git)
        XCTAssertNotNil(pair.before)
        XCTAssertNil(pair.after)
        let svg = Data(#"<svg xmlns="http://www.w3.org/2000/svg" width="12" height="8"><rect width="12" height="8" fill="red"/></svg>"#.utf8)
        let vector = await Task.detached { ImagePair.decode(svg, "logo.svg") }.value
        XCTAssertNotNil(vector)
        XCTAssertNil(ImagePair.decode(Data("<svg><script/></svg>".utf8), "script.svg"))
        XCTAssertNil(ImagePair.decode(Data("<svg><image href='file:///tmp/x'/></svg>".utf8), "link.svg"))
        XCTAssertFalse(GitFile(path: "a", staged: .deleted).canRemoveFromDisk)
        XCTAssertFalse(GitFile(path: "a", unstaged: .deleted).canRemoveFromDisk)
        XCTAssertTrue(GitFile(path: "a", unstaged: .untracked).canRemoveFromDisk)
    }
}
