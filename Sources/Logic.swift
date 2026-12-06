// Rules with no UI, kept apart from main.swift so tests/LumiCoreTests can check them (swift test).

import Foundation

enum Logic {
    /// A question selects "Ask <model>"; anything else lands on the first app or file.
    static func looksLikeQuestion(_ text: String) -> Bool {
        let t = text.trimmingCharacters(in: .whitespaces).lowercased()
        if t.hasSuffix("?") { return true }
        if t.split(separator: " ").count >= 4 { return true }
        let first = String(t.split(separator: " ").first ?? "")
        return Lang.questionWords.contains(first)
    }

    /// System and app-internal files Spotlight keeps out of its own results.
    static func isNoise(_ path: String) -> Bool {
        if path.hasSuffix(".app") && (path.hasPrefix("/Applications/") || path.hasPrefix("/System/Applications/")) {
            return false
        }
        let blocked = ["/Library/", "/usr/", "/System/", "/private/", "/opt/", "/.Trash/", "/node_modules/", ".app/Contents/"]
        if blocked.contains(where: { path.contains($0) }) { return true }
        return path.split(separator: "/").contains { $0.hasPrefix(".") }
    }

    /// Compares dotted version numbers: 1.10.0 is newer than 1.9.2.
    static func isNewer(_ a: String, than b: String) -> Bool {
        let x = a.split(separator: ".").map { Int($0) ?? 0 }
        let y = b.split(separator: ".").map { Int($0) ?? 0 }
        for i in 0..<max(x.count, y.count) {
            let l = i < x.count ? x[i] : 0, r = i < y.count ? y[i] : 0
            if l != r { return l > r }
        }
        return false
    }

    /// Whether an API address may hold and carry the key: HTTPS everywhere on the network;
    /// plain HTTP only for this computer (loopback), where nothing leaves the machine.
    static func isKeySafe(_ baseURL: String) -> Bool {
        guard let parts = URLComponents(string: baseURL.trimmingCharacters(in: .whitespaces)),
              let scheme = parts.scheme?.lowercased(),
              var host = parts.host?.lowercased(), !host.isEmpty else { return false }
        // IPv6 hosts come back with (or without) brackets depending on the OS.
        if host.hasPrefix("["), host.hasSuffix("]") { host = String(host.dropFirst().dropLast()) }
        if scheme == "https" { return true }
        guard scheme == "http" else { return false }
        if host == "localhost" || host.hasSuffix(".localhost") || host == "::1" { return true }
        // The whole 127.0.0.0/8 loopback range.
        let labels = host.split(separator: ".")
        return labels.count == 4 && labels[0] == "127"
            && labels.dropFirst().allSatisfy { !$0.isEmpty && $0.allSatisfy(\.isNumber) }
    }

    /// GigaChat endpoints must strictly match approved hosts.
    static func isGigaChatHost(_ urlString: String) -> Bool {
        guard let parts = URLComponents(string: urlString.trimmingCharacters(in: .whitespaces)),
              let host = parts.host?.lowercased() else { return false }
        return host == "api.giga.chat" || host == "ngw.devices.sberbank.ru"
    }
}

// MARK: - Live index (file watcher + incremental rebuild)
//
// Pure rules and math for the knowledge-base index. No UI, no watchers here —
// tests/LumiCoreTests exercises everything in this section directly, and the app-side
// plumbing (FSEvents, RagStore) lives in RagWatcher.swift / RagPersistence.swift.

/// Change stamp of one indexed file: mtime (seconds) + size in bytes.
struct FileStamp: Codable, Equatable {
    var mtime: Double
    var size: Int
}

/// A chunk that knows which file it came from. RagChunk conforms in the app target;
/// tests use their own tiny conformers, so the index math stays in LumiCore.
protocol PathedChunk {
    var indexPath: String { get }
}

/// What the index may hold. The single source of truth for filtering — the walk,
/// the reader and the tests all go through these rules.
enum IndexRules {
    /// Junk directories skipped at any depth (hidden entries are covered by the dot rule).
    static let skippedDirectories: Set<String> = ["node_modules", "bin", "obj", "dist", "build", "__pycache__", "DerivedData"]
    /// Text formats the index reads; anything else (binary included) is out.
    static let allowedExtensions: Set<String> = ["md", "txt", "cs", "swift", "py", "json"]
    /// Larger files are skipped entirely.
    static let maxFileBytes = 20 * 1024 * 1024

    /// An entry the walk must not descend into: hidden (.git, .build, .DS_Store…)
    /// or a known build-output directory.
    static func isSkippedEntry(_ name: String) -> Bool {
        name.hasPrefix(".") || skippedDirectories.contains(name)
    }

    /// A path the index may hold: an allowed extension and, when the size is known,
    /// within the byte cap. Case-insensitive on the extension.
    static func isIndexableFile(_ path: String, size: Int? = nil) -> Bool {
        let ext = (path as NSString).pathExtension.lowercased()
        guard allowedExtensions.contains(ext) else { return false }
        if let size, size > maxFileBytes { return false }
        return true
    }
}

enum IndexMath {
    /// Compares the previous per-file stamps with a fresh stat walk.
    struct Diff: Equatable {
        var changed: [String] = [] // new or modified — re-read and re-chunk
        var removed: [String] = [] // gone from disk or no longer indexable — purge now
        var kept: [String] = []    // unchanged — chunks stay valid
    }

    static func diff(old: [String: FileStamp], new: [String: FileStamp]) -> Diff {
        var d = Diff()
        for (path, stamp) in new.sorted(by: { $0.key < $1.key }) {
            if old[path] == stamp { d.kept.append(path) } else { d.changed.append(path) }
        }
        for path in old.keys.sorted() where new[path] == nil { d.removed.append(path) }
        return d
    }

    /// Keeps only chunks under one of `roots`; a chunk whose folder left the set
    /// (the user removed it) disappears at once.
    static func keepRoots<C: PathedChunk>(_ chunks: [C], roots: [String]) -> [C] {
        chunks.filter { chunk in
            roots.contains { root in chunk.indexPath == root || chunk.indexPath.hasPrefix(root + "/") }
        }
    }

    /// Drops one file's chunks and everything under a removed directory.
    static func purge<C: PathedChunk>(_ chunks: [C], path: String) -> [C] {
        chunks.filter { $0.indexPath != path && !$0.indexPath.hasPrefix(path + "/") }
    }
}

/// A lock-guarded value: the reader always gets a whole, consistent copy, and every
/// access goes through the lock, so Thread Sanitizer sees no race.
final class AtomicBox<T> {
    private let lock = NSLock()
    private var value: T

    init(_ value: T) { self.value = value }

    func get() -> T { lock.withLock { value } }

    func set(_ newValue: T) { lock.withLock { value = newValue } }
}

/// Coalesces a burst of triggers into one call, fired `window` seconds after the
/// last trigger — a save storm or `git checkout` must not storm the index.
final class Debouncer {
    private let window: TimeInterval
    private let queue: DispatchQueue
    private let lock = NSLock()
    private var work: DispatchWorkItem?

    init(window: TimeInterval, queue: DispatchQueue = DispatchQueue(label: "lumi.debouncer", qos: .utility)) {
        self.window = window
        self.queue = queue
    }

    /// Schedules `block`; a pending one is cancelled, so only the last runs.
    func trigger(_ block: @escaping () -> Void) {
        lock.lock()
        work?.cancel()
        let item = DispatchWorkItem(block: block)
        work = item
        lock.unlock()
        queue.asyncAfter(deadline: .now() + window, execute: item)
    }

    /// Drops the pending call, if any.
    func cancel() {
        lock.lock()
        work?.cancel()
        work = nil
        lock.unlock()
    }
}

extension Logic {
    /// All indexable file paths under `roots` (recursively), filtered by `IndexRules`.
    /// No file contents are read; sizes are checked by the caller after statting.
    /// Synchronous — call from a background queue.
    static func walkFiles(roots: [String]) -> [String] {
        let fm = FileManager.default
        var seen = Set<String>()
        var out: [String] = []
        for rawRoot in roots {
            // The enumerator reports real paths (/var/... as /private/var/...);
            // resolve the root the same way, so every path the index holds shares
            // one spelling and prefix matching (purge, keepRoots) cannot miss.
            let root = realPath(rawRoot) ?? rawRoot
            var isDir: ObjCBool = false
            guard fm.fileExists(atPath: root, isDirectory: &isDir) else { continue }
            if !isDir.boolValue {
                addFile(root, to: &out, seen: &seen)
                continue
            }
            let enumerator = fm.enumerator(
                at: URL(fileURLWithPath: root),
                includingPropertiesForKeys: nil,
                options: [],
                errorHandler: { _, _ in true }) // keep walking past unreadable entries
            while let any = enumerator?.nextObject() {
                guard let url = any as? URL else { continue }
                if IndexRules.isSkippedEntry(url.lastPathComponent) {
                    enumerator?.skipDescendants()
                    continue
                }
                addFile(url.path, to: &out, seen: &seen)
            }
        }
        return out
    }

    /// The absolute path with every symlink resolved — the spelling FileManager's
    /// enumerator itself reports. nil when the path does not exist.
    static func realPath(_ path: String) -> String? {
        var buf = [CChar](repeating: 0, count: Int(PATH_MAX))
        guard let resolved = realpath(path, &buf) else { return nil }
        return String(cString: resolved)
    }

    private static func addFile(_ path: String, to out: inout [String], seen: inout Set<String>) {
        guard !seen.contains(path) else { return }
        seen.insert(path)
        guard IndexRules.isIndexableFile(path) else { return }
        out.append(path)
    }
}
