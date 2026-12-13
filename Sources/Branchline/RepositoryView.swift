import AppKit
import SwiftUI

struct RepositoryView<ProjectTabs: View>: View {
    @Bindable var workspace: Workspace
    let workspaceTabs: WorkspaceTabs?
    let projectTabs: ProjectTabs
    @State private var sheet: ActionSheet?
    @State private var preparingPush = false
    @State private var syncTask: Task<Void, Never>?
    @State private var confirmation: Confirmation?
    @State private var queuedAction: (() -> Void)?
    @State private var branchesVisible = true
    @State private var commitFocusRequest: UInt = 0
    @State private var handledCommitFocus: UInt = 0
    @State private var diffFocusRequest: UInt = 0
    @State private var handledDiffFocus: UInt = 0
    @State private var workingReveal: FileFocus.ID?
    @State private var collapsedGroups: Set<ChangeGroup> = []
    @AppStorage("branchline.bottomDock.height") private var dockHeight = BottomDock.initialHeight
    @AppStorage("branchline.sidebar.width") private var sidebarWidth = 276.0
    @AppStorage("branchline.compare.branches") private var comparisonBranches = 184.0
    @AppStorage("branchline.compare.files") private var comparisonFiles = 264.0
    @AppStorage("branchline.log.branches") private var logBranches = 182.0
    @AppStorage("branchline.log.files") private var logFiles = 242.0
    private enum Column: String {
        case sidebar = "Project and Commit"
        case compareBranches = "Comparison branches"
        case compareFiles = "Comparison files"
        case branches = "Git Log branches"
        case files = "Git Log files"
    }
    @State private var dragWidth: (column: Column, value: CGFloat)?
    @State private var dockDragHeight: CGFloat?
    @FocusState private var changesFocused: Bool

    init(workspace: Workspace, workspaceTabs: WorkspaceTabs? = nil, @ViewBuilder projectTabs: () -> ProjectTabs) {
        self.workspace = workspace
        self.workspaceTabs = workspaceTabs
        self.projectTabs = projectTabs()
    }

    private struct Confirmation {
        let title: String
        let message: String
        let button: String
        var destructive = false
        let run: () -> Void
    }

    private enum ActionSheet: Identifiable {
        case branch(GitRef?), rename(GitRef), push(PushDestination, [String]), actions(Bool), branches, keymap
        case resolve(GitFile)
        case editFile(URL, String), reset(HistoryEntry, branch: String, head: String)
        var id: Int {
            switch self {
            case .branch: 0
            case .rename: 1
            case .push: 3
            case .actions: 4
            case .branches: 5
            case .keymap: 6
            case .editFile: 7
            case .reset: 8
            case .resolve: 9
            }
        }
    }

    private struct PushDestination {
        let branch: String
        let upstream: String?
        let head: String
        let initial: Result<GitPushPreview, Error>?
    }

    private enum ChangeGroup: String {
        case changes = "Changes"
        case unversioned = "Unversioned Files"
        case staged = "Staged"
        case unstaged = "Local Changes"
    }

    var body: some View {
        VStack(spacing: 0) {
            workspaceBar
            if workspace.operation != nil || !workspace.conflicts.isEmpty {
                operationBar(workspace.operation).padding(.bottom, WorkbenchLayout.gutter)
            }
            HStack(alignment: .top, spacing: 0) {
                toolStrip
                workArea
                    .frame(maxWidth: .infinity, maxHeight: .infinity)
                    .padding(.trailing, WorkbenchLayout.gutter)
            }
            .padding(.bottom, WorkbenchLayout.gutter)
        }
        .background(Palette.workbench)
        .alert(workspace.notice?.title ?? "", isPresented: Binding(
            get: { workspace.notice != nil }, set: { if !$0 { workspace.clearNotice() } }
        )) {
            if let message = workspace.notice?.message {
                Button("Copy") { workspace.copy(message) }
            }
            Button("Close", role: .cancel) { workspace.clearNotice() }
        } message: {
            Text(workspace.notice?.message ?? "")
        }
        .confirmationDialog(confirmation?.title ?? "", isPresented: Binding(
            get: { confirmation != nil }, set: { if !$0 { confirmation = nil } }
        ), titleVisibility: .visible) {
            if let confirmation {
                Button(confirmation.button, role: confirmation.destructive ? .destructive : nil, action: confirmation.run)
            }
            Button("Cancel", role: .cancel) {}
        } message: {
            Text(confirmation?.message ?? "")
        }
        .sheet(item: $sheet, onDismiss: runQueuedAction) { action in
            switch action {
            case .branch(let start):
                NameSheet(title: "New Branch", prompt: "Branch name", submit: "Create", icon: "arrow.triangle.branch",
                          subtitle: "The new branch will start at “\(start?.name ?? workspace.branch)”.", showCheckout: true) {
                    workspace.createBranch($0, checkout: $1, from: start)
                }
            case .rename(let ref):
                NameSheet(title: "Rename Branch", prompt: "New branch name", submit: "Rename",
                          icon: "pencil", subtitle: "Local branch “\(ref.name)”.", initialValue: ref.name) {
                    name, _ in if name != ref.name { workspace.renameBranch(ref, to: name) }
                }
            case .push(let destination, let remotes):
                if let git = workspace.git {
                    PushSheet(branch: destination.branch, upstream: destination.upstream, remotes: remotes, load: { remote in
                        try await git.pushPreview(branch: destination.branch, head: destination.head,
                                                  upstream: destination.upstream, remote: remote)
                    }, action: workspace.push, result: destination.initial)
                }
            case .reset(let entry, let branch, let head):
                ResetSheet(branch: branch, hash: String(entry.id.prefix(8)), subject: entry.subject) {
                    workspace.reset(to: entry.id, mode: $0, branch: branch, head: head)
                }
            case .actions(let search):
                GitActionPicker(title: search ? "Find Action" : "VCS Operations",
                                actions: availableActions, select: chooseAction)
            case .branches:
                GitBranchPicker(refs: workspace.refs, actions: branchActions,
                                create: { afterSheet { sheet = .branch(nil) } }, select: chooseAction,
                                canCreate: canCreateBranch)
            case .keymap:
                GitKeymapView().workbenchHints()
            case .resolve(let file):
                ConflictResolver(workspace: workspace, file: file)
            case .editFile(let root, let path):
                WorktreeFileEditor(root: root, path: path, saved: workspace.worktreeFileDidChange)
            }
        }
        .onChange(of: workspace.activity) { _, _ in
            if workspace.activity == nil, sheet == nil, let file = workspace.pendingConflict {
                workspace.pendingConflict = nil
                sheet = .resolve(file)
            } else if workspace.consumeCommitAndPush() { preparePush() }
        }
        .onChange(of: workspace.commandRequest) { _, request in
            if let request, sheet == nil, confirmation == nil { handle(request.command) }
        }
        .onAppear {
            if workspace.activity == nil, sheet == nil, let file = workspace.pendingConflict {
                workspace.pendingConflict = nil
                sheet = .resolve(file)
            } else if workspace.consumeCommitAndPush() { preparePush() }
        }
        .task(id: workspace.feedback) {
            guard workspace.feedback != nil else { return }
            try? await Task.sleep(for: .seconds(4))
            if !Task.isCancelled { workspace.clearFeedback() }
        }
        .task(id: workspace.npmManifestRevision) {
            await workspace.loadNPMScripts()
        }
        .onDisappear { syncTask?.cancel() }
    }

    private var toolStrip: some View {
        VStack(spacing: 4) {
            tool("Project", active: projectVisible, shortcut: GitKeymap.projectFiles, action: { handle(.projectFiles) }) {
                Image(systemName: "folder")
            }
            tool("Commit", active: workspace.commitToolVisible && !projectVisible &&
                 (workspace.mode == .changes || workspace.mode == .history && workspace.comparedRef == nil),
                 shortcut: GitKeymap.commitToolWindow, action: { handle(.commitTool) }) {
                GitGlyph.commit.glyph(size: 16)
            }
            Spacer(minLength: 0)
            if let workspaceTabs { ReleaseUpdateButton(desk: workspaceTabs) }
            tool("Terminal", active: terminalVisible, shortcut: GitKeymap.terminal, action: { handle(.terminal) }) {
                Image(systemName: "terminal")
            }
            tool("Git Log", active: historyVisible,
                 shortcut: GitKeymap.log, action: { handle(.log) }) {
                GitGlyph.branch.glyph(size: 16)
            }
        }
        .frame(width: WorkbenchLayout.toolStripWidth)
    }

    private func tool<Icon: View>(_ title: String, active: Bool, shortcut: KeyboardShortcut? = nil,
                                  action: @escaping () -> Void, @ViewBuilder icon: () -> Icon) -> some View {
        Button(action: action) {
            icon()
                .font(.system(size: 14, weight: .medium))
                .frame(width: WorkbenchLayout.controlHeight, height: WorkbenchLayout.controlHeight)
        }
        .buttonStyle(WorkbenchIconButton(selected: active))
        .workbenchHint(title, shortcut: shortcut)
        .accessibilityLabel(title)
        .accessibilityAddTraits(active ? .isSelected : [])
    }

    private var terminalVisible: Bool { workspace.terminalDock?.visible == true }
    private var projectVisible: Bool { workspace.activeProjectFiles != nil }
    private var historyVisible: Bool {
        workspace.mode == .history && workspace.historyToolVisible && workspace.comparedRef == nil && !terminalVisible
    }

    private enum BottomDock {
        case terminal, history

        var dividerLabel: String { self == .terminal ? "Terminal height" : "Git Log height" }

        static var initialHeight: Double {
            let defaults = UserDefaults.standard
            return defaults.object(forKey: "branchline.terminal.height") as? Double
                ?? defaults.object(forKey: "branchline.history.height") as? Double
                ?? 270
        }
    }

    private var activeDock: BottomDock? {
        if terminalVisible { return .terminal }
        if historyVisible { return .history }
        return nil
    }

    private var workArea: some View {
        GeometryReader { geometry in
            let dock = activeDock
            let gap = dock == nil ? 0 : WorkbenchLayout.gutter
            let maximumHeight = max(0, geometry.size.height - gap - 230)
            let limits = min(190, maximumHeight)...maximumHeight
            let preferredHeight = dockDragHeight ?? CGFloat(dockHeight)
            let height = dock == nil ? 0 : min(max(preferredHeight, limits.lowerBound), limits.upperBound)
            VStack(spacing: 0) {
                content(width: geometry.size.width, height: max(0, geometry.size.height - height - gap))
                if let dock {
                    WorkbenchDivider(edge: .bottom, size: height, limits: limits, label: dock.dividerLabel) { proposed, finished in
                        let newHeight = min(max(proposed, limits.lowerBound), limits.upperBound)
                        if finished {
                            dockHeight = Double(newHeight)
                            dockDragHeight = nil
                        } else {
                            dockDragHeight = newHeight
                        }
                    }
                    .frame(height: gap)
                    panel {
                        ZStack(alignment: .top) {
                            if dock == .terminal, let terminal = workspace.terminalDock {
                                TerminalDockView(dock: terminal)
                            } else {
                                logDock(width: geometry.size.width, height: height)
                            }
                        }
                        .frame(width: geometry.size.width, height: height, alignment: .top)
                    }
                }
            }
        }
        .onChange(of: activeDock == nil) { _, hidden in
            if hidden { dockDragHeight = nil }
        }
    }

    private var branchPane: some View {
        VStack(alignment: .leading, spacing: 0) {
            HStack(spacing: 2) {
                StudioSearch(placeholder: "Branch or tag", text: $workspace.branchFilter)
                Button { sheet = .branch(nil) } label: {
                    Image(systemName: "plus").font(.system(size: 11, weight: .medium))
                        .frame(width: 25, height: 27)
                        .contentShape(Rectangle())
                }
                .buttonStyle(WorkbenchIconButton())
                .disabled(!canCreateBranch)
                .accessibilityLabel("Create Branch")
                .workbenchHint("Create Branch")
            }
            .padding(.horizontal, WorkbenchLayout.panelInset)
            .padding(.vertical, 4)
            ScrollView {
                LazyVStack(alignment: .leading, spacing: 4) {
                    if workspace.branchFilter.isEmpty {
                        HStack(spacing: 3) {
                            rootBranch("All Branches", label: "All", all: true)
                            rootBranch("HEAD", label: "HEAD", all: false)
                        }
                        .frame(maxWidth: .infinity, alignment: .leading)
                    }
                    let visible = workspace.refs.filter {
                        workspace.branchFilter.isEmpty || $0.name.localizedCaseInsensitiveContains(workspace.branchFilter)
                    }
                    branchGroup("Favorites", refs: visible.filter { workspace.favoriteRefs.contains($0.id) }, grouped: false)
                    branchGroup("Local", refs: visible.filter { $0.kind == .local })
                    branchGroup("Remote", refs: visible.filter { $0.kind == .remote })
                    branchGroup("Tags", refs: visible.filter { $0.kind == .tag })
                    if !workspace.branchFilter.isEmpty && visible.isEmpty {
                        Text("No matches").font(.system(size: 11)).foregroundStyle(Palette.muted)
                            .padding(.horizontal, 9).padding(.vertical, 7)
                    }
                }
                .padding(.horizontal, 8)
                .padding(.bottom, 12)
            }
        }
        .frame(maxHeight: .infinity, alignment: .topLeading)
        .background(Palette.rail)
    }

    private func rootBranch(_ title: String, label: String, all: Bool) -> some View {
        let selected = workspace.mode == .history && workspace.comparedRef == nil &&
            workspace.scope == (all ? "" : "HEAD")
        return Button { workspace.browse(nil, all: all) } label: {
            Text(label)
                .font(.system(size: 11, weight: selected ? .semibold : .regular))
                .foregroundStyle(selected ? Palette.text : Palette.muted)
                .padding(.horizontal, 8)
                .frame(height: 24)
                .workbenchRowBackground(selected: selected)
                .contentShape(Rectangle())
        }
        .buttonStyle(WorkbenchPlainButton())
        .help(title)
        .accessibilityLabel(title)
        .accessibilityAddTraits(selected ? .isSelected : [])
    }

    @ViewBuilder private func branchGroup(_ title: String, refs: [GitRef], grouped: Bool = true) -> some View {
        if !refs.isEmpty {
            RefGroup(title: title, expanded: title != "Tags" || !workspace.branchFilter.isEmpty) {
                if grouped && workspace.branchFilter.isEmpty && title != "Tags" {
                    let parents = Dictionary(grouping: refs) { ref in
                        ref.name.firstIndex(of: "/").map { String(ref.name[..<$0]) } ?? ""
                    }
                    ForEach(parents["", default: []]) { ref in branchRow(ref) }
                    ForEach(parents.keys.filter { !$0.isEmpty }.sorted(), id: \.self) { prefix in
                        let children = parents[prefix, default: []]
                        RefGroup(title: prefix, expanded: title == "Remote" ||
                                 children.contains(where: { $0.isCurrent || workspace.favoriteRefs.contains($0.id) }),
                                 indent: 13, folder: true) {
                            ForEach(children) { ref in
                                branchRow(ref, label: String(ref.name.dropFirst(prefix.count + 1)), indent: 30)
                            }
                        }
                    }
                } else {
                    ForEach(refs) { ref in branchRow(ref) }
                }
            }
            .id(title + (workspace.branchFilter.isEmpty ? "" : "-filtered"))
        }
    }

    private func branchRow(_ ref: GitRef, label: String? = nil, indent: CGFloat = 17) -> some View {
        let selected = workspace.mode == .history && (workspace.comparedRef?.id == ref.id ||
            workspace.comparedRef == nil && workspace.scope == ref.fullName)
        return Button { workspace.browse(ref) } label: {
            HStack(spacing: 7) {
                Group {
                    if ref.kind == .tag { Image(systemName: "tag").font(.system(size: 11)) }
                    else { GitGlyph.branch.glyph(size: 12) }
                }
                .frame(width: 14)
                .foregroundStyle(ref.isCurrent ? Palette.activeIcon : Palette.icon)
                .accessibilityHidden(true)
                Text(label ?? ref.name).lineLimit(1).truncationMode(.middle)
                Spacer(minLength: 3)
                if !ref.tracking.isEmpty { BranchSyncBadge(tracking: ref.tracking) }
                if workspace.favoriteRefs.contains(ref.id) {
                    Image(systemName: "star.fill").foregroundStyle(Palette.yellow).font(.system(size: 8))
                        .accessibilityLabel("Favorite branch")
                }
                if ref.isCurrent {
                    Circle().fill(Palette.accent).frame(width: 5, height: 5)
                        .accessibilityLabel("Current branch")
                }
            }
            .font(.system(size: 12, weight: ref.isCurrent ? .semibold : .regular))
            .padding(.leading, indent).padding(.trailing, 8)
            .frame(height: 26)
            .workbenchRowBackground(selected: selected, radius: 5)
            .contentShape(Rectangle())
        }
        .buttonStyle(WorkbenchPlainButton())
        .help(ref.name)
        .accessibilityValue(ref.tracking.accessibilitySummary)
        .accessibilityAddTraits(selected ? .isSelected : [])
        .contextMenu {
            ForEach(branchActions(ref)) { action in
                Button { action.run() } label: { Label(action.title, systemImage: action.icon) }
                    .disabled(!action.enabled)
            }
        }
    }

    private var workspaceBar: some View {
        let ahead = workspace.status?.ahead ?? 0
        let behind = workspace.status?.behind ?? 0
        let tracking = GitTracking(ahead: ahead, behind: behind)
        let runningFetch = workspace.networkOperation == .fetch
        let runningPush = workspace.networkOperation == .push
        let cancelling = workspace.isCancellingNetworkOperation ? workspace.networkOperation?.rawValue : nil
        let progress = workspace.isUpdatingIndex ? nil
            : (cancelling.map { "Cancelling \($0)" } ?? workspace.activity ?? (preparingPush ? "Preparing push" : nil))
        return HStack(alignment: .center, spacing: 6) {
            projectTabs
                .padding(.leading, 78)
                .layoutPriority(1)
            WindowDragSpace()
                .frame(minWidth: 12, maxWidth: .infinity)
                .accessibilityHidden(true)
                .overlay(alignment: .trailing) {
                    DeferredVisibility(isPending: progress != nil) { showProgress in
                        if let message = showProgress ? progress : (progress == nil ? workspace.feedback : nil) {
                            HStack(spacing: 5) {
                                if showProgress { ProgressView().controlSize(.mini).accessibilityHidden(true) }
                                Text(message).lineLimit(1)
                            }
                            .font(.system(size: 11))
                            .foregroundStyle(Palette.muted)
                            .frame(maxWidth: 170, alignment: .trailing)
                        }
                    }
                    .allowsHitTesting(false)
                }
                .clipped()
            NPMRunControl(workspace: workspace)
            Button { sheet = .branches } label: {
                HStack(spacing: 5) {
                    GitGlyph.branch.glyph(size: 14).foregroundStyle(Palette.activeIcon)
                    Text(workspace.branch.count > 22
                         ? String(workspace.branch.prefix(10)) + "…" + String(workspace.branch.suffix(11))
                         : workspace.branch)
                    if !tracking.isEmpty { BranchSyncBadge(tracking: tracking) }
                    Image(systemName: "chevron.down").font(.system(size: 7, weight: .semibold))
                }
                .fixedSize(horizontal: true, vertical: false)
            }
            .buttonStyle(StudioButton(kind: .quiet))
            .workbenchHint(workspace.status?.upstream.map { "Git Branches · \($0)" } ?? "Git Branches")
            .accessibilityLabel("Git Branches, \(workspace.branch)")
            .accessibilityValue(tracking.accessibilitySummary)
            Rectangle()
                .fill(Palette.stroke)
                .frame(width: 1, height: 16)
                .accessibilityHidden(true)
            Button {
                if runningFetch { workspace.cancelNetworkOperation(.fetch) }
                else { workspace.fetch() }
            } label: {
                HStack(spacing: 5) {
                    Image(systemName: runningFetch ? "xmark" : "tray.and.arrow.down")
                        .frame(width: 14)
                    Text("Fetch")
                }
            }
            .buttonStyle(StudioButton(kind: .quiet, keepsEnabledAppearance: !runningFetch))
            .disabled(workspace.activity != nil && !workspace.canCancel(.fetch))
            .accessibilityLabel(runningFetch ? "Cancel Fetch" : "Fetch")
            .workbenchHint(runningFetch ? "Cancel Fetch" : "Fetch · Get updates from the remote")
            Button { workspace.updateFromUpstream() } label: {
                Image(systemName: "arrow.down.to.line").frame(width: 14)
            }
            .buttonStyle(StudioButton(kind: .quiet, keepsEnabledAppearance: canUpdateWhenIdle))
            .accessibilityLabel("Update Project")
            .accessibilityValue(behind > 0 ? "Incoming commits: \(behind)" : "")
            .disabled(!canUpdate)
            .workbenchHint(behind > 0 ? "Update Project · Apply incoming commits: \(behind)"
                           : "Update Project · No incoming commits",
                           shortcut: GitKeymap.update)
            Button {
                if runningPush { workspace.cancelNetworkOperation(.push) }
                else { preparePush() }
            } label: {
                Text("Push")
                    .opacity(runningPush ? 0 : 1)
                    .overlay {
                        if runningPush { Image(systemName: "xmark").accessibilityHidden(true) }
                    }
            }
            .buttonStyle(StudioButton(keepsEnabledAppearance: canPushWhenIdle))
            .accessibilityLabel(runningPush ? "Cancel Push" : "Push")
            .accessibilityValue(!runningPush && ahead > 0 ? "Outgoing commits: \(ahead)" : "")
            .disabled(runningPush ? !workspace.canCancel(.push) : !canPush)
            .workbenchHint(runningPush ? "Cancel Push" : (ahead > 0 ? "Push · Outgoing commits: \(ahead)" : "Push"),
                           shortcut: runningPush ? nil : GitKeymap.push)
        }
        .font(.system(size: 11, weight: .medium))
        .padding(.trailing, WorkbenchLayout.gutter)
        .frame(height: WorkbenchLayout.titleHeight)
        .background(Palette.header)
    }

    private func operationBar(_ operation: GitOperation?) -> some View {
        let conflicts = workspace.conflicts
        return HStack(spacing: 8) {
            Image(systemName: "exclamationmark.triangle").foregroundStyle(Palette.yellow)
            Text(conflicts.isEmpty ? "\(operation?.name ?? "Git") in progress" : "Unresolved files · \(conflicts.count)")
                .font(.system(size: 11, weight: .semibold)).lineLimit(1)
            Spacer()
            if let file = conflicts.first {
                Button("Resolve…") { sheet = .resolve(file) }
                    .buttonStyle(StudioButton(kind: .primary)).disabled(workspace.activity != nil)
            } else if workspace.commitMode == .selectedFiles {
                Button("Git Index") {
                    handle(.commit)
                    workspace.setCommitMode(.index)
                }
                .buttonStyle(StudioButton())
                .disabled(workspace.activity != nil)
            }
            if let operation {
                Button("Continue") { workspace.finish(operation, abort: false) }
                    .buttonStyle(StudioButton())
                    .disabled(workspace.activity != nil || !conflicts.isEmpty)
                Button("Abort…") {
                    confirmation = Confirmation(title: "Cancel \(operation.name)?",
                        message: "Git will try to restore the working tree to its state before the operation. Conflict resolutions will be lost.",
                        button: "Cancel Operation", destructive: true) {
                        workspace.finish(operation, abort: true)
                    }
                }
                .buttonStyle(StudioButton())
                .disabled(workspace.activity != nil)
            }
        }
        .padding(.horizontal, 10)
        .frame(height: 38)
        .background(Palette.header)
    }

    private func panel<Content: View>(@ViewBuilder _ content: () -> Content) -> some View {
        content()
            .background(Palette.panel)
            .clipShape(RoundedRectangle(cornerRadius: WorkbenchLayout.radius))
    }

    private func content(width: CGFloat, height: CGFloat) -> some View {
        let comparing = workspace.comparedRef != nil
        let showsSidebar = comparing || projectVisible || workspace.commitToolVisible
        let layout = WorkbenchColumns(width: width, centerMin: 360,
                                      leftMin: comparing ? 162 : (showsSidebar ? 244 : 0),
                                      rightMin: comparing ? 222 : 0,
                                      preferredLeft: comparing ? preferredWidth(.compareBranches, comparisonBranches) : preferredWidth(.sidebar, sidebarWidth),
                                      preferredRight: preferredWidth(.compareFiles, comparisonFiles))
        return HStack(spacing: 0) {
            if showsSidebar {
                panel {
                    Group {
                        if comparing { branchPane }
                        else if let project = workspace.projectFiles, projectVisible {
                            ProjectFilesView(model: project, onEdit: editFile)
                        } else { changesPane }
                    }
                    .frame(width: layout.left, height: height, alignment: .top)
                }
                widthHandle(.left, layout, comparing ? .compareBranches : .sidebar,
                            comparing ? $comparisonBranches : $sidebarWidth)
            }
            panel { patchPane.frame(maxWidth: .infinity).frame(height: height) }
            if let comparedRef = workspace.comparedRef {
                widthHandle(.right, layout, .compareFiles, $comparisonFiles)
                panel { comparisonPane(comparedRef).frame(width: layout.right, height: height, alignment: .top) }
            }
        }
        .frame(width: width, height: height, alignment: .top)
    }

    private func preferredWidth(_ column: Column, _ saved: Double) -> CGFloat {
        if let dragWidth, dragWidth.column == column { return dragWidth.value }
        return CGFloat(saved)
    }

    private func widthHandle(_ edge: WorkbenchDivider.Edge, _ layout: WorkbenchColumns,
                             _ column: Column, _ preferred: Binding<Double>) -> some View {
        let limits = edge == .left ? layout.leftLimits : layout.rightLimits
        let size = edge == .left ? layout.left : layout.right
        return WorkbenchDivider(edge: edge, size: size, limits: limits, label: column.rawValue + " width") { proposed, finished in
            let value = min(max(proposed.rounded(), limits.lowerBound), limits.upperBound)
            if finished {
                if dragWidth != nil || value != size { preferred.wrappedValue = value }
                dragWidth = nil
            } else if value != size {
                dragWidth = (column, value)
            }
        }
        .frame(width: WorkbenchLayout.gutter)
        .frame(maxHeight: .infinity)
        .background {
            if column == .branches || column == .files {
                Palette.stroke.frame(width: 1).allowsHitTesting(false)
            }
        }
    }

    private func logDock(width: CGFloat, height: CGFloat) -> some View {
        let layout = WorkbenchColumns(width: width, centerMin: 300, leftMin: branchesVisible ? 154 : 0,
                                      rightMin: 210, preferredLeft: preferredWidth(.branches, logBranches), preferredRight: preferredWidth(.files, logFiles))
        return HStack(spacing: 0) {
            if branchesVisible {
                branchPane.frame(width: layout.left, height: height)
                widthHandle(.left, layout, .branches, $logBranches)
            }
            HistoryView(entries: workspace.entries, title: workspace.historyTitle,
                        search: $workspace.search, selection: Binding(
                            get: { workspace.selection }, set: { workspace.selectCommit($0) }
                        ),
                        hasMore: workspace.hasMore, isLoading: workspace.isHistoryLoading,
                        loadMore: workspace.loadMore, authorFilter: $workspace.historyAuthor,
                        showDiff: showHistoryDiff, commitActions: logActions,
                        branchesVisible: branchesVisible, toggleBranches: { branchesVisible.toggle() },
                        clearFileFilter: workspace.clearFileHistory, fileFilter: workspace.historyPath,
                        isReplacing: workspace.isHistoryReplacing, loadError: workspace.historyError,
                        pageError: workspace.historyPageError,
                        scopeID: workspace.scope, retryLoad: { workspace.refresh(userInitiated: true) })
                .frame(maxWidth: .infinity)
                .frame(height: height)
            widthHandle(.right, layout, .files, $logFiles)
            inspector.frame(width: layout.right, height: height)
        }
        .background(Palette.panel)
    }

    private var changesPane: some View {
        VStack(spacing: 0) {
            HStack {
                Text(workspace.commitMode == .index ? "Git Index" : "Commit")
                    .font(.system(size: 12, weight: .semibold))
                    .accessibilityAddTraits(.isHeader)
                Spacer()
                Menu {
                    Picker("Commit mode", selection: Binding(
                        get: { workspace.commitMode }, set: workspace.setCommitMode
                    )) {
                        Text("Selected Files").tag(CommitMode.selectedFiles)
                        Text("Git Index").tag(CommitMode.index)
                    }
                } label: {
                    Label("Commit mode", systemImage: "ellipsis")
                        .labelStyle(.iconOnly)
                        .font(.system(size: 13, weight: .medium))
                        .frame(width: 24, height: 24)
                }
                .menuStyle(.borderlessButton)
                .menuIndicator(.hidden)
                .fixedSize()
                .accessibilityLabel("Commit mode")
                .workbenchHint("Commit mode")
                .disabled(workspace.activity != nil)
            }
            .padding(.horizontal, WorkbenchLayout.panelInset)
            .frame(height: WorkbenchLayout.panelHeaderHeight)
            changesAndMessage
        }
        .background(Palette.panel)
    }

    private var changesAndMessage: some View {
        let byIndex = workspace.commitMode == .index
        let first = byIndex ? workspace.staged : workspace.trackedChanges
        let second = byIndex ? workspace.unstaged : workspace.unversionedFiles
        let context = workspace.workingContext
        return VSplitView {
            ScrollViewReader { proxy in
                ScrollView {
                    LazyVStack(spacing: 4) {
                        if !first.isEmpty {
                            workingGroup(byIndex ? .staged : .changes, files: first, context: byIndex ? .staged : context)
                        }
                        if !second.isEmpty {
                            workingGroup(byIndex ? .unstaged : .unversioned, files: second, context: byIndex ? .unstaged : context)
                        }
                    }
                    .padding(WorkbenchLayout.panelInset / 2)
                }
                .focusable()
                .focusEffectDisabled()
                .focused($changesFocused)
                .accessibilityLabel("Working tree files")
                .onChange(of: workingReveal) { _, id in
                    guard let id else { return }
                    proxy.scrollTo(id)
                    workingReveal = nil
                }
                .onMoveCommand { direction in
                    if direction == .up { moveWorkingFile(-1) }
                    if direction == .down { moveWorkingFile(1) }
                }
                .background {
                    CommitFileShortcuts { event in
                        guard changesFocused, sheet == nil, confirmation == nil, workspace.notice == nil else {
                            return false
                        }
                        if event.keyCode == 51 {
                            guard let selected = workspace.focus, selected.context.isWorkingFile,
                                  workspace.canTrashWorkingFile(selected.file) else { return false }
                            if !event.isARepeat { workspace.trashWorkingFile(selected.file) }
                        } else if event.charactersIgnoringModifiers?.lowercased() == "z" {
                            guard workspace.canUndoFileDeletion else { return false }
                            if !event.isARepeat { workspace.undoFileDeletion() }
                        } else {
                            return false
                        }
                        return true
                    }
                }
            }
            .overlay {
                if workspace.hasWorkingStatus && first.isEmpty && second.isEmpty {
                    Text("Working tree clean")
                        .font(.system(size: 12))
                        .foregroundStyle(Palette.muted)
                        .allowsHitTesting(false)
                } else if !workspace.hasWorkingStatus {
                    DeferredVisibility(isPending: true) { showProgress in
                        if showProgress {
                            ProgressView().controlSize(.small)
                                .accessibilityLabel("Loading changes")
                        }
                    }
                }
            }
            .frame(minHeight: 95, idealHeight: 250, maxHeight: .infinity)
            VStack(alignment: .leading, spacing: 6) {
                Toggle("Amend", isOn: Binding(
                    get: { workspace.amend }, set: workspace.updateAmend
                ))
                .font(.system(size: 11))
                .disabled(!workspace.canEnableAmend || (workspace.activity != nil && !workspace.isUpdatingIndex))
                CommitMessageEditor(
                    text: $workspace.commitMessage,
                    focusRequest: commitFocusRequest == handledCommitFocus ? 0 : commitFocusRequest,
                    onFocus: { handledCommitFocus = $0 }
                )
                .frame(minHeight: 42, maxHeight: .infinity)
                HStack(spacing: 5) {
                    Button(workspace.amend ? "Amend" : "Commit") { workspace.commit() }
                        .buttonStyle(StudioButton(kind: .primary, keepsEnabledAppearance: workspace.canCommitWhenIdle))
                        .keyboardShortcut(GitKeymap.createCommit)
                        .workbenchHint(workspace.amend ? "Amend Last Commit" : "Create Commit",
                                       shortcut: GitKeymap.createCommit)
                        .disabled(!workspace.canCommit)
                    Button("Commit and Push…") { workspace.commit(pushAfter: true) }
                        .buttonStyle(StudioButton(keepsEnabledAppearance: workspace.canCommitWhenIdle && workspace.status?.branch != nil))
                        .disabled(!workspace.canCommit || workspace.status?.branch == nil)
                        .workbenchHint("Create a commit and open the push preview", shortcut: GitKeymap.commitAndPush)
                    Spacer(minLength: 0)
                    DeferredVisibility(isPending: workspace.isUpdatingIndex) { showProgress in
                        ZStack {
                            if showProgress {
                                ProgressView().controlSize(.mini)
                                    .accessibilityLabel("Updating index")
                            }
                        }
                        .frame(width: 14, height: 24)
                    }
                }
            }
            .padding(WorkbenchLayout.panelInset)
            .frame(minHeight: 114, idealHeight: 128, maxHeight: 147)
        }
        .background(Palette.panel)
    }

    private func workingGroup(_ group: ChangeGroup, files: [GitFile], context: GitPatchContext) -> some View {
        let expanded = !collapsedGroups.contains(group)
        let title = group.rawValue
        func toggleExpanded() {
            if expanded { collapsedGroups.insert(group) }
            else { collapsedGroups.remove(group) }
        }
        return LazyVStack(spacing: 1) {
            HStack(spacing: 4) {
                Button(action: toggleExpanded) {
                    Image(systemName: expanded ? "chevron.down" : "chevron.right")
                        .font(.system(size: 8, weight: .semibold))
                        .foregroundStyle(Palette.muted)
                        .frame(width: 15, height: 24)
                        .contentShape(Rectangle())
                }
                .buttonStyle(WorkbenchPlainButton())
                .accessibilityLabel(expanded ? "Collapse \(title)" : "Expand \(title)")
                if case .working = context {
                    inclusionGroupCheckbox(files, label: title)
                } else {
                    indexCheckbox(files, indexed: context == .staged, label: title)
                }
                Button(action: toggleExpanded) {
                    HStack(spacing: 4) {
                        Text(title).font(.system(size: 11, weight: .semibold))
                        Text(files.count.formatted())
                            .font(.system(size: 10).monospacedDigit())
                            .foregroundStyle(Palette.muted)
                        Spacer(minLength: 0)
                    }
                    .frame(height: 24)
                    .contentShape(Rectangle())
                }
                .buttonStyle(WorkbenchPlainButton())
                .accessibilityValue(expanded ? "Expanded" : "Collapsed")
            }
            .padding(.trailing, WorkbenchLayout.panelInset / 2)
            .contextMenu {
                if case .working = context {
                    Button("Include All in Commit") { workspace.setIncluded(files, included: true) }
                    Button("Exclude All from Commit") { workspace.setIncluded(files, included: false) }
                } else {
                    Button(context == .staged ? "Unstage All" : "Stage All") {
                        workspace.stage(files.filter { $0.unstaged != .conflicted }, undo: context == .staged)
                    }
                }
                Button("Copy Paths") { workspace.copy(files.map(\.path).joined(separator: "\n")) }
                Divider()
                let candidates = files.filter(\.canRemoveFromDisk)
                Button("Delete Files…", role: .destructive) {
                    let count = candidates.count
                    confirmation = Confirmation(title: "Move \(count) \(count == 1 ? "file" : "files") from \(title) to Trash?",
                        message: "Includes unchecked files. Staged content stays in the index. Use ⌘Z to restore.",
                        button: "Move to Trash", destructive: true) {
                            changesFocused = true
                            workspace.trashGroup(candidates)
                        }
                }.disabled(candidates.isEmpty || workspace.activity != nil)
            }
            if expanded {
                ForEach(files) { file in
                    fileRow(file, context: context, change: group == .staged ? file.staged : (file.unstaged ?? file.staged))
                        .id(FileFocus(file: file, context: context).id)
                }
            }
        }
    }

    private func inclusionGroupCheckbox(_ files: [GitFile], label: String) -> some View {
        let eligible = files.filter { $0.unstaged != .conflicted }
        let count = eligible.count(where: workspace.isIncluded)
        let all = count > 0 && count == eligible.count
        let title = "\(inclusionAction(all)) · \(label)"
        return FileCheckbox(state: all ? .on : (count == 0 ? .off : .mixed),
                            label: title, enabled: !eligible.isEmpty, busy: workspace.activity != nil) {
            workspace.setIncluded(eligible, included: $0)
        }
        .allowsHitTesting(workspace.activity == nil)
    }

    private func inclusionAction(_ included: Bool) -> String {
        included ? "Exclude from Commit" : "Include in Commit"
    }

    private func indexCheckbox(_ files: [GitFile], indexed: Bool, label: String) -> some View {
        let action = indexed ? "Unstage" : "Stage"
        return FileCheckbox(state: indexed ? .on : .off, label: "\(action) · \(label)",
                            enabled: true, busy: workspace.activity != nil) { value in
            if value != indexed && workspace.activity == nil { workspace.stage(files, undo: !value) }
        }
        .allowsHitTesting(workspace.activity == nil)
    }

    private func fileRow(_ file: GitFile, context: GitPatchContext, change: GitChange?) -> some View {
        let indexed: Bool? = switch context {
        case .staged: true
        case .unstaged: false
        default: nil
        }
        let included: Bool? = if case .working = context { workspace.isIncluded(file) } else { nil }
        let selected = workspace.focus?.id == FileFocus(file: file, context: context).id
        let path = file.originalPath.map { "\($0) → \(file.path)" } ?? file.path
        let checkboxIndent: CGFloat = 31
        return HStack(spacing: 1) {
            if let included {
                let title = "\(inclusionAction(included)) · \(file.name)"
                FileCheckbox(state: included ? .on : .off, label: title,
                             enabled: file.unstaged != .conflicted, busy: workspace.activity != nil) {
                    workspace.setIncluded([file], included: $0)
                }
                .allowsHitTesting(workspace.activity == nil)
                .padding(.leading, checkboxIndent)
            } else if let indexed {
                indexCheckbox([file], indexed: indexed, label: file.name)
                    .padding(.leading, checkboxIndent)
            }
            Button {
                workspace.preview(file, context)
                if context.isWorkingFile { changesFocused = true }
            } label: {
                HStack(spacing: 6) {
                    FileTypeIcon(name: file.name).saturation(change == .deleted ? 0 : 1)
                    Text(file.name)
                        .foregroundStyle(change == .deleted ? Palette.muted : Palette.text)
                        .font(.system(size: 12, weight: selected ? .semibold : .regular))
                        .lineLimit(1)
                        .truncationMode(.middle)
                        .layoutPriority(1)
                    if change == .deleted {
                        Image(systemName: "xmark").font(.system(size: 8, weight: .medium))
                            .foregroundStyle(Palette.muted).accessibilityHidden(true)
                    }
                    if !file.directory.isEmpty && file.directory != "." {
                        Text(file.directory)
                            .font(.system(size: 10))
                            .foregroundStyle(Palette.muted)
                            .lineLimit(1)
                            .truncationMode(.middle)
                    }
                    Spacer(minLength: 0)
                }
                .padding(.leading, 4)
                .frame(height: WorkbenchLayout.fileRowHeight)
                .contentShape(Rectangle())
            }
            .buttonStyle(WorkbenchPlainButton())
            .help(change.map { "\($0.label) · \(path)" } ?? path)
            .accessibilityValue(change?.label ?? "")
            .accessibilityAddTraits(selected ? .isSelected : [])
        }
        .workbenchRowBackground(selected: selected)
        .contextMenu {
            if file.unstaged == .conflicted {
                Button("Resolve Conflict…") { sheet = .resolve(file) }.disabled(workspace.activity != nil)
            }
            Button("Show Diff") {
                workspace.preview(file, context)
                diffFocusRequest &+= 1
            }
            Button("Show History") { workspace.showFileHistory(file) }
            if context.isWorkingFile, file.unstaged != .deleted,
               file.staged != .deleted || file.unstaged != nil {
                Button("Edit File…") { editFile(file.path) }
                    .disabled(workspace.activity != nil)
                Button("Delete", systemImage: "trash", role: .destructive) {
                    changesFocused = true
                    workspace.trashWorkingFile(file)
                }
                .disabled(!workspace.canTrashWorkingFile(file))
            }
            if context.isWorkingFile, context != .staged, allowsRollback(file) {
                Button("Rollback…") { confirmRollback(file) }.disabled(workspace.activity != nil)
            }
            if let included {
                Button(inclusionAction(included)) { workspace.setIncluded([file], included: !included) }
                    .disabled(file.unstaged == .conflicted || workspace.activity != nil)
            } else if let indexed {
                Button(indexed ? "Unstage" : "Stage") {
                    workspace.stage([file], undo: indexed)
                }
                .disabled(workspace.activity != nil)
            }
            Button("Copy Path") { workspace.copy(file.path) }
            Button("Show in Finder") {
                if let root = workspace.git?.root {
                    NSWorkspace.shared.activateFileViewerSelecting([root.appendingPathComponent(file.path)])
                }
            }
        }
    }

    private func editFile(_ path: String) {
        guard workspace.activity == nil, let root = workspace.git?.root else { return }
        sheet = .editFile(root, path)
    }

    private var patchPane: some View {
        VStack(spacing: 0) {
            if projectVisible, let project = workspace.projectFiles, let path = project.previewPath {
                if ImagePair.supports(path) {
                    ProjectPicture(root: project.root, path: path).id(path + String(describing: project.previewRevision))
                } else {
                    ProjectFilePreview(model: project, path: path, revision: project.previewRevision)
                }
            } else if let focus = workspace.focus {
                let labels = workspace.patchLabels
                DiffView(focus: focus, source: workspace.diffSource, oldLabel: labels.0, newLabel: labels.1,
                         fileNavigation: fileNavigation(for: focus), error: workspace.patchError,
                         focusRequest: diffFocusRequest == handledDiffFocus ? 0 : diffFocusRequest,
                         onFocus: { handledDiffFocus = $0 })
            } else if workspace.mode == .changes && workspace.hasWorkingStatus && workspace.status?.files.isEmpty == true {
                Button("Open Git Log") { handle(.log) }
                    .buttonStyle(StudioButton())
                    .workbenchHint("Open Git Log", shortcut: GitKeymap.log)
                    .frame(maxWidth: .infinity, maxHeight: .infinity)
            } else if workspace.isDetailLoading || !workspace.hasWorkingStatus {
                Color.clear.accessibilityHidden(true)
            } else {
                Text("Select a file")
                    .font(.system(size: 12))
                    .foregroundStyle(Palette.muted)
                    .frame(maxWidth: .infinity, maxHeight: .infinity)
            }
        }
        .frame(maxWidth: .infinity, maxHeight: .infinity)
        .background(Palette.base)
    }

    private var inspector: some View {
        let detail = workspace.detail
        let locked = workspace.isDetailLoading || workspace.isHistoryReplacing
        return VSplitView {
            VStack(spacing: 0) {
                paneHeading("Changed Files")
                    .overlay(alignment: .trailing) {
                        DeferredVisibility(isPending: workspace.isDetailLoading) { showProgress in
                            if showProgress {
                                ProgressView().controlSize(.mini)
                                    .accessibilityLabel("Loading commit")
                            }
                        }
                        .padding(.trailing, WorkbenchLayout.panelInset)
                    }
                StudioRule()
                ScrollView {
                    if let detail {
                        LazyVStack(spacing: 1) {
                            ForEach(detail.files) { file in
                                fileRow(file, context: .commit(detail.commit.hash), change: file.staged ?? file.unstaged)
                            }
                        }
                        .padding(WorkbenchLayout.panelInset / 2)
                    }
                }
                .allowsHitTesting(!locked)
                .accessibilityHidden(locked)
                .overlay {
                    if !locked {
                        if let error = workspace.detailError {
                            ScrollView {
                                Text(error)
                                    .font(.system(size: 11)).foregroundStyle(Palette.muted)
                                    .padding(WorkbenchLayout.panelInset)
                                    .frame(maxWidth: .infinity, alignment: .leading)
                            }
                        } else if detail?.files.isEmpty == true {
                            Text("No changed files").font(.system(size: 11)).foregroundStyle(Palette.muted)
                        } else if detail == nil && workspace.selection == nil && !workspace.entries.isEmpty {
                            Text("Select a commit").font(.system(size: 11)).foregroundStyle(Palette.muted)
                        }
                    }
                }
            }
            .frame(minHeight: 65, idealHeight: 139)
            ScrollView {
                if let detail {
                    commitMetadata(detail)
                }
            }
            .frame(minHeight: 72, idealHeight: 119)
            .allowsHitTesting(!locked)
            .accessibilityHidden(locked)
        }
        .background(Palette.panel)
    }

    private func commitMetadata(_ detail: GitCommitDetail) -> some View {
        VStack(alignment: .leading, spacing: 6) {
            Text(detail.commit.subject).font(.system(size: 12, weight: .semibold))
            if let body = detail.message.split(separator: "\n", maxSplits: 1).dropFirst().first {
                Text(body.trimmingCharacters(in: .whitespacesAndNewlines))
                    .font(.system(size: 11)).foregroundStyle(Palette.muted)
            }
            HStack(spacing: 6) {
                Text(detail.commit.author).font(.system(size: 11))
                Text(detail.commit.date.formatted(date: .abbreviated, time: .omitted))
                    .font(.system(size: 10)).lineLimit(1)
                    .help(detail.commit.date.formatted(date: .long, time: .shortened))
                Spacer(minLength: 1)
                Button(detail.commit.shortHash) { workspace.copy(detail.commit.hash) }
                    .font(.system(size: 10, weight: .medium, design: .monospaced))
                    .buttonStyle(WorkbenchPlainButton())
                    .foregroundStyle(Palette.accent)
                    .workbenchHint("Copy SHA")
                    .accessibilityLabel("Copy SHA \(detail.commit.shortHash)")
            }
            .foregroundStyle(Palette.muted)
            if !detail.email.isEmpty {
                Text(detail.email)
                    .font(.system(size: 11))
                    .foregroundStyle(Palette.muted)
                    .fixedSize(horizontal: false, vertical: true)
                    .contextMenu {
                        Button("Copy Email") { workspace.copy(detail.email) }
                    }
            }
        }
        .textSelection(.enabled)
        .padding(WorkbenchLayout.panelInset)
        .frame(maxWidth: .infinity, alignment: .leading)
    }

    private func comparisonPane(_ ref: GitRef) -> some View {
        VStack(alignment: .leading, spacing: 0) {
            HStack {
                Text("Branch Comparison")
                    .font(.system(size: 12, weight: .semibold))
                Spacer()
                Button { workspace.closeComparison() } label: { Image(systemName: "xmark") }
                    .buttonStyle(StudioButton(kind: .quiet))
                    .accessibilityLabel("Close Comparison")
                    .workbenchHint("Close Comparison")
            }.padding(.horizontal, 12).frame(height: 42)
            StudioRule()
            VStack(alignment: .leading, spacing: 8) {
                HStack(spacing: 5) {
                    Text(workspace.branch).truncationMode(.middle)
                    Image(systemName: "arrow.right").accessibilityHidden(true)
                    Text(ref.name).truncationMode(.middle)
                }
                .font(.system(size: 11, weight: .medium, design: .monospaced))
                .lineLimit(1)
                .foregroundStyle(Palette.accent)
                .help("\(workspace.branch) → \(ref.name)")
                .accessibilityLabel("\(workspace.branch) → \(ref.name)")
                if !workspace.comparedFiles.isEmpty {
                    Text("Files · \(workspace.comparedFiles.count)")
                        .font(.system(size: 11, weight: .semibold))
                }
            }.padding(12)
            if let error = workspace.detailError {
                EmptyPanel(icon: "exclamationmark.circle", title: "Comparison unavailable", subtitle: error)
            } else if workspace.comparedFiles.isEmpty {
                if workspace.activity != nil {
                    loadingBody("Comparing branches")
                } else {
                    EmptyPanel(icon: "equal", title: "No differences")
                }
            } else {
                ScrollView {
                    LazyVStack(spacing: 2) {
                        ForEach(workspace.comparedFiles) { file in
                            fileRow(file, context: .comparison(ref.fullName), change: file.staged ?? file.unstaged)
                        }
                    }.padding(.horizontal, 7)
                }
            }
        }
        .frame(maxHeight: .infinity, alignment: .topLeading)
        .background(Palette.panel)
    }

    private func paneHeading(_ title: String) -> some View {
        Text(title)
            .font(.system(size: 12, weight: .semibold))
            .frame(maxWidth: .infinity, alignment: .leading)
            .padding(.horizontal, WorkbenchLayout.panelInset)
            .frame(height: WorkbenchLayout.panelHeaderHeight)
    }

    private func loadingBody(_ label: String) -> some View {
        DeferredVisibility(isPending: true) { showProgress in
            if showProgress {
                ProgressView().controlSize(.small).accessibilityLabel(label)
            }
        }
        .frame(maxWidth: .infinity, maxHeight: .infinity)
    }

    private var canPush: Bool {
        canPushWhenIdle && workspace.activity == nil && !preparingPush
    }

    private var canPushWhenIdle: Bool {
        workspace.status?.branch != nil && workspace.status?.isUnborn == false && workspace.operation == nil
    }

    private var canUpdate: Bool {
        canUpdateWhenIdle && workspace.activity == nil
    }

    private var canUpdateWhenIdle: Bool {
        workspace.canUpdateFromUpstream
    }

    private var canCreateBranch: Bool {
        workspace.activity == nil && workspace.operation == nil && workspace.status?.isUnborn == false
    }

    private var availableActions: [GitAction] {
        let current = workspace.focus
        let mutable = workspace.activity == nil
        let ready = mutable && workspace.status?.isUnborn == false && workspace.operation == nil
        let byIndex = workspace.commitMode == .index
        return [
            GitAction(title: "Commit", detail: "Focus Commit Message", icon: "square.and.pencil",
                      shortcut: GitKeymap.commit) { handle(.commit) },
            GitAction(title: "Commit and Push…", detail: "Commit and Push", icon: "arrow.up",
                      shortcut: GitKeymap.commitAndPush, enabled: mutable) { handle(.commitAndPush) },
            GitAction(title: "Push…", detail: "Push Commits", icon: "arrow.up",
                      shortcut: GitKeymap.push, enabled: canPush) { preparePush() },
            GitAction(title: "Fetch", detail: "Fetch remote refs", icon: "tray.and.arrow.down",
                      enabled: mutable) { workspace.fetch() },
            GitAction(title: "Update Project", detail: "Apply fetched commits to the current branch", icon: "arrow.down.to.line",
                      shortcut: GitKeymap.update, enabled: canUpdate) { handle(.update) },
            GitAction(title: "Refresh File Status", detail: "Refresh Changed Files", icon: "arrow.clockwise",
                      shortcut: KeyboardShortcut("r"), enabled: mutable) { workspace.refresh(userInitiated: true) },
            GitAction(title: "Branches", detail: "Branches, tags, and checkout, compare, merge, and rebase actions", icon: "arrow.triangle.branch") {
                sheet = .branches
            },
            GitAction(title: "New Branch…", detail: "Create Branch from HEAD", icon: "plus", enabled: ready) { sheet = .branch(nil) },
            GitAction(title: "Git Log", detail: "Toggle Git Log", icon: "clock.arrow.circlepath",
                      shortcut: GitKeymap.log) { handle(.log) },
            GitAction(title: "Terminal", detail: "Toggle the project terminal", icon: "terminal",
                      shortcut: GitKeymap.terminal) { handle(.terminal) },
            GitAction(title: "Project", detail: "Toggle the project file tree", icon: "folder",
                      shortcut: GitKeymap.projectFiles) { handle(.projectFiles) },
            GitAction(title: "Show History", detail: "History of the selected file", icon: "clock",
                      enabled: current != nil) { if let current { workspace.showFileHistory(current.file) } },
            GitAction(title: "Show Diff", detail: "Focus the selected file's diff", icon: "rectangle.split.2x1",
                      shortcut: GitKeymap.showDiff, enabled: current != nil) { handle(.diff) },
            GitAction(title: byIndex ? "Stage" : "Toggle Inclusion in Commit",
                      detail: byIndex ? "Stage the selected file" : "Toggle the selected file",
                      icon: "checkmark.square", shortcut: GitKeymap.stage,
                      enabled: mutable && current.map {
                          $0.context.isWorkingFile && $0.context != .staged && $0.file.unstaged != .conflicted
                      } == true) { handle(.stage) },
            GitAction(title: "Rollback…", detail: "Roll back unstaged file changes", icon: "arrow.uturn.backward",
                      shortcut: GitKeymap.rollback,
                      enabled: mutable && current.map {
                          $0.context.isWorkingFile && $0.context != .staged && allowsRollback($0.file)
                      } == true) {
                handle(.rollback)
            },
            GitAction(title: "Keyboard Shortcuts", detail: "Keyboard Shortcuts", icon: "keyboard") { sheet = .keymap },
        ]
    }

    private func branchActions(_ ref: GitRef) -> [GitAction] {
        let able = workspace.activity == nil && workspace.operation == nil
        let target = workspace.status?.branch
        let canIntegrate = able && !ref.isCurrent && target != nil && workspace.status?.isUnborn == false
        var actions = [GitAction(title: "Show in Log", detail: "Filter History by Branch",
                                 icon: "clock.arrow.circlepath") { workspace.browse(ref) }]
        if ref.kind != .tag, !ref.isCurrent {
            actions.append(GitAction(title: "Checkout", detail: "Switch the working tree", icon: "arrow.turn.up.right",
                                     enabled: able) { workspace.checkout(ref) })
        }
        actions.append(GitAction(title: "New Branch from Selected…", detail: "Create Branch from “\(ref.name)”", icon: "plus",
                                 enabled: able) { sheet = .branch(ref) })
        if !ref.isCurrent {
            actions.append(GitAction(title: "Compare with Current", detail: "Compare snapshots of the two branches",
                                     icon: "arrow.left.and.right",
                                     enabled: workspace.activity == nil && workspace.status?.isUnborn == false) {
                workspace.compare(ref)
            })
        }
        if let target, !ref.isCurrent {
            actions.append(GitAction(title: "Merge into Current…", detail: "Merge “\(ref.name)” into “\(target)”",
                                     icon: "point.3.connected.trianglepath.dotted", enabled: canIntegrate) {
                confirmIntegration(ref, operation: .merge, target: target)
            })
            actions.append(GitAction(title: "Rebase Current onto Selected…", detail: "Rebase “\(target)” onto “\(ref.name)”",
                                     icon: "arrow.turn.up.right", enabled: canIntegrate) {
                confirmIntegration(ref, operation: .rebase, target: target)
            })
        }
        if ref.kind == .local {
            actions.append(GitAction(title: "Rename…", detail: "Rename Local Branch", icon: "pencil",
                                     enabled: able) { sheet = .rename(ref) })
            if !ref.isCurrent {
                actions.append(GitAction(title: "Delete…", detail: "Delete Merged Local Branch", icon: "trash",
                                         enabled: able) {
                    confirmation = Confirmation(title: "Delete branch “\(ref.name)”?",
                        message: "Git will check that the branch has been merged.", button: "Delete Branch", destructive: true) {
                        workspace.deleteBranch(ref)
                    }
                })
            }
        }
        let favorite = workspace.favoriteRefs.contains(ref.id)
        actions.append(GitAction(title: favorite ? "Remove from Favorites" : "Add to Favorites",
                                 detail: "Favorite branches in Git Log", icon: favorite ? "star.slash" : "star") {
            workspace.toggleFavorite(ref)
        })
        actions.append(GitAction(title: "Copy SHA", detail: "Copy Branch Tip Hash",
                                 icon: "document.on.document") { workspace.copy(ref.hash) })
        return actions
    }

    private func confirmIntegration(_ ref: GitRef, operation: GitOperation, target: String) {
        let title = operation == .merge ? "Merge “\(ref.name)” into “\(target)”?" :
            "Rebase “\(target)” onto “\(ref.name)”?"
        let message = operation == .merge ? "Git will create a merge commit if the branches diverged." :
            "Rebase changes the hashes of the local commits it reapplies."
        confirmation = Confirmation(title: title, message: message, button: operation.name) {
            workspace.integrate(ref, using: operation, into: target)
        }
    }

    private func logActions(_ entry: HistoryEntry) -> [HistoryAction] {
        guard let branch = workspace.status?.branch, workspace.operation == nil,
              workspace.activity == nil else { return [] }
        var actions: [HistoryAction] = []
        if !entry.isMerge {
            actions += [
                HistoryAction(title: "Cherry-pick…", systemImage: "plus.circle") {
                    confirmation = Confirmation(title: "Cherry-pick the commit onto “\(branch)”?",
                        message: entry.subject, button: "Cherry-pick") {
                        workspace.applyCommit(entry.id, operation: .cherryPick, into: branch)
                    }
                },
                HistoryAction(title: "Revert Commit…", systemImage: "arrow.uturn.backward") {
                    confirmation = Confirmation(title: "Revert this commit on “\(branch)”?",
                        message: "Git will create a new commit that reverses these changes.\n\(entry.subject)", button: "Revert Commit") {
                        workspace.applyCommit(entry.id, operation: .revert, into: branch)
                    }
                },
            ]
        }
        if let head = workspace.status?.head, head != entry.id {
            actions.append(HistoryAction(title: "Reset Current Branch to Here…", systemImage: "arrow.counterclockwise") {
                sheet = .reset(entry, branch: branch, head: head)
            })
        }
        return actions
    }

    private func handle(_ command: RepositoryCommand) {
        switch command {
        case .commit:
            handledDiffFocus = diffFocusRequest
            workspace.projectFiles?.visible = false
            if workspace.comparedRef != nil {
                workspace.activate(.changes)
            }
            workspace.commitToolVisible = true
            commitFocusRequest &+= 1
        case .commitTool:
            if projectVisible {
                workspace.projectFiles?.visible = false
                workspace.commitToolVisible = true
            } else if workspace.comparedRef != nil {
                workspace.activate(.changes)
                workspace.commitToolVisible = true
            } else {
                workspace.commitToolVisible.toggle()
            }
        case .commitAndPush:
            if workspace.canCommit, workspace.status?.branch != nil { workspace.commit(pushAfter: true) }
            else { handle(.commit) }
        case .amend:
            if workspace.canEnableAmend {
                workspace.updateAmend(!workspace.amend)
                handle(.commit)
            }
        case .log:
            workspace.toggleHistoryTool()
        case .terminal:
            workspace.toggleTerminalTool()
        case .projectFiles:
            if projectVisible {
                workspace.projectFiles?.visible = false
            } else if let root = workspace.git?.root {
                if workspace.comparedRef != nil {
                    workspace.activate(.changes)
                }
                if workspace.projectFiles == nil { workspace.projectFiles = ProjectFilesModel(root: root) }
                workspace.projectFiles?.visible = true
            }
        case .push:
            if canPush { preparePush() }
        case .update:
            if canUpdate { workspace.updateFromUpstream() }
        case .diff:
            handledCommitFocus = commitFocusRequest
            if projectVisible, let path = workspace.projectFiles?.previewPath,
               !workspace.previewWorkingFile(at: path) { return }
            if workspace.focus == nil && workspace.mode == .changes { workspace.selectInitialChange() }
            if workspace.focus != nil { diffFocusRequest &+= 1 }
        case .stage:
            if let selected = workspace.focus {
                if case .working = selected.context {
                    workspace.setIncluded([selected.file], included: !workspace.isIncluded(selected.file))
                } else if selected.context == .unstaged {
                    workspace.stage([selected.file])
                }
            }
        case .rollback:
            if let selected = workspace.focus, selected.context.isWorkingFile, selected.context != .staged,
               workspace.activity == nil, allowsRollback(selected.file) { confirmRollback(selected.file) }
        case .vcsActions:
            sheet = .actions(false)
        case .findAction:
            sheet = .actions(true)
        case .branches:
            sheet = .branches
        case .keymap:
            sheet = .keymap
        }
    }

    private func showHistoryDiff(_ entry: HistoryEntry) {
        workspace.selectCommit(entry.id, revealDiff: true)
        diffFocusRequest &+= 1
    }

    private func chooseAction(_ action: GitAction) {
        guard action.enabled else { return }
        afterSheet(action.run)
    }

    private func afterSheet(_ action: @escaping () -> Void) {
        queuedAction = action
        sheet = nil
    }

    private func runQueuedAction() {
        let action = queuedAction
        queuedAction = nil
        action?()
    }

    private func allowsRollback(_ file: GitFile) -> Bool {
        guard let change = file.unstaged else { return false }
        return change != .untracked && change != .conflicted
    }

    private func confirmRollback(_ file: GitFile) {
        confirmation = Confirmation(title: "Roll back changes to “\(file.name)”?",
            message: "The working copy of the file will be replaced by the staged version.",
            button: "Rollback", destructive: true) {
            workspace.rollback(file)
        }
    }

    private func revealWorkingFile(_ target: FileFocus) {
        let group: ChangeGroup
        switch target.context {
        case .working:
            group = target.file.staged == nil && target.file.unstaged == .untracked ? .unversioned : .changes
        case .staged: group = .staged
        case .unstaged: group = .unstaged
        default: return
        }
        collapsedGroups.remove(group)
        workingReveal = target.id
    }

    private func moveWorkingFile(_ offset: Int) {
        let list = workspace.workingFiles
        guard !list.isEmpty else { return }
        let current = list.firstIndex { $0.id == workspace.focus?.id } ?? (offset > 0 ? -1 : list.count)
        let target = list[max(0, min(current + offset, list.count - 1))]
        guard target.id != workspace.focus?.id else { return }
        workspace.preview(target.file, target.context)
        revealWorkingFile(target)
    }

    private func fileNavigation(for focus: FileFocus) -> DiffFileNavigation? {
        let files: [FileFocus]
        switch focus.context {
        case .working, .staged, .unstaged:
            files = workspace.workingFiles
        case .commit(let hash):
            guard let detail = workspace.detail, detail.commit.hash == hash else { return nil }
            files = detail.files.map { FileFocus(file: $0, context: focus.context) }
        case .comparison(let ref):
            guard workspace.comparedRef?.fullName == ref else { return nil }
            files = workspace.comparedFiles.map { FileFocus(file: $0, context: focus.context) }
        }
        guard let index = files.firstIndex(where: { $0.id == focus.id }), files.count > 1 else { return nil }
        func select(_ index: Int) {
            guard files.indices.contains(index) else { return }
            let next = files[index]
            workspace.preview(next.file, next.context)
            if !projectVisible && workspace.commitToolVisible { revealWorkingFile(next) }
        }
        return DiffFileNavigation(index: index, count: files.count,
                                  previous: { select(index - 1) }, next: { select(index + 1) })
    }

    private func preparePush() {
        guard let git = workspace.git, let status = workspace.status, let branch = status.branch,
              workspace.activity == nil, let head = status.head, !preparingPush else { return }
        preparingPush = true
        syncTask = Task {
            defer { preparingPush = false }
            do {
                let remotes = status.upstream == nil ? try await git.remotes() : []
                try Task.checkCancellation()
                let remote = remotes.contains("origin") ? "origin" : remotes.first
                var initial: Result<GitPushPreview, Error>?
                if status.upstream != nil || remote != nil {
                    do {
                        initial = .success(try await git.pushPreview(branch: branch, head: head,
                                                                    upstream: status.upstream, remote: remote))
                    } catch { initial = .failure(error) }
                }
                try Task.checkCancellation()
                guard workspace.git?.root == git.root, workspace.status?.head == head,
                      workspace.status?.branch == branch, workspace.status?.upstream == status.upstream,
                      workspace.activity == nil, sheet == nil else { return }
                let destination = PushDestination(branch: branch, upstream: status.upstream, head: head, initial: initial)
                sheet = .push(destination, remotes)
            } catch is CancellationError {
            } catch {
                workspace.report("Couldn't read remotes", error)
            }
        }
    }
}

private struct CommitFileShortcuts: NSViewRepresentable {
    let handle: (NSEvent) -> Bool

    func makeNSView(context: Context) -> ShortcutView { ShortcutView() }

    func updateNSView(_ view: ShortcutView, context: Context) {
        view.handle = handle
    }

    static func dismantleNSView(_ view: ShortcutView, coordinator: Void) {
        view.stopMonitoring()
    }

    final class ShortcutView: NSView {
        var handle: ((NSEvent) -> Bool)?
        private var monitor: Any?

        override func viewDidMoveToWindow() {
            super.viewDidMoveToWindow()
            stopMonitoring()
            guard window != nil else { return }
            monitor = NSEvent.addLocalMonitorForEvents(matching: .keyDown) { [weak self] event in
                guard let self, let window = self.window, window.isKeyWindow,
                      (event.window ?? NSApp.keyWindow) === window, !self.isHiddenOrHasHiddenAncestor,
                      event.modifierFlags.intersection([.command, .option, .control, .shift]) == .command,
                      (window.firstResponder as? NSTextView)?.isEditable != true else { return event }
                return self.handle?(event) == true ? nil : event
            }
        }

        func stopMonitoring() {
            if let monitor { NSEvent.removeMonitor(monitor) }
            monitor = nil
        }
    }
}

private struct FileCheckbox: View {
    let state: NSControl.StateValue
    let label: String
    let enabled: Bool
    let busy: Bool
    let onToggle: (Bool) -> Void

    var body: some View {
        NativeFileCheckbox(state: state, label: label, enabled: enabled, busy: busy, onToggle: onToggle)
            .frame(width: 22, height: 24)
    }
}

private struct NativeFileCheckbox: NSViewRepresentable {
    let state: NSControl.StateValue
    let label: String
    let enabled: Bool
    let busy: Bool
    let onToggle: (Bool) -> Void

    func makeCoordinator() -> Coordinator { Coordinator() }

    func makeNSView(context: Context) -> NSButton {
        let button = NSButton(checkboxWithTitle: "", target: context.coordinator, action: #selector(Coordinator.toggle(_:)))
        button.controlSize = .mini
        button.allowsMixedState = true
        return button
    }

    func updateNSView(_ button: NSButton, context: Context) {
        context.coordinator.state = state
        context.coordinator.onToggle = busy ? nil : onToggle
        if button.state != state { button.state = state }
        if button.isEnabled != enabled { button.isEnabled = enabled }
        button.setAccessibilityLabel(label)
    }

    @MainActor
    final class Coordinator: NSObject {
        var state: NSControl.StateValue = .off
        var onToggle: ((Bool) -> Void)?

        @objc func toggle(_ sender: NSButton) {
            guard let onToggle else { sender.state = state; return }
            let included = state != .on
            state = included ? .on : .off
            sender.state = state
            onToggle(included)
        }
    }
}

private struct RefGroup<Content: View>: View {
    let title: String
    @State var expanded: Bool
    var indent: CGFloat = 5
    var folder = false
    @ViewBuilder var content: Content

    var body: some View {
        LazyVStack(alignment: .leading, spacing: 2) {
            Button { expanded.toggle() } label: {
                HStack(spacing: 6) {
                    Image(systemName: expanded ? "chevron.down" : "chevron.right")
                        .font(.system(size: 8, weight: .semibold))
                        .frame(width: 15)
                    if folder {
                        Image(systemName: "folder").font(.system(size: 10))
                    }
                    Text(title).font(.system(size: 11, weight: .semibold))
                    Spacer()
                }
                .foregroundStyle(Palette.muted)
                .padding(.leading, indent)
                .frame(height: 24)
                .contentShape(Rectangle())
            }
            .buttonStyle(WorkbenchPlainButton())
            .accessibilityValue(expanded ? "Expanded" : "Collapsed")
            if expanded { content }
        }
    }
}

private extension GitChange {
    var label: String {
        switch self {
        case .modified: "Modified"
        case .added: "Added"
        case .deleted: "Deleted"
        case .renamed: "Renamed"
        case .copied: "Copied"
        case .typeChanged: "File type changed"
        case .untracked: "New file"
        case .conflicted: "Conflict"
        }
    }
}
