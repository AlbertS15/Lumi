// Persistent local RAG index for macOS: saves chunks and per-file stamps on disk,
// reindexes incrementally (mtime + size), writes atomically on a background queue.
// macOS-only companion of Rag.swift; no contract with the C# side is required here.

import Foundation

final class RagStore: RagEmbeddingCache {
    static let shared = RagStore()

    private let queue = DispatchQueue(label: "lumi.rag.store", qos: .utility)
    private let index = RagIndex()
    private var stamps: [String: Stamp] = [:]
    /// Cached chunk embeddings for the hybrid reranker; queue-confined.
    private var embeddings: [String: [Float]] = [:]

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
        /// Embedding cache (hybrid Ollama reranker); keyed by RagStore.embedKey.
        var embedVersion: Int?
        var embeddings: [String: [Float]]?
    }

    /// Version of the on-disk format; an index saved by another version is discarded
    /// and rebuilt from scratch.
    static let formatVersion = 1
    /// Version of the embedding cache; a bump drops the cached vectors (different
    /// model or dimension) while keeping the chunk index itself.
    static let embeddingVersion = 1

    static var fileURL: URL {
        FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask)[0]
            .appendingPathComponent("Lumi/rag-index.json")
    }

    init() {
        // The hybrid reranker makes search better when Ollama with an embedding
        // model is around, and silently falls back to pure BM25 when not.
        index.reranker = RagOllamaReranker(cache: self)
        queue.async { [weak self] in self?.restore() }
    }

    /// Loads the saved index. A version mismatch or a corrupt file starts empty —
    /// the next update() rebuilds everything. Embeddings survive only when their
    /// cache version matches.
    private func restore() {
        guard let data = try? Data(contentsOf: Self.fileURL),
              let file = try? JSONDecoder().decode(IndexFile.self, from: data),
              file.version == Self.formatVersion else { return }
        stamps = file.files
        index.setChunks(file.chunks.map { RagChunk(path: $0.path, startLine: $0.startLine, endLine: $0.endLine, text: $0.text) })
        if file.embedVersion == Self.embeddingVersion {
            embeddings = file.embeddings ?? [:]
        } else {
            embeddings = [:]
        }
    }

    // MARK: Embedding cache (RagEmbeddingCache) — call only from the store queue.

    /// Cache key: path + line range + a stable hash of the chunk text, so an edited
    /// chunk never reuses a stale vector.
    func embedKey(_ chunk: RagChunk) -> String {
        "\(chunk.path)#\(chunk.startLine)-\(chunk.endLine)#\(fnv1a(chunk.text))"
    }

    /// FNV-1a 64-bit: stable across launches, unlike String.hash.
    func fnv1a(_ s: String) -> UInt64 {
        var hash: UInt64 = 0xcbf29ce484222325
        for byte in s.utf8 {
            hash ^= UInt64(byte)
            hash = hash &* 0x100000001b3
        }
        return hash
    }

    func cachedEmbedding(for chunk: RagChunk) -> [Float]? { embeddings[embedKey(chunk)] }

    func storeEmbedding(for chunk: RagChunk, _ vector: [Float]) { embeddings[embedKey(chunk)] = vector }

    /// Drops embeddings whose chunk no longer exists in the index.
    private func pruneEmbeddings() {
        let live = Set(index.chunks.map { embedKey($0) })
        embeddings = embeddings.filter { live.contains($0.key) }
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
            self.pruneEmbeddings()
            self.save()
            done?(self.index.chunks.count, reindexed)
        }
    }

    func search(_ query: String, limit: Int = 5, done: @escaping ([RagHit]) -> Void) {
        queue.async { [weak self] in
            guard let self else { return done([]) }
            // Hybrid rerank over a wider BM25 candidate pool (mirrors C# SearchAsync);
            // with no Ollama the reranker returns the candidates in BM25 order.
            let known = self.embeddings.count
            let hits = self.index.searchWithReranker(query, limit: limit)
            // Freshly computed embeddings are worth the write: they survive restarts.
            if self.embeddings.count != known { self.save() }
            done(hits)
        }
    }

    /// Drops the saved index and everything in memory.
    func reset(done: (() -> Void)? = nil) {
        queue.async { [weak self] in
            guard let self else { return }
            self.stamps = [:]
            self.embeddings = [:]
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
            chunks: index.chunks.map { StoredChunk(path: $0.path, startLine: $0.startLine, endLine: $0.endLine, text: $0.text) },
            embedVersion: Self.embeddingVersion,
            embeddings: embeddings)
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
