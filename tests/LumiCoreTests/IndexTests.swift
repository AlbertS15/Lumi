import XCTest
@testable import LumiCore

/// The live index: path filtering rules, per-file stamps and their diff, purge and
/// root-keep math, the thread-safe snapshot box, the debouncer, and a real on-disk
/// walk with atomic rewrites. Everything here is pure Logic — no FSEvents, no UI.
final class IndexTests: XCTestCase {
    // MARK: - Filtering rules

    func testJunkDirectoriesAreSkipped() {
        for name in [".git", ".build", ".DS_Store", ".venv", "node_modules", "build", "obj", "bin", "dist", "__pycache__", "DerivedData"] {
            XCTAssertTrue(IndexRules.isSkippedEntry(name), name)
        }
        for name in ["src", "build2", "builds", "my.module", "Sources", "Documents"] {
            XCTAssertFalse(IndexRules.isSkippedEntry(name), name)
        }
    }

    func testFileFilters() {
        for path in ["/x/notes.md", "/x/notes.MD", "/x/code.swift", "/x/data.json", "/x/script.py", "/x/report.txt", "/x/Page.cs"] {
            XCTAssertTrue(IndexRules.isIndexableFile(path), path)
        }
        // Binaries and unknown formats never enter the index.
        for path in ["/x/photo.png", "/x/doc.pdf", "/x/app.bin", "/x/lib.dylib", "/x/archive.zip", "/x/noext"] {
            XCTAssertFalse(IndexRules.isIndexableFile(path), path)
        }
        // The size cap: known oversized files are out, the rest is fine.
        XCTAssertTrue(IndexRules.isIndexableFile("/x/big.md", size: IndexRules.maxFileBytes))
        XCTAssertFalse(IndexRules.isIndexableFile("/x/big.md", size: IndexRules.maxFileBytes + 1))
        XCTAssertTrue(IndexRules.isIndexableFile("/x/small.md", size: 10))
    }

    // MARK: - On-disk walk

    private var tmp: URL!

    override func setUpWithError() throws {
        tmp = FileManager.default.temporaryDirectory
            .appendingPathComponent("lumi-index-\(UUID().uuidString)")
        try FileManager.default.createDirectory(at: tmp, withIntermediateDirectories: true)
    }

    override func tearDownWithError() throws {
        try? FileManager.default.removeItem(at: tmp)
    }

    private func write(_ relative: String, _ text: String) throws -> String {
        let url = tmp.appendingPathComponent(relative)
        try FileManager.default.createDirectory(at: url.deletingLastPathComponent(), withIntermediateDirectories: true)
        try text.data(using: .utf8)!.write(to: url)
        return url.path
    }

    func testWalkCollectsTextFilesAndSkipsJunk() throws {
        let keep1 = try write("notes.md", "hello")
        let keep2 = try write("src/main.swift", "let x = 1")
        let keep3 = try write("nested/deep/data.json", "{}")
        try write(".git/config", "[core]")               // hidden directory
        try write(".hidden.md", "no")                    // hidden file at any depth
        try write("node_modules/pkg/readme.md", "no")    // junk directory
        try write("build/out.md", "no")
        try write("DerivedData/Cache.md", "no")
        try write("__pycache__/x.md", "no")
        try write("picture.png", "not text by extension")

        let walked = Set(Logic.walkFiles(roots: [tmp.path]))
        // The walker resolves roots to their real spelling (/var → /private/var),
        // so expectations go through the same normalization.
        let keep = [keep1, keep2, keep3].compactMap(Logic.realPath)
        XCTAssertEqual(walked, Set(keep))
    }

    func testWalkOfMissingRootIsEmpty() {
        XCTAssertEqual(Logic.walkFiles(roots: ["/lumi/no/such/path"]), [])
    }

    func testWalkOfASingleFileRoot() throws {
        let file = try write("solo.md", "one file")
        XCTAssertEqual(Logic.walkFiles(roots: [file]), [Logic.realPath(file)].compactMap { $0 })
    }

    // MARK: - Stamps and diff

    func testStampDiffClassifiesEverything() {
        let old: [String: FileStamp] = [
            "/a/kept.md": FileStamp(mtime: 100, size: 10),
            "/a/changed.md": FileStamp(mtime: 100, size: 10),
            "/a/gone.md": FileStamp(mtime: 100, size: 10),
        ]
        let new: [String: FileStamp] = [
            "/a/kept.md": FileStamp(mtime: 100, size: 10),
            "/a/changed.md": FileStamp(mtime: 200, size: 20),
            "/a/fresh.md": FileStamp(mtime: 300, size: 5),
        ]
        let diff = IndexMath.diff(old: old, new: new)
        XCTAssertEqual(Set(diff.kept), ["/a/kept.md"])
        XCTAssertEqual(Set(diff.changed), ["/a/changed.md", "/a/fresh.md"])
        XCTAssertEqual(Set(diff.removed), ["/a/gone.md"])
    }

    /// Xcode, VS Code and vim save by writing a temp file and renaming it over the
    /// target: same path, new inode. mtime + size must catch it.
    func testAtomicRewriteIsDetectedAsChange() throws {
        let path = try write("doc.md", String(repeating: "old ", count: 40))
        func stamp() -> FileStamp? {
            guard let attrs = try? FileManager.default.attributesOfItem(atPath: path),
                  let mtime = attrs[.modificationDate] as? Date,
                  let size = attrs[.size] as? Int else { return nil }
            return FileStamp(mtime: mtime.timeIntervalSince1970, size: size)
        }
        let before = try XCTUnwrap(stamp())

        // The atomic-save dance: temp file + rename over the target.
        let tmpURL = URL(fileURLWithPath: path + ".tmp")
        try String(repeating: "new content ", count: 35).data(using: .utf8)!.write(to: tmpURL)
        _ = try FileManager.default.replaceItemAt(URL(fileURLWithPath: path), withItemAt: tmpURL)

        let after = try XCTUnwrap(stamp())
        XCTAssertNotEqual(before, after, "atomic rewrite must change the stamp")
        let diff = IndexMath.diff(old: [path: before], new: [path: after])
        XCTAssertEqual(diff.changed, [path])
        XCTAssertTrue(diff.removed.isEmpty)
    }

    /// A same-size touch (content swap of equal length) still differs by mtime.
    func testSameSizeRewriteIsDetectedByMtime() throws {
        let path = try write("even.md", "aaaa")
        let before = try XCTUnwrap(try? FileManager.default.attributesOfItem(atPath: path)[.modificationDate] as? Date)
        // Ensure the mtime actually moves (coarse timestamps on some filesystems).
        Thread.sleep(forTimeInterval: 1.1)
        try "bbbb".data(using: .utf8)!.write(to: URL(fileURLWithPath: path))
        let after = try XCTUnwrap(try? FileManager.default.attributesOfItem(atPath: path)[.modificationDate] as? Date)
        let diff = IndexMath.diff(
            old: [path: FileStamp(mtime: before.timeIntervalSince1970, size: 4)],
            new: [path: FileStamp(mtime: after.timeIntervalSince1970, size: 4)])
        XCTAssertEqual(diff.changed, [path])
    }

    // MARK: - Purge and roots

    private struct TChunk: PathedChunk {
        let p: String
        var indexPath: String { p }
    }

    func testPurgeRemovesFileAndWholeFolder() {
        let chunks = [
            TChunk(p: "/proj/a.md"),
            TChunk(p: "/proj/sub/b.md"),
            TChunk(p: "/proj/sub/deep/c.md"),
            TChunk(p: "/other/d.md"),
        ]
        // One file out.
        XCTAssertEqual(IndexMath.purge(chunks, path: "/proj/a.md").map(\.indexPath), ["/proj/sub/b.md", "/proj/sub/deep/c.md", "/other/d.md"])
        // A whole folder out, at any depth.
        XCTAssertEqual(IndexMath.purge(chunks, path: "/proj/sub").map(\.indexPath), ["/proj/a.md", "/other/d.md"])
        // A prefix that merely looks similar must survive ("/proj/sub2" is not "/proj/sub").
        let tricky = [TChunk(p: "/proj/sub2/e.md")]
        XCTAssertEqual(IndexMath.purge(tricky, path: "/proj/sub").map(\.indexPath), ["/proj/sub2/e.md"])
    }

    func testKeepRootsDropsChunksOfRemovedFolders() {
        let chunks = [TChunk(p: "/one/a.md"), TChunk(p: "/two/sub/b.md"), TChunk(p: "/three/c.md")]
        XCTAssertEqual(IndexMath.keepRoots(chunks, roots: ["/one", "/three"]).map(\.indexPath), ["/one/a.md", "/three/c.md"])
        // An empty root list empties the snapshot.
        XCTAssertTrue(IndexMath.keepRoots(chunks, roots: []).isEmpty)
    }

    // MARK: - Thread-safe snapshot box

    /// Readers must always see a whole snapshot while writers swap new ones —
    /// this test exists for Thread Sanitizer; the assertions are the best-effort
    /// functional counterpart.
    func testAtomicBoxUnderConcurrentReadsAndWrites() {
        let box = AtomicBox([TChunk(p: "/start/a.md")])
        let group = DispatchGroup()
        let queue = DispatchQueue(label: "index-tests.concurrent", attributes: .concurrent)
        for writer in 0..<8 {
            group.enter()
            queue.async {
                defer { group.leave() }
                for i in 0..<50 {
                    box.set([TChunk(p: "/w\(writer)/f\(i).md"), TChunk(p: "/w\(writer)/g\(i).md")])
                    let snapshot = box.get()
                    // A reader never sees a torn snapshot: always exactly 2 chunks.
                    XCTAssertEqual(snapshot.count, 2)
                }
            }
        }
        for _ in 0..<4 {
            group.enter()
            queue.async {
                defer { group.leave() }
                for _ in 0..<200 { _ = box.get() }
            }
        }
        XCTAssertEqual(group.wait(timeout: .now() + 10), .success, "concurrent workers deadlocked")
    }

    // MARK: - Debouncer

    func testDebouncerFiresOnceWithTheLastBlock() {
        let debouncer = Debouncer(window: 0.05, queue: DispatchQueue(label: "index-tests.debouncer"))
        let exp = expectation(description: "fired once")
        var fired: [Int] = []
        let lock = NSLock()
        for i in 0..<5 {
            debouncer.trigger {
                lock.lock(); fired.append(i); lock.unlock()
                exp.fulfill()
            }
        }
        waitForExpectations(timeout: 2)
        lock.lock(); let result = fired; lock.unlock()
        XCTAssertEqual(result, [4], "only the last trigger must run")
    }

    func testDebouncerCancelDropsThePendingCall() {
        let debouncer = Debouncer(window: 0.05, queue: DispatchQueue(label: "index-tests.debouncer"))
        debouncer.trigger { XCTFail("a cancelled call must not run") }
        debouncer.cancel()
        Thread.sleep(forTimeInterval: 0.2) // longer than the window
    }

    func testDebouncerFiresAgainAfterAFiredCycle() {
        let debouncer = Debouncer(window: 0.03, queue: DispatchQueue(label: "index-tests.debouncer"))
        let second = expectation(description: "second cycle fired")
        var round = 0
        debouncer.trigger { round += 1 }
        DispatchQueue.global().asyncAfter(deadline: .now() + 0.15) {
            debouncer.trigger { second.fulfill() }
        }
        waitForExpectations(timeout: 2)
        XCTAssertGreaterThanOrEqual(round, 1)
    }
}
