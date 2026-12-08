import Darwin
import Foundation
import XCTest
@testable import Branchline

final class PublishedUpdateTests: XCTestCase {
    @MainActor func testPublishedReleaseDownloadsInstallsAndRelaunches() async throws {
        let settings = ProcessInfo.processInfo.environment
        guard let expected = settings["BRANCHLINE_LIVE_UPDATE_VERSION"] else {
            throw XCTSkip("Set BRANCHLINE_LIVE_UPDATE_VERSION to check a published release.")
        }
        let previous = settings["BRANCHLINE_LIVE_UPDATE_PREVIOUS_VERSION"] ?? "1.0.21"
        let replace = settings["BRANCHLINE_LIVE_UPDATE_RELAUNCH"] == "1"
        if replace {
            // cfprefsd can still share preferences within a macOS login session.
            guard settings["GITHUB_ACTIONS"] == "true", let home = settings["CFFIXED_USER_HOME"],
                  URL(fileURLWithPath: home).resolvingSymlinksInPath().lastPathComponent.hasPrefix("branchline-live-home.") else {
                XCTFail("Relaunch requires a disposable GitHub runner and test home.")
                return
            }
        }

        let githubToken = settings["GITHUB_ACTIONS"] == "true" ? settings["BRANCHLINE_LIVE_UPDATE_GITHUB_TOKEN"] : nil
        unsetenv("BRANCHLINE_LIVE_UPDATE_GITHUB_TOKEN")
        let release = try await Self.waitForRelease(previous: previous, expected: expected, githubToken: githubToken)
        let archive = try await ReleaseFeed.download(release)
        let files = FileManager.default
        defer { try? files.removeItem(at: archive) }
        let root = files.temporaryDirectory.resolvingSymlinksInPath().appendingPathComponent("branchline-live-" + UUID().uuidString)
        try files.createDirectory(at: root, withIntermediateDirectories: false)
        let installed = root.appendingPathComponent("Branchline.app")
        let executable = installed.appendingPathComponent("Contents/MacOS/Branchline")
        defer {
            if replace { Self.stopTestApp(executable) }
            try? files.removeItem(at: root)
        }
        try files.createDirectory(at: installed, withIntermediateDirectories: false)
        let sentinel = installed.appendingPathComponent("previous-build")
        try Data(previous.utf8).write(to: sentinel)
        let staged = try MacUpdateInstallation.stage(archive, version: expected, installed: installed, id: "com.branchline.git")
        XCTAssertTrue(files.isExecutableFile(atPath: staged.appendingPathComponent("payload.app/Contents/MacOS/Branchline").path))
        let current = try await ReleaseFeed.check(current: expected, githubToken: githubToken)
        XCTAssertNil(current, "An up-to-date copy should not offer the same release.")
        guard replace else { return }

        let oldProcess = Process()
        oldProcess.executableURL = URL(fileURLWithPath: "/bin/sleep")
        oldProcess.arguments = ["120"]
        try oldProcess.run()
        defer { if oldProcess.isRunning { oldProcess.terminate() } }
        let helper = try MacUpdateInstallation.launch(stage: staged, installed: installed, parent: oldProcess.processIdentifier)
        defer { if helper.isRunning { helper.terminate() } }
        XCTAssertTrue(files.fileExists(atPath: sentinel.path), "The updater must wait for the previous process to close.")
        oldProcess.terminate()
        for _ in 0..<120 where helper.isRunning {
            try await Task.sleep(for: .milliseconds(500))
        }
        guard !helper.isRunning else {
            XCTFail("The live update did not acknowledge relaunch.")
            return
        }
        XCTAssertEqual(helper.terminationStatus, 0)
        XCTAssertFalse(files.fileExists(atPath: staged.path), "The new process must acknowledge a successful launch.")
        XCTAssertFalse(files.fileExists(atPath: sentinel.path))
        XCTAssertTrue(files.isExecutableFile(atPath: executable.path))
        XCTAssertEqual(Bundle(url: installed)?.object(forInfoDictionaryKey: "CFBundleShortVersionString") as? String, expected)
        XCTAssertNotNil(Self.findTestApp(executable), "The new application must still be running.")
    }

    private static func waitForRelease(previous: String, expected: String, githubToken: String?) async throws -> ReleaseUpdate {
        var reason = "The release feed did not offer an update."
        for attempt in 0..<10 {
            do {
                if let release = try await ReleaseFeed.check(current: previous, githubToken: githubToken) {
                    if release.version == expected { return release }
                    reason = "The public feed offered \(release.version), expected \(expected)."
                }
            } catch {
                reason = "The public feed check failed: \(error.localizedDescription)"
            }
            if attempt < 9 { try await Task.sleep(for: .seconds(8)) }
        }
        throw NSError(domain: "BranchlineLiveUpdate", code: 1, userInfo: [NSLocalizedDescriptionKey: reason])
    }

    private static func findTestApp(_ executable: URL) -> Int32? {
        let process = Process()
        let output = Pipe()
        process.executableURL = URL(fileURLWithPath: "/usr/bin/pgrep")
        let match = NSRegularExpression.escapedPattern(for: executable.resolvingSymlinksInPath().path)
        process.arguments = ["-f", "^\(match) --finish-release "]
        process.standardOutput = output
        process.standardError = FileHandle.nullDevice
        guard (try? process.run()) != nil else { return nil }
        let pids = output.fileHandleForReading.readDataToEndOfFile()
        process.waitUntilExit()
        guard process.terminationStatus == 0 else { return nil }
        return String(decoding: pids, as: UTF8.self).split(whereSeparator: \.isNewline).first.flatMap { Int32($0) }
    }

    private static func stopTestApp(_ executable: URL) {
        guard let pid = findTestApp(executable) else { return }
        kill(pid, SIGTERM)
    }
}
