// Persistent local RAG index for macOS: saves chunks and per-file stamps on disk,
// reindexes incrementally (mtime + size), writes atomically on a background queue.
// macOS-only companion of Rag.swift; no contract with the C# side is required here.

import Foundation

final class RagStore {
    static let shared = RagStore()

    private let queue = DispatchQueue(label: "lumi.rag.store", qos: .utility)
    private let index = RagIndex()
    private var stamps: [String: Stamp] = [:]

    private struct Stamp: Codable, Equatable {
        var mtime: Double
        var size: Int
    }

    private struct StoredChunk: Codable {
        var path: String
        var startLine: Int
        var endLine: Int
        var text: String
    }

    private struct IndexFile: Codable {
        var version: Int
        var files: [String: Stamp]
        var chunks: [StoredChunk]
    }

    /// Version of the on-disk format; an index saved by another version is discarded
    /// and rebuilt from scratch.
    static let formatVersion = 1

    static var fileURL: URL {
        FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask)[0]
            .appendingPathComponent("Lumi/rag-index.json")
    }

    init() {
        queue.async { [weak self] in self?.restore() }
    }

    /// Loads the saved index. A version mismatch or a corrupt file starts empty —
    /// the next update() rebuilds everything.
    private func restore() {
        guard let data = try? Data(contentsOf: Self.fileURL),
              let file = try? JSONDecoder().decode(IndexFile.self, from: data),
              file.version == Self.formatVersion else { return }
        stamps = file.files
        index.setChunks(file.chunks.map { RagChunk(path: $0.path, startLine: $0.startLine, endLine: $0.endLine, text: $0.text) })
    }

    /// Brings the index in line with `folders`: reads and chunks only new or changed
    /// files, drops the chunks of deleted and removed files, then saves atomically.
    /// `done` runs on the store queue with (chunks, reindexed files).
    func update(folders: [String], done: ((Int, Int) -> Void)? = nil) {
        queue.async { [weak self] in
            guard let self else { return }
            // 1. Stat walk: what exists now (no file contents read).
            var current: [String: Stamp] = [:]
            for (path, size) in RagFiles.enumerate(roots: folders) {
                if let mtime = (try? FileManager.default.attributesOfItem(atPath: path)[.modificationDate]) as? Date {
                    current[path] = Stamp(mtime: mtime.timeIntervalSince1970, size: size)
                }
            }
            // 2. Chunks worth keeping: files that exist and did not change.
            let kept = self.index.chunks.filter { chunk in
                guard let stamp = current[chunk.path] else { return false }
                return stamp == self.stamps[chunk.path]
            }
            // 3. Read and chunk only new or changed files.
            var fresh: [RagChunk] = []
            var reindexed = 0
            for path in current.keys.sorted() where current[path] != self.stamps[path] {
                if let source = RagFiles.read(path) {
                    fresh += RagChunker.chunk(path: path, source: source)
                    reindexed += 1
                } else {
                    current.removeValue(forKey: path) // unreadable now — treat as absent
                }
            }
            self.stamps = current
            self.index.setChunks(kept + fresh)
            self.save()
            done?(self.index.chunks.count, reindexed)
        }
    }

    func search(_ query: String, limit: Int = 5, done: @escaping ([RagHit]) -> Void) {
        queue.async { [weak self] in
            guard let self else { return done([]) }
            done(self.index.search(query, limit: limit))
        }
    }

    /// Drops the saved index and everything in memory.
    func reset(done: (() -> Void)? = nil) {
        queue.async { [weak self] in
            guard let self else { return }
            self.stamps = [:]
            self.index.setChunks([])
            try? FileManager.default.removeItem(at: Self.fileURL)
            done?()
        }
    }

    /// Atomic write: full contents to a temporary file, then a rename over the target.
    /// Runs on the store queue only.
    private func save() {
        let file = IndexFile(
            version: Self.formatVersion,
            files: stamps,
            chunks: index.chunks.map { StoredChunk(path: $0.path, startLine: $0.startLine, endLine: $0.endLine, text: $0.text) })
        guard let data = try? JSONEncoder().encode(file) else { return }
        let url = Self.fileURL
        let tmp = url.appendingPathExtension("tmp")
        do {
            try FileManager.default.createDirectory(atPath: url.deletingLastPathComponent().path, withIntermediateDirectories: true)
            try data.write(to: tmp, options: .noFileProtection)
            if let replaced = try? FileManager.default.replaceItemAt(url, withItemAt: tmp) {
                _ = replaced
            } else {
                try? FileManager.default.removeItem(at: url)
                try FileManager.default.moveItem(at: tmp, to: url)
            }
        } catch {
            try? FileManager.default.removeItem(at: tmp)
        }
    }
}
