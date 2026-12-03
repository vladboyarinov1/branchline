import Foundation
import XCTest
@testable import Branchline

final class NPMScriptsTests: XCTestCase {
    func testLaunchLoadsInteractiveProfileAndRunsInSelectedRepository() throws {
        let root = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        try FileManager.default.createDirectory(at: root, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: root) }
        let repository = root.appendingPathComponent("Repo with spaces")
        let bin = root.appendingPathComponent("bin")
        try FileManager.default.createDirectory(at: repository, withIntermediateDirectories: false)
        try FileManager.default.createDirectory(at: bin, withIntermediateDirectories: false)
        let profile = "export PATH=\"$TEST_NPM_BIN:$PATH\"\ncd -- \"$ZDOTDIR\"\n"
        try profile.write(to: root.appendingPathComponent(".zshrc"), atomically: true, encoding: .utf8)

        let npm = bin.appendingPathComponent("npm")
        let stub = "#!/bin/sh\nprintf '%s\\n' \"$PWD\" \"$@\"\n"
        try stub.write(to: npm, atomically: true, encoding: .utf8)
        try FileManager.default.setAttributes([.posixPermissions: 0o700], ofItemAtPath: npm.path)

        let process = Process()
        let script = "format;example"
        process.executableURL = URL(fileURLWithPath: "/bin/zsh")
        process.arguments = NPMScripts.arguments(for: script, in: repository)
        process.environment = ["PATH": "/usr/bin:/bin", "ZDOTDIR": root.path, "TEST_NPM_BIN": bin.path]
        process.currentDirectoryURL = repository
        let output = Pipe()
        process.standardOutput = output
        process.standardError = FileHandle.nullDevice
        try process.run()
        let data = output.fileHandleForReading.readDataToEndOfFile()
        process.waitUntilExit()

        XCTAssertEqual(process.terminationStatus, 0)
        let lines = String(decoding: data, as: UTF8.self).split(separator: "\n").map(String.init)
        XCTAssertEqual(lines.suffix(3), ["run", "--", script])
        let workingDirectory = try XCTUnwrap(lines.dropLast(3).last)
        XCTAssertEqual(URL(fileURLWithPath: workingDirectory, isDirectory: true).resolvingSymlinksInPath(),
                       repository.resolvingSymlinksInPath())
    }
}
