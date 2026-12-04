import Foundation
import XCTest
@testable import Branchline

final class AppUpdaterTests: XCTestCase {
    @MainActor func testReplacementWaitsForExitAndStartsNewBundle() throws {
        let files = FileManager.default
        let root = files.temporaryDirectory.appendingPathComponent("Branchline updater \(UUID().uuidString)")
        try files.createDirectory(at: root, withIntermediateDirectories: false)
        defer { try? files.removeItem(at: root) }

        let installed = root.appendingPathComponent("Branchline.app")
        try files.createDirectory(at: installed, withIntermediateDirectories: false)
        try Data("old".utf8).write(to: installed.appendingPathComponent("version"))
        let stage = root.appendingPathComponent(".branchline-update-\(UUID().uuidString)")
        let replacement = stage.appendingPathComponent("payload.app")
        let programs = replacement.appendingPathComponent("Contents/MacOS")
        try files.createDirectory(at: programs, withIntermediateDirectories: true)
        let executable = programs.appendingPathComponent("Branchline")
        let script = """
        #!/bin/bash
        bin="$(cd -- "$(dirname -- "$0")" && pwd)"
        printf new > "$bin/../../version"
        touch "$bin/../../../$2/ready"
        """
        try Data(script.utf8).write(to: executable)
        try files.setAttributes([.posixPermissions: 0o755], ofItemAtPath: executable.path)

        let oldProcess = Process()
        oldProcess.executableURL = URL(fileURLWithPath: "/bin/sleep")
        oldProcess.arguments = ["20"]
        try oldProcess.run()
        defer { if oldProcess.isRunning { oldProcess.terminate() } }
        let helper = try MacUpdateInstallation.launch(stage: stage, installed: installed, parent: oldProcess.processIdentifier)
        defer { if helper.isRunning { helper.terminate() } }
        XCTAssertEqual(try String(contentsOf: installed.appendingPathComponent("version"), encoding: .utf8), "old")
        oldProcess.terminate()
        oldProcess.waitUntilExit()
        helper.waitUntilExit()

        XCTAssertEqual(helper.terminationStatus, 0)
        XCTAssertEqual(try String(contentsOf: installed.appendingPathComponent("version"), encoding: .utf8), "new")
        XCTAssertFalse(files.fileExists(atPath: stage.path))
    }
}
