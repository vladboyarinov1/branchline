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
    func testSplitDiffScrollsTogetherInBothDirectionsWithUnequalPanes() async throws {
        _ = NSApplication.shared
        let root = try makeRepository()
        defer { try? FileManager.default.removeItem(at: root) }
        let lines = (1...120).map { "Line \($0) " + String(repeating: "abcdefghij", count: 40) }
        try Data(("base\n" + lines.joined(separator: "\n") + "\n").utf8)
            .write(to: root.appendingPathComponent("sample.txt"))

        let workspace = Workspace()
        try await workspace.attach(Git(root: root))
        workspace.setFront(true)
        defer { workspace.setFront(false) }
        workspace.selectInitialChange()

        let suite = UUID().uuidString
        let settings = try XCTUnwrap(UserDefaults(suiteName: suite))
        defer { settings.removePersistentDomain(forName: suite) }
        settings.set("split", forKey: "branchline.diff.layout")
        settings.set(0.3, forKey: "branchline.diff.splitFraction")

        let window = NSWindow(contentRect: NSRect(x: 0, y: 0, width: 1300, height: 780),
                              styleMask: [.titled, .resizable], backing: .buffered, defer: false)
        let host = NSHostingView(rootView: RepositoryView(workspace: workspace) { Text("Scroll test") }
            .defaultAppStorage(settings))
        window.contentView = host

        var panes: [NSScrollView] = []
        for _ in 0..<100 {
            host.layoutSubtreeIfNeeded()
            panes = diffPanes(in: host)
            if panes.count == 2, panes.allSatisfy({ ($0.documentView?.frame.width ?? 0) > 1600 }) { break }
            try await Task.sleep(for: .milliseconds(5))
        }
        XCTAssertEqual(panes.count, 2)
        let left = try XCTUnwrap(panes.first?.contentView)
        let right = try XCTUnwrap(panes.dropFirst().first?.contentView)
        XCTAssertNotEqual(left.bounds.width, right.bounds.width)

        left.scroll(to: NSPoint(x: 180, y: 150))
        XCTAssertEqual(left.bounds.origin, NSPoint(x: 180, y: 150))
        XCTAssertEqual(right.bounds.origin, left.bounds.origin)

        right.scroll(to: NSPoint(x: 80, y: 300))
        XCTAssertEqual(right.bounds.origin, NSPoint(x: 80, y: 300))
        XCTAssertEqual(left.bounds.origin, right.bounds.origin)

        for clip in [left, right] {
            clip.scroll(to: clip.constrainBoundsRect(NSRect(x: 100_000, y: 300,
                                                           width: clip.bounds.width, height: clip.bounds.height)).origin)
            XCTAssertGreaterThan(clip.bounds.minX, 1_000)
            XCTAssertEqual(left.bounds.minX, right.bounds.minX, accuracy: 1)
            XCTAssertEqual(left.bounds.minY, right.bounds.minY, accuracy: 1)
        }
    }

    @MainActor
    private func diffPanes(in view: NSView) -> [NSScrollView] {
        if String(describing: type(of: view)) == "DiffSurfaceView" {
            return view.subviews.compactMap { $0 as? NSScrollView }.filter { !$0.isHidden }
        }
        return view.subviews.lazy.map { self.diffPanes(in: $0) }.first { !$0.isEmpty } ?? []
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
