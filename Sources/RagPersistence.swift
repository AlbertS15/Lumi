// Persistent local RAG index for macOS: per-file stamps on disk, incremental
// reindexing (mtime + size), atomic saves, and a live snapshot model —
//   * a fast queue owns the active snapshot (index + stamps + embeddings) and
//     serves search; it never waits for a reindex in flight;
//   * a slow queue does stat walks, file reads and chunking, then hands the
//     next snapshot back as a whole;
//   * a watcher (RagWatcher.swift) feeds debounced file-change events, and paths
//     that vanished from disk are excluded from answers at once, before the
//     rebuilt snapshot lands.
// macOS-only companion of Rag.swift; no contract with the C# side is required here.

import Foundation

final class RagStore: RagEmbeddingCache {
    static let shared = RagStore()

    /// Fast queue: owns the active snapshot and serves search.
    private let queue = DispatchQueue(label: "lumi.rag.store", qos: .userInitiated)
    /// Slow queue: stat walks, file reads, chunking. Serial, so two refreshes
    /// never interleave; each builds its snapshot from the disk it sees.
    private let work = DispatchQueue(label: "lumi.rag.work", qos: .utility)
    private let watcher = RagWatcher()

    // Snapshot state — queue-confined, replaced as a whole.
    private var index = RagIndex()
    private var stamps: [String: FileStamp] = [:]
    /// Cached chunk embeddings for the hybrid reranker; queue-confined.
    private var embeddings: [String: [Float]] = [:]
    /// Paths (files or whole folders) already excluded from answers while their
    /// rebuilt snapshot is still being prepared on the work queue.
    private var purging: Set<String> = []
    /// The folder list the current snapshot and the watcher were built for.
    private var folders: [String] = []
    /// The folder list the watcher callbacks refresh; atomic because the watcher
    /// queues read it from outside the store queue.
    private let watchedRoots: AtomicBox<[String]> = AtomicBox([])
    /// The reranker needs the store itself (its embedding cache), so it is built
    /// lazily: a stored property cannot take `self` before init assigns the rest.
    private lazy var reranker: RagReranker = RagOllamaReranker(cache: self)

    private struct StoredChunk: Codable {
        var path: String
        var startLine: Int
        var endLine: Int
        var text: String
    }

    private struct IndexFile: Codable {
        var version: Int
        var files: [String: FileStamp]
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
        index.reranker = reranker
        // The hybrid reranker makes search better when Ollama with an embedding
        // model is around, and silently falls back to pure BM25 when not.
        watcher.onEvents = { [weak self] in
            guard let self else { return }
            self.update(folders: self.watchedRoots.get())
        }
        watcher.onRootRemoved = { [weak self] path in
            guard let self else { return }
            // Stale chunks leave the answers at once; the debounced refresh that
            // follows rebuilds the snapshot without the vanished root.
            self.purge(path: path)
            self.update(folders: self.watchedRoots.get())
        }
        work.async { [weak self] in self?.restore() }
    }

    /// Stops the FSEvents stream, the sweep timer and pending refreshes; called
    /// at app termination so no descriptor or stream outlives the process's UI.
    func shutdown() {
        watcher.stop()
    }

    /// Loads the saved index. A version mismatch or a corrupt file starts empty —
    /// the next update() rebuilds everything. Embeddings survive only when their
    /// cache version matches. Work queue; swaps the snapshot on the fast queue.
    private func restore() {
        guard let data = try? Data(contentsOf: Self.fileURL),
              let file = try? JSONDecoder().decode(IndexFile.self, from: data),
              file.version == Self.formatVersion else { return }
        let restored = RagIndex()
        restored.reranker = reranker
        restored.setChunks(file.chunks.map { RagChunk(path: $0.path, startLine: $0.startLine, endLine: $0.endLine, text: $0.text) })
        queue.async { [weak self] in
            guard let self else { return }
            self.stamps = file.files
            self.index = restored
            self.embeddings = file.embedVersion == Self.embeddingVersion ? (file.embeddings ?? [:]) : [:]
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

    /// Brings the index in line with `folders` and keeps watching them for changes.
    /// Reads and chunks only new or changed files; chunks of deleted files and of
    /// removed folders leave the answers immediately. `done` runs on the store
    /// queue with (chunks, reindexed files).
    func update(folders newFolders: [String], done: ((Int, Int) -> Void)? = nil) {
        queue.async { [weak self] in
            guard let self else { return }
            // Roots the user just removed leave the answers at once.
            for removed in self.folders where !newFolders.contains(removed) { self.purging.insert(removed) }
            let rootsChanged = self.folders != newFolders
            self.folders = newFolders
            let base = self.stamps
            let baseChunks = self.index.chunks
            if rootsChanged {
                self.watchedRoots.set(newFolders)
                self.watcher.start(roots: newFolders)
            }
            if !newFolders.isEmpty { self.reportStart() }
            self.work.async { self.reindex(folders: newFolders, base: base, baseChunks: baseChunks, done: done) }
        }
    }

    /// The heavy half of update(): stat walk, diff, read only what changed.
    /// Work queue; swaps the finished snapshot on the fast queue.
    private func reindex(folders: [String], base: [String: FileStamp], baseChunks: [RagChunk], done: ((Int, Int) -> Void)?) {
        // 1. Stat walk: what exists now (no file contents read).
        var current: [String: FileStamp] = [:]
        for (path, size) in RagFiles.enumerate(roots: folders) where size <= IndexRules.maxFileBytes {
            if let mtime = (try? FileManager.default.attributesOfItem(atPath: path)[.modificationDate]) as? Date {
                current[path] = FileStamp(mtime: mtime.timeIntervalSince1970, size: size)
            }
        }
        // 2. What changed on disk since the base snapshot.
        let diff = IndexMath.diff(old: base, new: current)
        let keptSet = Set(diff.kept)
        let keptChunks = baseChunks.filter { keptSet.contains($0.indexPath) }
        // 3. Read and chunk only new or changed files; report progress per file.
        var fresh: [RagChunk] = []
        var reindexed = 0
        for (i, path) in diff.changed.enumerated() {
            if let source = RagFiles.read(path) {
                fresh += RagChunker.chunk(path: path, source: source)
                reindexed += 1
            } else {
                current.removeValue(forKey: path) // unreadable now — treat as absent
            }
            reportProgress(done: i + 1, total: diff.changed.count)
        }
        // 4. The next snapshot, built off the fast queue.
        let next = RagIndex()
        next.reranker = reranker
        next.setChunks(keptChunks + fresh)
        let nextStamps = current
        let droppedRoots = folders
        // 5. Swap on the fast queue, then persist.
        queue.async { [weak self] in
            guard let self else { return }
            self.index = next
            self.stamps = nextStamps
            // This refresh has accounted for every purge it knows about.
            for path in diff.removed { self.purging.remove(path) }
            for root in droppedRoots { self.purging.remove(root) }
            self.pruneEmbeddings()
            self.save()
            self.reportFinish()
            done?(next.chunks.count, reindexed)
        }
    }

    /// Immediately drops `path` (a file or a whole folder) from the answers: the
    /// purge set filters live searches at once, and the snapshot rebuild follows.
    func purge(path: String) {
        queue.async { [weak self] in
            guard let self else { return }
            self.purging.insert(path)
        }
        work.async { [weak self] in
            guard let self else { return }
            let current = self.queue.sync { self.index.chunks }
            let next = RagIndex()
            next.reranker = self.reranker
            next.setChunks(IndexMath.purge(current, path: path))
            self.queue.async { [weak self] in
                guard let self else { return }
                self.index = next
                self.purging.remove(path)
                self.pruneEmbeddings()
                self.save()
            }
        }
    }

    func search(_ query: String, limit: Int = 5, done: @escaping ([RagHit]) -> Void) {
        queue.async { [weak self] in
            guard let self else { return done([]) }
            // Hybrid rerank over a wider BM25 candidate pool (mirrors C# SearchAsync);
            // with no Ollama the reranker returns the candidates in BM25 order.
            let known = self.embeddings.count
            var hits = self.index.searchWithReranker(query, limit: limit)
            // A purge in flight wins over the snapshot that has not swapped yet:
            // stale chunks never reach a prompt.
            if !self.purging.isEmpty {
                hits = hits.filter { hit in
                    !self.purging.contains { p in hit.chunk.path == p || hit.chunk.path.hasPrefix(p + "/") }
                }
            }
            // Freshly computed embeddings are worth the write: they survive restarts.
            if self.embeddings.count != known { self.save() }
            done(hits)
        }
    }

    /// Drops the saved index and everything in memory, and stops watching.
    func reset(done: (() -> Void)? = nil) {
        watcher.stop()
        watchedRoots.set([])
        queue.async { [weak self] in
            guard let self else { done?(); return }
            self.stamps = [:]
            self.embeddings = [:]
            self.purging = []
            self.folders = []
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

    // MARK: - Live status for the UI (hops to the main thread)

    private func reportStart() {
        DispatchQueue.main.async { Settings.shared.ragIndexDidStart() }
    }

    private func reportProgress(done: Int, total: Int) {
        guard total > 0 else { return }
        DispatchQueue.main.async { Settings.shared.ragIndexProgress(done: done, total: total) }
    }

    private func reportFinish() {
        DispatchQueue.main.async { Settings.shared.ragIndexDidFinish() }
    }
}
