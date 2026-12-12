import SwiftUI

struct NameSheet: View {
    let title: String
    let prompt: String
    let submit: String
    let icon: String
    let subtitle: String
    var showCheckout = false
    var initialValue = ""
    let action: (String, Bool) -> Void

    @Environment(\.dismiss) private var dismiss
    @State private var text = ""
    @State private var checkout = true
    @FocusState private var focused: Bool

    private var name: String { text.trimmingCharacters(in: .whitespacesAndNewlines) }
    private var canSubmit: Bool { !name.isEmpty && name != initialValue }

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            GitSheetHeading(title: title, icon: icon)
            Text(subtitle)
                .font(.system(size: 12))
                .foregroundStyle(Palette.muted)
                .fixedSize(horizontal: false, vertical: true)
            VStack(alignment: .leading, spacing: 5) {
                Text(prompt).font(.system(size: 12, weight: .medium))
                TextField(prompt, text: $text, prompt: Text(""))
                    .textFieldStyle(.plain)
                    .padding(.horizontal, 8)
                    .frame(height: 30)
                    .background(Palette.base, in: RoundedRectangle(cornerRadius: 6))
                    .overlay { RoundedRectangle(cornerRadius: 6).strokeBorder(focused ? Palette.focusBorder : Palette.stroke) }
                    .focused($focused)
            }
            if showCheckout { Toggle("Switch to the new branch", isOn: $checkout) }
            GitSheetButtons(title: submit, enabled: canSubmit) {
                dismiss()
                action(name, checkout)
            }
        }
        .padding(16)
        .frame(width: 390)
        .foregroundStyle(Palette.text)
        .background(Palette.panel)
        .onAppear { text = initialValue; focused = true }
    }
}

struct PushSheet: View {
    let branch: String
    let upstream: String?
    let remotes: [String]
    let load: (String?) async throws -> GitPushPreview
    let action: (GitPushPreview) -> Void

    @Environment(\.dismiss) private var dismiss
    @State private var selectedRemote: String?
    @State var result: Result<GitPushPreview, Error>?

    private var remote: String? { selectedRemote ?? (remotes.contains("origin") ? "origin" : remotes.first) }
    private var target: String? { upstream ?? remote.map { "\($0)/\(branch)" } }

    private var preview: GitPushPreview? {
        guard case .success(let preview) = result,
              upstream != nil || preview.remote == remote else { return nil }
        return preview
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            GitSheetHeading(title: "Push Commits", icon: "arrow.up")
            if upstream == nil, remotes.count > 1 {
                Picker("Remote", selection: Binding(
                    get: { remote ?? "" },
                    set: { selectedRemote = $0; result = nil }
                )) {
                    ForEach(remotes, id: \.self) { Text($0).tag($0) }
                }
            }
            if let target {
                route(to: target)
                if let preview {
                    commitList(preview)
                } else if case .failure(let error) = result {
                    note(error.localizedDescription)
                } else {
                    HStack(spacing: 8) {
                        ProgressView().controlSize(.small)
                        note("Loading commits")
                    }
                }
            } else {
                note("Add a Git remote before pushing.")
            }
            GitSheetButtons(title: "Push", enabled: preview?.canPush == true) {
                guard let preview else { return }
                dismiss()
                action(preview)
            }
        }
        .padding(16)
        .frame(width: 500)
        .foregroundStyle(Palette.text)
        .background(Palette.panel)
        .task(id: target) {
            guard target != nil, result == nil else { return }
            do {
                let preview = try await load(upstream == nil ? remote : nil)
                try Task.checkCancellation()
                result = .success(preview)
            } catch {
                if !Task.isCancelled { result = .failure(error) }
            }
        }
    }

    private func route(to target: String) -> some View {
        HStack(alignment: .firstTextBaseline, spacing: 8) {
            Text(branch).textSelection(.enabled)
            Image(systemName: "arrow.right")
                .foregroundStyle(Palette.muted)
                .accessibilityHidden(true)
            Text(target)
                .foregroundStyle(Palette.accent)
                .textSelection(.enabled)
        }
        .font(.system(size: 12, weight: .medium, design: .monospaced))
        .fixedSize(horizontal: false, vertical: true)
        .accessibilityElement(children: .combine)
        .accessibilityLabel("\(branch) → \(target)")
    }

    @ViewBuilder private func commitList(_ preview: GitPushPreview) -> some View {
        if preview.commits.isEmpty {
            note(preview.upstream == nil ? "This branch will be published." : "No commits to push.")
        } else {
            let count = "\(preview.commits.count)\(preview.hasMore ? "+" : "")"
            Text("Commits · \(count)")
                .font(.system(size: 12, weight: .semibold))
                .accessibilityAddTraits(.isHeader)
            ViewThatFits(in: .vertical) {
                commitRows(preview.commits)
                ScrollView { commitRows(preview.commits) }
            }
            .frame(maxHeight: 238)
            .background(Palette.base, in: RoundedRectangle(cornerRadius: 6))
        }
        if preview.requiresUpdate {
            if preview.upstream == nil {
                note("A branch with this name already exists on the remote. Set it as the upstream and update your local branch first.")
            } else {
                note("The remote branch has new commits. Fetch and update your branch before pushing.")
            }
        } else if preview.destinationHead == nil && !preview.commits.isEmpty {
            note("Based on the last fetch.")
        }
    }

    private func commitRows(_ commits: [GitCommit]) -> some View {
        LazyVStack(alignment: .leading, spacing: 0) {
            ForEach(commits, id: \.hash) { commit in
                HStack(alignment: .firstTextBaseline, spacing: 10) {
                    Text(commit.shortHash)
                        .font(.system(size: 11, design: .monospaced))
                        .foregroundStyle(Palette.muted)
                    Text(commit.subject.isEmpty ? "No message" : commit.subject)
                        .font(.system(size: 12))
                        .lineLimit(3)
                        .fixedSize(horizontal: false, vertical: true)
                        .help(commit.subject)
                }
                .padding(.horizontal, 10)
                .padding(.vertical, 6)
                .accessibilityElement(children: .combine)
            }
        }
        .frame(maxWidth: .infinity, alignment: .leading)
        .padding(.vertical, 3)
        .textSelection(.enabled)
    }

    private func note(_ text: String) -> some View {
        Text(text)
            .font(.system(size: 12))
            .foregroundStyle(Palette.muted)
            .fixedSize(horizontal: false, vertical: true)
    }
}

struct ResetSheet: View {
    let branch: String
    let hash: String
    let subject: String
    let action: (GitResetMode) -> Void

    @Environment(\.dismiss) private var dismiss
    @State private var mode = GitResetMode.soft
    @State private var confirmsHardReset = false

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            GitSheetHeading(title: "Reset Branch to Commit", icon: "arrow.counterclockwise")
            VStack(alignment: .leading, spacing: 5) {
                Text("\(branch) → \(hash)")
                    .font(.system(size: 12, weight: .medium, design: .monospaced))
                    .foregroundStyle(Palette.accent)
                Text(subject)
                    .font(.system(size: 13))
                    .lineLimit(3)
                    .help(subject)
            }
            .textSelection(.enabled)

            Picker("Reset mode", selection: $mode) {
                ForEach(GitResetMode.allCases) { Text($0.rawValue.capitalized).tag($0) }
            }
            .pickerStyle(.segmented)
            .labelsHidden()
            .accessibilityLabel("Reset mode")
            .onChange(of: mode) { _, _ in confirmsHardReset = false }

            Text(explanation)
                .font(.system(size: 12))
                .foregroundStyle(mode == .hard ? Palette.yellow : Palette.muted)
                .frame(minHeight: 47, alignment: .topLeading)
                .fixedSize(horizontal: false, vertical: true)
            if mode == .hard {
                Toggle("Discard uncommitted changes", isOn: $confirmsHardReset)
                    .font(.system(size: 12))
            }
            GitSheetButtons(title: mode == .hard ? "Hard Reset" : "Reset",
                            enabled: mode != .hard || confirmsHardReset, destructive: mode == .hard) {
                dismiss()
                action(mode)
            }
        }
        .padding(16)
        .frame(width: 430)
        .foregroundStyle(Palette.text)
        .background(Palette.panel)
    }

    private var explanation: String {
        switch mode {
        case .soft: "Moves the branch to the selected commit and keeps your files and index. Changes from removed commits typically remain staged."
        case .mixed: "Moves the branch and index to the selected commit. File changes are kept as unstaged changes."
        case .hard: "Resets files and the index to the selected commit. Discards uncommitted changes and may remove untracked files that are in the way."
        case .keep: "Keeps local edits and resets other files to the selected commit. Git stops if the changes overlap."
        }
    }
}

private struct GitSheetHeading: View {
    let title: String
    let icon: String

    var body: some View {
        Label(title, systemImage: icon)
            .font(.system(size: 15, weight: .semibold))
            .accessibilityAddTraits(.isHeader)
    }
}

private struct GitSheetButtons: View {
    let title: String
    let enabled: Bool
    var destructive = false
    let action: () -> Void
    @Environment(\.dismiss) private var dismiss

    var body: some View {
        HStack(spacing: 8) {
            Spacer()
            Button("Cancel", role: .cancel) { dismiss() }
                .keyboardShortcut(.cancelAction)
                .buttonStyle(StudioButton())
            if destructive {
                Button(title, role: .destructive, action: action)
                    .buttonStyle(StudioButton())
                    .disabled(!enabled)
            } else {
                Button(title, action: action)
                    .keyboardShortcut(.defaultAction)
                    .buttonStyle(StudioButton(kind: .primary))
                    .disabled(!enabled)
            }
        }
    }
}
