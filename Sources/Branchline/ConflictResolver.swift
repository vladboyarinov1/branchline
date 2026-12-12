import SwiftUI

struct MergeDocument {
    struct Block {
        let line: Int
        var left = "", right = ""
        var result: String?
    }
    private var context = [""]
    var blocks: [Block] = []
    var remaining: Int { blocks.count { $0.result == nil } }

    // Keep original line endings and all Git-merged text outside the conflict ranges.
    init() {}

    init(_ text: String) throws {
        var phase = 0, width = 0
        var block = Block(line: 0)
        var start = text.startIndex, number = 0
        while start < text.endIndex {
            number += 1
            let end = text[start...].firstIndex(where: { $0.isNewline }).map { text.index(after: $0) } ?? text.endIndex
            let line = text[start..<end]
            start = end
            if let sign = line.first, "<|=>".contains(sign) {
                let count = line.prefix { $0 == sign }.count
                let rest = line.dropFirst(count)
                if count >= 7 && (rest.first?.isWhitespace ?? true) &&
                    (sign != "=" || rest.allSatisfy(\.isWhitespace)) {
                    if phase == 0 && sign == "<" {
                        width = count
                        block = Block(line: number)
                        phase = 1
                        continue
                    }
                    if count == width && phase != 0 {
                        switch (phase, sign) {
                        case (1, "|"): phase = 2
                        case (1, "="), (2, "="): phase = 3
                        case (3, ">"):
                            blocks.append(block)
                            context.append("")
                            phase = 0
                        default: throw Self.invalid
                        }
                        continue
                    }
                    if sign == ">" { throw Self.invalid }
                }
            }
            switch phase {
            case 0: context[context.count - 1].append(contentsOf: line)
            case 1: block.left.append(contentsOf: line)
            case 3: block.right.append(contentsOf: line)
            default: break // diff3 ancestor
            }
        }
        guard phase == 0 else { throw Self.invalid }
    }

    static var invalid: GitError { .command("Check the conflict markers in the file before staging.") }

    func merged() throws -> String {
        var text = context[0]
        for (i, block) in blocks.enumerated() {
            guard let result = block.result else { throw Self.invalid }
            text += result
            if !result.isEmpty && result.last?.isNewline == false && (i + 1 < blocks.count || !context[i+1].isEmpty) {
                text += block.left.hasSuffix("\r\n") || block.right.hasSuffix("\r\n") ? "\r\n" : "\n"
            }
            text += context[i+1]
        }
        return text
    }
}

struct ConflictResolver: View {
    let workspace: Workspace
    let file: GitFile
    @Environment(\.dismiss) private var dismiss
    @State private var draft: WorktreeFileDraft?
    @State private var stages = Data()
    @State private var doc = MergeDocument()
    @State private var index = 0
    @State private var review: String?
    @State private var error: String?
    @State private var saving = false

    var body: some View {
        VStack(spacing: 12) {
            HStack {
                Text(file.path).font(.headline).lineLimit(1).truncationMode(.middle)
                Spacer()
                if review == nil && !doc.blocks.isEmpty {
                    Button { index -= 1 } label: { Image(systemName: "chevron.left") }.disabled(index == 0)
                    Text("\(index+1) / \(doc.blocks.count)   ·   Line \(doc.blocks[index].line)").monospacedDigit()
                    Button { index += 1 } label: { Image(systemName: "chevron.right") }.disabled(index+1 == doc.blocks.count)
                }
            }
            if review != nil {
                Text("Review merged file").frame(maxWidth: .infinity, alignment: .leading)
                editor(Binding(get: { review ?? "" }, set: { review = $0 }))
            } else if !doc.blocks.isEmpty {
                let block = doc.blocks[index]
                let rebase = workspace.operation == .rebase
                HStack(spacing: 8) {
                    side(rebase ? "Rebase target" : "Current", block.left, "Accept Left →")
                    VStack {
                        Text(block.result == nil ? "Result · unresolved" : "Result").fontWeight(.medium)
                        editor(Binding(get: { doc.blocks[index].result ?? "" }, set: { doc.blocks[index].result = $0 }))
                            .id(index)
                        Button("Accept Both") { doc.blocks[index].result = block.left + block.right }
                    }
                    side(rebase ? "Replayed commit" : "Incoming", block.right, "← Accept Right")
                }
            } else if error == nil { Spacer(); ProgressView(); Spacer() }
            else { Spacer() }
            if let error { Text(error).foregroundStyle(Palette.red).textSelection(.enabled) }
            HStack {
                if review == nil && !doc.blocks.isEmpty {
                    Text("\(doc.remaining) unresolved").foregroundStyle(Palette.muted)
                }
                Spacer()
                Button("Cancel") { dismiss() }.keyboardShortcut(.cancelAction)
                if review == nil {
                    Button("Review Result") { review = try? doc.merged() }
                        .disabled(doc.remaining > 0 || draft == nil)
                } else {
                    Button("Apply and Stage") { apply() }.disabled(workspace.activity != nil)
                }
            }
        }
        .buttonStyle(StudioButton())
        .disabled(saving)
        .padding(16).frame(minWidth: 700, idealWidth: 960, minHeight: 340, idealHeight: 500)
        .background(Palette.panel).foregroundStyle(Palette.text)
        .interactiveDismissDisabled()
        .task {
            guard let git = workspace.git else { return }
            do {
                guard workspace.projectFiles?.pendingEditor(at: file.path) == nil else {
                    throw GitError.command("Save your edits and reopen this conflict.")
                }
                stages = try await git.conflictStages(file.path)
                let value = try await Task.detached { try WorktreeFileDraft.read(root: git.root, path: file.path) }.value
                doc = try MergeDocument(value.text)
                draft = value
                if doc.blocks.isEmpty { review = value.text }
            } catch { self.error = error.localizedDescription }
        }
    }

    private func side(_ title: String, _ text: String, _ action: String) -> some View {
        VStack {
            Text(title).fontWeight(.medium)
            ScrollView([.vertical, .horizontal]) {
                Text(verbatim: text).font(.system(size: 12, design: .monospaced)).textSelection(.enabled).padding(5)
            }.frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .topLeading).background(Palette.base)
            Button(action) { doc.blocks[index].result = text }
        }
    }

    private func editor(_ text: Binding<String>) -> some View {
        TextEditor(text: text).font(.system(size: 12, design: .monospaced))
            .autocorrectionDisabled().scrollContentBackground(.hidden).background(Palette.base)
    }

    private func apply() {
        guard let draft, let review, let git = workspace.git else { return }
        saving = true
        Task {
            defer { saving = false }
            do {
                try await git.resolve(file, stages: stages, draft: draft, result: review)
                workspace.worktreeFileDidChange()
                dismiss()
            } catch { self.error = error.localizedDescription }
        }
    }
}
