import AppKit
import SwiftUI
import XCTest
@testable import Branchline

final class ToolWindowLayoutTests: XCTestCase {
    @MainActor
    func testClosingTerminalAfterGitLogLeavesBothToolsHidden() async throws {
        _ = NSApplication.shared
        let root = try makeRepository()
        defer { try? FileManager.default.removeItem(at: root) }
        let workspace = Workspace()
        try await workspace.attach(Git(root: root))
        workspace.setFront(true)
        defer {
            workspace.terminalDock?.stopAll()
            workspace.setFront(false)
        }

        let window = NSWindow(contentRect: NSRect(x: 0, y: 0, width: 1300, height: 780),
                              styleMask: [.titled, .resizable, .fullSizeContentView],
                              backing: .buffered, defer: false)
        let host = NSHostingView(rootView: RepositoryView(workspace: workspace) { Text("Dock test") })
        window.contentView = host
        host.layoutSubtreeIfNeeded()

        let steps: [(RepositoryCommand, history: Bool, terminal: Bool)] = [
            (.log, true, false),
            (.terminal, false, true),
            (.terminal, false, false),
            (.terminal, false, true),
            (.log, true, false),
            (.log, false, false),
        ]
        var terminalID: UUID?
        for (command, history, terminal) in steps {
            workspace.send(command)
            for _ in 0..<50 {
                try await Task.sleep(for: .milliseconds(5))
                host.layoutSubtreeIfNeeded()
                if workspace.mode == .history, workspace.historyToolVisible == history,
                   (workspace.terminalDock?.visible == true) == terminal { break }
            }
            XCTAssertEqual(workspace.mode, .history)
            XCTAssertEqual(workspace.historyToolVisible, history, "After \(command)")
            XCTAssertEqual(workspace.terminalDock?.visible == true, terminal, "After \(command)")
            if terminal {
                let id = try XCTUnwrap(workspace.terminalDock?.selectedSession?.id)
                if let terminalID { XCTAssertEqual(id, terminalID) }
                terminalID = id
            }
        }
    }

    @MainActor
    func testSidebarSwitchesKeepTheEditorAtFullHeight() async throws {
        _ = NSApplication.shared
        let root = try makeRepository()
        defer { try? FileManager.default.removeItem(at: root) }

        let workspace = Workspace()
        try await workspace.attach(Git(root: root))
        workspace.setFront(true)
        defer { workspace.setFront(false) }
        workspace.selectInitialChange()

        let window = NSWindow(contentRect: NSRect(x: 0, y: 0, width: 1300, height: 780),
                              styleMask: [.titled, .resizable, .fullSizeContentView],
                              backing: .buffered, defer: false)
        let host = NSHostingView(rootView: RepositoryView(workspace: workspace) { Text("Layout test") })
        window.contentView = host

        for _ in 0..<100 {
            host.layoutSubtreeIfNeeded()
            if workspace.diffSource != nil, diffHeight(in: host) > 0 { break }
            try await Task.sleep(for: .milliseconds(5))
        }
        let initial = diffHeight(in: host)
        XCTAssertGreaterThan(initial, 400, "The working diff must be visible before switching tools")

        let tools: [(RepositoryCommand, () -> Bool)] = [
            (.commitTool, { workspace.commitToolVisible }),
            (.projectFiles, { workspace.projectFiles?.visible == true }),
        ]
        for (command, isVisible) in tools {
            for _ in 0..<8 {
                let wasVisible = isVisible()
                workspace.send(command)
                for _ in 0..<16 {
                    try await Task.sleep(for: .milliseconds(3))
                    host.layoutSubtreeIfNeeded()
                    let height = diffHeight(in: host)
                    guard height >= initial * 0.8 else {
                        XCTFail("Editor collapsed from \(initial) to \(height) while switching \(command)")
                        return
                    }
                }
                XCTAssertNotEqual(isVisible(), wasVisible, "Tool visibility did not change for \(command)")
            }
        }
    }

    @MainActor
    private func diffHeight(in view: NSView) -> CGFloat {
        if String(describing: type(of: view)) == "DiffSurfaceView" {
            return view.frame.height
        }
        return view.subviews.lazy.map { self.diffHeight(in: $0) }.first { $0 > 0 } ?? 0
    }

    private func makeRepository() throws -> URL {
        let root = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        try FileManager.default.createDirectory(at: root, withIntermediateDirectories: true)
        do {
            try git(["init", "--quiet", "--initial-branch=main"], at: root)
            let file = root.appendingPathComponent("sample.txt")
            try Data("base\n".utf8).write(to: file)
            try git(["add", "sample.txt"], at: root)
            try git(["commit", "--quiet", "-m", "Initial"], at: root)
            try Data("base\nworking\n".utf8).write(to: file)
            return root
        } catch {
            try? FileManager.default.removeItem(at: root)
            throw error
        }
    }

    private func git(_ arguments: [String], at root: URL) throws {
        let process = Process()
        process.executableURL = URL(fileURLWithPath: "/usr/bin/git")
        process.currentDirectoryURL = root
        process.environment = ["PATH": "/usr/bin:/bin", "GIT_CONFIG_GLOBAL": "/dev/null", "GIT_CONFIG_NOSYSTEM": "1"]
        process.arguments = ["-c", "user.name=Layout Test", "-c", "user.email=layout@example.invalid",
                             "-c", "core.hooksPath=/dev/null", "-c", "commit.gpgsign=false"] + arguments
        try process.run()
        process.waitUntilExit()
        guard process.terminationStatus == 0 else {
            throw NSError(domain: "LayoutTest.Git", code: Int(process.terminationStatus),
                          userInfo: [NSLocalizedDescriptionKey: "Git failed: \(arguments.joined(separator: " "))"])
        }
    }
}
