import Foundation
import XCTest
@testable import Branchline

final class TrashedWorktreeFileTests: XCTestCase {
    func testRestorePreservesContentsAndRefusesToReplaceANewFile() throws {
        let directory = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        let root = directory.appendingPathComponent("repository")
        let trash = directory.appendingPathComponent("trash")
        try FileManager.default.createDirectory(at: root.appendingPathComponent("tests"), withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: directory) }
        try FileManager.default.createDirectory(at: trash, withIntermediateDirectories: true)

        let path = "tests/example.txt"
        let file = root.appendingPathComponent(path)
        let original = Data("local edits\n".utf8)
        try original.write(to: file)
        let stored = trash.appendingPathComponent("example 2.txt")
        let deleted = try TrashedWorktreeFile.moveToTrash(root: root, path: path) { source in
            try FileManager.default.moveItem(at: source, to: stored)
            return stored
        }
        XCTAssertFalse(FileManager.default.fileExists(atPath: file.path))

        let replacement = Data("new file\n".utf8)
        try replacement.write(to: file)
        XCTAssertThrowsError(try deleted.restore(in: root)) { error in
            guard case TrashedWorktreeFile.RecoveryError.occupied = error else {
                return XCTFail("Unexpected restore error: \(error)")
            }
        }
        XCTAssertEqual(try Data(contentsOf: file), replacement)
        XCTAssertEqual(try Data(contentsOf: stored), original)

        try FileManager.default.moveItem(at: file, to: root.appendingPathComponent("replacement.txt"))
        try deleted.restore(in: root)
        XCTAssertEqual(try Data(contentsOf: file), original)
        XCTAssertFalse(FileManager.default.fileExists(atPath: stored.path))
    }
}
