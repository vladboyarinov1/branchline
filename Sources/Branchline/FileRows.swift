import SwiftUI

private struct FileViewport: Equatable {
    var first = 0
    var count = 48
}

/// Fixed-height rows keep the document size exact even on a jump to the end.
/// Reuse a small ring of views instead of rebuilding a checkbox on every scroll.
struct FileRows<Row: View>: View {
    let files: [GitFile]
    var spacing: CGFloat = 1
    var reveal: Binding<FileFocus.ID?>?
    @ViewBuilder let row: (GitFile) -> Row

    @State private var viewport = FileViewport()

    var body: some View {
        let stride = WorkbenchLayout.fileRowHeight + spacing
        let count = min(files.count, viewport.count)
        let first = min(viewport.first, files.count - count)
        Color.clear
            .frame(height: max(0, CGFloat(files.count) * stride - spacing))
            .overlay(alignment: .topLeading) {
                ZStack(alignment: .topLeading) {
                    ForEach(0..<count, id: \.self) { slot in
                        let index = first + (slot + count - first % count) % count
                        row(files[index])
                            .offset(y: CGFloat(index) * stride)
                    }
                }
            }
            .background {
                if let reveal, let target = reveal.wrappedValue,
                   let index = files.firstIndex(where: { $0.id == target.fileID }) {
                    FileReveal(target: target, position: CGFloat(index) * stride, request: reveal)
                        .allowsHitTesting(false)
                }
            }
            .onGeometryChange(for: FileViewport.self) { geometry in
                guard let rect = geometry.bounds(of: .scrollView) else { return FileViewport() }
                let buffer = 8
                let top = max(0, Int(rect.minY / stride))
                return FileViewport(first: max(0, top / 4 * 4 - buffer),
                                    count: Int(ceil(rect.height / stride)) + buffer * 2 + 1)
            } action: { viewport = $0 }
    }
}

// A row outside the viewport has no SwiftUI view for ScrollViewReader to find.
// Scroll the corresponding rectangle in the document after layout instead.
private struct FileReveal: NSViewRepresentable {
    let target: FileFocus.ID
    let position: CGFloat
    @Binding var request: FileFocus.ID?

    final class Anchor: NSView {
        override var isFlipped: Bool { true }
    }

    func makeNSView(context: Context) -> Anchor { Anchor() }

    func updateNSView(_ view: Anchor, context: Context) {
        DispatchQueue.main.async { [weak view] in
            guard let view, view.window != nil, request == target else { return }
            view.scrollToVisible(NSRect(x: 0, y: position, width: 1, height: WorkbenchLayout.fileRowHeight))
            request = nil
        }
    }
}
