import AppKit
import CryptoKit
import Foundation
import Observation

struct ReleaseUpdate: Sendable {
    let version: String
    let archive: URL
    let sha256: String
    var size: Int64? = nil
}

enum ReleaseFeed {
    private static let repository = "vladboyarinov1/branchline"
    private static let allowedHosts: Set<String> = [
        "api.github.com", "github.com", "release-assets.githubusercontent.com", "objects.githubusercontent.com"
    ]
    private static let limit = 200 * 1024 * 1024

    private struct Release: Decodable {
        struct Asset: Decodable { let name: String; let digest: String?; let size: Int64? }
        let tag_name: String
        let assets: [Asset]
    }

    private struct Manifest: Decodable {
        struct Asset: Decodable { let name: String; let sha256: String }
        let version: String
        let assets: [String: Asset]
    }

    private class Redirects: NSObject, URLSessionTaskDelegate, @unchecked Sendable {
        func urlSession(_ session: URLSession, task: URLSessionTask, willPerformHTTPRedirection response: HTTPURLResponse,
                        newRequest request: URLRequest, completionHandler: @escaping @Sendable (URLRequest?) -> Void) {
            guard request.url.map(ReleaseFeed.allowed) == true else {
                completionHandler(nil)
                return
            }
            var request = request
            request.setValue(nil, forHTTPHeaderField: "Authorization")
            completionHandler(request)
        }
    }

    private static let session: URLSession = {
        let config = URLSessionConfiguration.ephemeral
        config.timeoutIntervalForRequest = 25
        config.timeoutIntervalForResource = 180
        config.httpAdditionalHeaders = ["User-Agent": "Branchline/1.0"]
        return URLSession(configuration: config, delegate: Redirects(), delegateQueue: nil)
    }()

    static func check(current: String, githubToken: String? = nil) async throws -> ReleaseUpdate? {
        guard let installed = components(current) else { return nil }
        guard let api = URL(string: "https://api.github.com/repos/\(repository)/releases/latest") else {
            throw UpdateError.verification
        }
        var metadataRequest = URLRequest(url: api)
        metadataRequest.setValue("application/vnd.github+json", forHTTPHeaderField: "Accept")
        if let githubToken, !githubToken.isEmpty {
            metadataRequest.setValue("Bearer \(githubToken)", forHTTPHeaderField: "Authorization")
        }
        let release: Release = try await json(metadataRequest, limit: 256 * 1024)
        guard release.tag_name.hasPrefix("v") else { return nil }
        let version = String(release.tag_name.dropFirst())
        guard let offered = components(version), installed.lexicographicallyPrecedes(offered),
              release.assets.contains(where: { $0.name == "Branchline-update.json" }) else { return nil }
        let prefix = "https://github.com/\(repository)/releases/download/\(release.tag_name)/"
        guard let manifestURL = URL(string: prefix + "Branchline-update.json") else { throw UpdateError.verification }
        let manifest: Manifest = try await json(URLRequest(url: manifestURL), limit: 8 * 1024)
        let name = "Branchline.dmg"
        guard manifest.version == version, let record = manifest.assets["macos"], record.name == name,
              record.sha256.utf8.count == 64, record.sha256.utf8.allSatisfy({ (48...57).contains($0) || (97...102).contains($0) }),
              release.assets.first(where: { $0.name == name })?.digest == "sha256:\(record.sha256)",
              let url = URL(string: prefix + name) else { throw UpdateError.verification }
        return ReleaseUpdate(version: version, archive: url, sha256: record.sha256, size: release.assets.first { $0.name == name }?.size)
    }

    private static func json<T: Decodable>(_ request: URLRequest, limit: Int) async throws -> T {
        guard request.url.map(allowed) == true else { throw UpdateError.verification }
        let (bytes, response) = try await session.bytes(for: request)
        try validate(response)
        var data = Data()
        for try await byte in bytes {
            guard data.count < limit else { throw UpdateError.verification }
            data.append(byte)
        }
        return try JSONDecoder().decode(T.self, from: data)
    }

    private final class Meter: Redirects, URLSessionDownloadDelegate, @unchecked Sendable {
        let expected: Int64
        let report: @Sendable (Int) -> Void
        init(_ size: Int64?, _ report: @escaping @Sendable (Int) -> Void) {
            expected = size ?? 0
            self.report = report
        }
        // A dedicated session serializes callbacks. The async convenience API suppresses byte events.
        private var completion: CheckedContinuation<URL, Error>?
        private var last = -1
        func fetch(_ url: URL) async throws -> URL {
            let client = URLSession(configuration: ReleaseFeed.session.configuration, delegate: self, delegateQueue: nil)
            defer { client.finishTasksAndInvalidate() }
            return try await withCheckedThrowingContinuation { continuation in
                completion = continuation
                client.downloadTask(with: url).resume()
            }
        }
        func urlSession(_ session: URLSession, task: URLSessionTask, didCompleteWithError error: Error?) {
            completion?.resume(throwing: error ?? UpdateError.verification)
            completion = nil
        }
        func urlSession(_ session: URLSession, downloadTask: URLSessionDownloadTask, didFinishDownloadingTo location: URL) {
            guard let callback = completion else { return }
            completion = nil
            do {
                guard let response = downloadTask.response else { throw UpdateError.verification }
                try validate(response)
                let file = FileManager.default.temporaryDirectory.appendingPathComponent("branchline-\(UUID().uuidString).dmg")
                try FileManager.default.moveItem(at: location, to: file)
                report(100)
                callback.resume(returning: file)
            } catch { callback.resume(throwing: error) }
        }
        func urlSession(_ session: URLSession, downloadTask: URLSessionDownloadTask, didWriteData bytes: Int64,
                        totalBytesWritten total: Int64, totalBytesExpectedToWrite length: Int64) {
            guard total <= limit else { downloadTask.cancel(); return }
            let size = length > 0 ? length : expected
            guard size > 0 else { return }
            let value = Int(min(100, total * 100 / size))
            if value > last { last = value; report(value) }
        }
    }

    static func download(_ release: ReleaseUpdate, progress: @escaping @Sendable (Int) -> Void = { _ in }) async throws -> URL {
        let meter = Meter(release.size, progress)
        let temporary = try await meter.fetch(release.archive)
        do {
            let size = try temporary.resourceValues(forKeys: [.fileSizeKey]).fileSize ?? 0
            guard size > 0, size <= limit else { throw UpdateError.verification }
            let file = try FileHandle(forReadingFrom: temporary)
            defer { try? file.close() }
            var hash = SHA256()
            while let data = try file.read(upToCount: 65_536), !data.isEmpty { hash.update(data: data) }
            let digest = hash.finalize().map { String(format: "%02x", $0) }.joined()
            guard digest == release.sha256 else { throw UpdateError.verification }
            return temporary
        } catch {
            try? FileManager.default.removeItem(at: temporary)
            throw error
        }
    }

    private static func allowed(_ url: URL) -> Bool {
        url.scheme == "https" && (url.port == nil || url.port == 443) && url.user == nil &&
            url.host.map(allowedHosts.contains) == true
    }

    private static func validate(_ response: URLResponse) throws {
        guard let http = response as? HTTPURLResponse,
              let url = http.url, allowed(url) else { throw UpdateError.verification }
        guard http.statusCode == 200 else {
            throw UpdateError.httpStatus(http.statusCode, url.host ?? "GitHub")
        }
    }

    private static func components(_ value: String) -> [Int]? {
        let parts = value.split(separator: ".", omittingEmptySubsequences: false)
        let digits = parts.compactMap { Int($0) }
        guard parts.count == 3, digits.count == 3, digits.allSatisfy({ $0 >= 0 }),
              digits.map(String.init).joined(separator: ".") == value else { return nil }
        return digits
    }
}

private enum UpdateError: LocalizedError {
    case installation, verification, busy
    case httpStatus(Int, String)

    var errorDescription: String? {
        switch self {
        case .installation: "Move Branchline to a writable Applications folder before installing the update."
        case .verification: "Branchline could not verify the downloaded update."
        case .busy: "Finish the active Git operation before restarting Branchline."
        case let .httpStatus(status, host): "\(host) returned HTTP \(status) while fetching the update."
        }
    }
}

enum MacUpdateInstallation {
    private static let prefix = ".branchline-update-"

    static func stage(_ archive: URL, version: String, installed: URL, id: String) throws -> URL {
        let fm = FileManager.default
        defer { try? fm.removeItem(at: archive) }
        let sibling = installed.deletingLastPathComponent()
        guard installed.pathExtension == "app", fm.isWritableFile(atPath: sibling.path) else { throw UpdateError.installation }
        let stage = sibling.appendingPathComponent(prefix + UUID().uuidString, isDirectory: true)
        try fm.createDirectory(at: stage, withIntermediateDirectories: false, attributes: [.posixPermissions: 0o700])
        let mount = stage.appendingPathComponent("disk", isDirectory: true)
        let candidate = stage.appendingPathComponent("payload.app", isDirectory: true)
        do {
            try fm.createDirectory(at: mount, withIntermediateDirectories: false)
            try run("/usr/bin/hdiutil", ["attach", archive.path, "-readonly", "-nobrowse", "-mountpoint", mount.path])
            do {
                defer { try? run("/usr/bin/hdiutil", ["detach", mount.path]) }
                try run("/usr/bin/ditto", [mount.appendingPathComponent("Branchline.app").path, candidate.path])
            }
            guard let bundle = Bundle(url: candidate), bundle.bundleIdentifier == id,
                  bundle.object(forInfoDictionaryKey: "CFBundleShortVersionString") as? String == version,
                  bundle.executableURL?.lastPathComponent == "Branchline" else { throw UpdateError.verification }
            try run("/usr/bin/codesign", ["--verify", "--deep", "--strict", candidate.path])
            return stage
        } catch {
            try? fm.removeItem(at: stage)
            throw error
        }
    }

    @MainActor static func launch(stage: URL, installed: URL,
                                  parent: Int32 = ProcessInfo.processInfo.processIdentifier) throws -> Process {
        let script = """
        set -eu
        target="$1"
        stage="$2"
        parent="$3"
        for attempt in {1..120}; do
            if ! kill -0 "$parent" 2>/dev/null; then break; fi
            sleep 1
        done
        if kill -0 "$parent" 2>/dev/null; then exit 1; fi
        previous="$stage/previous.app"
        if ! mv "$target" "$previous"; then exec /usr/bin/open -n "$target" --args --update-failed; fi
        if ! mv "$stage/payload.app" "$target"; then
            mv "$previous" "$target"
            exec /usr/bin/open -n "$target" --args --update-failed
        fi
        "$target/Contents/MacOS/Branchline" --finish-release "${stage##*/}" &
        successor=$!
        for attempt in {1..90}; do
            if [[ -f "$stage/ready" ]]; then /bin/rm -rf "$stage"; exit 0; fi
            if ! kill -0 "$successor" 2>/dev/null; then
                mv "$target" "$stage/failed.app"
                mv "$previous" "$target"
                exec /usr/bin/open -n "$target" --args --update-failed
            fi
            sleep 1
        done
        """
        let process = Process()
        process.executableURL = URL(fileURLWithPath: "/bin/bash")
        process.arguments = ["-c", script, "--", installed.path, stage.path, String(parent)]
        process.standardOutput = FileHandle.nullDevice
        process.standardError = FileHandle.nullDevice
        try process.run()
        return process
    }

    static func markReady(_ name: String, installed: URL) {
        guard name.hasPrefix(prefix), UUID(uuidString: String(name.dropFirst(prefix.count))) != nil else { return }
        let stage = installed.deletingLastPathComponent().appendingPathComponent(name, isDirectory: true)
        guard let values = try? stage.resourceValues(forKeys: [.isDirectoryKey, .isSymbolicLinkKey]),
              values.isDirectory == true, values.isSymbolicLink == false else { return }
        let ready = stage.appendingPathComponent("ready")
        try? Data().write(to: ready, options: .atomic)
    }

    private static func run(_ path: String, _ arguments: [String]) throws {
        let process = Process()
        process.executableURL = URL(fileURLWithPath: path)
        process.arguments = arguments
        process.standardOutput = FileHandle.nullDevice
        process.standardError = FileHandle.nullDevice
        try process.run()
        process.waitUntilExit()
        guard process.terminationStatus == 0 else { throw UpdateError.verification }
    }
}

@MainActor @Observable
final class AppUpdateController {
    private var release: ReleaseUpdate?
    private(set) var busy = false
    private(set) var percent = 0
    private var checking = false
    private var lastCheck = Date.distantPast

    var title: String? {
        release.map { _ in busy ? (percent == 100 ? "Verifying update…" : "Downloading update · \(percent)%") : "Update Branchline" }
    }

    func check(interactive: Bool = false) async {
        guard !checking, !busy, let current = Bundle.main.object(forInfoDictionaryKey: "CFBundleShortVersionString") as? String else { return }
        guard interactive || Date().timeIntervalSince(lastCheck) >= 45 * 60 else { return }
        lastCheck = Date()
        checking = true
        defer { checking = false }
        do {
            release = try await ReleaseFeed.check(current: current)
            if interactive && release == nil { alert("Branchline is up to date.") }
        } catch {
            if interactive && !Task.isCancelled { alert("Couldn't check for updates", detail: error.localizedDescription) }
        }
    }

    func install(desk: WorkspaceTabs) async {
        guard let release, !busy, let id = Bundle.main.bundleIdentifier else { return }
        percent = 0
        busy = true
        defer { busy = false }
        let installed = Bundle.main.bundleURL.resolvingSymlinksInPath()
        var staged: URL?
        do {
            guard !desk.tabs.contains(where: { $0.loaded?.activity != nil }) else { throw UpdateError.busy }
            guard installed.pathExtension == "app", FileManager.default.isWritableFile(atPath: installed.deletingLastPathComponent().path)
                else { throw UpdateError.installation }
            staged = try await Task.detached {
                let archive = try await ReleaseFeed.download(release) { value in
                    Task { @MainActor in
                        if self.busy && value > self.percent { self.percent = value }
                    }
                }
                return try MacUpdateInstallation.stage(archive, version: release.version, installed: installed, id: id)
            }.value
            guard !desk.tabs.contains(where: { $0.loaded?.activity != nil }) else { throw UpdateError.busy }
            guard await desk.flushEditors(), let staged else {
                if let staged { try? FileManager.default.removeItem(at: staged) }
                return
            }
            UserDefaults.standard.synchronize()
            _ = try MacUpdateInstallation.launch(stage: staged, installed: installed)
            NSApplication.shared.terminate(nil)
            return
        } catch {
            alert("Couldn't install the update", detail: error.localizedDescription)
        }
        if let staged { try? FileManager.default.removeItem(at: staged) }
    }

    private func alert(_ title: String, detail: String? = nil) {
        let notice = NSAlert()
        notice.messageText = title
        if let detail { notice.informativeText = detail }
        notice.addButton(withTitle: "OK")
        if let window = NSApplication.shared.keyWindow { notice.beginSheetModal(for: window) }
        else { _ = notice.runModal() }
    }
}
