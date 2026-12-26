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
    func testWideSidebarAcrossToolsAndWindowSizes() async throws {
        _ = NSApplication.shared
        let root = try makeRepository()
        defer { try? FileManager.default.removeItem(at: root) }
        let workspace = Workspace()
        try await workspace.attach(Git(root: root))
        workspace.setFront(true)
        defer { workspace.setFront(false) }
        workspace.commitToolVisible = true
        let defaults = try XCTUnwrap(UserDefaults(suiteName: root.lastPathComponent))
        defer { defaults.removePersistentDomain(forName: root.lastPathComponent) }
        let window = NSWindow(contentRect: NSRect(x: 0, y: 0, width: 1300, height: 780),
                              styleMask: [.titled, .resizable], backing: .buffered, defer: false)
        let host = NSHostingView(rootView: RepositoryView(workspace: workspace) { Text("Width test") }
            .defaultAppStorage(defaults))
        window.contentView = host
        func find(_ view: NSView) -> WorkbenchDivider.Handle? {
            if let divider = view as? WorkbenchDivider.Handle,
               divider.accessibilityLabel() == "Project and Commit width" { return divider }
            for child in view.subviews {
                if let result = find(child) { return result }
            }
            return nil
        }
        func settle() async throws -> WorkbenchDivider.Handle {
            try await Task.sleep(for: .milliseconds(50))
            host.layoutSubtreeIfNeeded()
            return try XCTUnwrap(find(host))
        }
        let handle = try await settle()
        XCTAssertGreaterThan(handle.bounds.height, 200)
        XCTAssertEqual(handle.bounds.width, WorkbenchLayout.gutter, accuracy: 1)
        func mouse(_ type: NSEvent.EventType, _ x: CGFloat) throws -> NSEvent {
            try XCTUnwrap(NSEvent.mouseEvent(with: type, location: CGPoint(x: x, y: 500),
                modifierFlags: [], timestamp: 0, windowNumber: window.windowNumber,
                context: nil, eventNumber: 1, clickCount: 1, pressure: 1))
        }
        handle.mouseDown(with: try mouse(.leftMouseDown, handle.size))
        handle.mouseDragged(with: try mouse(.leftMouseDragged, 760))
        let live = try await settle()
        XCTAssertEqual(live.size, 760)
        handle.mouseUp(with: try mouse(.leftMouseUp, 760))
        for tool in [RepositoryCommand.projectFiles, .commitTool] {
            workspace.send(tool)
            let current = try await settle()
            XCTAssertEqual(current.size, 760)
            XCTAssertEqual(workspace.activeProjectFiles != nil, tool == .projectFiles)
        }
        window.setContentSize(NSSize(width: 950, height: 740))
        let small = try await settle()
        XCTAssertLessThan(small.size, 590)
        XCTAssertGreaterThan(small.size, 500)
        window.setContentSize(NSSize(width: 1300, height: 780))
        let restored = try await settle()
        XCTAssertEqual(restored.size, 760)
    }

    @MainActor
    func testLogDividersReceiveDragsAndRememberBothWidths() async throws {
        _ = NSApplication.shared
        let root = try makeRepository()
        defer { try? FileManager.default.removeItem(at: root) }
        let workspace = Workspace()
        try await workspace.attach(Git(root: root))
        workspace.setFront(true)
        defer { workspace.setFront(false) }
        let defaults = try XCTUnwrap(UserDefaults(suiteName: root.lastPathComponent))
        defer { defaults.removePersistentDomain(forName: root.lastPathComponent) }
        let window = NSWindow(contentRect: NSRect(x: 0, y: 0, width: 1400, height: 800),
                              styleMask: [.titled, .resizable], backing: .buffered, defer: false)
        let host = NSHostingView(rootView: RepositoryView(workspace: workspace) { Text("Log test") }
            .defaultAppStorage(defaults))
        window.contentView = host
        func settle() async throws {
            try await Task.sleep(for: .milliseconds(60))
            host.layoutSubtreeIfNeeded()
        }
        try await settle()
        if workspace.mode != .history || !workspace.historyToolVisible { workspace.send(.log) }
        try await settle()
        func find(_ view: NSView, _ name: String) -> WorkbenchDivider.Handle? {
            if let divider = view as? WorkbenchDivider.Handle,
               divider.accessibilityLabel() == "Git Log " + name + " width" { return divider }
            for child in view.subviews {
                if let result = find(child, name) { return result }
            }
            return nil
        }
        for (name, direction) in [("branches", CGFloat(1)), ("files", CGFloat(-1))] {
            for target in [CGFloat(480), CGFloat(350)] {
                let handle = try XCTUnwrap(find(host, name))
                let rect = handle.convert(handle.bounds, to: nil)
                XCTAssertGreaterThan(rect.height, 150)
                XCTAssertEqual(rect.width, WorkbenchLayout.gutter, accuracy: 1)
                for x in [rect.minX + 1, rect.midX, rect.maxX - 1] {
                    let point = try XCTUnwrap(host.superview).convert(CGPoint(x: x, y: rect.midY), from: nil)
                    XCTAssertTrue(host.hitTest(point) === handle, "\(name) \(String(describing: host.hitTest(point)))")
                }
                func event(_ type: NSEvent.EventType, _ x: CGFloat) throws -> NSEvent {
                    try XCTUnwrap(NSEvent.mouseEvent(with: type, location: CGPoint(x: x, y: rect.midY),
                        modifierFlags: [], timestamp: 0, windowNumber: window.windowNumber,
                        context: nil, eventNumber: 1, clickCount: 1, pressure: 1))
                }
                let end = rect.midX + direction * (target - handle.size)
                handle.mouseDown(with: try event(.leftMouseDown, rect.midX))
                handle.mouseDragged(with: try event(.leftMouseDragged, end))
                try await settle()
                XCTAssertEqual(handle.convert(handle.bounds, to: nil).midX, end, accuracy: 1)
                handle.mouseUp(with: try event(.leftMouseUp, end))
                try await settle()
                XCTAssertEqual(defaults.double(forKey: "branchline.log." + name), target)
            }
        }
        workspace.send(.log)
        try await settle()
        workspace.send(.log)
        try await settle()
        for name in ["branches", "files"] {
            XCTAssertEqual(try XCTUnwrap(find(host, name)).size, 350)
        }
    }

    func testLogColumnLimits() {
        let log = WorkbenchColumns(width: 1400, centerMin: 300, leftMin: 154, rightMin: 210,
                                   preferredLeft: 670, preferredRight: 380)
        XCTAssertEqual(log.left, 670)
        XCTAssertEqual(log.right, 380)
        XCTAssertEqual(log.leftLimits.upperBound, 708)
        XCTAssertEqual(log.rightLimits.upperBound, 418)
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

    @MainActor
    func testCommitAndPushKeepReviewStable() async throws {
        _ = NSApplication.shared
        let root = try makeRepository()
        defer { try? FileManager.default.removeItem(at: root) }
        let remote = root.appendingPathComponent(".git/origin.git")
        try git(["init", "--bare", "--quiet", remote.path], at: root)
        for (key, value) in [("user.name", "UI Test"), ("user.email", "ui@example.invalid"),
                             ("commit.gpgsign", "false"), ("core.hooksPath", "/dev/null")] {
            try git(["config", "--local", key, value], at: root)
        }
        try git(["remote", "add", "origin", remote.path], at: root)
        try git(["push", "-qu", "origin", "main"], at: root)
        try Data("remaining\n".utf8).write(to: root.appendingPathComponent("other.txt"))
        let repo = Git(root: root)
        let model = Workspace()
        try await model.attach(repo)
        model.setFront(true)
        defer { model.setFront(false) }
        model.setCommitMode(.selectedFiles)
        model.commitMessage = "Test change"
        let file = try XCTUnwrap(model.trackedChanges.first)
        model.setIncluded(model.unversionedFiles, included: false)
        model.setIncluded([file], included: true)
        model.preview(file, model.workingContext)
        let window = NSWindow(contentRect: NSRect(x: 0, y: 0, width: 1300, height: 780),
                              styleMask: [.titled, .resizable], backing: .buffered, defer: false)
        let host = NSHostingView(rootView: RepositoryView(workspace: model) { Text("Review test") })
        window.contentView = host
        func views(_ view: NSView) -> [NSView] {
            var result = [view]
            for child in view.subviews { result.append(contentsOf: views(child)) }
            return result
        }
        for _ in 0..<300 {
            host.layoutSubtreeIfNeeded()
            if model.patch != nil && diffHeight(in: host) > 0 { break }
            try await Task.sleep(for: .milliseconds(10))
        }
        XCTAssertTrue(model.canCommit)
        var heights = Set<Int>()
        var unchecked = 0, blank = 0, collapsed = 0, frames = 0
        func sample() {
            host.layoutSubtreeIfNeeded()
            let controls = views(host)
            for view in controls where String(describing: type(of: view)) == "EditorScrollView" {
                heights.insert(Int(view.frame.height.rounded()))
            }
            if diffPanes(in: host).isEmpty || diffHeight(in: host) < 10 { collapsed += 1 }
            if model.status?.files.contains(file) == true && !model.isIncluded(file) { unchecked += 1 }
            if model.patch == nil { blank += 1 }
            frames += 1
        }
        func settle() async throws {
            for _ in 0..<600 {
                sample()
                if model.activity == nil && model.patch != nil { break }
                try await Task.sleep(for: .milliseconds(8))
            }
            XCTAssertNil(model.activity)
            XCTAssertNil(model.notice)
        }
        sample()
        model.commit()
        try await settle()
        XCTAssertEqual(model.status?.ahead, 1)
        XCTAssertEqual(model.focus?.file.path, "other.txt")
        let push = try await repo.pushPreview(branch: "main", head: XCTUnwrap(model.status?.head), upstream: model.status?.upstream, remote: nil)
        model.push(push)
        try await settle()
        XCTAssertEqual(model.status?.ahead, 0)
        XCTAssertEqual(model.commitMessage, "Test change")
        print("Review samples", frames, "editor heights", heights, "collapsed", collapsed, "unchecked", unchecked, "blank", blank)
        XCTAssertEqual(heights.count, 1)
        XCTAssertEqual(collapsed, 0)
        XCTAssertEqual(unchecked, 0)
        XCTAssertEqual(blank, 0)

        // Commit the last file using the combined action, then confirm the outgoing commit locally.
        window.contentView = nil
        model.setFront(false)
        let combined = Workspace()
        try await combined.attach(repo)
        combined.setFront(true)
        defer { combined.setFront(false) }
        combined.setCommitMode(.selectedFiles)
        combined.setIncluded(combined.unversionedFiles, included: true)
        combined.commitMessage = "Last change"
        XCTAssertTrue(combined.canCommit)
        combined.commit(pushAfter: true)
        func finish() async throws {
            for _ in 0..<600 {
                if combined.activity == nil { break }
                try await Task.sleep(for: .milliseconds(10))
            }
            XCTAssertNil(combined.activity)
            XCTAssertNil(combined.notice)
            XCTAssertNil(combined.focus)
            XCTAssertTrue(combined.status?.files.isEmpty == true)
        }
        try await finish()
        XCTAssertTrue(combined.consumeCommitAndPush())
        XCTAssertFalse(combined.consumeCommitAndPush())
        let last = try await repo.pushPreview(branch: "main", head: XCTUnwrap(combined.status?.head),
                                              upstream: combined.status?.upstream, remote: nil)
        XCTAssertEqual(last.commits.count, 1)
        let sheet = NSHostingView(rootView: PushSheet(branch: "main", upstream: last.upstream, remotes: [],
            load: { _ in XCTFail("Repeated preview read"); return last },
            action: combined.push, result: .success(last)))
        window.contentView = sheet
        let height = sheet.fittingSize.height
        try await Task.sleep(for: .milliseconds(100))
        XCTAssertEqual(sheet.fittingSize.height, height, accuracy: 1)
        combined.push(last)
        try await finish()
        XCTAssertEqual(combined.status?.ahead, 0)
        try git(["--git-dir", remote.path, "cat-file", "-e", last.head], at: root)
    }

    func testMergeDocument() throws {
        var doc = try MergeDocument("before\r\n<<<<<<< HEAD\r\nleft\r\n=======\r\nright\r\n>>>>>>> side\r\nafter")
        XCTAssertEqual(doc.blocks.count, 1)
        guard doc.blocks.count == 1 else { return }
        doc.blocks[0].result = doc.blocks[0].left + doc.blocks[0].right
        XCTAssertEqual(try doc.merged(), "before\r\nleft\r\nright\r\nafter")
        doc.blocks[0].result = ""
        XCTAssertEqual(try doc.merged(), "before\r\nafter")
        doc.blocks[0].result = "edited"
        XCTAssertEqual(try doc.merged(), "before\r\nedited\r\nafter")
        XCTAssertThrowsError(try MergeDocument("<<<<<<< HEAD\nleft\n=======\n"))
    }

    @MainActor
    func testConflictFlow() async throws {
        let root = try makeRepository()
        defer { try? FileManager.default.removeItem(at: root) }
        let url = root.appendingPathComponent("sample.txt")
        for (key, value) in [("user.name", "UI Test"), ("user.email", "ui@example.invalid"),
                             ("commit.gpgsign", "false"), ("core.hooksPath", "/dev/null"), ("merge.conflictStyle", "diff3")] {
            try git(["config", key, value], at: root)
        }
        let middle = String(repeating: "unchanged\n", count: 15)
        func change(_ value: String) throws {
            try Data((value + "\n" + middle + value + "\n").utf8).write(to: url)
            try git(["commit", "-qam", value], at: root)
        }
        try change("ancestor")
        try git(["checkout", "-qb", "feature"], at: root)
        try change("right")
        try git(["checkout", "-q", "main"], at: root)
        try change("left")
        let repo = Git(root: root)
        let model = Workspace()
        try await model.attach(repo)
        model.setFront(true)
        defer { model.setFront(false) }
        let refs = try await repo.refs()
        let other = try XCTUnwrap(refs.first { $0.name == "feature" })
        func finish() async throws {
            for _ in 0..<600 {
                if model.activity == nil { break }
                try await Task.sleep(for: .milliseconds(10))
            }
            XCTAssertNil(model.activity)
            XCTAssertNil(model.notice)
        }
        for operation in [GitOperation.rebase, .cherryPick] {
            if operation == .rebase { model.integrate(other, using: operation, into: "main") }
            else { model.applyCommit(other.hash, operation: operation, into: "main") }
            try await finish()
            XCTAssertEqual(model.operation, operation)
            XCTAssertEqual(model.pendingConflict?.path, "sample.txt")
            model.pendingConflict = nil
            model.finish(operation, abort: true)
            try await finish()
            XCTAssertNil(model.operation)
            XCTAssertTrue(model.status?.files.isEmpty == true)
        }
        model.integrate(other, using: .merge, into: "main")
        try await finish()
        XCTAssertEqual(model.operation, .merge)
        let file = try XCTUnwrap(model.pendingConflict)
        let stages = try await repo.conflictStages(file.path)
        let draft = try WorktreeFileDraft.read(root: root, path: file.path)
        var doc = try MergeDocument(draft.text)
        XCTAssertEqual(doc.remaining, 2)
        XCTAssertThrowsError(try doc.merged())
        guard doc.blocks.count == 2 else { return }
        doc.blocks[0].result = doc.blocks[0].left
        doc.blocks[1].result = doc.blocks[1].right
        let result = try doc.merged()
        XCTAssertEqual(result, "left\n" + middle + "right\n")
        try Data("external edit".utf8).write(to: url)
        do {
            try await repo.resolve(file, stages: stages, draft: draft, result: result)
            XCTFail("Stale draft accepted")
        } catch WorktreeFileError.changed {}
        try Data(draft.text.utf8).write(to: url)
        try await repo.resolve(file, stages: stages, draft: draft, result: result)
        model.finish(.merge, abort: false)
        try await finish()
        XCTAssertNil(model.operation)
        XCTAssertTrue(model.status?.files.isEmpty == true)
        XCTAssertEqual(try String(contentsOf: url, encoding: .utf8), result)
    }

    @MainActor
    func testChangesListKeepsSidebarWidthAfterCommit() async throws {
        _ = NSApplication.shared
        let window = NSWindow(contentRect: NSRect(x: 0, y: 0, width: 1200, height: 800),
                              styleMask: [.borderless], backing: .buffered, defer: false)
        let workspace = Workspace()
        let root = try makeRepository()
        defer { try? FileManager.default.removeItem(at: root) }
        try await workspace.attach(Git(root: root))
        workspace.setFront(true)
        defer { workspace.setFront(false) }
        workspace.commitToolVisible = true
        let suite = UUID().uuidString
        let defaults = try XCTUnwrap(UserDefaults(suiteName: suite))
        defer { defaults.removePersistentDomain(forName: suite) }
        defaults.set(244.0, forKey: "branchline.sidebar.width")
        let host = NSHostingView(rootView: RepositoryView(workspace: workspace) { Text("Test") }.defaultAppStorage(defaults))
        window.contentView = host
        window.orderBack(nil)
        defer { window.orderOut(nil) }

        func findScroll(_ view: NSView) -> NSScrollView? {
            if let scroll = view as? NSScrollView, scroll.convert(scroll.bounds, to: host).minX < 244, scroll.frame.height > 100 { return scroll }
            for child in view.subviews {
                if let scroll = findScroll(child) { return scroll }
            }
            return nil
        }
        for _ in 0..<100 where workspace.trackedChanges.isEmpty {
            try await Task.sleep(for: .milliseconds(20))
        }
        XCTAssertEqual(workspace.trackedChanges.count, 1)
        host.layoutSubtreeIfNeeded()
        try git(["commit", "-am", "Save changes"], at: root)
        workspace.refresh()
        for _ in 0..<100 where !workspace.trackedChanges.isEmpty || !workspace.hasWorkingStatus {
            try await Task.sleep(for: .milliseconds(20))
        }
        XCTAssertTrue(workspace.hasWorkingStatus && workspace.trackedChanges.isEmpty)
        try await Task.sleep(for: .milliseconds(120))
        host.layoutSubtreeIfNeeded()
        let scroll = try XCTUnwrap(findScroll(host))
        XCTAssertEqual(scroll.frame.width, 244, accuracy: 1)
    }

    @MainActor
    func testWrappedDraftUsesFullHeightAndScrolls() async throws {
        _ = NSApplication.shared
        let draft = "feat: Сделать команду - Создать копию компонента интерфейса проекта"
        let window = NSWindow(contentRect: NSRect(x: 0, y: 0, width: 1200, height: 800),
                              styleMask: [.borderless], backing: .buffered, defer: false)
        let workspace = Workspace()
        let root = try makeRepository()
        defer { try? FileManager.default.removeItem(at: root) }
        try await workspace.attach(Git(root: root))
        workspace.setFront(true)
        defer { workspace.setFront(false) }
        workspace.commitToolVisible = true
        workspace.commitMessage = draft
        let suite = UUID().uuidString
        let defaults = try XCTUnwrap(UserDefaults(suiteName: suite))
        defer { defaults.removePersistentDomain(forName: suite) }
        defaults.set(244.0, forKey: "branchline.sidebar.width")
        let host = NSHostingView(rootView: RepositoryView(workspace: workspace) { Text("Test") }.defaultAppStorage(defaults))
        window.contentView = host
        window.orderBack(nil)
        defer { window.orderOut(nil) }
        func find(_ view: NSView) -> NSTextView? {
            if let text = view as? NSTextView, text.string == draft { return text }
            for child in view.subviews {
                if let text = find(child) { return text }
            }
            return nil
        }
        func settle() async throws {
            host.layoutSubtreeIfNeeded()
            try await Task.sleep(for: .milliseconds(80))
            host.layoutSubtreeIfNeeded()
        }
        try await settle()
        let editor = try XCTUnwrap(find(host))
        let scroll = try XCTUnwrap(editor.enclosingScrollView)

        var parent = editor.superview
        while parent != nil && !(parent is NSSplitView) { parent = parent?.superview }
        let split = try XCTUnwrap(parent as? NSSplitView)
        let manager = try XCTUnwrap(editor.layoutManager)
        let container = try XCTUnwrap(editor.textContainer)
        for height: CGFloat in [114, 147] {
            split.setPosition(split.bounds.height - height - split.dividerThickness, ofDividerAt: 0)
            try await settle()
            manager.ensureLayout(for: container)
            let textRect = manager.usedRect(for: container).offsetBy(
                dx: editor.textContainerOrigin.x, dy: editor.textContainerOrigin.y
            )
            XCTAssertEqual(scroll.frame.width, 228, accuracy: 1)
            XCTAssertGreaterThanOrEqual(scroll.contentSize.height, 57)
            XCTAssertTrue(editor.visibleRect.contains(textRect))
        }

        let long = Array(repeating: draft, count: 10).joined(separator: "\n")
        workspace.commitMessage = long
        try await settle()
        editor.scrollRangeToVisible(NSRange(location: editor.string.utf16.count, length: 0))
        try await settle()
        XCTAssertGreaterThan(scroll.contentView.bounds.minY, 100)
        XCTAssertEqual(editor.string, long)
        workspace.commitMessage = draft
        try await settle()
        XCTAssertEqual(editor.string, draft)
        XCTAssertEqual(scroll.contentView.bounds.minY, 0, accuracy: 1)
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
