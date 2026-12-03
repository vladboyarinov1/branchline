import AppKit
import SwiftUI

enum GitKeymap {
    static let commit = KeyboardShortcut("k")
    static let createCommit = KeyboardShortcut(.return, modifiers: .command)
    static let commitToolWindow = KeyboardShortcut("0")
    static let projectFiles = KeyboardShortcut("1")
    static let log = KeyboardShortcut("9")
    private static let f12 = KeyEquivalent(Character(UnicodeScalar(NSF12FunctionKey)!))
    static let terminal = KeyboardShortcut(f12, modifiers: .option)
    static let push = KeyboardShortcut("k", modifiers: [.command, .shift])
    static let commitAndPush = KeyboardShortcut("k", modifiers: [.command, .option])
    static let update = KeyboardShortcut("t")
    static let vcsOperations = KeyboardShortcut("v", modifiers: .control)
    static let findAction = KeyboardShortcut("a", modifiers: [.command, .shift])
    static let rollback = KeyboardShortcut("z", modifiers: [.command, .option])
    static let deleteFile = KeyboardShortcut(.delete, modifiers: .command)
    static let undoFileDeletion = KeyboardShortcut("z")
    static let amend = KeyboardShortcut("m", modifiers: [.control, .option])
    static let stage = KeyboardShortcut("a", modifiers: [.command, .option])
    static let showDiff = KeyboardShortcut("d")
    static let focusCommitSearch = KeyboardShortcut("f")
    static let previousFile = KeyboardShortcut(.leftArrow, modifiers: [.control, .shift])
    static let nextFile = KeyboardShortcut(.rightArrow, modifiers: [.control, .shift])

    private static let f7 = KeyEquivalent(Character(UnicodeScalar(NSF7FunctionKey)!))
    static let previousDifference = KeyboardShortcut(f7, modifiers: .shift)
    static let nextDifference = KeyboardShortcut(f7, modifiers: [])

    static func display(_ shortcut: KeyboardShortcut) -> String {
        let symbols: [(EventModifiers, String)] = [
            (.control, "⌃"), (.option, "⌥"), (.shift, "⇧"), (.command, "⌘"),
        ]
        let modifiers = symbols
            .filter { shortcut.modifiers.contains($0.0) }
            .map(\.1)
            .joined()
        let key: String
        switch shortcut.key {
        case f7: key = "F7"
        case f12: key = "F12"
        case .return: key = "↩"
        case .delete: key = "⌫"
        case .leftArrow: key = "←"
        case .rightArrow: key = "→"
        default: key = String(shortcut.key.character).uppercased()
        }
        return modifiers + key
    }
}

struct GitKeymapView: View {
    @Environment(\.dismiss) private var dismiss
    @State private var search = ""

    private struct Shortcut: Identifiable {
        let name: String
        let summary: String
        let shortcut: KeyboardShortcut
        var id: String { name }

        init(_ name: String, _ summary: String, _ shortcut: KeyboardShortcut) {
            self.name = name
            self.summary = summary
            self.shortcut = shortcut
        }

        func matches(_ query: String) -> Bool {
            query.isEmpty || [name, summary, GitKeymap.display(shortcut)]
                .contains { $0.localizedCaseInsensitiveContains(query) }
        }
    }

    private struct Group: Identifiable {
        let name: String
        let shortcuts: [Shortcut]
        var id: String { name }
    }

    private static let groups: [Group] = [
        Group(name: "Navigation", shortcuts: [
            Shortcut("Commit Tool Window", "Open the Commit panel", GitKeymap.commitToolWindow),
            Shortcut("Project", "Toggle the project file tree", GitKeymap.projectFiles),
            Shortcut("Git Log", "Open the commit graph", GitKeymap.log),
            Shortcut("Terminal", "Toggle the project terminal", GitKeymap.terminal),
            Shortcut("VCS Operations Popup", "Open the list of Git actions", GitKeymap.vcsOperations),
            Shortcut("Find Action", "Find an action by name", GitKeymap.findAction),
            Shortcut("Search Log", "Find a commit by message or hash", GitKeymap.focusCommitSearch),
        ]),
        Group(name: "Commits and sync", shortcuts: [
            Shortcut("Commit", "Open Commit and focus the message field", GitKeymap.commit),
            Shortcut("Commit and Push…", "Create a commit and open the push preview", GitKeymap.commitAndPush),
            Shortcut("Push…", "Preview the destination before pushing", GitKeymap.push),
            Shortcut("Update Project", "Update the current branch", GitKeymap.update),
            Shortcut("Include in Commit / Stage", "Include the file in the commit or stage it", GitKeymap.stage),
            Shortcut("Amend", "Toggle amending the last local commit", GitKeymap.amend),
            Shortcut("Rollback…", "Review and confirm rolling back changes", GitKeymap.rollback),
            Shortcut("Delete", "Move the selected file in Commit to the Trash", GitKeymap.deleteFile),
            Shortcut("Undo Move to Trash", "Restore the last trashed file while the Commit list has focus",
                     GitKeymap.undoFileDeletion),
        ]),
        Group(name: "Reviewing diffs", shortcuts: [
            Shortcut("Show Diff", "Show the selected file's diff", GitKeymap.showDiff),
            Shortcut("Previous Difference", "Go to the previous change", GitKeymap.previousDifference),
            Shortcut("Next Difference", "Go to the next change", GitKeymap.nextDifference),
            Shortcut("Compare Previous File", "Show the previous file's diff", GitKeymap.previousFile),
            Shortcut("Compare Next File", "Show the next file's diff", GitKeymap.nextFile),
        ]),
    ]

    private var results: [Group] {
        let query = search.trimmingCharacters(in: .whitespacesAndNewlines)
        return Self.groups.compactMap { group in
            let matches = group.shortcuts.filter { $0.matches(query) }
            return matches.isEmpty ? nil : Group(name: group.name, shortcuts: matches)
        }
    }

    var body: some View {
        let filtered = results
        VStack(spacing: 0) {
            VStack(alignment: .leading, spacing: 11) {
                HStack(spacing: 9) {
                    Image(systemName: "keyboard")
                        .font(.system(size: 17))
                        .foregroundStyle(Palette.accent)
                        .accessibilityHidden(true)
                    Text("Keyboard Shortcuts")
                        .font(.system(size: 20, weight: .semibold))
                        .accessibilityAddTraits(.isHeader)
                    Spacer()
                    Button("Done") { dismiss() }
                        .keyboardShortcut(.cancelAction)
                        .buttonStyle(StudioButton())
                }
                StudioSearch(placeholder: "Action name or shortcut", text: $search)
            }
            .padding(16)
            StudioRule()

            if filtered.isEmpty {
                EmptyPanel(icon: "magnifyingglass", title: "No actions found")
            } else {
                ScrollView {
                    LazyVStack(alignment: .leading, spacing: 14) {
                        ForEach(filtered) { group in
                            VStack(alignment: .leading, spacing: 0) {
                                Text(group.name)
                                    .font(.system(size: 12, weight: .semibold))
                                    .foregroundStyle(Palette.muted)
                                    .padding(.bottom, 5)
                                    .accessibilityAddTraits(.isHeader)
                                ForEach(group.shortcuts) { shortcut in
                                    shortcutRow(shortcut)
                                    if shortcut.id != group.shortcuts.last?.id { StudioRule() }
                                }
                            }
                        }
                    }
                    .padding(16)
                }
            }
        }
        .frame(width: 560, height: 515)
        .foregroundStyle(Palette.text)
        .background(Palette.panel)
    }

    private func shortcutRow(_ shortcut: Shortcut) -> some View {
        HStack(spacing: 12) {
            VStack(alignment: .leading, spacing: 3) {
                Text(shortcut.name).font(.system(size: 13, weight: .medium))
                Text(shortcut.summary)
                    .font(.system(size: 11))
                    .foregroundStyle(Palette.muted)
            }
            Spacer()
            Text(GitKeymap.display(shortcut.shortcut))
                .font(.system(size: 12, weight: .medium, design: .monospaced))
                .foregroundStyle(Palette.accent)
                .padding(.horizontal, 8)
                .padding(.vertical, 4)
                .background(Palette.selection, in: RoundedRectangle(cornerRadius: 4))
        }
        .padding(.vertical, 7)
        .accessibilityElement(children: .combine)
    }
}
