import AppKit
import SwiftUI

struct WorkbenchDivider: NSViewRepresentable {
    enum Edge { case left, right, bottom }
    let edge: Edge
    let size: CGFloat
    let limits: ClosedRange<CGFloat>
    let label: String
    let resize: (CGFloat, Bool) -> Void

    func makeNSView(context: Context) -> Handle { Handle() }

    func updateNSView(_ view: Handle, context: Context) {
        view.size = size
        view.edge = edge
        view.setAccessibilityHelp(edge == .bottom ? "Drag or use the up and down arrow keys." : "Drag or use the left and right arrow keys.")
        view.resize = resize
        view.setAccessibilityLabel(label)
        view.setAccessibilityValue(Int(size.rounded()))
        view.setAccessibilityMinValue(Int(limits.lowerBound.rounded()))
        view.setAccessibilityMaxValue(Int(limits.upperBound.rounded()))
    }

    final class Handle: NSView {
        var size: CGFloat = 0
        var edge: Edge = .bottom
        var resize: ((CGFloat, Bool) -> Void)?
        private var drag: (start: CGFloat, size: CGFloat)?

        init() {
            super.init(frame: .zero)
            setAccessibilityElement(true)
            setAccessibilityRole(.splitter)
        }

        @available(*, unavailable)
        required init?(coder: NSCoder) { nil }

        override var acceptsFirstResponder: Bool { true }
        override func resetCursorRects() { addCursorRect(bounds, cursor: edge == .bottom ? .resizeUpDown : .resizeLeftRight) }

        override func mouseDown(with event: NSEvent) {
            window?.makeFirstResponder(self)
            drag = (position(event), size)
        }

        override func mouseDragged(with event: NSEvent) { move(event, finished: false) }
        override func mouseUp(with event: NSEvent) {
            if drag != nil {
                move(event, finished: true)
            }
            drag = nil
        }

        override func keyDown(with event: NSEvent) {
            switch event.specialKey {
            case .leftArrow where edge != .bottom: _ = adjust(by: edge == .left ? -16 : 16)
            case .rightArrow where edge != .bottom: _ = adjust(by: edge == .left ? 16 : -16)
            case .upArrow where edge == .bottom: _ = accessibilityPerformIncrement()
            case .downArrow where edge == .bottom: _ = accessibilityPerformDecrement()
            default: super.keyDown(with: event)
            }
        }

        override func accessibilityPerformIncrement() -> Bool { adjust(by: 16) }
        override func accessibilityPerformDecrement() -> Bool { adjust(by: -16) }

        private func adjust(by delta: CGFloat) -> Bool {
            guard let resize else { return false }
            resize(size + delta, true)
            return true
        }

        private func position(_ event: NSEvent) -> CGFloat {
            switch edge {
            case .left: event.locationInWindow.x
            case .right: -event.locationInWindow.x
            case .bottom: event.locationInWindow.y
            }
        }

        private func move(_ event: NSEvent, finished: Bool) {
            guard let drag else { return }
            resize?(drag.size + position(event) - drag.start, finished)
        }
    }
}

// Constrain displayed sizes only. A temporarily narrow window should not erase a saved width.
struct WorkbenchColumns {
    let left: CGFloat
    let right: CGFloat
    let leftLimits: ClosedRange<CGFloat>
    let rightLimits: ClosedRange<CGFloat>

    init(width: CGFloat, centerMin: CGFloat, leftMin: CGFloat, rightMin: CGFloat,
         preferredLeft: CGFloat, preferredRight: CGFloat) {
        let gaps = (leftMin > 0 ? WorkbenchLayout.gutter : 0) + (rightMin > 0 ? WorkbenchLayout.gutter : 0)
        let available = max(leftMin + rightMin, width - gaps - centerMin)
        right = rightMin == 0 ? 0 : min(max(rightMin, preferredRight), available - leftMin)
        left = leftMin == 0 ? 0 : min(max(leftMin, preferredLeft), available - right)
        leftLimits = leftMin...max(leftMin, available - right)
        rightLimits = rightMin...max(rightMin, available - left)
    }
}
