import Foundation

enum DemoRepository {
    static func prepare() async throws -> URL {
        try await Task.detached(priority: .utility) {
            let files = FileManager.default
            let support = try files.url(for: .applicationSupportDirectory, in: .userDomainMask,
                                        appropriateFor: nil, create: true)
            let directory = support.appendingPathComponent("Branchline/Demo", isDirectory: true)
            let finalRepo = directory.appendingPathComponent("Northstar", isDirectory: true)
            if files.fileExists(atPath: finalRepo.appendingPathComponent(".git").path) { return finalRepo }
            let preparation = directory.deletingLastPathComponent()
                .appendingPathComponent("intro-" + UUID().uuidString, isDirectory: true)
            let repo = preparation.appendingPathComponent("Northstar", isDirectory: true)
            let remote = preparation.appendingPathComponent("origin.git", isDirectory: true)
            try files.createDirectory(at: repo, withIntermediateDirectories: true)
            defer { try? files.removeItem(at: preparation) }
            let executable = ["/opt/homebrew/bin/git", "/usr/local/bin/git", "/usr/bin/git"]
                .first(where: files.isExecutableFile(atPath:)) ?? "/usr/bin/git"

            func run(_ args: [String], day: Int? = nil, author: String = "Anna Reed") throws {
                let process = Process()
                process.executableURL = URL(fileURLWithPath: executable)
                process.currentDirectoryURL = repo
                process.arguments = ["-c", "core.hooksPath=/dev/null", "-c", "commit.gpgsign=false",
                                     "-c", "core.fsmonitor=false", "-c", "init.templateDir="] + args
                var environment = ProcessInfo.processInfo.environment.filter { !$0.key.hasPrefix("GIT_") }
                environment["GIT_CONFIG_GLOBAL"] = "/dev/null"
                environment["GIT_CONFIG_SYSTEM"] = "/dev/null"
                environment["GIT_TERMINAL_PROMPT"] = "0"
                if let day {
                    let date = Date().addingTimeInterval(Double(day) * 86_400)
                    let epoch = Int(date.timeIntervalSince1970)
                    environment["GIT_AUTHOR_DATE"] = "\(epoch) +0000"
                    environment["GIT_COMMITTER_DATE"] = "\(epoch) +0000"
                    environment["GIT_AUTHOR_NAME"] = author
                }
                process.environment = environment
                process.standardInput = FileHandle.nullDevice
                process.standardOutput = FileHandle.nullDevice
                process.standardError = FileHandle.nullDevice
                try process.run()
                process.waitUntilExit()
                guard process.terminationStatus == 0 else {
                    throw CocoaError(.fileWriteUnknown, userInfo: [NSLocalizedDescriptionKey:
                        "Git command '\(args.first ?? "")' exited with code \(process.terminationStatus)."])
                }
            }

            func write(_ path: String, _ content: String) throws {
                let url = repo.appendingPathComponent(path)
                try files.createDirectory(at: url.deletingLastPathComponent(), withIntermediateDirectories: true)
                try content.write(to: url, atomically: true, encoding: .utf8)
            }
            func commit(_ message: String, _ day: Int, _ author: String = "Anna Reed") throws {
                try run(["add", "-A"])
                try run(["commit", "-m", message], day: day, author: author)
            }

            try run(["init", "-b", "main", "--quiet"])
            try run(["config", "user.name", "Anna Reed"])
            try run(["config", "user.email", "anna@example.invalid"])
            try run(["config", "commit.gpgsign", "false"])
            try run(["config", "core.hooksPath", "/dev/null"])
            try write("README.md", "# Northstar\n\nA sample project for Branchline.\n")
            try write(".gitignore", "node_modules/\n.DS_Store\n")
            try commit("Start the Northstar project", -25)
            try write("src/ui/theme.css", ":root {\n  --space: 8px;\n  --surface: #14191f;\n  --accent: #80e4bb;\n}\n")
            try commit("Define UI tokens", -22, "Ivan Cole")
            try write("src/core/cache.ts", "export const cache = new Map<string, string>();\n")
            try commit("Cache requests", -20, "Ivan Cole")
            try write("docs/architecture.md", "# Architecture\n\nData is loaded on demand.\n")
            try commit("Document the data flow", -17)
            try run(["tag", "v0.1.0"])
            try run(["switch", "-c", "develop"])
            try write("src/ui/Dashboard.tsx", oldDashboard)
            try commit("Add the project dashboard", -15)
            try run(["switch", "-c", "feature/keyboard"])
            try write("src/ui/shortcuts.ts", "export const shortcuts = { search: '⌘K', close: 'Escape' };\n")
            try commit("Add keyboard shortcuts", -13, "Ivan Cole")
            try write("docs/shortcuts.md", "# Keyboard shortcuts\n\nUse ⌘K to search and Escape to close.\n")
            try commit("Document keyboard shortcuts", -11, "Ivan Cole")
            try run(["switch", "develop"])
            try write("src/core/preferences.ts", "export const preferences = { compact: true };\n")
            try commit("Remember view preferences", -12)
            try run(["merge", "--no-ff", "feature/keyboard", "-m", "Merge keyboard navigation changes"], day: -10)
            try write("src/api/client.ts", "export const requestTimeout = 8000;\n")
            try commit("Set a request timeout", -8, "Ivan Cole")
            try write("docs/setup.md", "# Setup\n\nStart the local server.\n")
            try commit("Update the setup instructions", -6)
            try run(["init", "--bare", "--quiet", remote.path])
            try run(["remote", "add", "origin", remote.path])
            try run(["push", "--quiet", "-u", "origin", "main", "develop", "feature/keyboard"])
            try write("src/core/cache.ts", "export const cache = new Map<string, string>();\nexport const clearCache = () => cache.clear();\n")
            try commit("Add a cache reset", -4, "Ivan Cole")
            try write("README.md", "# Northstar\n\nA sample project for Branchline.\n\n## Navigation\n\nOpen the project overview from the sidebar.\n")
            try commit("Document navigation in the README", -2)
            try run(["branch", "release/0.2"])
            try write("src/ui/theme.css", ":root {\n  --space: 8px;\n  --surface: #14191f;\n  --accent: #80e4bb;\n  --focus: #98bff2;\n}\n")
            try run(["add", "src/ui/theme.css"])
            try write("src/ui/Dashboard.tsx", newDashboard)
            try write("docs/setup.md", "# Setup\n\nInstall dependencies and start the local server.\n")
            try write("src/core/retry.ts", "export const maxAttempts = 3;\nexport const retryDelay = 250;\n")
            try run(["remote", "set-url", "origin", directory.appendingPathComponent("origin.git").path])
            do { try files.moveItem(at: preparation, to: directory) }
            catch {
                // Another window may have finished preparing the demo first.
                guard files.fileExists(atPath: finalRepo.appendingPathComponent(".git").path) else { throw error }
            }
            return finalRepo
        }.value
    }

    private static let oldDashboard = """
    import { useMemo } from 'react';
    import { SummaryCard } from './SummaryCard';

    type Props = {
      projects: Project[];
      selected: string | null;
    };

    export function Dashboard({ projects, selected }: Props) {
      const active = useMemo(
        () => projects.find(project => project.id === selected),
        [projects, selected]
      );

      return (
        <main className="dashboard">
          <header>
            <h1>Projects</h1>
            <p>{projects.length} active projects</p>
          </header>
          <SummaryCard project={active} />
        </main>
      );
    }

    export const dashboardRoute = '/dashboard';

    """

    private static let newDashboard = """
    import { useMemo } from 'react';
    import { SummaryCard } from './SummaryCard';
    import { EmptyProjects } from './EmptyProjects';

    type Props = {
      projects: Project[];
      selected: string | null;
    };

    export function Dashboard({ projects, selected }: Props) {
      const active = useMemo(
        () => projects.find(project => project.id === selected),
        [projects, selected]
      );

      if (projects.length === 0) {
        return <EmptyProjects />;
      }

      return (
        <main className="dashboard">
          <header className="dashboard__header">
            <h1>Project overview</h1>
            <p>{projects.length} active projects</p>
          </header>
          {active && <SummaryCard project={active} />}
        </main>
      );
    }

    export const dashboardRoute = '/dashboard';

    """
}
