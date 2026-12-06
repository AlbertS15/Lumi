// Hybrid reranker for the local RAG: reorders the BM25 candidates by cosine
// similarity of embeddings from a local Ollama (nomic-embed-text or another
// small embedding model). Every failure — Ollama not running, model not
// pulled, timeout — is silent and fast: the pure BM25 order is returned, no
// errors, no UI delays. Runs on the RagStore queue only (queue-confined state).

import Foundation

final class RagOllamaReranker: RagReranker {
    /// Embedding models tried in order against /api/tags; the first installed one wins.
    static let preferredModels = ["nomic-embed-text", "mxbai-embed-large", "all-minilm", "snowflake-arctic-embed"]
    /// How long one HTTP call may take before the fallback kicks in.
    static let httpTimeout: TimeInterval = 4
    /// How many BM25 candidates get re-ranked.
    static let candidateLimit = 20

    /// Test hook: a mock Ollama can point the reranker elsewhere. getenv, not
    /// ProcessInfo.environment — the latter is a start-time snapshot and never
    /// sees setenv from tests.
    static var baseURL: String {
        if let raw = getenv("LUMI_OLLAMA_URL"), let value = String(validatingCString: raw), !value.isEmpty {
            return value
        }
        return "http://127.0.0.1:11434"
    }

    /// The embedding cache (RagStore). Its accessors are queue-confined; the
    /// reranker is only ever called from that same queue.
    private weak var cache: RagEmbeddingCache?
    /// Probe result: a found model (or nil when nothing is usable) and when it was checked.
    private var probe: (model: String?, at: Date)?

    init(cache: RagEmbeddingCache? = nil) {
        self.cache = cache
    }

    /// RagReranker: never throws, never blocks longer than httpTimeout.
    func rerank(query: String, hits: [RagHit]) -> [RagHit] {
        tryRerank(query: query, hits: hits) ?? hits
    }

    /// nil when the embeddings are unavailable (no Ollama, no model, timeout).
    func tryRerank(query: String, hits: [RagHit]) -> [RagHit]? {
        guard hits.count > 1, let model = availableModel() else { return nil }

        // Cached chunk embeddings first; only the missing ones go over the wire.
        var vectors = [RagHit: [Float]](minimumCapacity: hits.count)
        var missing: [RagHit] = []
        for hit in hits {
            if let v = cache?.cachedEmbedding(for: hit.chunk) {
                vectors[hit] = v
            } else {
                missing.append(hit)
            }
        }
        if !missing.isEmpty {
            let texts = [query] + missing.map { $0.chunk.text }
            guard let embeddings = Self.embed(texts: texts, model: model), embeddings.count == texts.count,
                  let queryVector = embeddings.first else { return nil }
            for (i, hit) in missing.enumerated() {
                let v = embeddings[i + 1]
                vectors[hit] = v
                cache?.storeEmbedding(for: hit.chunk, v)
            }
            return Self.order(queryVector: queryVector, hits: hits, vectors: vectors)
        }
        // All cached: still need the query embedding.
        guard let embeddings = Self.embed(texts: [query], model: model), let queryVector = embeddings.first else { return nil }
        return Self.order(queryVector: queryVector, hits: hits, vectors: vectors)
    }

    /// Sorts by cosine similarity to the query, stable on ties (BM25 order wins).
    private static func order(queryVector: [Float], hits: [RagHit], vectors: [RagHit: [Float]]) -> [RagHit] {
        var sims: [(index: Int, sim: Double)] = []
        sims.reserveCapacity(hits.count)
        for (i, hit) in hits.enumerated() {
            sims.append((i, cosine(queryVector, vectors[hit] ?? [])))
        }
        sims.sort { a, b in
            a.sim == b.sim ? a.index < b.index : a.sim > b.sim
        }
        return sims.map { hits[$0.index] }
    }

    static func cosine(_ a: [Float], _ b: [Float]) -> Double {
        guard a.count == b.count, !a.isEmpty else { return -1 }
        var dot: Double = 0, na: Double = 0, nb: Double = 0
        for i in 0..<a.count {
            dot += Double(a[i]) * Double(b[i])
            na += Double(a[i]) * Double(a[i])
            nb += Double(b[i]) * Double(b[i])
        }
        guard na > 0, nb > 0 else { return -1 }
        return dot / (sqrt(na) * sqrt(nb))
    }

    /// The first installed embedding model from /api/tags; the probe is cached:
    /// 10 minutes on success, 60 s on failure, so a dead Ollama costs one cheap
    /// call per minute at most.
    private func availableModel() -> String? {
        if let probe, Date().timeIntervalSince(probe.at) < (probe.model != nil ? 600 : 60) {
            return probe.model
        }
        var request = URLRequest(url: URL(string: Self.baseURL + "/api/tags")!)
        request.timeoutInterval = Self.httpTimeout
        guard let data = Self.syncData(request),
              let obj = try? JSONSerialization.jsonObject(with: data) as? [String: Any],
              let models = obj["models"] as? [[String: Any]] else {
            probe = (nil, Date())
            return nil
        }
        let installed = models.compactMap { $0["name"] as? String }
        let found = Self.preferredModels.first { preferred in
            installed.contains { $0 == preferred || $0.hasPrefix(preferred + ":") }
        }
        probe = (found, Date())
        return found
    }

    /// POST /api/embed {model, input: [...]} → embeddings[[Float]]; nil on any failure.
    static func embed(texts: [String], model: String) -> [[Float]]? {
        guard let body = try? JSONSerialization.data(withJSONObject: ["model": model, "input": texts]) else { return nil }
        var request = URLRequest(url: URL(string: baseURL + "/api/embed")!)
        request.timeoutInterval = httpTimeout
        request.httpMethod = "POST"
        request.setValue("application/json", forHTTPHeaderField: "Content-Type")
        request.httpBody = body
        guard let data = syncData(request),
              let obj = try? JSONSerialization.jsonObject(with: data) as? [String: Any],
              let raw = obj["embeddings"] as? [[Double]] else { return nil }
        return raw.map { $0.map { Float($0) } }
    }

    /// Synchronous GET/POST with a hard timeout; the late response of a timed-out
    /// task is simply dropped.
    private static func syncData(_ request: URLRequest) -> Data? {
        final class Box { var data: Data? }
        let box = Box()
        let sem = DispatchSemaphore(value: 0)
        let task = URLSession.shared.dataTask(with: request) { data, response, _ in
            if let http = response as? HTTPURLResponse, (200..<300).contains(http.statusCode) { box.data = data }
            sem.signal()
        }
        task.resume()
        if sem.wait(timeout: .now() + request.timeoutInterval + 0.5) == .timedOut { return nil }
        return box.data
    }
}

/// Queue-confined embedding cache the reranker reads through. Implemented by RagStore;
/// the methods must be called from the store's own queue.
protocol RagEmbeddingCache: AnyObject {
    func cachedEmbedding(for chunk: RagChunk) -> [Float]?
    func storeEmbedding(for chunk: RagChunk, _ vector: [Float])
}
