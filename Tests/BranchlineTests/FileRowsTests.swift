import AppKit
import SwiftUI
import XCTest
@testable import Branchline

@MainActor
private final class ScrollFixture: ObservableObject {
    @Published var files = (0..<5_000).map { GitFile(path: "src/Item\($0).tsx", unstaged: .modified) }
    @Published var target: FileFocus.ID?
}

private struct ScrollFixtureView: View {
    @ObservedObject var model: ScrollFixture

    var body: some View {
        ScrollView {
            VStack(spacing: 1) {
                Text("Changes").frame(height: 24)
                FileRows(files: model.files, reveal: $model.target) { file in
                    Text(file.name).frame(height: WorkbenchLayout.fileRowHeight)
                }
            }
        }
    }
}

final class FileRowsTests: XCTestCase {
    @MainActor
    func testRevealOffscreenFileAndShrinkList() async throws {
        _ = NSApplication.shared
        let model = ScrollFixture()
        let window = NSWindow(contentRect: NSRect(x: 0, y: 0, width: 330, height: 400),
                              styleMask: [.titled], backing: .buffered, defer: false)
        let host = NSHostingView(rootView: ScrollFixtureView(model: model))
        window.contentView = host
        window.orderBack(nil)
        defer { window.orderOut(nil) }
        func scrollView(_ view: NSView) -> NSScrollView? {
            if let scroll = view as? NSScrollView { return scroll }
            for child in view.subviews {
                if let found = scrollView(child) { return found }
            }
            return nil
        }
        func settle() async throws {
            host.layoutSubtreeIfNeeded()
            try await Task.sleep(for: .milliseconds(100))
            host.layoutSubtreeIfNeeded()
        }
        try await settle()
        let scroll = try XCTUnwrap(scrollView(host))
        for index in [4999, 1730, 0, 4998] {
            model.target = FileFocus(file: model.files[index], context: .working(unborn: false)).id
            try await settle()
            let rowY = CGFloat(index + 1) * 25
            XCTAssertLessThanOrEqual(scroll.contentView.bounds.minY, rowY + 1)
            XCTAssertGreaterThanOrEqual(scroll.contentView.bounds.maxY, rowY + 23)
        }
        model.files = [model.files[0]]
        try await settle()
        XCTAssertEqual(scroll.contentView.bounds.minY, 0, accuracy: 1)
        model.files = []
        try await settle()
    }
}
