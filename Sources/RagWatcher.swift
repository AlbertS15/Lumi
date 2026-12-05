// Live file watching for the local RAG index (macOS): an FSEvents stream over the
// indexed roots, a debounced fire so a save burst or `git checkout` cannot storm the
// index, and a periodic mtime sweep for mounts that never deliver FSEvents (network
// volumes, some editors' atomic saves). All stream state is queue-confined.
//
// The pure rules (filters, stamps, diff, purge) live in Logic.swift and are covered
// by tests/LumiCoreTests; this file is only the OS plumbing.

import Foundation

final class RagWatcher {
    /// Event coalescing window: one refresh after the last event of a burst.
    static let debounceWindow: TimeInterval = 0.4
    /// Latency handed to FSEvents itself.
    static let latency: TimeInterval = 0.3
    /// Metadata sweep for volumes that never deliver FSEvents.
    static let sweepInterval: TimeInterval = 30

    private let queue = DispatchQueue(label: "lumi.rag.watcher", qos: .utility)
    private let fireQueue = DispatchQueue(label: "lumi.rag.watcher.fire", qos: .utility)
    private let debouncer: Debouncer
    private var stream: FSEventStreamRef?
    private var sweep: DispatchSourceTimer?
    private var roots: [String] = []

    /// Watched paths changed; fires on `fireQueue` at most once per quiet window.
    var onEvents: (() -> Void)?
    /// A watched root disappeared (deleted or renamed away); fires on `queue` at once,
    /// so the store can drop its chunks from the active snapshot immediately.
    var onRootRemoved: ((String) -> Void)?

    init(debounceWindow: TimeInterval = RagWatcher.debounceWindow) {
        debouncer = Debouncer(window: debounceWindow, queue: fireQueue)
    }

    /// Watches `roots` (replacing any previous set). Empty list — just stops.
    func start(roots newRoots: [String]) {
        queue.async { [weak self] in
            guard let self else { return }
            self.stopLocked()
            self.roots = newRoots
            guard !newRoots.isEmpty else { return }
            self.startStream()
            self.startSweep()
        }
    }

    /// Stops the stream and the sweep and drops everything. Safe from any queue.
    func stop() {
        queue.async { [weak self] in self?.stopLocked() }
    }

    // MARK: - Stream plumbing (watcher queue only)

    private func stopLocked() {
        debouncer.cancel()
        sweep?.cancel()
        sweep = nil
        if let stream {
            FSEventStreamStop(stream)
            FSEventStreamInvalidate(stream)
            FSEventStreamRelease(stream)
            self.stream = nil
        }
    }

    private func startStream() {
        // The store owns the watcher for its whole lifetime; the stream holds an
        // unretained reference, and stopLocked() runs before the stream could dangle.
        var context = FSEventStreamContext(
            version: 0,
            info: Unmanaged.passUnretained(self).toOpaque(),
            retain: nil, release: nil, copyDescription: nil)
        guard let stream = FSEventStreamCreate(
            kCFAllocatorDefault,
            { _, info, count, paths, flags, _ in
                guard let info else { return }
                // eventPaths is the CFArrayRef itself, not a pointer to one.
                let cfList = unsafeBitCast(paths, to: CFArray.self)
                let watcher = Unmanaged<RagWatcher>.fromOpaque(info).takeUnretainedValue()
                var eventPaths: [String] = []
                let list = cfList as NSArray
                for i in 0..<list.count {
                    if let p = list[i] as? String { eventPaths.append(p) }
                }
                let eventFlags = (0..<Int(count)).map { flags[$0] }
                watcher.receive(eventPaths, flags: eventFlags)
            },
            &context,
            roots as CFArray,
            FSEventStreamEventId(kFSEventStreamEventIdSinceNow),
            Self.latency,
            FSEventStreamCreateFlags(kFSEventStreamCreateFlagFileEvents | kFSEventStreamCreateFlagWatchRoot)
        ) else { return } // no stream — the periodic sweep still keeps the index fresh
        FSEventStreamSetDispatchQueue(stream, queue)
        guard FSEventStreamStart(stream) else {
            FSEventStreamInvalidate(stream)
            FSEventStreamRelease(stream)
            return
        }
        self.stream = stream
    }

    private func startSweep() {
        let timer = DispatchSource.makeTimerSource(queue: queue)
        timer.schedule(deadline: .now() + Self.sweepInterval, repeating: Self.sweepInterval)
        timer.setEventHandler { [weak self] in
            // A plain refresh: the stat walk finds what FSEvents never reported.
            self?.debouncer.trigger { [weak self] in self?.onEvents?() }
        }
        timer.resume()
        sweep = timer
    }

    private func receive(_ eventPaths: [String], flags: [FSEventStreamEventFlags]) {
        let watched = roots
        // A watched root that vanished must leave the snapshot without waiting for
        // the debounce window — stale chunks must never reach a prompt.
        for (i, path) in eventPaths.enumerated() {
            let flag = flags[i]
            let rootChanged = flag & FSEventStreamEventFlags(kFSEventStreamEventFlagRootChanged) != 0
            let removed = flag & FSEventStreamEventFlags(kFSEventStreamEventFlagItemRemoved) != 0
            let isWatchedRoot = watched.contains(path)
            if isWatchedRoot, rootChanged || removed {
                queue.async { [weak self] in self?.onRootRemoved?(path) }
                continue
            }
        }
        // Everything else — edits, creations, renames inside the trees — coalesces
        // into one incremental refresh.
        let relevant = eventPaths.contains { path in
            watched.contains { root in path == root || path.hasPrefix(root + "/") }
        }
        guard relevant || eventPaths.isEmpty else { return } // ignore neighbours' noise
        debouncer.trigger { [weak self] in self?.onEvents?() }
    }
}
