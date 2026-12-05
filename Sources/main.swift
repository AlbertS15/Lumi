// Lumi — Spotlight-style launcher: finds apps and files, and asks Claude.
// Option+Space opens the panel. Built by build.sh with swiftc, no Xcode project.

import AppKit
import Carbon.HIToolbox
import Combine
import ServiceManagement
import SwiftUI

// MARK: - Search results

struct Hit: Identifiable, Equatable {
    let id: String
    let name: String
    let path: String
    let isApp: Bool

    var url: URL { URL(fileURLWithPath: path) }
    var subtitle: String {
        let dir = (path as NSString).deletingLastPathComponent
        return dir.replacingOccurrences(of: NSHomeDirectory(), with: "~")
    }
}

/// Wraps NSMetadataQuery, the same index Spotlight reads.
final class FileSearch: NSObject {
    private var query: NSMetadataQuery?
    private var pending: DispatchWorkItem?
    private var term = ""
    var onResults: ([Hit]) -> Void = { _ in }

    func search(_ text: String) {
        pending?.cancel()
        stop()
        let term = text.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !term.isEmpty else {
            onResults([])
            return
        }
        let work = DispatchWorkItem { [weak self] in self?.start(term) }
        pending = work
        DispatchQueue.main.asyncAfter(deadline: .now() + 0.12, execute: work)
    }

    private func start(_ term: String) {
        self.term = term.lowercased()
        let escaped = term.replacingOccurrences(of: "\\", with: "\\\\").replacingOccurrences(of: "\"", with: "\\\"")
        let string = "kMDItemDisplayName == \"*\(escaped)*\"cd || kMDItemTextContent == \"\(escaped)*\"cdw"
        guard let predicate = NSPredicate(fromMetadataQueryString: string) else { return }

        let q = NSMetadataQuery()
        q.predicate = predicate
        q.searchScopes = [NSMetadataQueryLocalComputerScope]
        q.sortDescriptors = [NSSortDescriptor(key: "kMDItemLastUsedDate", ascending: false)]
        NotificationCenter.default.addObserver(self, selector: #selector(update), name: .NSMetadataQueryDidUpdate, object: q)
        NotificationCenter.default.addObserver(self, selector: #selector(finish), name: .NSMetadataQueryDidFinishGathering, object: q)
        query = q
        q.start()
    }

    @objc private func update() { publish() }

    @objc private func finish() {
        publish()
        query?.stop()
    }

    private func publish() {
        guard let q = query else { return }
        q.disableUpdates()
        var apps: [Hit] = []
        var files: [Hit] = []
        var seen = Set<String>()
        for i in 0..<min(q.resultCount, 400) {
            guard let item = q.result(at: i) as? NSMetadataItem,
                  let path = item.value(forAttribute: NSMetadataItemPathKey) as? String,
                  !seen.contains(path),
                  !Self.isNoise(path)
            else { continue }
            seen.insert(path)
            let name = (item.value(forAttribute: NSMetadataItemDisplayNameKey) as? String) ?? (path as NSString).lastPathComponent
            let type = item.value(forAttribute: "kMDItemContentType") as? String
            let isApp = type == "com.apple.application-bundle"
            let hit = Hit(id: path, name: isApp ? name.replacingOccurrences(of: ".app", with: "") : name, path: path, isApp: isApp)
            if isApp { apps.append(hit) } else { files.append(hit) }
        }
        q.enableUpdates()
        // Name matches first, as Spotlight does; the sort is stable, so recency holds within each group.
        let named = { (h: Hit) in h.name.lowercased().contains(self.term) }
        files = files.filter(named) + files.filter { !named($0) }
        onResults(Array(apps.prefix(5)) + Array(files.prefix(12 - min(apps.count, 5))))
    }

    /// System and app-internal files Spotlight keeps out of its own results.
    static func isNoise(_ path: String) -> Bool { Logic.isNoise(path) }

    func stop() {
        // A debounced start that hasn't fired yet must not open a query under an open answer.
        pending?.cancel()
        pending = nil
        if let q = query {
            q.stop()
            NotificationCenter.default.removeObserver(self, name: nil, object: q)
        }
        query = nil
    }
}

// MARK: - Settings

/// The models the picker offers; `auto` leaves the choice to Claude Code's own default.
enum ClaudeModel: String, CaseIterable, Identifiable {
    case auto = "", haiku, sonnet, opus, fable

    var id: String { rawValue }

    var title: String {
        switch self {
        case .auto: return S.modelAuto
        case .haiku: return "Haiku"
        case .sonnet: return "Sonnet"
        case .opus: return "Opus"
        case .fable: return "Fable"
        }
    }

    var note: String {
        switch self {
        case .auto: return S.noteAuto
        case .haiku: return S.noteHaiku
        case .sonnet: return S.noteSonnet
        case .opus: return S.noteOpus
        case .fable: return S.noteFable
        }
    }
}

/// A model on any OpenAI-compatible service. The API key lives in the Keychain under `id`.
struct Connection: Codable, Identifiable, Equatable {
    var id = UUID()
    var name: String
    var baseURL: String
    var model: String
}

/// Ready-made addresses for the add-connection form.
enum ServicePreset: String, CaseIterable, Identifiable {
    case openRouter, openAI, deepSeek, groq, mistral, yandex, gigaChat, ollama, lmStudio, other

    var id: String { rawValue }

    var title: String {
        switch self {
        case .openRouter: return "OpenRouter"
        case .openAI: return "OpenAI"
        case .deepSeek: return "DeepSeek"
        case .groq: return "Groq"
        case .mistral: return "Mistral"
        case .yandex: return "YandexGPT"
        case .gigaChat: return "GigaChat"
        case .ollama: return S.presetOllama
        case .lmStudio: return S.presetLmstudio
        case .other: return S.presetOther
        }
    }

    var baseURL: String {
        switch self {
        case .openRouter: return "https://openrouter.ai/api/v1"
        case .openAI: return "https://api.openai.com/v1"
        case .deepSeek: return "https://api.deepseek.com"
        case .groq: return "https://api.groq.com/openai/v1"
        case .mistral: return "https://api.mistral.ai/v1"
        case .yandex: return "https://ai.api.cloud.yandex.net/v1"
        case .gigaChat: return "https://api.giga.chat/v1"
        case .ollama: return "http://127.0.0.1:11434/v1"
        case .lmStudio: return "http://localhost:1234/v1"
        case .other: return ""
        }
    }

    var modelHint: String {
        switch self {
        case .openRouter: return S.hintExample("openai/gpt-4o")
        case .openAI: return S.hintExample("gpt-4o")
        case .deepSeek: return S.hintExample("deepseek-flash")
        case .groq: return S.hintExample("llama-3.3-70b-versatile")
        case .mistral: return S.hintExample("mistral-large-latest")
        case .yandex: return S.hintExample("gpt://b1g…/yandexgpt")
        case .gigaChat: return S.hintExample("GigaChat-2")
        case .ollama: return S.hintExample("llama3.2")
        case .lmStudio: return S.hintLoadedModel
        case .other: return S.hintModelName
        }
    }

    var needsKey: Bool { self != .ollama && self != .lmStudio }
}

/// Generic-password items in the login Keychain, one per connection.
enum Keychain {
    private static let service = "io.github.alberts15.claudelight"

    @discardableResult
    static func set(_ key: String, for id: UUID) -> Bool {
        delete(id)
        guard !key.isEmpty else { return true }
        let item: [String: Any] = [
            kSecClass as String: kSecClassGenericPassword,
            kSecAttrService as String: service,
            kSecAttrAccount as String: id.uuidString,
            kSecValueData as String: Data(key.utf8),
        ]
        // A locked or unavailable keychain must not silently swallow the key: the connection
        // would then save without it and every request would fail with a bare 401.
        return SecItemAdd(item as CFDictionary, nil) == errSecSuccess
    }

    static func get(_ id: UUID) -> String? {
        let query: [String: Any] = [
            kSecClass as String: kSecClassGenericPassword,
            kSecAttrService as String: service,
            kSecAttrAccount as String: id.uuidString,
            kSecReturnData as String: true,
        ]
        var out: AnyObject?
        guard SecItemCopyMatching(query as CFDictionary, &out) == errSecSuccess, let data = out as? Data else { return nil }
        return String(data: data, encoding: .utf8)
    }

    static func delete(_ id: UUID) {
        let query: [String: Any] = [
            kSecClass as String: kSecClassGenericPassword,
            kSecAttrService as String: service,
            kSecAttrAccount as String: id.uuidString,
        ]
        SecItemDelete(query as CFDictionary)
    }
}

/// What answers a question: a Claude model through Claude Code, or a connection.
/// Gemini models through the person's own Google login in Gemini CLI; `auto` leaves the choice to the CLI.
enum GeminiModel: String, CaseIterable, Identifiable {
    case auto = "", pro = "gemini-3.1-pro-preview", flash = "gemini-3.8-flash", lite = "gemini-3.1-flash-lite"

    var id: String { rawValue }

    var title: String {
        switch self {
        case .auto: return "Gemini"
        case .pro: return "Gemini 3.1 Pro"
        case .flash: return "Gemini 3.8 Flash"
        case .lite: return "Gemini 3.1 Flash-Lite"
        }
    }

    var note: String {
        switch self {
        case .auto: return S.noteGeminiAuto
        case .pro: return S.noteOpus
        case .flash: return S.noteSonnet
        case .lite: return S.noteHaiku
        }
    }
}

enum Choice: Hashable {
    case claude(ClaudeModel)
    case gemini(GeminiModel)
    case codex
    case opencode
    case custom(UUID)

    var stored: String {
        switch self {
        case let .claude(m): return "claude:" + m.rawValue
        case let .gemini(m): return "gemini:" + m.rawValue
        case .codex: return "codex:"
        case .opencode: return "opencode:"
        case let .custom(id): return "custom:" + id.uuidString
        }
    }

    init(stored: String) {
        if stored.hasPrefix("custom:"), let id = UUID(uuidString: String(stored.dropFirst(7))) {
            self = .custom(id)
        } else if stored.hasPrefix("codex:") {
            self = .codex
        } else if stored.hasPrefix("opencode:") {
            self = .opencode
        } else if stored.hasPrefix("gemini:") {
            self = .gemini(GeminiModel(rawValue: String(stored.dropFirst(7))) ?? .auto)
        } else {
            let raw = stored.hasPrefix("claude:") ? String(stored.dropFirst(7)) : stored
            self = .claude(ClaudeModel(rawValue: raw) ?? .auto)
        }
    }
}

// MARK: - Roles

/// The Markdown a copy of an answer holds: model, role, sources, the question as a quote and the answer,
/// with a partial marker for an interrupted or still-streaming reply. Pure logic, no UI.
enum MarkdownReport {
    static func make(question: String, model: String, role: String, sources: [String], answer: String, partial: Bool) -> String {
        var md = "**\(S.mdModel):** \(model) · **\(S.mdRole):** \(role)\n"
        if !sources.isEmpty { md += "**\(S.mdSources):** \(sources.joined(separator: ", "))\n" }
        md += "\n> \(question.replacingOccurrences(of: "\n", with: "\n> "))\n\n---\n\n\(answer)"
        if partial { md += "\n\n*\(S.mdPartial)*" }
        return md
    }
}

/// A system role: extra instructions every request made with it carries. "" adds nothing beyond Lumi's own prompt.
struct RolePreset: Hashable, Identifiable {
    let id: String
    let title: String
    let prompt: String
}

enum RolePresets {
    static let builtIn: [RolePreset] = [
        RolePreset(id: "default", title: S.roleDefault, prompt: ""),
        RolePreset(id: "code-review", title: S.roleCodeReview, prompt:
            "You are doing a code review. Point out real bugs, security issues and edge cases first, style second. " +
            "Quote the exact line and suggest a concrete fix for every issue. If the code is fine, say so plainly."),
        RolePreset(id: "fix-refactor", title: S.roleFixRefactor, prompt:
            "You fix and refactor code. Give the corrected code first, as a complete snippet ready to paste, " +
            "then one or two sentences on what you changed and why."),
        RolePreset(id: "concise", title: S.roleConcise, prompt:
            "Answer in at most two short sentences. No preamble, no lists; code only if the user pasted code."),
        RolePreset(id: "translate", title: S.roleTranslate, prompt:
            "Translate the user's text. Detect the source language; with no target language named, translate Russian " +
            "to English and anything else to Russian. Reply with the translation only, nothing else."),
    ]

    /// The Lumi config that overrides and extends the built-in roles.
    static var configURL: URL {
        FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask)[0]
            .appendingPathComponent("Lumi/roles.json")
    }

    /// Reads the config: {"roles": [{"id", "title", "prompt"}]}. A built-in id overrides that role
    /// (title or prompt), a new id appends it; everything the config doesn't mention stays as built in.
    static func load() -> [RolePreset] {
        var roles = builtIn
        guard let data = try? Data(contentsOf: configURL),
              let obj = try? JSONSerialization.jsonObject(with: data) as? [String: Any],
              let items = obj["roles"] as? [[String: Any]] else { return roles }
        for item in items {
            guard let id = item["id"] as? String, !id.isEmpty,
                  let title = item["title"] as? String, !title.isEmpty else { continue }
            let role = RolePreset(id: id, title: title, prompt: item["prompt"] as? String ?? "")
            if let i = roles.firstIndex(where: { $0.id == id }) { roles[i] = role } else { roles.append(role) }
        }
        return roles
    }
}

/// Choices kept across launches and shared by the panel, the welcome window and the menu.
final class Settings: ObservableObject {
    static let shared = Settings()

    @Published var choice: Choice {
        didSet { UserDefaults.standard.set(choice.stored, forKey: "model") }
    }
    /// Whether results offer "Ask in ChatGPT" (opens chatgpt.com on the person's own login).
    @Published var showsChatGPT: Bool {
        didSet { UserDefaults.standard.set(showsChatGPT, forKey: "showsChatGPT") }
    }
    /// The active role (a RolePresets id); a change mid-answer applies to the next request only.
    @Published var roleID: String {
        didSet { UserDefaults.standard.set(roleID, forKey: "role") }
    }
    /// Folders indexed for the local RAG ("ask my files"); a change schedules a reindex.
    @Published var ragFolders: [String] {
        didSet {
            guard ragFolders != oldValue else { return }
            UserDefaults.standard.set(ragFolders, forKey: "ragFolders")
            RagStore.shared.update(folders: ragFolders)
        }
    }
    /// Live knowledge-base status for the welcome window: a background refresh runs now.
    @Published private(set) var ragIndexing = false
    /// Per-file progress of that refresh.
    @Published private(set) var ragIndexDone = 0
    @Published private(set) var ragIndexTotal = 0
    /// Shown for a moment after a refresh: the index is up to date with the disk.
    @Published private(set) var ragIndexFresh = false
    private var ragFreshReset: DispatchWorkItem?

    /// Called by RagStore from the main queue. Start: a refresh began.
    func ragIndexDidStart() {
        ragFreshReset?.cancel()
        ragIndexing = true
        ragIndexDone = 0
        ragIndexTotal = 0
    }

    func ragIndexProgress(done: Int, total: Int) {
        ragIndexDone = done
        ragIndexTotal = total
    }

    /// Finish: the refresh ended; the fresh note stays for a moment, then fades.
    func ragIndexDidFinish() {
        ragIndexing = false
        ragIndexFresh = true
        ragFreshReset?.cancel()
        let reset = DispatchWorkItem { [weak self] in self?.ragIndexFresh = false }
        ragFreshReset = reset
        DispatchQueue.main.asyncAfter(deadline: .now() + 2.5, execute: reset)
    }

    /// Cached roles and the config's modification stamp: roles.json is reread only when it changes.
    private var rolesCache: [RolePreset] = []
    private var rolesStamp: Date?

    /// The roles available now: built-ins plus overrides from the Lumi config.
    var roles: [RolePreset] {
        let path = RolePresets.configURL.path
        let stamp = (try? FileManager.default.attributesOfItem(atPath: path)[.modificationDate]) as? Date
        if rolesCache.isEmpty || stamp != rolesStamp {
            rolesCache = RolePresets.load()
            rolesStamp = stamp
            // A role that the config removed falls back to Default.
            if !rolesCache.contains(where: { $0.id == roleID }) { roleID = RolePresets.builtIn[0].id }
        }
        return rolesCache
    }

    /// The role in effect for the next request.
    var role: RolePreset {
        roles.first { $0.id == roleID } ?? RolePresets.builtIn[0]
    }

    /// The extra instructions a request carries with this role, ready to append to Lumi's own prompt.
    var rolePrompt: String {
        let p = role.prompt
        return p.isEmpty ? "" : "\n\n" + p
    }
    /// Interface language code, "" for the system's. Strings read it through Lang.index.
    @Published var language: String {
        didSet { UserDefaults.standard.set(language, forKey: "language") }
    }
    @Published private(set) var connections: [Connection] {
        didSet { UserDefaults.standard.set(try? JSONEncoder().encode(connections), forKey: "connections") }
    }

    private init() {
        choice = Choice(stored: UserDefaults.standard.string(forKey: "model") ?? "")
        language = UserDefaults.standard.string(forKey: "language") ?? ""
        showsChatGPT = UserDefaults.standard.object(forKey: "showsChatGPT") as? Bool ?? true
        roleID = UserDefaults.standard.string(forKey: "role") ?? RolePresets.builtIn[0].id
        ragFolders = UserDefaults.standard.stringArray(forKey: "ragFolders") ?? []
        let data = UserDefaults.standard.data(forKey: "connections")
        connections = data.flatMap { try? JSONDecoder().decode([Connection].self, from: $0) } ?? []
        if case let .custom(id) = choice, !connections.contains(where: { $0.id == id }) { choice = .claude(.auto) }
    }

    var connection: Connection? {
        guard case let .custom(id) = choice else { return nil }
        return connections.first { $0.id == id }
    }

    func title(of c: Choice) -> String {
        switch c {
        case let .claude(m): return m.title
        case let .gemini(m): return m.title
        case .codex: return S.codexTitle
        case .opencode: return S.opencodeTitle
        case let .custom(id): return connections.first { $0.id == id }?.name ?? "—"
        }
    }

    func add(_ connection: Connection, key: String) {
        guard Keychain.set(key, for: connection.id) else { NSSound.beep(); return }
        connections.append(connection)
        choice = .custom(connection.id)
    }

    func remove(_ connection: Connection) {
        Keychain.delete(connection.id)
        connections.removeAll { $0.id == connection.id }
        if choice == .custom(connection.id) { choice = .claude(.auto) }
    }
}

/// The label of the hotkey's key: Ё on a Russian layout, ` elsewhere (the same physical key).
var hotkeyKey: String { Lang.codes[Lang.index] == "ru" ? "Ё" : "`" }

/// The shortcut that opens the bar: Option + the key left of 1, unless the user picked another one.
struct Hotkey: Equatable {
    var keyCode: UInt32
    /// Carbon modifier mask (optionKey, cmdKey…).
    var modifiers: UInt32

    static let standard = Hotkey(keyCode: UInt32(kVK_ANSI_Grave), modifiers: UInt32(optionKey))

    static var current: Hotkey {
        get {
            let d = UserDefaults.standard
            guard d.object(forKey: "hotkeyCode") != nil else { return .standard }
            return Hotkey(keyCode: UInt32(d.integer(forKey: "hotkeyCode")), modifiers: UInt32(d.integer(forKey: "hotkeyModifiers")))
        }
        set {
            let d = UserDefaults.standard
            if newValue == .standard {
                d.removeObject(forKey: "hotkeyCode")
                d.removeObject(forKey: "hotkeyModifiers")
            } else {
                d.set(Int(newValue.keyCode), forKey: "hotkeyCode")
                d.set(Int(newValue.modifiers), forKey: "hotkeyModifiers")
            }
        }
    }

    private static let functionKeys: [Int: String] = [
        kVK_F1: "F1", kVK_F2: "F2", kVK_F3: "F3", kVK_F4: "F4", kVK_F5: "F5", kVK_F6: "F6", kVK_F7: "F7", kVK_F8: "F8",
        kVK_F9: "F9", kVK_F10: "F10", kVK_F11: "F11", kVK_F12: "F12", kVK_F13: "F13", kVK_F14: "F14", kVK_F15: "F15",
        kVK_F16: "F16", kVK_F17: "F17", kVK_F18: "F18", kVK_F19: "F19", kVK_F20: "F20",
    ]

    /// The shortcut a key press makes, or nil when it can't be one: a plain letter would fire while typing,
    /// so it needs Control, Option or Command, or has to be a function key.
    init?(_ event: NSEvent) {
        let flags = event.modifierFlags
        var mods = 0
        if flags.contains(.control) { mods |= controlKey }
        if flags.contains(.option) { mods |= optionKey }
        if flags.contains(.shift) { mods |= shiftKey }
        if flags.contains(.command) { mods |= cmdKey }
        let code = Int(event.keyCode)
        guard mods & (controlKey | optionKey | cmdKey) != 0 || Self.functionKeys[code] != nil else { return nil }
        self.init(keyCode: UInt32(code), modifiers: UInt32(mods))
    }

    init(keyCode: UInt32, modifiers: UInt32) {
        self.keyCode = keyCode
        self.modifiers = modifiers
    }

    /// Labels for key caps, modifiers first, in the order the Mac shows them: ⌃ ⌥ ⇧ ⌘.
    var caps: [String] {
        var caps: [String] = []
        let m = Int(modifiers)
        if m & controlKey != 0 { caps.append("⌃") }
        if m & optionKey != 0 { caps.append("⌥") }
        if m & shiftKey != 0 { caps.append("⇧") }
        if m & cmdKey != 0 { caps.append("⌘") }
        return caps + [keyName]
    }

    var label: String { caps.joined(separator: " ") }

    private var keyName: String {
        let code = Int(keyCode)
        if code == kVK_ANSI_Grave || code == kVK_ISO_Section { return hotkeyKey }
        if let name = Self.functionKeys[code] { return name }
        switch code {
        case kVK_Space: return S.keySpace
        case kVK_Return: return "↩"
        case kVK_Tab: return "⇥"
        case kVK_Delete: return "⌫"
        case kVK_LeftArrow: return "←"
        case kVK_RightArrow: return "→"
        case kVK_UpArrow: return "↑"
        case kVK_DownArrow: return "↓"
        default: return Self.character(for: UInt16(code)) ?? "?"
        }
    }

    /// The character the key types on the current keyboard layout, so a Russian layout shows Ж, not ;.
    private static func character(for keyCode: UInt16) -> String? {
        guard let source = TISCopyCurrentKeyboardLayoutInputSource()?.takeRetainedValue(),
              let raw = TISGetInputSourceProperty(source, kTISPropertyUnicodeKeyLayoutData) else { return nil }
        let data = Unmanaged<CFData>.fromOpaque(raw).takeUnretainedValue() as Data
        var dead: UInt32 = 0
        var chars = [UniChar](repeating: 0, count: 4)
        var length = 0
        let status = data.withUnsafeBytes { bytes -> OSStatus in
            guard let layout = bytes.baseAddress?.assumingMemoryBound(to: UCKeyboardLayout.self) else { return -1 }
            return UCKeyTranslate(layout, keyCode, UInt16(kUCKeyActionDisplay), 0, UInt32(LMGetKbdType()),
                                  OptionBits(kUCKeyTranslateNoDeadKeysBit), &dead, chars.count, &length, &chars)
        }
        guard status == noErr, length > 0 else { return nil }
        return String(utf16CodeUnits: chars, count: length).uppercased()
    }
}

/// Picks the interface language, "As in system" first.
struct LanguagePicker: View {
    @ObservedObject var settings = Settings.shared

    var body: some View {
        Picker("", selection: $settings.language) {
            Text(S.languageSystem).tag("")
            ForEach(Array(zip(Lang.codes, Lang.names)), id: \.0) { code, name in
                Text(name).tag(code)
            }
        }
        .labelsHidden()
        .fixedSize()
    }
}

extension Notification.Name {
    static let addConnection = Notification.Name("addConnection")
}

/// The model menu shown in the panel and the welcome window.
struct ModelPicker: View {
    @ObservedObject var settings = Settings.shared
    var isCompact = false

    var body: some View {
        Menu {
            Picker("Claude", selection: $settings.choice) {
                ForEach(ClaudeModel.allCases) { m in
                    Text("\(m.title) — \(m.note)").tag(Choice.claude(m))
                }
            }
            .pickerStyle(.inline)
            Picker(S.codexSection, selection: $settings.choice) {
                Text("\(S.codexTitle) — \(S.noteCodex)").tag(Choice.codex)
            }
            .pickerStyle(.inline)
            if opencodeEnabled {
                Picker(S.opencodeSection, selection: $settings.choice) {
                    Text("\(S.opencodeTitle) — \(S.noteOpencode)").tag(Choice.opencode)
                }
                .pickerStyle(.inline)
            }
            Picker(S.geminiSection, selection: $settings.choice) {
                ForEach(GeminiModel.allCases) { m in
                    Text("\(m.title) — \(m.note)").tag(Choice.gemini(m))
                }
            }
            .pickerStyle(.inline)
            Picker(S.roleSection, selection: $settings.roleID) {
                ForEach(settings.roles) { r in
                    Text(r.title).tag(r.id)
                }
            }
            .pickerStyle(.inline)
            if !settings.connections.isEmpty {
                Picker(S.connections, selection: $settings.choice) {
                    ForEach(settings.connections) { c in
                        Text("\(c.name) — \(c.model)").tag(Choice.custom(c.id))
                    }
                }
                .pickerStyle(.inline)
            }
            Divider()
            Button(S.connectModel) {
                NotificationCenter.default.post(name: .addConnection, object: nil)
            }
        } label: {
            Text(settings.title(of: settings.choice))
                .font(.system(size: isCompact ? 12 : 13, weight: .medium))
        }
        .menuStyle(.borderlessButton)
        .fixedSize()
        .padding(.horizontal, isCompact ? 8 : 0)
        .padding(.vertical, isCompact ? 3 : 0)
        .background(
            Capsule().fill(Color.primary.opacity(isCompact ? 0.07 : 0))
        )
        .help(S.model)
    }
}

/// The knowledge-folder section of the welcome window: the folders the local RAG
/// indexes. Adding or removing a folder saves it and schedules a background reindex.
struct RagFoldersSection: View {
    @ObservedObject var settings = Settings.shared

    var body: some View {
        VStack(alignment: .leading, spacing: 6) {
            HStack(spacing: 8) {
                Image(systemName: "doc.text.magnifyingglass")
                    .foregroundStyle(.secondary)
                    .help(S.watchLive)
                Text(S.ragSection)
                Spacer()
                Button {
                    addFolder()
                } label: {
                    Image(systemName: "plus")
                }
                .buttonStyle(.borderless)
                .help(S.ragAdd)
            }
            ForEach(settings.ragFolders, id: \.self) { folder in
                HStack(spacing: 8) {
                    Text((folder as NSString).lastPathComponent)
                        .lineLimit(1)
                        .truncationMode(.middle)
                        .foregroundStyle(.secondary)
                        .help(folder)
                    Spacer()
                    Button {
                        settings.ragFolders.removeAll { $0 == folder }
                    } label: {
                        Image(systemName: "minus")
                    }
                    .buttonStyle(.borderless)
                    .help(S.ragRemove)
                }
            }
            // Live index status: a background refresh with per-file progress, then a
            // short "up to date" note. Readable by VoiceOver as plain text.
            if settings.ragIndexing {
                HStack(spacing: 6) {
                    ProgressView().controlSize(.mini)
                    Text(S.watchIndexing(String(settings.ragIndexDone), String(settings.ragIndexTotal)))
                        .font(.system(size: 12))
                        .foregroundStyle(.secondary)
                        .accessibilityLabel(S.watchIndexing(String(settings.ragIndexDone), String(settings.ragIndexTotal)))
                    Spacer()
                }
            } else if settings.ragIndexFresh {
                Label(S.watchUpdated, systemImage: "checkmark.circle")
                    .font(.system(size: 12))
                    .foregroundStyle(Color.lumi)
                    .accessibilityLabel(S.watchUpdated)
            }
        }
        .font(.system(size: 13))
        .padding(.horizontal, 14)
        .padding(.vertical, 10)
    }

    private func addFolder() {
        let panel = NSOpenPanel()
        panel.canChooseDirectories = true
        panel.canChooseFiles = false
        panel.allowsMultipleSelection = true
        panel.prompt = S.ragAdd
        guard panel.runModal() == .OK, !panel.urls.isEmpty else { return }
        var folders = settings.ragFolders
        for url in panel.urls where !folders.contains(url.path) { folders.append(url.path) }
        settings.ragFolders = folders
    }
}

// MARK: - Other services

/// Streams a chat completion from an OpenAI-compatible endpoint, keeping the conversation for follow-ups.
final class APIRunner {
    private var task: Task<Void, Never>?
    private var history: [[String: String]] = []
    /// Id of the live request; a replaced or cancelled task's callbacks are dropped on the main
    /// actor before they can touch the bar or the history. Main thread only.
    private var taskId: UInt64 = 0

    func reset() {
        cancel()
        history = []
    }

    func cancel() {
        taskId &+= 1 // a stopped request loses its id at once, even when no new ask() follows
        task?.cancel()
        task = nil
    }

    func ask(_ question: String, via c: Connection, role: String, onText: @escaping (String) -> Void, onDone: @escaping (String?) -> Void) {
        cancel()
        let id = taskId
        let base = c.baseURL.trimmingCharacters(in: .whitespaces).trimmingCharacters(in: CharacterSet(charactersIn: "/"))
        guard let url = URL(string: base + "/chat/completions") else {
            onDone(S.errBadUrl(c.name))
            return
        }
        // The key must not travel over plain HTTP off this computer, whatever an old saved
        // connection holds: HTTPS outside, loopback only for http.
        guard Logic.isKeySafe(base) else {
            onDone(S.errInsecure(c.name))
            return
        }
        // The question joins the history only with its answer, so a failed try never repeats in it.
        // Lumi's own Ollama models carry their own prompt; sending ours would replace it.
        let ownModel = OllamaStatus.isOllama(c.baseURL) && c.model.lowercased().hasPrefix("lumi")
        let system = ownModel ? [] : [["role": "system", "content": ClaudeRunner.systemPrompt + role]]
        let messages = system + history + [["role": "user", "content": question]]

        var request = URLRequest(url: url)
        request.httpMethod = "POST"
        // The timeout is the longest silence between bytes: an Ollama model loading into memory
        // (num_ctx 8192 on a small Mac) can stay quiet for minutes before its first token.
        request.timeoutInterval = OllamaStatus.isOllama(c.baseURL) ? 600 : 120
        request.setValue("application/json", forHTTPHeaderField: "Content-Type")
        // Yandex reads the folder from "gpt://<folder>/<model>"; the OpenAI SDK sends it as the project too.
        if c.model.hasPrefix("gpt://"), let folder = c.model.dropFirst(6).split(separator: "/").first {
            request.setValue(String(folder), forHTTPHeaderField: "OpenAI-Project")
        }
        var body: [String: Any] = ["model": c.model, "messages": messages, "stream": true]
        // Thinking models in Ollama (Qwen 3.5 and the like) think first and answer 20–30 seconds later;
        // a quick bar wants the answer, so local Ollama models skip it.
        if OllamaStatus.isOllama(c.baseURL) { body["reasoning_effort"] = "none" }
        request.httpBody = try? JSONSerialization.data(withJSONObject: body)

        task = Task { [weak self] in
            var reply = ""
            do {
                // The key is read off the main thread: a locked keychain shows a dialog that
                // must not freeze the bar while it waits.
                let key = Keychain.get(c.id) ?? ""
                var request = request
                if !key.isEmpty, !GigaChat.handles(url) {
                    request.setValue("Bearer \(key)", forHTTPHeaderField: "Authorization")
                }
                if GigaChat.handles(url) {
                    request.setValue("Bearer \(try await GigaChat.token(for: c.id, key: key))", forHTTPHeaderField: "Authorization")
                }
                let (bytes, response) = try await URLSession.shared.bytes(for: request)
                let status = (response as? HTTPURLResponse)?.statusCode ?? 0
                if status != 200 {
                    var body = ""
                    for try await line in bytes.lines { body += line }
                    throw APIError(status: status, body: body)
                }
                for try await line in bytes.lines {
                    guard line.hasPrefix("data:") else { continue }
                    let payload = line.dropFirst(5).trimmingCharacters(in: .whitespaces)
                    if payload == "[DONE]" { break }
                    guard let obj = try? JSONSerialization.jsonObject(with: Data(payload.utf8)) as? [String: Any] else { continue }
                    // Services such as OpenRouter report a failure after the 200 as an "error" event in the stream.
                    if let error = obj["error"] {
                        let detail = (error as? [String: Any])?["message"] as? String ?? "\(error)"
                        throw StreamError(message: S.errStream(c.name, detail))
                    }
                    guard let choices = obj["choices"] as? [[String: Any]],
                          let delta = choices.first?["delta"] as? [String: Any],
                          let text = delta["content"] as? String, !text.isEmpty
                    else { continue }
                    reply += text
                    await MainActor.run { [weak self] in
                        guard self?.taskId == id else { return } // replaced or cancelled
                        onText(text)
                    }
                }
                if reply.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty {
                    throw StreamError(message: S.errEmpty(c.name))
                }
                let full = reply
                await MainActor.run { [weak self] in
                    guard let self, self.taskId == id else { return } // replaced or cancelled
                    self.history.append(["role": "user", "content": question])
                    self.history.append(["role": "assistant", "content": full])
                    onDone(nil)
                }
            } catch is CancellationError {
                return
            } catch let e as StreamError {
                await MainActor.run { [weak self] in
                    guard self?.taskId == id else { return }
                    onDone(e.message)
                }
            } catch let e as APIError {
                // Ollama answers 404 for a model name it doesn't have; say which ones it does have.
                if e.status == 404, OllamaStatus.isOllama(c.baseURL), let installed = await OllamaStatus.models(),
                   !installed.isEmpty, !installed.contains(c.model) {
                    await MainActor.run { [weak self] in
                        guard self?.taskId == id else { return }
                        onDone(S.errOllamaModel(c.model, installed.joined(separator: ", ")))
                    }
                    return
                }
                await MainActor.run { [weak self] in
                    guard self?.taskId == id else { return }
                    onDone(e.message(for: c))
                }
            } catch {
                if (error as? URLError)?.code == .cancelled { return }
                if let code = (error as? URLError)?.code,
                   [.serverCertificateUntrusted, .serverCertificateHasUnknownRoot, .serverCertificateHasBadDate,
                    .serverCertificateNotYetValid, .secureConnectionFailed].contains(code) {
                    await MainActor.run { [weak self] in
                        guard self?.taskId == id else { return }
                        onDone(S.errCert(c.name))
                    }
                    return
                }
                let hint = c.baseURL.contains("localhost") ? S.errLocalHint : ""
                await MainActor.run { [weak self] in
                    guard self?.taskId == id else { return }
                    onDone(S.errConnect(c.name, error.localizedDescription) + hint)
                }
            }
        }
    }
}

/// GigaChat trades the authorization key for a 30-minute access token before each chat; tokens are reused until they expire.
enum GigaChat {
    private static let authURL = URL(string: "https://ngw.devices.sberbank.ru:9443/api/v2/oauth")!
    private static var tokens: [UUID: (token: String, expires: Date)] = [:]
    private static let lock = NSLock()

    static func handles(_ url: URL) -> Bool {
        return Logic.isGigaChatHost(url.absoluteString)
    }

    static func token(for id: UUID, key: String) async throws -> String {
        let cached = lock.withLock { tokens[id] }
        if let cached, cached.expires.timeIntervalSinceNow > 60 { return cached.token }

        var request = URLRequest(url: authURL)
        request.httpMethod = "POST"
        request.timeoutInterval = 30
        request.setValue("Basic \(key)", forHTTPHeaderField: "Authorization")
        request.setValue(UUID().uuidString.lowercased(), forHTTPHeaderField: "RqUID")
        request.setValue("application/x-www-form-urlencoded", forHTTPHeaderField: "Content-Type")
        request.setValue("application/json", forHTTPHeaderField: "Accept")
        request.httpBody = Data("scope=GIGACHAT_API_PERS".utf8)

        let (data, response) = try await URLSession.shared.data(for: request)
        let status = (response as? HTTPURLResponse)?.statusCode ?? 0
        guard status == 200,
              let json = try? JSONSerialization.jsonObject(with: data) as? [String: Any],
              let token = json["access_token"] as? String
        else {
            // A refused key shows as a key error, like any other service.
            throw APIError(status: status == 200 ? 401 : status, body: String(data: data, encoding: .utf8) ?? "")
        }
        let expiresMs = (json["expires_at"] as? Double) ?? Date().addingTimeInterval(25 * 60).timeIntervalSince1970 * 1000
        lock.withLock { tokens[id] = (token, Date(timeIntervalSince1970: expiresMs / 1000)) }
        return token
    }
}

struct StreamError: Error {
    let message: String
}

struct APIError: Error {
    let status: Int
    let body: String

    static func isBlock(_ detail: String, _ body: String) -> Bool {
        let text = (detail + " " + body).lowercased()
        return ["security policy", "cloudflare", "blocked", "region", "country", "unsupported_country", "location is not supported"]
            .contains { text.contains($0) }
    }

    func message(for c: Connection) -> String {
        let json = try? JSONSerialization.jsonObject(with: Data(body.utf8)) as? [String: Any]
        let detail = (json?["error"] as? [String: Any])?["message"] as? String ?? (json?["error"] as? String) ?? String(body.prefix(300))
        switch status {
        // A 403 from a firewall (Cloudflare, a country block) arrives before any key check.
        case 403 where Self.isBlock(detail, body): return S.errBlocked(c.name, detail.contains("<") ? "Cloudflare" : detail)
        case 401, 403: return S.errKey(c.name, String(status), detail)
        case 404: return S.err404(c.name, detail)
        case 429: return S.err429(c.name, detail)
        default: return S.errStatus(c.name, String(status), detail)
        }
    }
}

// MARK: - Claude

/// Runs the local `claude` CLI in print mode and streams the reply text.
final class ClaudeRunner {
    private var process: Process?
    private(set) var sessionID: String?
    /// Monotonic id of the live request: callbacks of a stopped or replaced request are dropped.
    /// Runners are called from the main thread only.
    private var requestId: UInt64 = 0
    /// Buffers and errors are touched by the readability handler (unspecified thread) and the
    /// termination handler; the parse state lives on this serial queue so the two never interleave.
    private let io = DispatchQueue(label: "lumi.runner.claude")

    static let binary: String? = {
        let candidates = [
            NSHomeDirectory() + "/.local/bin/claude",
            "/opt/homebrew/bin/claude",
            "/usr/local/bin/claude",
            NSHomeDirectory() + "/.claude/local/claude",
        ]
        return candidates.first { FileManager.default.isExecutableFile(atPath: $0) }
    }()

    static let systemPrompt = """
        You were called from a Spotlight-style quick bar on a Mac. Answer briefly and to the point, \
        in the language of the question. Use Markdown only for lists, bold and code.
        """

    func reset() {
        cancel()
        sessionID = nil
    }

    func cancel() {
        requestId &+= 1 // a stopped request loses its id at once, even when no new ask() follows
        process?.terminate()
        process = nil
    }

    func ask(_ question: String, role: String, web: Bool = false, onText: @escaping (String) -> Void, onDone: @escaping (String?) -> Void) {
        cancel()
        let id = requestId
        guard let binary = Self.binary else {
            onDone(S.errNoClaude)
            return
        }

        // The question itself goes on stdin (below): not in argv, where any user on the
        // machine could read it via `ps`, and no length limit.
        var args = [
            "-p",
            "--output-format", "stream-json", "--verbose", "--include-partial-messages",
            "--append-system-prompt", Self.systemPrompt + role,
        ]
        if web {
            // Web access on an explicit command: the run may search and fetch, and only that.
            // Verified on the CLI: the stream's system event then lists exactly WebSearch and WebFetch.
            args += ["--strict-mcp-config", "--tools", "WebSearch,WebFetch", "--allowedTools", "WebSearch,WebFetch"]
        } else {
            // An ordinary request runs with no tools at all: --tools "" removes every built-in
            // tool and --strict-mcp-config ignores MCP servers from the person's own settings
            // (both verified: the system event lists no tools at all); --disallowedTools keeps
            // the web pair denied even on a CLI too old for --tools.
            args += ["--strict-mcp-config", "--tools", "", "--disallowedTools", "WebSearch,WebFetch"]
        }
        if case let .claude(model) = Settings.shared.choice, model != .auto { args += ["--model", model.rawValue] }
        if let id = sessionID { args += ["--resume", id] }

        let p = Process()
        p.executableURL = URL(fileURLWithPath: binary)
        p.arguments = args
        p.currentDirectoryURL = URL(fileURLWithPath: NSHomeDirectory())
        var env = ProcessInfo.processInfo.environment
        env["PATH"] = "\(NSHomeDirectory())/.local/bin:/opt/homebrew/bin:/usr/local/bin:/usr/bin:/bin:/usr/sbin:/sbin"
        p.environment = env

        let out = Pipe()
        let inPipe = Pipe()
        p.standardOutput = out
        p.standardError = FileHandle.nullDevice
        p.standardInput = inPipe

        var buffer = Data()
        var streamed = false
        var error: String?
        var stdoutEOF = false
        var stdinDone = false
        var stdinError: String?
        var exitStatus: Int32?
        var exitKilled = false
        var finalized = false
        weak var liveP = p
        let handle = out.fileHandleForReading

        // One parser for the stream, called on the io queue — by the readability handler and,
        // for a final line without '\n', by the finalizer.
        func parse(_ obj: [String: Any]) {
            let type = obj["type"] as? String

            if type == "system", let sid = obj["session_id"] as? String {
                DispatchQueue.main.async { [weak self] in
                    guard self?.requestId == id else { return }
                    self?.sessionID = sid
                }
            } else if type == "stream_event",
                      let event = obj["event"] as? [String: Any],
                      let delta = event["delta"] as? [String: Any],
                      delta["type"] as? String == "text_delta",
                      let text = delta["text"] as? String {
                streamed = true
                DispatchQueue.main.async { [weak self] in
                    guard self?.requestId == id else { return }
                    onText(text)
                }
            } else if type == "assistant",
                      let message = obj["message"] as? [String: Any],
                      let content = message["content"] as? [[String: Any]] {
                let text = content.compactMap { $0["text"] as? String }.joined()
                if obj["error"] != nil {
                    error = text
                } else if !streamed, !text.isEmpty {
                    DispatchQueue.main.async { [weak self] in
                        guard self?.requestId == id else { return }
                        onText(text)
                    }
                } else if streamed, !text.isEmpty {
                    // Separates the text of successive assistant messages (around tool use).
                    DispatchQueue.main.async { [weak self] in
                        guard self?.requestId == id else { return }
                        onText("\n\n")
                    }
                }
            } else if type == "result", obj["is_error"] as? Bool == true, error == nil {
                error = (obj["result"] as? String) ?? S.errClaude
            }
        }

        // Reports the outcome once stdout is closed, the question was written to stdin and the
        // process is gone; a cancelled or replaced request fails the checks on the main actor
        // and touches nothing.
        func finalize() {
            guard !finalized, stdoutEOF, stdinDone, exitStatus != nil else { return }
            finalized = true
            // The last line may lack '\n': drain the tail before judging the run.
            if !buffer.isEmpty {
                if let obj = try? JSONSerialization.jsonObject(with: buffer) as? [String: Any] { parse(obj) }
                buffer.removeAll()
            }
            let finalError = error
            let finalStdinError = stdinError
            let killed = exitKilled
            let status = exitStatus!
            DispatchQueue.main.async { [weak self] in
                guard let self, self.requestId == id, self.process === liveP else { return }
                self.process = nil
                if killed { onDone(nil); return } // cancel is dropped by the guard above; an external kill ends the run quietly, partial text stays
                if let e = finalStdinError, !streamed {
                    // The question never reached the CLI.
                    onDone(S.errStart(e))
                    return
                }
                if let e = finalError, e.localizedCaseInsensitiveContains("authenticate") || e.localizedCaseInsensitiveContains("login") {
                    onDone(S.errNotLoggedIn)
                } else if let e = finalError {
                    onDone(e)
                } else if status != 0 {
                    onDone(S.errClaude)
                } else {
                    onDone(nil)
                }
            }
        }

        handle.readabilityHandler = { [weak self] h in
            let chunk = h.availableData
            let eof = chunk.isEmpty
            if eof { h.readabilityHandler = nil }
            self?.io.async { [weak self] in
                if eof {
                    stdoutEOF = true
                    finalize()
                    return
                }
                buffer.append(chunk)
                while let nl = buffer.firstIndex(of: 0x0A) {
                    let line = buffer.subdata(in: buffer.startIndex..<nl)
                    buffer.removeSubrange(buffer.startIndex...nl)
                    guard let obj = try? JSONSerialization.jsonObject(with: line) as? [String: Any] else { continue }
                    parse(obj)
                }
            }
        }

        p.terminationHandler = { [weak self] proc in
            self?.io.async { [weak self] in
                exitKilled = proc.terminationReason == .uncaughtSignal
                exitStatus = proc.terminationStatus
                finalize()
            }
        }

        do {
            try p.run()
            process = p
        } catch {
            handle.readabilityHandler = nil
            onDone(S.errStart(error.localizedDescription))
            return
        }
        // Write on a background queue with a guaranteed close: a dead or cancelled CLI must not
        // block the main thread (EPIPE). The outcome lands in the io state, not in onDone —
        // finalize() is the single place that reports.
        let inputData = Data(question.utf8)
        DispatchQueue.global().async { [weak self] in
            let writer = inPipe.fileHandleForWriting
            var writeError: String?
            defer { try? writer.close() }
            do {
                try writer.write(contentsOf: inputData)
            } catch {
                writeError = error.localizedDescription
            }
            self?.io.async { [weak self] in
                stdinError = writeError
                stdinDone = true
                finalize()
            }
        }
    }
}

// MARK: - Gemini

/// Runs Gemini CLI (`gemini`) headless on the person's own Google login and streams the reply.
/// Gemini CLI keeps no conversation between headless runs here, so follow-ups carry the history in the prompt.
final class GeminiRunner {
    private var process: Process?
    private var history: [(question: String, answer: String)] = []
    /// Late callbacks of a stopped or replaced request are dropped; main thread only.
    private var requestId: UInt64 = 0
    /// Serial queue for the stream parse state (readability vs termination handlers).
    private let io = DispatchQueue(label: "lumi.runner.gemini")

    static var binary: String? {
        let home = NSHomeDirectory()
        var candidates = ["/opt/homebrew/bin/gemini", "/usr/local/bin/gemini", home + "/.local/bin/gemini", home + "/.npm-global/bin/gemini"]
        // nvm keeps one bin folder per Node version.
        if let versions = try? FileManager.default.contentsOfDirectory(atPath: home + "/.nvm/versions/node") {
            candidates += versions.sorted().reversed().map { home + "/.nvm/versions/node/\($0)/bin/gemini" }
        }
        return candidates.first { FileManager.default.isExecutableFile(atPath: $0) }
    }

    /// An empty folder to run in, so Gemini never reads or indexes the home folder.
    private static var workFolder: URL {
        let url = FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask)[0]
            .appendingPathComponent("Lumi/gemini", isDirectory: true)
        try? FileManager.default.createDirectory(at: url, withIntermediateDirectories: true)
        return url
    }

    func reset() {
        cancel()
        history = []
    }

    func cancel() {
        requestId &+= 1 // a stopped request loses its id at once, even when no new ask() follows
        process?.terminate()
        process = nil
    }

    func ask(_ question: String, role: String, model: GeminiModel, onText: @escaping (String) -> Void, onDone: @escaping (String?) -> Void) {
        cancel()
        let id = requestId
        guard let binary = Self.binary else {
            onDone(S.errNoGemini)
            return
        }

        // The conversation goes in on stdin; -p adds the instructions after it.
        var input = ""
        for turn in history {
            input += "User: \(turn.question)\n\nAssistant: \(turn.answer)\n\n"
        }
        input += history.isEmpty ? question : "User: \(question)"

        var args = ["-p", ClaudeRunner.systemPrompt + role, "--output-format", "stream-json", "--approval-mode", "plan"]
        if model != .auto { args += ["--model", model.rawValue] }

        let p = Process()
        p.executableURL = URL(fileURLWithPath: binary)
        p.arguments = args
        p.currentDirectoryURL = Self.workFolder
        var env = ProcessInfo.processInfo.environment
        let nodeDir = (binary as NSString).deletingLastPathComponent
        env["PATH"] = "\(nodeDir):/opt/homebrew/bin:/usr/local/bin:/usr/bin:/bin:/usr/sbin:/sbin"
        p.environment = env

        let out = Pipe()
        let inPipe = Pipe()
        p.standardOutput = out
        p.standardError = FileHandle.nullDevice
        p.standardInput = inPipe

        var buffer = Data()
        var reply = ""
        var error: String?
        var stdoutEOF = false
        var stdinDone = false
        var stdinError: String?
        var exitStatus: Int32?
        var exitKilled = false
        var finalized = false
        weak var liveP = p

        // One parser for the stream, called on the io queue — by the readability handler and,
        // for a final line without '\n', by the finalizer.
        func parse(_ obj: [String: Any]) {
            switch obj["type"] as? String {
            case "message" where obj["role"] as? String == "assistant":
                if let text = obj["content"] as? String, !text.isEmpty {
                    reply += text
                    DispatchQueue.main.async { [weak self] in
                        guard self?.requestId == id else { return }
                        onText(text)
                    }
                }
            case "error" where obj["severity"] as? String == "error":
                error = obj["message"] as? String
            case "result" where obj["status"] as? String == "error":
                error = ((obj["error"] as? [String: Any])?["message"] as? String) ?? error ?? S.errGemini("")
            default:
                break
            }
        }

        // Reports the outcome once stdout is closed, the question was written to stdin and the
        // process is gone; a cancelled or replaced request fails the checks on the main actor
        // and touches nothing.
        func finalize() {
            guard !finalized, stdoutEOF, stdinDone, exitStatus != nil else { return }
            finalized = true
            // The last line may lack '\n': drain the tail before judging the run.
            if !buffer.isEmpty {
                if let obj = try? JSONSerialization.jsonObject(with: buffer) as? [String: Any] { parse(obj) }
                buffer.removeAll()
            }
            let finalError = error
            let finalReply = reply
            let finalStdinError = stdinError
            let killed = exitKilled
            let status = exitStatus!
            DispatchQueue.main.async { [weak self] in
                guard let self, self.requestId == id, self.process === liveP else { return }
                self.process = nil
                if killed { onDone(nil); return } // cancel is dropped by the guard above; an external kill ends the run quietly, nothing in the history
                if let e = finalStdinError, finalReply.isEmpty {
                    // The question never reached the CLI.
                    onDone(S.errGemini(e))
                    return
                }
                let text = finalError ?? ""
                if ["auth", "login", "credential", "sign in"].contains(where: { text.localizedCaseInsensitiveContains($0) }) {
                    onDone(S.errGeminiLogin)
                } else if let e = finalError {
                    onDone(S.errGemini(e))
                } else if finalReply.isEmpty {
                    // An empty answer is never written to the history.
                    onDone(S.errGemini(status != 0 ? "exit \(status)" : "no answer"))
                } else {
                    self.history.append((question, finalReply))
                    onDone(nil)
                }
            }
        }

        out.fileHandleForReading.readabilityHandler = { [weak self] h in
            let chunk = h.availableData
            let eof = chunk.isEmpty
            if eof { h.readabilityHandler = nil }
            self?.io.async { [weak self] in
                if eof {
                    stdoutEOF = true
                    finalize()
                    return
                }
                buffer.append(chunk)
                while let nl = buffer.firstIndex(of: 0x0A) {
                    let line = buffer.subdata(in: buffer.startIndex..<nl)
                    buffer.removeSubrange(buffer.startIndex...nl)
                    guard let obj = try? JSONSerialization.jsonObject(with: line) as? [String: Any] else { continue }
                    parse(obj)
                }
            }
        }

        p.terminationHandler = { [weak self] proc in
            self?.io.async { [weak self] in
                exitKilled = proc.terminationReason == .uncaughtSignal
                exitStatus = proc.terminationStatus
                finalize()
            }
        }

        do {
            try p.run()
            process = p
        } catch {
            out.fileHandleForReading.readabilityHandler = nil
            onDone(S.errGemini(error.localizedDescription))
            return
        }
        // Write on a background queue with a guaranteed close: a dead or cancelled CLI must not
        // block the main thread (EPIPE). The outcome lands in the io state, not in onDone —
        // finalize() is the single place that reports.
        let inputData = Data(input.utf8)
        DispatchQueue.global().async { [weak self] in
            let writer = inPipe.fileHandleForWriting
            var writeError: String?
            defer { try? writer.close() }
            do {
                try writer.write(contentsOf: inputData)
            } catch {
                writeError = error.localizedDescription
            }
            self?.io.async { [weak self] in
                stdinError = writeError
                stdinDone = true
                finalize()
            }
        }
    }
}

// MARK: - Codex

/// Runs Codex CLI (`codex exec`) read-only on the person's own ChatGPT login and returns its answer.
/// Codex sends the answer whole, not in pieces; follow-ups carry the conversation in the prompt.
final class CodexRunner {
    private var process: Process?
    private var history: [(question: String, answer: String)] = []
    /// Late callbacks of a stopped or replaced request are dropped; main thread only.
    private var requestId: UInt64 = 0
    /// Serial queue for the stream parse state (readability vs termination handlers).
    private let io = DispatchQueue(label: "lumi.runner.codex")

    static var binary: String? {
        let home = NSHomeDirectory()
        var candidates = ["/opt/homebrew/bin/codex", "/usr/local/bin/codex", home + "/.local/bin/codex", home + "/.npm-global/bin/codex"]
        if let versions = try? FileManager.default.contentsOfDirectory(atPath: home + "/.nvm/versions/node") {
            candidates += versions.sorted().reversed().map { home + "/.nvm/versions/node/\($0)/bin/codex" }
        }
        return candidates.first { FileManager.default.isExecutableFile(atPath: $0) }
    }

    /// An empty folder to run in, so Codex never reads the home folder.
    private static var workFolder: URL {
        let url = FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask)[0]
            .appendingPathComponent("Lumi/codex", isDirectory: true)
        try? FileManager.default.createDirectory(at: url, withIntermediateDirectories: true)
        return url
    }

    func reset() {
        cancel()
        history = []
    }

    func cancel() {
        requestId &+= 1 // a stopped request loses its id at once, even when no new ask() follows
        process?.terminate()
        process = nil
    }

    func ask(_ question: String, role: String, onText: @escaping (String) -> Void, onDone: @escaping (String?) -> Void) {
        cancel()
        let id = requestId
        guard let binary = Self.binary else {
            onDone(S.errNoCodex)
            return
        }

        var input = ClaudeRunner.systemPrompt + role + " Do not run commands or read files; just answer.\n\n"
        for turn in history {
            input += "User: \(turn.question)\n\nAssistant: \(turn.answer)\n\n"
        }
        input += history.isEmpty ? question : "User: \(question)"

        let p = Process()
        p.executableURL = URL(fileURLWithPath: binary)
        p.arguments = ["exec", "--json", "--skip-git-repo-check", "--ephemeral",
                       "--sandbox", "read-only", "--cd", Self.workFolder.path, "-"]
        p.currentDirectoryURL = Self.workFolder
        var env = ProcessInfo.processInfo.environment
        env["PATH"] = "\((binary as NSString).deletingLastPathComponent):/opt/homebrew/bin:/usr/local/bin:/usr/bin:/bin:/usr/sbin:/sbin"
        p.environment = env

        let out = Pipe()
        let inPipe = Pipe()
        p.standardOutput = out
        p.standardError = FileHandle.nullDevice
        p.standardInput = inPipe

        var buffer = Data()
        var reply = ""
        var error: String?
        var stdoutEOF = false
        var stdinDone = false
        var stdinError: String?
        var exitStatus: Int32?
        var exitKilled = false
        var finalized = false
        weak var liveP = p

        // One parser for the stream, called on the io queue — by the readability handler and,
        // for a final line without '\n', by the finalizer.
        func parse(_ obj: [String: Any]) {
            switch obj["type"] as? String {
            case "item.completed":
                let item = obj["item"] as? [String: Any]
                if item?["type"] as? String == "agent_message", let text = item?["text"] as? String, !text.isEmpty {
                    let piece = reply.isEmpty ? text : "\n\n" + text
                    reply += piece
                    DispatchQueue.main.async { [weak self] in
                        guard self?.requestId == id else { return }
                        onText(piece)
                    }
                }
            case "turn.failed":
                error = ((obj["error"] as? [String: Any])?["message"] as? String) ?? error
            case "error":
                error = (obj["message"] as? String) ?? error
            default:
                break
            }
        }

        // Reports the outcome once stdout is closed, the question was written to stdin and the
        // process is gone; a cancelled or replaced request fails the checks on the main actor
        // and touches nothing.
        func finalize() {
            guard !finalized, stdoutEOF, stdinDone, exitStatus != nil else { return }
            finalized = true
            // The last line may lack '\n': drain the tail before judging the run.
            if !buffer.isEmpty {
                if let obj = try? JSONSerialization.jsonObject(with: buffer) as? [String: Any] { parse(obj) }
                buffer.removeAll()
            }
            let finalError = error
            let finalReply = reply
            let finalStdinError = stdinError
            let killed = exitKilled
            let status = exitStatus!
            DispatchQueue.main.async { [weak self] in
                guard let self, self.requestId == id, self.process === liveP else { return }
                self.process = nil
                if killed { onDone(nil); return } // cancel is dropped by the guard above; an external kill ends the run quietly, nothing in the history
                if let e = finalStdinError, finalReply.isEmpty {
                    // The question never reached the CLI.
                    onDone(S.errCodex(e))
                    return
                }
                let text = finalError ?? ""
                if ["login", "logged in", "auth", "401", "unauthorized"].contains(where: { text.localizedCaseInsensitiveContains($0) }) {
                    onDone(S.errCodexLogin)
                } else if let e = finalError {
                    onDone(S.errCodex(e))
                } else if finalReply.isEmpty {
                    // An empty answer is never written to the history.
                    onDone(S.errCodex(status != 0 ? "exit \(status)" : "no answer"))
                } else {
                    self.history.append((question, finalReply))
                    onDone(nil)
                }
            }
        }

        out.fileHandleForReading.readabilityHandler = { [weak self] h in
            let chunk = h.availableData
            let eof = chunk.isEmpty
            if eof { h.readabilityHandler = nil }
            self?.io.async { [weak self] in
                if eof {
                    stdoutEOF = true
                    finalize()
                    return
                }
                buffer.append(chunk)
                while let nl = buffer.firstIndex(of: 0x0A) {
                    let line = buffer.subdata(in: buffer.startIndex..<nl)
                    buffer.removeSubrange(buffer.startIndex...nl)
                    guard let obj = try? JSONSerialization.jsonObject(with: line) as? [String: Any] else { continue }
                    parse(obj)
                }
            }
        }

        p.terminationHandler = { [weak self] proc in
            self?.io.async { [weak self] in
                exitKilled = proc.terminationReason == .uncaughtSignal
                exitStatus = proc.terminationStatus
                finalize()
            }
        }

        do {
            try p.run()
            process = p
        } catch {
            out.fileHandleForReading.readabilityHandler = nil
            onDone(S.errCodex(error.localizedDescription))
            return
        }
        // Write on a background queue with a guaranteed close: a dead or cancelled CLI must not
        // block the main thread (EPIPE), and the pipe must not leak across frequent restarts.
        // The outcome lands in the io state, not in onDone — finalize() is the single place that reports.
        let inputData = Data(input.utf8)
        DispatchQueue.global().async { [weak self] in
            let writer = inPipe.fileHandleForWriting
            var writeError: String?
            defer { try? writer.close() }
            do {
                try writer.write(contentsOf: inputData)
            } catch {
                writeError = error.localizedDescription
            }
            self?.io.async { [weak self] in
                stdinError = writeError
                stdinDone = true
                finalize()
            }
        }
    }
}

// MARK: - OpenCode

/// OpenCode ships disabled in the stable build: its CLI-level isolation (fresh HOME, scrubbed
/// environment, permission deny-all) could not be confirmed end to end without a real provider
/// login to run against. A nightly or developer build opts in with `-D LUMI_OPENCODE_ENABLED`.
#if LUMI_OPENCODE_ENABLED
let opencodeEnabled = true
#else
let opencodeEnabled = false
#endif

/// Runs OpenCode CLI (`opencode run --format json`) on the person's own provider login and streams the reply.
/// Text arrives whole per part (not as deltas); follow-ups continue the run's session with -s, so no history is kept here.
final class OpenCodeRunner {
    private var process: Process?
    private(set) var sessionID: String?
    /// Late callbacks of a stopped or replaced request are dropped; main thread only.
    private var requestId: UInt64 = 0
    /// Serial queue for the stream parse state (readability vs termination handlers).
    private let io = DispatchQueue(label: "lumi.runner.opencode")

    static let binary: String? = {
        let candidates = [
            "/opt/homebrew/bin/opencode",
            "/usr/local/bin/opencode",
            NSHomeDirectory() + "/.opencode/bin/opencode",
            NSHomeDirectory() + "/.local/bin/opencode",
        ]
        return candidates.first { FileManager.default.isExecutableFile(atPath: $0) }
    }()

    private static let credentialVariables = [
        "ANTHROPIC_API_KEY", "OPENAI_API_KEY", "OPENROUTER_API_KEY", "GOOGLE_GENERATIVE_AI_API_KEY",
        "GEMINI_API_KEY", "MISTRAL_API_KEY", "DEEPSEEK_API_KEY", "GROQ_API_KEY", "XAI_API_KEY",
        "OPENCODE_API_KEY", "HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY", "NO_PROXY",
        "http_proxy", "https_proxy", "all_proxy", "no_proxy",
    ]

    private static func prepareLaunch(binary: String) throws -> (URL, [String: String]) {
        let files = FileManager.default
        let home = try files.url(for: .applicationSupportDirectory, in: .userDomainMask,
                                 appropriateFor: nil, create: true)
            .appendingPathComponent("Lumi/opencode-chat", isDirectory: true)
        let workFolder = home.appendingPathComponent("work", isDirectory: true)
        try files.createDirectory(at: workFolder, withIntermediateDirectories: true,
                                  attributes: [.posixPermissions: 0o700])

        let inherited = ProcessInfo.processInfo.environment
        var env: [String: String] = [:]
        for name in credentialVariables + ["TMPDIR", "LANG", "LC_ALL"] {
            env[name] = inherited[name]
        }
        env["HOME"] = home.path
        env["XDG_CONFIG_HOME"] = home.appendingPathComponent("config").path
        // Keep OpenCode's saved sign-in, model cache and sessions while using Lumi's own config.
        let userHome = files.homeDirectoryForCurrentUser
        let existingPaths = ["XDG_DATA_HOME": ".local/share", "XDG_STATE_HOME": ".local/state", "XDG_CACHE_HOME": ".cache"]
        for (name, relativePath) in existingPaths {
            let configured = inherited[name] ?? ""
            env[name] = configured.hasPrefix("/") ? configured : userHome.appendingPathComponent(relativePath).path
        }
        let nodeDir = (binary as NSString).deletingLastPathComponent
        env["PATH"] = "\(nodeDir):/opt/homebrew/bin:/usr/local/bin:/usr/bin:/bin:/usr/sbin:/sbin"
        env["OPENCODE_DISABLE_PROJECT_CONFIG"] = "1"
        env["OPENCODE_DISABLE_CLAUDE_CODE"] = "1"
        env["OPENCODE_DISABLE_AUTOUPDATE"] = "1"
        env["OPENCODE_DISABLE_SHARE"] = "1"
        env["OPENCODE_CONFIG_CONTENT"] = #"{"share":"disabled"}"#
        // Apply the permission policy after the CLI merges its config sources.
        env["OPENCODE_PERMISSION"] = #"{"*":"deny","read":"deny","external_directory":"deny"}"#
        return (workFolder, env)
    }

    func reset() {
        cancel()
        sessionID = nil
    }

    func cancel() {
        requestId &+= 1 // a stopped request loses its id at once, even when no new ask() follows
        process?.terminate()
        process = nil
    }

    func ask(_ question: String, role: String, onText: @escaping (String) -> Void, onDone: @escaping (String?) -> Void) {
        cancel()
        let id = requestId
        guard let binary = Self.binary else {
            onDone(S.errNoOpencode)
            return
        }

        // The question goes on stdin (below), like the Windows runner: not in argv,
        // where any user on the machine could read it via `ps`. Verified on the CLI:
        // `opencode run --format json` with no positional message reads the prompt from stdin.
        var args = ["--pure", "run", "--format", "json", "--agent", "build"]
        if let sid = sessionID { args += ["-s", sid] }

        let workFolder: URL
        let environment: [String: String]
        do {
            (workFolder, environment) = try Self.prepareLaunch(binary: binary)
        } catch {
            onDone(S.errOpencode(error.localizedDescription))
            return
        }
        let p = Process()
        p.executableURL = URL(fileURLWithPath: binary)
        p.arguments = args
        p.currentDirectoryURL = workFolder
        p.environment = environment

        let out = Pipe()
        let inPipe = Pipe()
        p.standardOutput = out
        p.standardError = FileHandle.nullDevice
        p.standardInput = inPipe

        var buffer = Data()
        var reply = ""
        var error: String?
        var stdoutEOF = false
        var stdinDone = false
        var stdinError: String?
        var exitStatus: Int32?
        var exitKilled = false
        var finalized = false
        weak var liveP = p
        let handle = out.fileHandleForReading

        // One parser for the stream, called on the io queue — by the readability handler and,
        // for a final line without '\n', by the finalizer.
        func parse(_ obj: [String: Any]) {
            let type = obj["type"] as? String
            // Every event carries the session of this run; the last one wins for follow-ups.
            if let sid = obj["sessionID"] as? String {
                DispatchQueue.main.async { [weak self] in
                    guard self?.requestId == id else { return }
                    self?.sessionID = sid
                }
            }
            if type == "text",
               let part = obj["part"] as? [String: Any],
               let text = part["text"] as? String, !text.isEmpty {
                // Separates the text of successive parts (around tool use).
                let piece = reply.isEmpty ? text : "\n\n" + text
                reply += piece
                DispatchQueue.main.async { [weak self] in
                    guard self?.requestId == id else { return }
                    onText(piece)
                }
            } else if type == "error", let err = obj["error"] as? [String: Any] {
                let message = (err["data"] as? [String: Any])?["message"] as? String
                    ?? (err["name"] as? String) ?? "unknown error"
                error = message
            }
        }

        // Reports the outcome once stdout is closed, the question was written to stdin and the
        // process is gone; a cancelled or replaced request fails the checks on the main actor
        // and touches nothing.
        func finalize() {
            guard !finalized, stdoutEOF, stdinDone, exitStatus != nil else { return }
            finalized = true
            // The last line may lack '\n': drain the tail before judging the run.
            if !buffer.isEmpty {
                if let obj = try? JSONSerialization.jsonObject(with: buffer) as? [String: Any] { parse(obj) }
                buffer.removeAll()
            }
            let finalError = error
            let finalReply = reply
            let finalStdinError = stdinError
            let killed = exitKilled
            let status = exitStatus!
            DispatchQueue.main.async { [weak self] in
                guard let self, self.requestId == id, self.process === liveP else { return }
                self.process = nil
                if killed { onDone(nil); return } // cancel is dropped by the guard above; an external kill ends the run quietly, partial text stays
                if let e = finalStdinError, finalReply.isEmpty {
                    // The question never reached the CLI.
                    onDone(S.errStart(e))
                    return
                }
                let text = finalError ?? ""
                if ["auth", "login", "credential", "provider", "api key"].contains(where: { text.localizedCaseInsensitiveContains($0) }) {
                    onDone(S.errOpencodeLogin)
                } else if let e = finalError {
                    onDone(S.errOpencode(e))
                } else if finalReply.isEmpty {
                    // An empty answer is never written anywhere.
                    onDone(S.errOpencode(status != 0 ? "exit \(status)" : "no answer"))
                } else if status != 0 {
                    onDone(S.errOpencode("exit \(status)")) // crashed after a partial answer: no truncated reply kept
                } else {
                    onDone(nil)
                }
            }
        }

        handle.readabilityHandler = { [weak self] h in
            let chunk = h.availableData
            let eof = chunk.isEmpty
            if eof { h.readabilityHandler = nil }
            self?.io.async { [weak self] in
                if eof {
                    stdoutEOF = true
                    finalize()
                    return
                }
                buffer.append(chunk)
                while let nl = buffer.firstIndex(of: 0x0A) {
                    let line = buffer.subdata(in: buffer.startIndex..<nl)
                    buffer.removeSubrange(buffer.startIndex...nl)
                    guard let obj = try? JSONSerialization.jsonObject(with: line) as? [String: Any] else { continue }
                    parse(obj)
                }
            }
        }

        p.terminationHandler = { [weak self] proc in
            self?.io.async { [weak self] in
                exitKilled = proc.terminationReason == .uncaughtSignal
                exitStatus = proc.terminationStatus
                finalize()
            }
        }

        do {
            try p.run()
            process = p
        } catch {
            handle.readabilityHandler = nil
            onDone(S.errOpencode(error.localizedDescription))
            return
        }
        // The question (with the role instruction) goes on stdin, on a background queue with a
        // guaranteed close: a dead or cancelled CLI must not block the main thread (EPIPE).
        // The outcome lands in the io state — finalize() is the single place that reports.
        let prompt = ClaudeRunner.systemPrompt + role + " Do not run commands or read files; just answer.\n\n" + question
        DispatchQueue.global().async { [weak self] in
            let writer = inPipe.fileHandleForWriting
            var writeError: String?
            defer { try? writer.close() }
            do {
                try writer.write(contentsOf: Data(prompt.utf8))
            } catch {
                writeError = error.localizedDescription
            }
            self?.io.async { [weak self] in
                stdinError = writeError
                stdinDone = true
                finalize()
            }
        }
    }
}

// MARK: - Model

enum Row: Equatable {
    case ask
    case chatGPT
    case action(ActionRow)
    case hit(Hit)

    /// What VoiceOver reads for the row: its name first, then the note.
    var accessibilityName: String {
        switch self {
        case .ask: return S.askRow(Settings.shared.title(of: Settings.shared.choice))
        case .chatGPT: return S.askChatgpt + ", " + S.chatgptNote
        case let .action(a): return a.title + ", " + a.subtitle
        case let .hit(h): return h.name + ", " + (h.isApp ? S.application : h.subtitle)
        }
    }
}

/// Opens chatgpt.com with the question filled in: it runs in the browser on the person's own ChatGPT login.
func openInChatGPT(_ question: String) {
    var allowed = CharacterSet.urlQueryAllowed
    allowed.remove(charactersIn: "&+=?#")
    let q = question.addingPercentEncoding(withAllowedCharacters: allowed) ?? ""
    if let url = URL(string: "https://chatgpt.com/?q=" + q) { NSWorkspace.shared.open(url) }
}

final class LauncherModel: ObservableObject {
    @Published var query = "" {
        didSet {
            if query != capturedText { capturedFrom = nil }
            guard query != oldValue else { return }
            if answer != nil, !isAnswering {
                // Typing after an answer starts a follow-up, keep it visible until Enter.
                isFollowUp = true
            }
            if answer == nil {
                // A system command ("volume 50", "тёмная тема") shows as rows above the files; Enter runs the first one.
                actions = SystemActions.rows(for: query)
                search.search(query)
                selection = !actions.isEmpty ? firstAction : looksLikeQuestion(query) || hits.isEmpty ? 0 : firstHit
            }
        }
    }
    @Published var hits: [Hit] = []
    @Published var actions: [ActionRow] = []
    @Published var selection = 0
    @Published var answer: String?
    @Published var asked = ""
    @Published var isAnswering = false
    @Published var answerError: String?
    @Published var isFollowUp = false
    /// The answer was interrupted (Esc or still streaming): a Markdown copy marks it partial.
    @Published var wasStopped = false
    /// File sources ([path:lines]) the current answer was grounded on, from the local RAG.
    @Published private(set) var ragSources: [String] = []
    /// True for a moment after a copy, for the confirmation in the footer.
    @Published var copied = false
    private var copiedReset: DispatchWorkItem?
    /// The app the captured text was taken from, shown until the text changes.
    @Published var capturedFrom: String?
    private var capturedText: String?
    /// Web tools (WebSearch, WebFetch) for the Claude CLI: off for every ordinary request,
    /// on only after an explicit command (⌘⇧W or the globe button) and never saved.
    @Published var webAccess = false

    /// Shows the "Copied" confirmation, then takes it back.
    func flashCopied() {
        copiedReset?.cancel()
        copied = true
        let reset = DispatchWorkItem { [weak self] in self?.copied = false }
        copiedReset = reset
        DispatchQueue.main.asyncAfter(deadline: .now() + 1.5, execute: reset)
    }

    let search = FileSearch()
    let claude = ClaudeRunner()
    let api = APIRunner()
    let gemini = GeminiRunner()
    let codex = CodexRunner()
    let opencode = OpenCodeRunner()
    var hide: () -> Void = {}

    init() {
        search.onResults = { [weak self] hits in
            guard let self else { return }
            self.hits = hits
            let maxIndex = hits.count + self.actions.count
            if self.selection > maxIndex { self.selection = maxIndex }
            // A search lands on the first file or app; a question stays on the ask row.
            if self.actions.isEmpty, !self.looksLikeQuestion(self.query), self.selection < self.firstHit, !hits.isEmpty { self.selection = self.firstHit }
        }
        // Published fires before the value is stored, so retry on the next turn of the run loop.
        choiceWatch = Settings.shared.$choice.dropFirst().sink { [weak self] _ in
            DispatchQueue.main.async { self?.retryAfterError() }
        }
    }

    private var choiceWatch: AnyCancellable?

    /// Asks the last question again when its answer failed: Enter on an empty bar, or a switch of model.
    func retryAfterError() {
        guard answer != nil, answerError != nil, !isAnswering, !asked.isEmpty else { return }
        claude.reset()
        api.reset()
        gemini.reset()
        codex.reset()
        opencode.reset()
        ask(asked)
    }

    var rows: [Row] {
        guard !query.trimmingCharacters(in: .whitespaces).isEmpty else { return [] }
        return [.ask] + (Settings.shared.showsChatGPT ? [.chatGPT] : []) + actions.map { .action($0) } + hits.map { .hit($0) }
    }

    /// Where the system actions start, after the ask rows.
    var firstAction: Int { Settings.shared.showsChatGPT ? 2 : 1 }

    /// Where the file results start, after the ask rows and the system actions.
    var firstHit: Int { firstAction + actions.count }

    /// ⇧⌘↩ or the ChatGPT row: the typed text, else the question on screen.
    func askChatGPT() {
        let text = query.trimmingCharacters(in: .whitespacesAndNewlines)
        let question = text.isEmpty ? asked : text
        guard !question.isEmpty else { return }
        openInChatGPT(question)
        hide()
    }

    func looksLikeQuestion(_ text: String) -> Bool { Logic.looksLikeQuestion(text) }

    /// ⌘⇧A: takes the selected text of the frontmost app as the draft question, on an explicit
    /// command only — nothing is read or filled in when the bar merely opens. AX can answer
    /// slowly on a busy app, so the grab never touches the main thread.
    func captureSelection() {
        DispatchQueue.global(qos: .userInitiated).async { [weak self] in
            guard let text = SelectedText.grab() else {
                DispatchQueue.main.async { NSSound.beep() } // no rights or no selection
                return
            }
            // The panel is non-activating, so the frontmost app is still the one the text came from.
            let app = NSWorkspace.shared.frontmostApplication?.localizedName
            DispatchQueue.main.async {
                guard let self, self.panelShowsDraft else { return }
                self.capturedText = text
                self.capturedFrom = app
                if self.answer == nil { self.selection = 0 } // lands on the ask row
                self.query = text
            }
        }
    }

    /// The draft is editable only while the bar shows the search, not an answer.
    private var panelShowsDraft: Bool { answer == nil }

    func move(_ delta: Int) {
        let count = rows.count
        guard count > 0 else { return }
        selection = (selection + delta + count) % count
        announceSelection()
    }

    /// VoiceOver reads the row the selection landed on: the arrows are handled outside the
    /// list, so nothing else announces it.
    private func announceSelection() {
        guard NSWorkspace.shared.isVoiceOverEnabled, rows.indices.contains(selection) else { return }
        guard let window = NSApp.keyWindow else { return }
        NSAccessibility.post(element: window, notification: .announcementRequested,
                             userInfo: [.announcement: rows[selection].accessibilityName])
    }

    /// VoiceOver reads a short note when the request ends: "answer ready" or the error text,
    /// so a streaming answer never ends silently.
    private func announceAnswerEnd(_ message: String) {
        guard NSWorkspace.shared.isVoiceOverEnabled, let window = NSApp.keyWindow else { return }
        NSAccessibility.post(element: window, notification: .announcementRequested,
                             userInfo: [.announcement: message])
    }

    func activate(forceAsk: Bool = false, reveal: Bool = false) {
        let text = query.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !text.isEmpty else {
            retryAfterError()
            return
        }
        if answer != nil || forceAsk || selection == 0 || rows.count <= selection {
            ask(text)
            return
        }
        if rows[selection] == .chatGPT {
            askChatGPT()
            return
        }
        if case let .action(action) = rows[selection] {
            // Hidden first, so the lock screen isn't covered by the bar.
            query = ""
            hide()
            DispatchQueue.main.async { action.run() }
            return
        }
        if case let .hit(hit) = rows[selection] {
            if reveal {
                NSWorkspace.shared.activateFileViewerSelecting([hit.url])
            } else {
                NSWorkspace.shared.open(hit.url)
            }
            hide()
        }
    }

    func ask(_ text: String) {
        search.stop()
        actions = []
        asked = text
        answer = ""
        answerError = nil
        isAnswering = true
        isFollowUp = false
        wasStopped = false
        copied = false
        ragSources = []
        query = ""
        let onText: (String) -> Void = { [weak self] chunk in
            guard let self, self.isAnswering else { return } // a late chunk from a stopped request
            self.answer = (self.answer ?? "") + chunk
        }
        let onDone: (String?) -> Void = { [weak self] error in
            guard let self, self.isAnswering else { return }
            self.isAnswering = false
            self.answerError = error
            // VoiceOver hears the end of the answer or the error; sighted users see the footer hint change.
            self.announceAnswerEnd(error ?? S.answerDone)
        }
        // The role snapshot at ask time: a role switched mid-answer applies to the next request only.
        let role = Settings.shared.rolePrompt
        // Local RAG context, if folders are configured. The dispatch waits for the search and
        // is dropped when the request was stopped or replaced meanwhile.
        let dispatch: ([RagHit]) -> Void = { [weak self] hits in
            guard let self, self.isAnswering, self.asked == text else { return }
            self.ragSources = hits.map { "\($0.chunk.path):\($0.chunk.startLine)-\($0.chunk.endLine)" }
            let question = hits.isEmpty ? text : LauncherModel.ragQuestion(text, hits: hits)
            self.dispatch(question: question, role: role, onText: onText, onDone: onDone)
        }
        let folders = Settings.shared.ragFolders
        if folders.isEmpty {
            dispatch([])
        } else {
            RagStore.shared.search(text, limit: 6) { hits in
                DispatchQueue.main.async { dispatch(hits) }
            }
        }
    }

    /// Wraps the question with the RAG excerpts for CLI runners (a single prompt string):
    /// answer only from the excerpts, citing them.
    static func ragQuestion(_ question: String, hits: [RagHit]) -> String {
        var block = "CONTEXT (answer only from these excerpts from my files; cite every claim taken from them as [file:start-end]; if they lack the answer, say so instead of guessing):\n"
        for hit in hits { block += "\n\(hit.chunk.citation)\n\(hit.chunk.text)\n" }
        return question + "\n\n" + block
    }

    private func dispatch(question: String, role: String, onText: @escaping (String) -> Void, onDone: @escaping (String?) -> Void) {
        claude.cancel()
        api.cancel()
        gemini.cancel()
        codex.cancel()
        opencode.cancel()
        if let connection = Settings.shared.connection {
            api.ask(question, via: connection, role: role, onText: onText, onDone: onDone)
        } else if case let .gemini(model) = Settings.shared.choice {
            gemini.ask(question, role: role, model: model, onText: onText, onDone: onDone)
        } else if Settings.shared.choice == .codex {
            codex.ask(question, role: role, onText: onText, onDone: onDone)
        } else if Settings.shared.choice == .opencode {
            if opencodeEnabled {
                opencode.ask(question, role: role, onText: onText, onDone: onDone)
            } else {
                // OpenCode is disabled in this build: say so and let the person pick another
                // model — the saved choice stays and is never switched silently.
                onDone(S.errOpencodeDisabled)
            }
        } else {
            claude.ask(question, role: role, web: webAccess, onText: onText, onDone: onDone)
        }
    }

    /// Esc: stop an answer, leave the answer view, or hide the panel.
    func escape() {
        if isAnswering {
            // The visible partial text stays; a later copy marks it as partial.
            wasStopped = answer != nil && !answer!.isEmpty
            claude.cancel()
            api.cancel()
            gemini.cancel()
            codex.cancel()
            opencode.cancel()
            isAnswering = false
        } else if answer != nil {
            answer = nil
            answerError = nil
            ragSources = []
            claude.reset()
            api.reset()
            gemini.reset()
            codex.reset()
            opencode.reset()
            query = ""
            capturedText = nil
            capturedFrom = nil
        } else if !query.isEmpty {
            query = ""
            hits = []
            actions = []
        } else {
            hide()
        }
    }

    func copyAnswer() {
        guard let a = answer, !a.isEmpty else { return }
        NSPasteboard.general.clearContents()
        NSPasteboard.general.setString(a, forType: .string)
        flashCopied()
    }

    /// Copies the whole exchange as a Markdown report: question, model, role, sources and the answer,
    /// with a partial marker when it was interrupted or is still streaming.
    func copyMarkdown() {
        guard let a = answer, !a.isEmpty else { return }
        let md = MarkdownReport.make(
            question: asked,
            model: Settings.shared.title(of: Settings.shared.choice),
            role: Settings.shared.role.title,
            sources: ragSources,
            answer: a,
            partial: isAnswering || wasStopped
        )
        NSPasteboard.general.clearContents()
        NSPasteboard.general.setString(md, forType: .string)
        flashCopied()
    }

    func resetIfStale() {
        answer = nil
        answerError = nil
        isAnswering = false
        wasStopped = false
        copied = false
        ragSources = []
        webAccess = false // web tools need an explicit command again after the long pause
        claude.reset()
        api.reset()
        gemini.reset()
        codex.reset()
        opencode.reset()
        query = ""
        capturedText = nil
        capturedFrom = nil
        hits = []
        actions = []
        selection = 0
    }
}

// MARK: - Citations and selected text

/// Opens RAG citations [file:startLine-endLine]: in VS Code / Cursor (`-g` jumps to
/// the line) when one is installed, else in the default editor for the file type.
enum CitationOpener {
    /// [path:startLine-endLine]; the path may not contain ] or newlines.
    static let pattern = #"\[[^\[\]\n]+:\d+-\d+\]"#

    static func url(for citation: String) -> URL? {
        guard let match = CitationOpener.parse(citation) else { return nil }
        var components = URLComponents()
        components.scheme = "lumi-cite"
        components.host = "open"
        components.queryItems = [
            URLQueryItem(name: "path", value: match.path),
            URLQueryItem(name: "start", value: String(match.start)),
            URLQueryItem(name: "end", value: String(match.end)),
        ]
        return components.url
    }

    /// Parses "[path:startLine-endLine]" without regex: the path is everything
    /// before the last colon that is followed by two number groups split by a dash.
    static func parse(_ citation: String) -> (path: String, start: Int, end: Int)? {
        guard citation.hasPrefix("["), citation.hasSuffix("]") else { return nil }
        let inner = citation.dropFirst().dropLast()
        guard let dash = inner.lastIndex(of: "-") else { return nil }
        let endPart = inner[inner.index(after: dash)...]
        guard !endPart.isEmpty, endPart.allSatisfy(\.isNumber), let end = Int(endPart) else { return nil }
        let head = inner[..<dash]
        guard let colon = head.lastIndex(of: ":") else { return nil }
        let startPart = head[head.index(after: colon)...]
        guard !startPart.isEmpty, startPart.allSatisfy(\.isNumber), let start = Int(startPart) else { return nil }
        let path = String(head[..<colon])
        return path.isEmpty ? nil : (path, start, end)
    }

    static func open(_ url: URL) {
        guard let items = URLComponents(url: url, resolvingAgainstBaseURL: false)?.queryItems,
              let path = items.first(where: { $0.name == "path" })?.value,
              let start = items.first(where: { $0.name == "start" })?.value.flatMap(Int.init) else {
            NSSound.beep()
            return
        }
        open(path: path, startLine: start)
    }

    static func open(path: String, startLine: Int) {
        guard FileManager.default.fileExists(atPath: path) else { NSSound.beep(); return }
        if let editor = editorCommand(for: path) {
            let p = Process()
            p.executableURL = URL(fileURLWithPath: editor)
            p.arguments = ["-g", "\(path):\(startLine)"]
            p.standardOutput = FileHandle.nullDevice
            p.standardError = FileHandle.nullDevice
            try? p.run()
        } else {
            NSWorkspace.shared.open(URL(fileURLWithPath: path))
        }
    }

    /// `code` (VS Code) or `cursor`, whichever is installed; nil means "no editor CLI".
    static func editorCommand(for path: String) -> String? {
        for name in ["code", "cursor"] {
            for dir in ["/opt/homebrew/bin", "/usr/local/bin", NSHomeDirectory() + "/.local/bin"] {
                let candidate = dir + "/" + name
                if FileManager.default.isExecutableFile(atPath: candidate) { return candidate }
            }
        }
        return nil
    }
}

/// The text selected in the frontmost app, via the Accessibility API. Returns nil
/// (never crashes, never blocks the UI) when Accessibility rights are missing, the
/// focused element exposes no selected text, or the app is slow to answer.
enum SelectedText {
    static let maxLength = 2000

    /// Synchronous and potentially slow on a busy app — call from a background queue.
    static func grab() -> String? {
        guard AXIsProcessTrusted() else { return nil } // no rights — silently skip, no prompt
        let systemWide = AXUIElementCreateSystemWide()
        var focused: CFTypeRef?
        guard AXUIElementCopyAttributeValue(systemWide, kAXFocusedUIElementAttribute as CFString, &focused) == .success,
              focused != nil else { return nil }
        var value: CFTypeRef?
        guard AXUIElementCopyAttributeValue(focused as! AXUIElement, kAXSelectedTextAttribute as CFString, &value) == .success,
              let text = value as? String else { return nil }
        let trimmed = text.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty else { return nil }
        return trimmed.count > maxLength ? String(trimmed.prefix(maxLength)) : trimmed
    }
}

// MARK: - Views

struct LauncherView: View {
    @ObservedObject var model: LauncherModel
    @ObservedObject var settings = Settings.shared
    @FocusState private var isFocused: Bool

    var body: some View {
        VStack(spacing: 0) {
            HStack(spacing: 12) {
                MascotView(isWalking: model.isAnswering)
                    .frame(width: 26, height: 24)
                TextField(model.answer != nil ? S.followupPlaceholder : S.searchPlaceholder, text: $model.query)
                    .textFieldStyle(.plain)
                    .font(.system(size: 24, weight: .regular))
                    .focused($isFocused)
                    .onSubmit { model.activate() }
                if model.isAnswering {
                    ProgressView().controlSize(.small)
                }
                // Web tools for the next Claude request, off until pressed (or ⌘⇧W).
                Button {
                    model.webAccess.toggle()
                } label: {
                    Image(systemName: model.webAccess ? "globe" : "globe.slash")
                        .font(.system(size: 14, weight: .medium))
                        .foregroundStyle(model.webAccess ? Color.lumi : Color.secondary)
                }
                .buttonStyle(.plain)
                .help(model.webAccess ? S.webOn : S.webOff)
                .accessibilityLabel(model.webAccess ? S.webOn : S.webOff)
                ModelPicker(isCompact: true)
            }
            .padding(.horizontal, 18)
            .frame(height: 58)

            // Where an explicitly captured text came from (⌘⇧A).
            if model.answer == nil, let from = model.capturedFrom {
                Divider()
                HStack(spacing: 6) {
                    Image(systemName: "doc.on.doc").font(.system(size: 11))
                    Text(S.capturedFrom(from)).font(.system(size: 11))
                    Spacer()
                }
                .foregroundStyle(.secondary)
                .padding(.horizontal, 18)
                .padding(.vertical, 6)
            }

            if model.answer != nil {
                Divider()
                AnswerView(model: model)
            } else if !model.rows.isEmpty {
                Divider()
                ResultsView(model: model)
            }
        }
        .frame(width: 720)
        .id(settings.language)
        .background(VisualEffect().clipShape(RoundedRectangle(cornerRadius: 26, style: .continuous)))
        .overlay(RoundedRectangle(cornerRadius: 26, style: .continuous).strokeBorder(Color.primary.opacity(0.12)))
        .onAppear { isFocused = true }
        .onReceive(NotificationCenter.default.publisher(for: .launcherShown)) { _ in isFocused = true }
    }
}

struct ResultsView: View {
    @ObservedObject var model: LauncherModel

    var body: some View {
        ScrollViewReader { proxy in
            ScrollView {
                VStack(spacing: 2) {
                    ForEach(Array(model.rows.enumerated()), id: \.offset) { index, row in
                        RowView(row: row, query: model.query, isSelected: index == model.selection) {
                            model.selection = index
                            model.activate()
                        }
                            .id(index)
                            .contentShape(Rectangle())
                            .onTapGesture {
                                model.selection = index
                                model.activate()
                            }
                    }
                }
                .padding(8)
            }
            .frame(maxHeight: 420)
            .fixedSize(horizontal: false, vertical: true)
            .onChange(of: model.selection) { _, s in proxy.scrollTo(s) }
        }
    }
}

struct RowView: View {
    let row: Row
    let query: String
    let isSelected: Bool
    /// What the row does when activated: selects it and runs it. Wired as an accessibility
    /// action, because a bare tap gesture leaves the row button without a press action —
    /// VoiceOver could hear the row but could not open it (verified in the AX tree).
    var onActivate: () -> Void = {}

    var body: some View {
        HStack(spacing: 10) {
            switch row {
            case .ask:
                MascotView(color: isSelected ? .white : .ghost, eyes: isSelected ? nil : .black)
                    .frame(width: 28, height: 28)
                VStack(alignment: .leading, spacing: 1) {
                    Text(S.askRow(Settings.shared.title(of: Settings.shared.choice))).font(.system(size: 14, weight: .semibold))
                    Text(query).font(.system(size: 12)).foregroundStyle(.secondary).lineLimit(1)
                }
                Spacer()
                Text("⌘↩").font(.system(size: 12)).foregroundStyle(.tertiary)
            case .chatGPT:
                Image(systemName: "bubble.left.and.text.bubble.right.fill")
                    .font(.system(size: 17))
                    .foregroundStyle(isSelected ? Color.white : Color(red: 0.06, green: 0.64, blue: 0.5))
                    .frame(width: 28, height: 28)
                VStack(alignment: .leading, spacing: 1) {
                    Text(S.askChatgpt).font(.system(size: 14, weight: .semibold))
                    Text(S.chatgptNote).font(.system(size: 12)).foregroundStyle(.secondary).lineLimit(1)
                }
                Spacer()
                Text("⇧⌘↩").font(.system(size: 12)).foregroundStyle(.tertiary)
            case let .action(action):
                Image(systemName: action.symbol)
                    .font(.system(size: 15, weight: .semibold))
                    .foregroundStyle(isSelected ? Color.white : Color.accentColor)
                    .frame(width: 28, height: 28)
                    .background(
                        RoundedRectangle(cornerRadius: 7, style: .continuous)
                            .fill(isSelected ? Color.white.opacity(0.2) : Color.primary.opacity(0.06))
                    )
                VStack(alignment: .leading, spacing: 1) {
                    Text(action.title).font(.system(size: 14, weight: .semibold)).lineLimit(1)
                    Text(action.subtitle).font(.system(size: 11)).foregroundStyle(.secondary).lineLimit(1)
                }
                Spacer()
                Text(S.actionHint).font(.system(size: 12)).foregroundStyle(.tertiary)
            case let .hit(hit):
                Image(nsImage: NSWorkspace.shared.icon(forFile: hit.path))
                    .resizable()
                    .frame(width: 28, height: 28)
                VStack(alignment: .leading, spacing: 1) {
                    Text(hit.name).font(.system(size: 14, weight: .medium)).lineLimit(1)
                    Text(hit.isApp ? S.application : hit.subtitle)
                        .font(.system(size: 11))
                        .foregroundStyle(.secondary)
                        .lineLimit(1)
                        .truncationMode(.middle)
                }
                Spacer()
            }
        }
        .padding(.horizontal, 10)
        .padding(.vertical, 6)
        .background(
            RoundedRectangle(cornerRadius: 8, style: .continuous)
                .fill(isSelected ? Color.accentColor.opacity(0.85) : Color.clear)
        )
        .foregroundStyle(isSelected ? Color.white : Color.primary)
        // One element per row, named for VoiceOver, acting as a button; the chosen row is announced.
        .accessibilityElement(children: .ignore)
        .accessibilityLabel(row.accessibilityName)
        .accessibilityAddTraits(isSelected ? [.isButton, .isSelected] : [.isButton])
        .accessibilityAction(.default) { onActivate() }
    }
}

struct AnswerView: View {
    @ObservedObject var model: LauncherModel

    var body: some View {
        ScrollViewReader { proxy in
            ScrollView {
                VStack(alignment: .leading, spacing: 10) {
                    Text(model.asked)
                        .font(.system(size: 13, weight: .semibold))
                        .foregroundStyle(.secondary)
                    if let answer = model.answer, !answer.isEmpty {
                        Text(markdown(answer))
                            .font(.system(size: 15))
                            .textSelection(.enabled)
                            .lineSpacing(3)
                    } else if model.isAnswering {
                        Text(S.thinking).foregroundStyle(.secondary)
                    }
                    if let error = model.answerError {
                        Text(markdown(error)).foregroundStyle(.red)
                    }
                    Color.clear.frame(height: 1).id("end")
                }
                .frame(maxWidth: .infinity, alignment: .leading)
                .padding(18)
            }
            .frame(maxHeight: 460)
            .fixedSize(horizontal: false, vertical: true)
            .onChange(of: model.answer) { _, _ in proxy.scrollTo("end", anchor: .bottom) }
        }
        HStack {
            Text(model.isAnswering ? S.hintStop : S.hintDone("⌘C"))
            if model.answer != nil, !model.answer!.isEmpty {
                Spacer()
                if model.copied {
                    Text("✓ " + S.copied)
                        .font(.system(size: 11))
                        .foregroundStyle(Color.lumi)
                        .transition(.opacity)
                }
                Button(S.copyMarkdown) { model.copyMarkdown() }
                    .buttonStyle(.plain)
                    .font(.system(size: 11, weight: .medium))
                    .foregroundStyle(Color.lumi)
                    .keyboardShortcut("c", modifiers: [.command, .shift])
            }
            Spacer()
        }
        .font(.system(size: 11))
        .foregroundStyle(.tertiary)
        .padding(.horizontal, 18)
        .padding(.bottom, 10)
        .animation(.easeOut(duration: 0.2), value: model.copied)
        .environment(\.openURL, OpenURLAction { url in handleCitationClick(url) })
    }

    private func markdown(_ s: String) -> AttributedString {
        let options = AttributedString.MarkdownParsingOptions(interpretedSyntax: .inlineOnlyPreservingWhitespace)
        var attr = (try? AttributedString(markdown: s, options: options)) ?? AttributedString(s)
        // Citations [file:startLine-endLine] become links: a click opens the file
        // at that line in the default editor.
        var range = attr.startIndex..<attr.endIndex
        while let found = attr[range].range(of: CitationOpener.pattern, options: [.regularExpression]) {
            let citation = String(attr[found].characters)
            if let url = CitationOpener.url(for: citation) {
                attr[found].link = url
                attr[found].underlineStyle = .single
            }
            if found.upperBound > range.upperBound { break }
            range = found.upperBound..<attr.endIndex
        }
        return attr
    }

    /// Clicks on citation links; other links (rare in answers) open as usual.
    @Environment(\.openURL) private var openURLAction

    private func handleCitationClick(_ url: URL) -> OpenURLAction.Result {
        if url.scheme == "lumi-cite" {
            CitationOpener.open(url)
            return .handled
        }
        return .systemAction
    }
}

extension Color {
    /// The ghost's own teal, all year round.
    static let ghost = Color(red: 93 / 255, green: 202 / 255, blue: 165 / 255)
    /// The accent for buttons and links: teal, or pumpkin orange in the Halloween week.
    static var lumi: Color { Mascot.isHalloween ? Color(red: 1, green: 138 / 255, blue: 40 / 255) : ghost }
}

/// Lumi, the glowing ghost: B body, E eyes and mouth.
/// `step` 1 is the floating pose: the ghost rises a pixel and its hem ripples the other way.
enum Mascot {
    static let width = 14
    static var height: Int { isHalloween ? 12 + hat.count : 12 }

    /// From October 24 to November 1 Lumi wears a witch's hat and the accent turns pumpkin orange.
    /// LUMI_HALLOWEEN=1 forces it on (and =0 off), to try it any day.
    /// Checked on every use, not once at launch: Lumi often runs for weeks without a restart.
    static var isHalloween: Bool {
        if let forced = ProcessInfo.processInfo.environment["LUMI_HALLOWEEN"] { return forced == "1" }
        let d = Calendar.current.dateComponents([.month, .day], from: Date())
        return (d.month == 10 && d.day! >= 24) || (d.month == 11 && d.day! == 1)
    }

    /// The hat: H crown and brim, O the orange band.
    private static let hat = [
        "........HH....",
        ".......HHH....",
        "......HHHH....",
        ".....OOOOOO...",
        "..HHHHHHHHHH..",
    ]

    private static let rows = [
        "....BBBBBB....",
        "..BBBBBBBBBB..",
        ".BBBBBBBBBBBB.",
        ".BBBBBBBBBBBB.",
        "BBBEEBBBBEEBBB",
        "BBBEEBBBBEEBBB",
        "BBBBBBBBBBBBBB",
        "BBBBBBEEBBBBBB",
        "BBBBBBBBBBBBBB",
        "BBBBBBBBBBBBBB",
    ]
    private static let hems = ["BB..BBBBBB..BB", "..BBBB..BBBB.."]

    /// Each lit pixel as (column, row, isEye), row 0 at the top. With the hat on, the ghost sits below it.
    static func pixels(step: Int = 0, withHat: Bool = true) -> [(x: Int, y: Int, isEye: Bool)] {
        let lift = step == 1 ? 0 : 1
        let top = withHat && isHalloween ? hat.count : 0
        var out: [(x: Int, y: Int, isEye: Bool)] = []
        for (r, line) in (rows + [hems[step]]).enumerated() {
            for (c, ch) in line.enumerated() where ch != "." {
                out.append((c, r + lift + top, ch == "E"))
            }
        }
        return out
    }

    /// The hat's pixels as (column, row, isBand); empty outside the Halloween week. It bobs with the ghost.
    static func hatPixels(step: Int = 0) -> [(x: Int, y: Int, isBand: Bool)] {
        guard isHalloween else { return [] }
        let lift = step == 1 ? 0 : 1
        var out: [(x: Int, y: Int, isBand: Bool)] = []
        for (r, line) in hat.enumerated() {
            for (c, ch) in line.enumerated() where ch != "." {
                out.append((c, r + lift, ch == "O"))
            }
        }
        return out
    }
}

/// Lumi in the panel; it walks while `isWalking`. `eyes` nil cuts the eyes out instead.
struct MascotView: View {
    var color: Color = .ghost
    var eyes: Color? = .black
    var isWalking = false

    var body: some View {
        TimelineView(.animation(minimumInterval: 0.18, paused: !isWalking)) { context in
            let step = isWalking ? Int(context.date.timeIntervalSinceReferenceDate / 0.18) % 2 : 0
            Canvas { ctx, size in
                let u = min(size.width / CGFloat(Mascot.width), size.height / CGFloat(Mascot.height))
                let x0 = (size.width - u * CGFloat(Mascot.width)) / 2
                let y0 = (size.height - u * CGFloat(Mascot.height)) / 2
                for p in Mascot.pixels(step: step) {
                    // A hair of overlap so neighbouring pixels never show a seam.
                    let rect = CGRect(x: x0 + CGFloat(p.x) * u, y: y0 + CGFloat(p.y) * u, width: u + 0.4, height: u + 0.4)
                    var layer = ctx
                    if p.isEye, eyes == nil { layer.blendMode = .destinationOut }
                    layer.fill(Path(rect), with: .color(p.isEye ? (eyes ?? color) : color))
                }
                for p in Mascot.hatPixels(step: step) {
                    let rect = CGRect(x: x0 + CGFloat(p.x) * u, y: y0 + CGFloat(p.y) * u, width: u + 0.4, height: u + 0.4)
                    let hat = Color(red: 0.36, green: 0.2, blue: 0.52), band = Color(red: 1, green: 138 / 255, blue: 40 / 255)
                    ctx.fill(Path(rect), with: .color(p.isBand ? band : hat))
                }
            }
            .compositingGroup()
        }
    }
}

struct VisualEffect: NSViewRepresentable {
    func makeNSView(context: Context) -> NSVisualEffectView {
        let v = NSVisualEffectView()
        v.material = .popover
        v.blendingMode = .behindWindow
        v.state = .active
        return v
    }

    func updateNSView(_ v: NSVisualEffectView, context: Context) {}
}

extension Notification.Name {
    static let launcherShown = Notification.Name("launcherShown")
}

// MARK: - Panel

final class LauncherPanel: NSPanel {
    var model: LauncherModel?

    override var canBecomeKey: Bool { true }

    override func resignKey() {
        super.resignKey()
        orderOut(nil)
    }

    override func keyDown(with event: NSEvent) {
        if handle(event) { return }
        super.keyDown(with: event)
    }

    /// Keys the panel answers before the text field sees them.
    func handle(_ event: NSEvent) -> Bool {
        guard let model, isKeyWindow else { return false }
        let cmd = event.modifierFlags.contains(.command)
        switch Int(event.keyCode) {
        case kVK_Escape:
            model.escape()
            return true
        case kVK_DownArrow where model.answer == nil:
            model.move(1)
            return true
        case kVK_UpArrow where model.answer == nil:
            model.move(-1)
            return true
        case kVK_Return, kVK_ANSI_KeypadEnter:
            if cmd && event.modifierFlags.contains(.shift) {
                model.askChatGPT()
                return true
            }
            if cmd {
                model.activate(forceAsk: true)
                return true
            }
            if event.modifierFlags.contains(.option) {
                model.activate(reveal: true)
                return true
            }
            return false
        case kVK_ANSI_A where cmd && event.modifierFlags.contains(.shift):
            model.captureSelection() // ⌘⇧A: take the selected text, on an explicit command
            return true
        case kVK_ANSI_W where cmd && event.modifierFlags.contains(.shift):
            model.webAccess.toggle() // ⌘⇧W: web tools for the next Claude request
            return true
        case kVK_ANSI_C where cmd && model.answer != nil && model.query.isEmpty:
            if let editor = firstResponder as? NSTextView, editor.selectedRange().length > 0 { return false }
            if event.modifierFlags.contains(.shift) {
                model.copyMarkdown()
            } else {
                model.copyAnswer()
            }
            return true
        default:
            return false
        }
    }
}

// MARK: - Welcome window

/// What the welcome window shows and changes: Claude's sign-in, the login item, the window itself.
final class WelcomeModel: ObservableObject {
    enum Auth { case checking, signedIn, signedOut, missing }

    @Published var auth: Auth = .checking
    @Published var isMascotWalking = false
    @Published var isAddingConnection = false
    let form = ConnectionForm()

    func startAdding() {
        form.reset()
        isAddingConnection = true
    }

    /// The offline route: the add-connection form, already on Ollama.
    func startAddingOllama() {
        form.reset()
        form.preset = .ollama
        isAddingConnection = true
    }

    func saveConnection() {
        let c = Connection(
            name: form.name.trimmingCharacters(in: .whitespaces),
            baseURL: form.baseURL.trimmingCharacters(in: .whitespaces),
            model: form.model.trimmingCharacters(in: .whitespaces)
        )
        Settings.shared.add(c, key: form.key.trimmingCharacters(in: .whitespacesAndNewlines))
        isAddingConnection = false
    }
    @Published var launchesAtLogin = SMAppService.mainApp.status == .enabled
    @Published var showsOnLaunch: Bool {
        didSet { UserDefaults.standard.set(showsOnLaunch, forKey: "showsWelcomeOnLaunch") }
    }

    var openSearch: () -> Void = {}
    var onLoginItemChange: () -> Void = {}

    @Published var hotkey = Hotkey.current
    @Published var isRecordingHotkey = false
    @Published var isHotkeyTaken = false
    /// Registers a shortcut (nil lets go of it while a new one is recorded); false when another app holds it.
    var applyHotkey: (Hotkey?) -> Bool = { _ in true }
    private var recorder: Any?

    /// Waits for the next shortcut pressed in the window and makes it the hotkey.
    func recordHotkey() {
        isHotkeyTaken = false
        isRecordingHotkey = true
        // Let go of the current one, so pressing it now records it instead of opening the bar.
        _ = applyHotkey(nil)
        recorder = NSEvent.addLocalMonitorForEvents(matching: .keyDown) { [weak self] event in
            guard let self else { return event }
            if event.keyCode == UInt16(kVK_Escape) {
                self.finishRecording(nil)
            } else if let key = Hotkey(event) {
                self.finishRecording(key)
            } else {
                NSSound.beep()
            }
            return nil
        }
    }

    func resetHotkey() {
        if isRecordingHotkey { finishRecording(nil) }
        isHotkeyTaken = false
        if applyHotkey(.standard) {
            Hotkey.current = .standard
            hotkey = .standard
        } else {
            _ = applyHotkey(hotkey)
        }
    }

    func resetHotkeyRecording() { finishRecording(nil) }

    private func finishRecording(_ key: Hotkey?) {
        if let recorder { NSEvent.removeMonitor(recorder) }
        recorder = nil
        isRecordingHotkey = false
        if let key, applyHotkey(key) {
            Hotkey.current = key
            hotkey = key
        } else {
            isHotkeyTaken = key != nil
            _ = applyHotkey(hotkey)
        }
    }

    init() {
        showsOnLaunch = UserDefaults.standard.object(forKey: "showsWelcomeOnLaunch") as? Bool ?? true
    }

    /// Asks `claude auth status`, which answers from the local credentials without a model call.
    func checkAuth() {
        guard !_checking else { return } // one flight: the window fires this on every activation
        guard let binary = ClaudeRunner.binary else {
            auth = .missing
            return
        }
        _checking = true
        auth = .checking
        DispatchQueue.global().async { [weak self] in
            let p = Process()
            p.executableURL = URL(fileURLWithPath: binary)
            p.arguments = ["auth", "status"]
            let out = Pipe()
            p.standardOutput = out
            p.standardError = FileHandle.nullDevice
            var isSignedIn = false
            if (try? p.run()) != nil {
                let data = out.fileHandleForReading.readDataToEndOfFile()
                // A CLI that never exits must not park this thread and the status forever.
                for _ in 0..<150 where p.isRunning { usleep(100_000) }
                if p.isRunning { p.terminate() }
                let json = try? JSONSerialization.jsonObject(with: data) as? [String: Any]
                isSignedIn = json?["loggedIn"] as? Bool ?? false
            }
            DispatchQueue.main.async { [weak self] in
                self?._checking = false
                self?.auth = isSignedIn ? .signedIn : .signedOut
            }
        }
    }

    private var _checking = false

    /// Opens Terminal on `claude auth login` through a throwaway .command file (no Automation permission needed).
    func signIn() {
        guard let binary = ClaudeRunner.binary else { return }
        // Single quotes in the path (a home like /Users/O'Brien) must not break the script.
        let quoted = binary.replacingOccurrences(of: "'", with: "'\\''")
        let url = FileManager.default.temporaryDirectory.appendingPathComponent("claudelight-login.command")
        let script = "#!/bin/zsh\n'\(quoted)' auth login\necho\necho '\(S.loginDone.replacingOccurrences(of: "'", with: ""))'\n"
        try? script.write(to: url, atomically: true, encoding: .utf8)
        try? FileManager.default.setAttributes([.posixPermissions: 0o755], ofItemAtPath: url.path)
        NSWorkspace.shared.open(url)
    }

    func setLaunchesAtLogin(_ isOn: Bool) {
        do {
            if isOn { try SMAppService.mainApp.register() } else { try SMAppService.mainApp.unregister() }
        } catch {
            NSSound.beep()
        }
        launchesAtLogin = SMAppService.mainApp.status == .enabled
        onLoginItemChange()
    }
}

/// The add-connection form's fields.
/// Whether Ollama answers on this computer, and which models it has.
enum OllamaStatus: Equatable {
    case checking, missing, ready([String])

    static let downloadPage = URL(string: "https://ollama.com/download")!

    /// Whether an address points at Ollama on this computer.
    static func isOllama(_ address: String) -> Bool {
        address.contains("localhost:11434") || address.contains("127.0.0.1:11434")
    }

    /// Ollama's installed models, or nil when it doesn't answer. 127.0.0.1 rather than localhost: Ollama listens on
    /// IPv4 only, and trying IPv6 first can eat the timeout.
    static func models() async -> [String]? {
        var request = URLRequest(url: URL(string: "http://127.0.0.1:11434/api/tags")!)
        request.timeoutInterval = 5
        guard let (data, _) = try? await URLSession.shared.data(for: request),
              let json = try? JSONSerialization.jsonObject(with: data) as? [String: Any]
        else { return nil }
        return (json["models"] as? [[String: Any]] ?? []).compactMap { $0["name"] as? String }
    }

    static func check(_ done: @escaping (OllamaStatus) -> Void) {
        Task {
            let found = await models()
            await MainActor.run { done(found.map { .ready($0) } ?? .missing) }
        }
    }

    struct Failure: LocalizedError {
        let errorDescription: String?
    }

    fileprivate static func post(_ path: String, _ body: [String: Any]) -> URLRequest {
        var request = URLRequest(url: URL(string: "http://127.0.0.1:11434" + path)!)
        request.httpMethod = "POST"
        // For a stream this is the longest pause between chunks, so a stalled download fails instead of hanging.
        request.timeoutInterval = 60
        request.setValue("application/json", forHTTPHeaderField: "Content-Type")
        request.httpBody = try? JSONSerialization.data(withJSONObject: body)
        return request
    }

    /// Downloads a model, reporting progress from 0 to 1. Ollama keeps the finished parts, so a retry resumes.
    static func pull(_ model: String, progress: @escaping @MainActor (Double) -> Void) async throws {
        let (bytes, _) = try await URLSession.shared.bytes(for: post("/api/pull", ["model": model, "stream": true]))
        var layers: [String: (total: Double, done: Double)] = [:]
        for try await line in bytes.lines {
            guard let json = try? JSONSerialization.jsonObject(with: Data(line.utf8)) as? [String: Any] else { continue }
            if let error = json["error"] as? String { throw Failure(errorDescription: error) }
            if let digest = json["digest"] as? String, let total = json["total"] as? Double, total > 0 {
                layers[digest] = (total, json["completed"] as? Double ?? 0)
                let total = layers.values.reduce(0) { $0 + $1.total }
                let done = layers.values.reduce(0) { $0 + $1.done }
                await progress(done / total)
            }
            if json["status"] as? String == "success" { return }
        }
        throw Failure(errorDescription: "Ollama")
    }

    /// Builds one of Lumi's models on top of its downloaded base: the prompt, settings and sample dialogs.
    static func create(_ recipe: LumiRecipe) async throws {
        let messages = LumiModels.examples.flatMap {
            [["role": "user", "content": $0.question], ["role": "assistant", "content": $0.answer]]
        }
        var request = post("/api/create", [
            "model": recipe.name, "from": recipe.base, "system": LumiModels.system(for: "macOS"), "messages": messages,
            "parameters": ["temperature": recipe.temperature, "num_ctx": 8192], "stream": false,
        ])
        request.timeoutInterval = 300
        let (data, _) = try await URLSession.shared.data(for: request)
        let json = try? JSONSerialization.jsonObject(with: data) as? [String: Any]
        if let error = json?["error"] as? String { throw Failure(errorDescription: error) }
    }
}

extension OllamaStatus {
    /// Lumi's models built by an older version don't know which system they run on; rebuilding one from the base
    /// already on disk takes seconds and downloads nothing. Models whose base is gone are left as they are.
    static func refreshOwnModels() async {
        guard let installed = await models() else { return }
        for recipe in LumiModels.all where recipe.isInstalled(in: installed) && installed.contains(recipe.base) {
            guard let (data, _) = try? await URLSession.shared.data(for: post("/api/show", ["model": recipe.name])),
                  let json = try? JSONSerialization.jsonObject(with: data) as? [String: Any] else { continue }
            let current = (json["system"] as? String ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
            if current != LumiModels.system(for: "macOS") { try? await create(recipe) }
        }
    }
}

extension LumiRecipe {
    /// This computer's memory, in whole gigabytes.
    static let memoryGB = Int((Double(ProcessInfo.processInfo.physicalMemory) / 1_073_741_824).rounded())

    /// The largest model that fits this computer.
    static var recommended: LumiRecipe {
        LumiModels.all.last { $0.memoryGB <= memoryGB } ?? LumiModels.all[0]
    }

    var size: String { String(format: "%.1f", sizeGB) }

    func isInstalled(in models: [String]) -> Bool {
        models.contains(name) || models.contains(name + ":latest")
    }
}

/// Where the download and setup of one of Lumi's models stands.
enum LumiInstall: Equatable {
    case idle, ollamaDownloading(Double), ollamaStarting, downloading(Double), building, failed(String)

    var isBusy: Bool {
        switch self {
        case .idle, .failed: false
        default: true
        }
    }
}

/// Installs Ollama itself, so the offline route needs no trip to a website.
enum OllamaSetup {
    static let archive = URL(string: "https://ollama.com/download/Ollama-darwin.zip")!
    static let sizeGB = "0.2"
    /// Ollama's Developer ID team: the app is installed only if it's signed by them.
    private static let requirement = "anchor apple generic and certificate leaf[subject.OU] = \"3MU9H2V9Y9\""

    private static var installed: URL? {
        ["/Applications/Ollama.app", NSHomeDirectory() + "/Applications/Ollama.app"]
            .map { URL(fileURLWithPath: $0) }
            .first { FileManager.default.fileExists(atPath: $0.path) }
    }

    /// Downloads Ollama when it isn't on this Mac, checks its signature, moves it to Applications,
    /// starts it and waits until it answers.
    static func install(stage: @escaping @MainActor (LumiInstall) -> Void) async throws {
        var app = installed
        if app == nil {
            await stage(.ollamaDownloading(0))
            let zip = try await download(archive) { part in await stage(.ollamaDownloading(part)) }
            await stage(.ollamaStarting)
            let folder = FileManager.default.temporaryDirectory.appendingPathComponent("lumi-ollama-" + UUID().uuidString)
            try await run("/usr/bin/ditto", ["-x", "-k", zip.path, folder.path])
            try? FileManager.default.removeItem(at: zip)
            let unpacked = folder.appendingPathComponent("Ollama.app")
            try await run("/usr/bin/codesign", ["--verify", "--deep", "--strict", "-R=" + requirement, unpacked.path])
            let applications = FileManager.default.isWritableFile(atPath: "/Applications")
                ? URL(fileURLWithPath: "/Applications")
                : URL(fileURLWithPath: NSHomeDirectory() + "/Applications")
            try FileManager.default.createDirectory(at: applications, withIntermediateDirectories: true)
            let target = applications.appendingPathComponent("Ollama.app")
            try FileManager.default.moveItem(at: unpacked, to: target)
            try? FileManager.default.removeItem(at: folder)
            app = target
        }
        await stage(.ollamaStarting)
        guard let app else { return }
        _ = try? await NSWorkspace.shared.openApplication(at: app, configuration: NSWorkspace.OpenConfiguration())
        for _ in 0..<90 {
            if await OllamaStatus.models() != nil { return }
            try await Task.sleep(nanoseconds: 1_000_000_000)
        }
        throw OllamaStatus.Failure(errorDescription: S.ollamaNotStarted)
    }

    private static func download(_ url: URL, progress: @escaping (Double) async -> Void) async throws -> URL {
        try await withCheckedThrowingContinuation { done in
            var watch: NSKeyValueObservation?
            let task = URLSession.shared.downloadTask(with: url) { file, response, error in
                watch?.invalidate()
                guard let file, error == nil, (response as? HTTPURLResponse)?.statusCode == 200 else {
                    return done.resume(throwing: error ?? OllamaStatus.Failure(errorDescription: "ollama.com"))
                }
                // The system deletes `file` when this returns, so keep it under a name of our own.
                let kept = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString + ".zip")
                do {
                    try FileManager.default.moveItem(at: file, to: kept)
                    done.resume(returning: kept)
                } catch {
                    done.resume(throwing: error)
                }
            }
            watch = task.progress.observe(\.fractionCompleted) { p, _ in Task { await progress(p.fractionCompleted) } }
            task.resume()
        }
    }

    private static func run(_ tool: String, _ arguments: [String]) async throws {
        try await Task.detached {
            let p = Process()
            p.executableURL = URL(fileURLWithPath: tool)
            p.arguments = arguments
            p.standardOutput = FileHandle.nullDevice
            p.standardError = FileHandle.nullDevice
            try p.run()
            p.waitUntilExit()
            if p.terminationStatus != 0 { throw OllamaStatus.Failure(errorDescription: "Ollama") }
        }.value
    }
}

final class ConnectionForm: ObservableObject {
    @Published var preset: ServicePreset = .openRouter {
        didSet {
            baseURL = preset.baseURL
            if name.isEmpty || ServicePreset.allCases.contains(where: { $0.title == name }) { name = preset.title }
            if preset == .ollama { checkOllama() }
        }
    }
    @Published var ollama: OllamaStatus = .checking
    @Published var lumiRecipe = LumiRecipe.recommended
    @Published var lumiInstall = LumiInstall.idle
    private var installTask: Task<Void, Never>?

    /// Installs Ollama if needed, then downloads the chosen model's base, builds the Lumi model on it and fills it in.
    func installLumi() {
        let recipe = lumiRecipe
        let needsOllama = ollama == .missing
        installTask?.cancel()
        lumiInstall = needsOllama ? .ollamaDownloading(0) : .downloading(0)
        installTask = Task { @MainActor in
            do {
                if needsOllama {
                    try await OllamaSetup.install { [weak self] in self?.lumiInstall = $0 }
                    guard !Task.isCancelled else { return } // a restarted install owns the form now
                    ollama = .ready(await OllamaStatus.models() ?? [])
                    lumiInstall = .downloading(0)
                }
                try await OllamaStatus.pull(recipe.base) { [weak self] in self?.lumiInstall = .downloading($0) }
                try Task.checkCancellation()
                lumiInstall = .building
                try await OllamaStatus.create(recipe)
                try Task.checkCancellation()
                lumiInstall = .idle
                model = recipe.name
                checkOllama()
            } catch is CancellationError {
                // A restarted or reset install left this one behind on purpose.
            } catch {
                lumiInstall = .failed(error.localizedDescription)
            }
        }
    }

    func useLumi() { model = lumiRecipe.name }

    func checkOllama() {
        ollama = .checking
        OllamaStatus.check { [weak self] status in
            guard let self else { return }
            self.ollama = status
            // Fill in the first installed model so the form is ready to save.
            if case let .ready(models) = status, let first = models.first, self.model.isEmpty { self.model = first }
        }
    }
    @Published var name = ServicePreset.openRouter.title
    @Published var baseURL = ServicePreset.openRouter.baseURL
    @Published var model = ""
    @Published var key = ""

    var isValid: Bool {
        !name.trimmingCharacters(in: .whitespaces).isEmpty
            && Logic.isKeySafe(baseURL.trimmingCharacters(in: .whitespaces))
            && !model.trimmingCharacters(in: .whitespaces).isEmpty
    }

    func reset() {
        installTask?.cancel()
        lumiInstall = .idle
        preset = .openRouter
        name = preset.title
        model = ""
        key = ""
    }
}

struct ConnectionFormView: View {
    @ObservedObject var form: ConnectionForm
    var onCancel: () -> Void
    var onSave: () -> Void

    var body: some View {
        VStack(alignment: .leading, spacing: 14) {
            Text(S.formTitle).font(.system(size: 17, weight: .semibold))
            Text(S.formSubtitle)
                .font(.system(size: 12)).foregroundStyle(.secondary)

            Form {
                Picker(S.service, selection: $form.preset) {
                    ForEach(ServicePreset.allCases) { Text($0.title).tag($0) }
                }
                TextField(S.name, text: $form.name)
                TextField(S.address, text: $form.baseURL, prompt: Text("https://…/v1"))
                TextField(S.model, text: $form.model, prompt: Text(form.preset.modelHint))
                SecureField(S.apiKey, text: $form.key, prompt: Text(form.preset == .gigaChat ? S.hintGigachatKey : form.preset.needsKey ? S.keyStored : S.keyNotNeeded))
            }
            .formStyle(.columns)
            .font(.system(size: 13))

            if form.preset == .ollama { ollamaHelp }

            HStack {
                Spacer()
                Button(S.cancel, action: onCancel).keyboardShortcut(.cancelAction)
                Button(S.connect, action: onSave)
                    .keyboardShortcut(.defaultAction)
                    .disabled(!form.isValid)
            }
        }
        .padding(22)
        .frame(width: 400)
    }

    /// Under the Ollama preset: whether it's installed, with a download link and the first command if not.
    @ViewBuilder private var ollamaHelp: some View {
        VStack(alignment: .leading, spacing: 6) {
            switch form.ollama {
            case .checking:
                HStack(spacing: 6) { ProgressView().controlSize(.mini); Text("Ollama…").foregroundStyle(.secondary) }
            case .missing:
                Text(S.ollamaMissing).fixedSize(horizontal: false, vertical: true)
                lumiSetup([])
                if !form.lumiInstall.isBusy {
                    Text(S.ollamaAuto(OllamaSetup.sizeGB)).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
                    HStack {
                        Link(S.ollamaDownload, destination: OllamaStatus.downloadPage).controlSize(.small)
                        Button(S.checkAgain, action: form.checkOllama).controlSize(.small)
                    }
                }
            case let .ready(models):
                Label(S.ollamaReady(String(models.count)), systemImage: "checkmark.circle.fill").foregroundStyle(Color.lumi)
                lumiSetup(models)
                if !models.isEmpty {
                    Divider().padding(.vertical, 2)
                    Text(S.ollamaPick).foregroundStyle(.secondary)
                    // The exact installed names, so the model field can't hold a name Ollama doesn't have.
                    FlowButtons(items: models, selected: form.model) { form.model = $0 }
                }
            }
        }
        .font(.system(size: 12))
        .padding(10)
        .frame(maxWidth: .infinity, alignment: .leading)
        .background(RoundedRectangle(cornerRadius: 8).fill(Color.primary.opacity(0.05)))
    }

    /// Lumi's own models: pick a size, then download and set it up in one press.
    @ViewBuilder private func lumiSetup(_ models: [String]) -> some View {
        let recipe = form.lumiRecipe
        let busy = form.lumiInstall.isBusy
        Text(S.lumiOwn).fixedSize(horizontal: false, vertical: true)
        Picker("", selection: $form.lumiRecipe) {
            ForEach(LumiModels.all, id: \.self) { Text($0.title).tag($0) }
        }
        .pickerStyle(.segmented).labelsHidden().disabled(busy)
        Text(S.lumiFit(recipe.title, String(recipe.memoryGB), String(LumiRecipe.memoryGB))
             + (recipe.memoryGB > LumiRecipe.memoryGB ? " " + S.lumiSlow : ""))
            .foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
        switch form.lumiInstall {
        case let .ollamaDownloading(part):
            ProgressView(value: part) { Text(S.ollamaDownloading(String(Int(part * 100)))) }
                .tint(.lumi)
        case .ollamaStarting:
            HStack(spacing: 6) { ProgressView().controlSize(.mini); Text(S.ollamaStarting) }
        case let .downloading(part):
            ProgressView(value: part) { Text(S.lumiDownloading(recipe.title, String(Int(part * 100)))) }
                .tint(.lumi)
        case .building:
            HStack(spacing: 6) { ProgressView().controlSize(.mini); Text(S.lumiBuilding(recipe.title)) }
        case .idle, .failed:
            if case let .failed(reason) = form.lumiInstall {
                Text(S.lumiFailed(reason)).foregroundStyle(.red).fixedSize(horizontal: false, vertical: true)
            }
            if recipe.isInstalled(in: models) {
                Button(S.lumiUse(recipe.title), action: form.useLumi).controlSize(.small)
            } else {
                Button(S.lumiInstall(recipe.title, recipe.size), action: form.installLumi)
                    .buttonStyle(.borderedProminent).tint(.lumi).controlSize(.small)
            }
        }
    }
}

struct WelcomeView: View {
    @ObservedObject var model: WelcomeModel
    @ObservedObject var settings = Settings.shared
    @ObservedObject var updates = UpdateChecker.shared

    var body: some View {
        VStack(spacing: 0) {
            MascotView(isWalking: model.isMascotWalking)
                .frame(width: 84, height: 72)
                .onHover { model.isMascotWalking = $0 }
                .padding(.top, 34)

            Text("Lumi")
                .font(.system(size: 26, weight: .bold, design: .rounded))
                .padding(.top, 14)
            Text(S.welcomeSubtitle)
                .font(.system(size: 13))
                .foregroundStyle(.secondary)
                .padding(.top, 4)

            hotkeyRow.padding(.top, 22)

            if let version = updates.newVersion {
                Link(destination: UpdateChecker.releasesPage) {
                    Label(S.updateAvailable(version), systemImage: "arrow.down.circle.fill")
                }
                .font(.system(size: 13, weight: .semibold))
                .foregroundStyle(Color.lumi)
                .padding(.top, 14)
            }

            VStack(spacing: 0) {
                authRow
                Divider().padding(.leading, 14)
                HStack {
                    Text(S.model)
                    Spacer()
                    ModelPicker()
                }
                .padding(.horizontal, 14).padding(.vertical, 10)
                Divider().padding(.leading, 14)
                HStack {
                    Text(S.language)
                    Spacer()
                    LanguagePicker()
                }
                .padding(.horizontal, 14).padding(.vertical, 6)
                ForEach(settings.connections) { c in
                    Divider().padding(.leading, 14)
                    HStack(spacing: 8) {
                        Image(systemName: "link").foregroundStyle(.secondary)
                        VStack(alignment: .leading, spacing: 1) {
                            Text(c.name)
                            Text(c.model).font(.system(size: 11)).foregroundStyle(.secondary)
                        }
                        Spacer()
                        Button {
                            settings.remove(c)
                        } label: {
                            Image(systemName: "trash")
                        }
                        .buttonStyle(.borderless)
                        .help(S.deleteConnection)
                    }
                    .padding(.horizontal, 14).padding(.vertical, 8)
                }
                Divider().padding(.leading, 14)
                HStack {
                    Button(S.connectModel, action: model.startAdding)
                        .buttonStyle(.borderless)
                        .foregroundStyle(Color.lumi)
                    Spacer()
                }
                .padding(.horizontal, 14).padding(.vertical, 10)
                if !settings.connections.contains(where: { OllamaStatus.isOllama($0.baseURL) }) {
                    Divider().padding(.leading, 14)
                    HStack(spacing: 8) {
                        Image(systemName: "airplane").foregroundStyle(.secondary)
                        Button(S.ollamaOffer, action: model.startAddingOllama)
                            .buttonStyle(.borderless)
                            .foregroundStyle(Color.lumi)
                        Spacer()
                    }
                    .padding(.horizontal, 14).padding(.vertical, 10)
                }
                Divider().padding(.leading, 14)
                Toggle(S.launchAtLogin, isOn: Binding(
                    get: { model.launchesAtLogin },
                    set: { model.setLaunchesAtLogin($0) }
                ))
                .padding(.horizontal, 14).padding(.vertical, 10)
                Divider().padding(.leading, 14)
                Toggle(S.showOnLaunch, isOn: $model.showsOnLaunch)
                    .padding(.horizontal, 14).padding(.vertical, 10)
                Divider().padding(.leading, 14)
                Toggle(S.showChatgpt, isOn: $settings.showsChatGPT)
                    .padding(.horizontal, 14).padding(.vertical, 10)
                Divider().padding(.leading, 14)
                RagFoldersSection()
            }
            .toggleStyle(.switch)
            .controlSize(.small)
            .font(.system(size: 13))
            .background(RoundedRectangle(cornerRadius: 12, style: .continuous).fill(Color.primary.opacity(0.05)))
            .padding(.horizontal, 24)
            .padding(.top, 22)

            Spacer(minLength: 22)

            Button(action: model.openSearch) {
                Text(S.openSearch)
                    .font(.system(size: 14, weight: .semibold))
                    .frame(maxWidth: .infinity)
                    .padding(.vertical, 6)
            }
            .buttonStyle(.borderedProminent)
            .tint(.lumi)
            .controlSize(.large)
            .keyboardShortcut(.defaultAction)
            .padding(.horizontal, 24)

            HStack {
                Button(S.quitApp) { NSApp.terminate(nil) }
                Spacer()
                Button(S.uninstall) { Uninstaller.confirmAndRun() }
            }
            .buttonStyle(.borderless)
            .font(.system(size: 12))
            .foregroundStyle(.secondary)
            .padding(.horizontal, 26)
            .padding(.top, 12)
            .padding(.bottom, 18)
        }
        .frame(width: 400)
        .id(settings.language)
        .frame(minHeight: 560)
        .fixedSize(horizontal: false, vertical: true)
        .background(VisualEffect())
        .sheet(isPresented: $model.isAddingConnection) {
            ConnectionFormView(form: model.form, onCancel: { model.isAddingConnection = false }, onSave: model.saveConnection)
        }
        .onAppear { model.checkAuth() }
        .onReceive(NotificationCenter.default.publisher(for: NSApplication.didBecomeActiveNotification)) { _ in
            model.checkAuth()
        }
    }

    @ViewBuilder private var authRow: some View {
        HStack(spacing: 8) {
            switch model.auth {
            case .checking:
                ProgressView().controlSize(.mini)
                Text(S.authChecking).foregroundStyle(.secondary)
                Spacer()
            case .signedIn:
                Circle().fill(Color.green).frame(width: 8, height: 8)
                Text(S.authOk)
                Spacer()
            case .signedOut:
                Circle().fill(Color.orange).frame(width: 8, height: 8)
                Text(S.authSignedOut)
                Spacer()
                Button(S.signIn, action: model.signIn).controlSize(.small)
            case .missing:
                Circle().fill(Color.red).frame(width: 8, height: 8)
                Text(S.authMissing)
                Spacer()
                Link(S.download, destination: URL(string: "https://claude.com/claude-code")!)
            }
        }
        .font(.system(size: 13))
        .padding(.horizontal, 14)
        .padding(.vertical, 10)
    }
}

/// A wrapping row of small buttons, one per item; the selected one is tinted.
struct FlowButtons: View {
    let items: [String]
    let selected: String
    let onPick: (String) -> Void

    var body: some View {
        VStack(alignment: .leading, spacing: 4) {
            ForEach(items, id: \.self) { item in
                Button(item) { onPick(item) }
                    .buttonStyle(.bordered)
                    .controlSize(.small)
                    .tint(item == selected ? .lumi : nil)
            }
        }
    }
}

extension WelcomeView {
    /// The shortcut as key caps, with a way to pick another one.
    @ViewBuilder var hotkeyRow: some View {
        VStack(spacing: 6) {
            HStack(spacing: 6) {
                if model.isRecordingHotkey {
                    Text(S.hotkeyRecord)
                        .font(.system(size: 12))
                        .foregroundStyle(Color.lumi)
                        .multilineTextAlignment(.center)
                        .frame(maxWidth: 300)
                } else {
                    ForEach(Array(model.hotkey.caps.enumerated()), id: \.offset) { KeyCap($0.element) }
                    Text(S.hotkeyHint)
                        .font(.system(size: 13))
                        .foregroundStyle(.secondary)
                }
            }
            HStack(spacing: 10) {
                Button(model.isRecordingHotkey ? S.cancel : S.hotkeyChange) {
                    model.isRecordingHotkey ? model.resetHotkeyRecording() : model.recordHotkey()
                }
                if model.hotkey != .standard && !model.isRecordingHotkey {
                    Button(S.hotkeyReset, action: model.resetHotkey)
                }
            }
            .buttonStyle(.link)
            .font(.system(size: 11))
            if model.isHotkeyTaken {
                Text(S.hotkeyTaken).font(.system(size: 11)).foregroundStyle(.red)
            }
        }
    }
}

struct KeyCap: View {
    let label: String
    init(_ label: String) { self.label = label }

    var body: some View {
        Text(label)
            .font(.system(size: 13, weight: .medium, design: .rounded))
            .frame(minWidth: 26, minHeight: 24)
            .background(RoundedRectangle(cornerRadius: 6, style: .continuous).fill(Color.primary.opacity(0.08)))
            .overlay(RoundedRectangle(cornerRadius: 6, style: .continuous).strokeBorder(Color.primary.opacity(0.15)))
    }
}

// MARK: - App

private var debugLogTrimmedAt = Date.distantPast

/// Appends a line to ~/Library/Logs/Lumi.log.
func debugLog(_ line: String) {
    let url = URL(fileURLWithPath: NSHomeDirectory() + "/Library/Logs/Lumi.log")
    // The log grows on every open/close of the panel; once a day it's cut back instead of growing forever.
    let now = Date()
    if now.timeIntervalSince(debugLogTrimmedAt) > 24 * 3600 {
        debugLogTrimmedAt = now
        let size = (try? FileManager.default.attributesOfItem(atPath: url.path)[.size] as? Int) ?? 0
        if size > 1_000_000 { try? FileManager.default.removeItem(at: url) }
    }
    let data = Data("\(Date()) \(line)\n".utf8)
    if let h = try? FileHandle(forWritingTo: url) {
        h.seekToEndOfFile()
        h.write(data)
        try? h.close()
    } else {
        try? data.write(to: url)
    }
}

/// Removes Lumi completely: login item, saved keys, settings, and the app itself (to the Trash, so it can be restored).
enum Uninstaller {
    static func confirmAndRun() {
        NSApp.activate(ignoringOtherApps: true)
        let alert = NSAlert()
        alert.messageText = S.uninstallTitle
        alert.informativeText = S.uninstallText
        alert.alertStyle = .warning
        alert.addButton(withTitle: S.uninstallButton)
        alert.addButton(withTitle: S.cancel)
        alert.buttons.first?.hasDestructiveAction = true
        guard alert.runModal() == .alertFirstButtonReturn else { return }

        try? SMAppService.mainApp.unregister()
        for connection in Settings.shared.connections { Keychain.delete(connection.id) }
        if let domain = Bundle.main.bundleIdentifier { UserDefaults.standard.removePersistentDomain(forName: domain) }
        let support = FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask)[0]
        try? FileManager.default.removeItem(at: support.appendingPathComponent("Lumi"))
        // A running app may move its own bundle; the process keeps running from memory until it quits.
        NSWorkspace.shared.recycle([Bundle.main.bundleURL]) { _, _ in
            DispatchQueue.main.async { NSApp.terminate(nil) }
        }
    }
}

/// Asks GitHub once a day whether a newer release is out; the menu bar menu and the welcome window then offer it.
final class UpdateChecker: ObservableObject {
    static let shared = UpdateChecker()
    static let releasesPage = URL(string: "https://github.com/AlbertS15/Lumi/releases/latest")!
    private static let latestRelease = URL(string: "https://api.github.com/repos/AlbertS15/Lumi/releases/latest")!

    @Published private(set) var newVersion: String?
    var onChange: (() -> Void)?
    private var timer: Timer?

    func start() {
        let current = Bundle.main.object(forInfoDictionaryKey: "CFBundleShortVersionString") as? String ?? ""
        // Builds made from source without a release tag have no real version to compare.
        guard !current.isEmpty, !current.hasPrefix("0.") else { return }
        check(current)
        timer = Timer.scheduledTimer(withTimeInterval: 24 * 3600, repeats: true) { [weak self] _ in self?.check(current) }
    }

    private func check(_ current: String) {
        var request = URLRequest(url: Self.latestRelease)
        request.setValue("application/vnd.github+json", forHTTPHeaderField: "Accept")
        URLSession.shared.dataTask(with: request) { [weak self] data, _, _ in
            guard let data,
                  let json = try? JSONSerialization.jsonObject(with: data) as? [String: Any],
                  let tag = json["tag_name"] as? String else { return }
            let latest = tag.hasPrefix("v") ? String(tag.dropFirst()) : tag
            guard Self.isNewer(latest, than: current) else { return }
            DispatchQueue.main.async {
                guard self?.newVersion != latest else { return }
                self?.newVersion = latest
                self?.onChange?()
            }
        }.resume()
    }

    /// Compares dotted version numbers: 1.10.0 is newer than 1.9.2.
    static func isNewer(_ a: String, than b: String) -> Bool { Logic.isNewer(a, than: b) }
}

final class AppDelegate: NSObject, NSApplicationDelegate, NSMenuDelegate {
    private var panel: LauncherPanel!
    private let model = LauncherModel()
    private var statusItem: NSStatusItem!
    private var hotKey: EventHotKeyRef?
    private var isoHotKey: EventHotKeyRef?
    private var monitor: Any?
    private var hiddenAt = Date.distantPast
    private let welcome = WelcomeModel()
    private var welcomeWindow: NSWindow?
    private var loginItem: NSMenuItem?
    private var languageWatch: AnyCancellable?

    func applicationDidFinishLaunching(_ notification: Notification) {
        NSApp.setActivationPolicy(.accessory)
        Self.retireClaudeLight()
        Task.detached { await OllamaStatus.refreshOwnModels() } // its first call is OllamaStatus.models():
        // it wakes a cold Ollama while the bar opens, so the first chat doesn't eat the 120 s timeout
        // bring the local RAG index up to date for the configured folders
        RagStore.shared.update(folders: Settings.shared.ragFolders)
        buildMainMenu()
        buildPanel()
        buildMenu()
        registerHotKey()

        monitor = NSEvent.addLocalMonitorForEvents(matching: .keyDown) { [weak self] event in
            guard let panel = self?.panel, event.window === panel else { return event }
            return panel.handle(event) ? nil : event
        }
        model.hide = { [weak self] in self?.hidePanel() }
        welcome.openSearch = { [weak self] in
            self?.welcomeWindow?.close()
            self?.showPanel()
        }
        welcome.onLoginItemChange = { [weak self] in self?.syncLoginItem() }
        NotificationCenter.default.addObserver(self, selector: #selector(addConnection), name: .addConnection, object: nil)
        UpdateChecker.shared.onChange = { [weak self] in self?.rebuildMenu() }
        UpdateChecker.shared.start()

        if welcome.showsOnLaunch && !Self.launchedAsLoginItem() { showWelcome() }
    }

    /// Opening the app again while it runs (Finder, Launchpad, Spotlight) brings the welcome window back.
    func applicationShouldHandleReopen(_ sender: NSApplication, hasVisibleWindows flag: Bool) -> Bool {
        showWelcome()
        return false
    }

    /// The file watcher must not outlive the UI: the FSEvents stream and the sweep
    /// timer stop before the process goes away.
    func applicationWillTerminate(_ notification: Notification) {
        RagStore.shared.shutdown()
    }

    private static func launchedAsLoginItem() -> Bool {
        guard let event = NSAppleEventManager.shared().currentAppleEvent else { return false }
        return event.eventID == kAEOpenApplication
            && event.paramDescriptor(forKeyword: keyAEPropData)?.enumCodeValue == keyAELaunchedAsLogInItem
    }

    @objc func showWelcome() {
        if welcomeWindow == nil {
            let window = NSWindow(
                contentRect: NSRect(x: 0, y: 0, width: 400, height: 520),
                styleMask: [.titled, .closable, .fullSizeContentView],
                backing: .buffered,
                defer: false
            )
            window.titlebarAppearsTransparent = true
            window.titleVisibility = .hidden
            window.isMovableByWindowBackground = true
            window.isReleasedWhenClosed = false
            let host = NSHostingController(rootView: WelcomeView(model: welcome))
            host.sizingOptions = [.preferredContentSize]
            window.contentViewController = host
            window.center()
            welcomeWindow = window
            // A closed window must not leave the key recorder behind, swallowing keyDowns app-wide.
            NotificationCenter.default.addObserver(self, selector: #selector(welcomeResigned),
                name: NSWindow.didResignKeyNotification, object: window)
        }
        NSApp.activate(ignoringOtherApps: true)
        welcomeWindow?.makeKeyAndOrderFront(nil)
    }

    @objc private func welcomeResigned() {
        if welcome.isRecordingHotkey { welcome.resetHotkeyRecording() }
    }

    /// Rebuilds the model submenu each time it opens: Claude models, then connections, ticking the current one.
    func menuNeedsUpdate(_ menu: NSMenu) {
        menu.removeAllItems()
        let settings = Settings.shared
        func add(_ title: String, _ choice: Choice) {
            let item = NSMenuItem(title: title, action: #selector(pickModel(_:)), keyEquivalent: "")
            item.representedObject = choice.stored
            item.target = self
            item.state = settings.choice == choice ? .on : .off
            menu.addItem(item)
        }
        for m in ClaudeModel.allCases { add("\(m.title) — \(m.note)", .claude(m)) }
        menu.addItem(.separator())
        menu.addItem(.separator())
        add("\(S.codexTitle) — \(S.noteCodex)", .codex)
        menu.addItem(.separator())
        if opencodeEnabled {
            add("\(S.opencodeTitle) — \(S.noteOpencode)", .opencode)
            menu.addItem(.separator())
        }
        for m in GeminiModel.allCases { add("\(m.title) — \(m.note)", .gemini(m)) }
        if !settings.connections.isEmpty {
            menu.addItem(.separator())
            for c in settings.connections { add("\(c.name) — \(c.model)", .custom(c.id)) }
        }
        menu.addItem(.separator())
        let roleHeader = NSMenuItem(title: S.roleSection, action: nil, keyEquivalent: "")
        menu.addItem(roleHeader)
        for r in settings.roles {
            let item = NSMenuItem(title: r.title, action: #selector(pickRole(_:)), keyEquivalent: "")
            item.representedObject = r.id
            item.target = self
            item.state = settings.roleID == r.id ? .on : .off
            menu.addItem(item)
        }
        menu.addItem(.separator())
        let item = NSMenuItem(title: S.connectModel, action: #selector(addConnection), keyEquivalent: "")
        item.target = self
        menu.addItem(item)
    }

    private func syncLoginItem() {
        loginItem?.state = SMAppService.mainApp.status == .enabled ? .on : .off
        welcome.launchesAtLogin = SMAppService.mainApp.status == .enabled
    }

    private func buildPanel() {
        panel = LauncherPanel(
            contentRect: NSRect(x: 0, y: 0, width: 720, height: 58),
            styleMask: [.borderless, .nonactivatingPanel, .fullSizeContentView],
            backing: .buffered,
            defer: false
        )
        panel.model = model
        panel.isFloatingPanel = true
        panel.level = .modalPanel
        panel.backgroundColor = .clear
        panel.isOpaque = false
        panel.hasShadow = true
        panel.isMovableByWindowBackground = true
        panel.hidesOnDeactivate = false
        panel.collectionBehavior = [.canJoinAllSpaces, .fullScreenAuxiliary, .transient]

        // The controller resizes the window to the SwiftUI content; resized() then pins the top edge.
        let host = NSHostingController(rootView: LauncherView(model: model))
        host.sizingOptions = [.preferredContentSize]
        panel.contentViewController = host
        host.view.wantsLayer = true
        host.view.layer?.backgroundColor = .clear
        host.view.layer?.cornerRadius = 26
        host.view.layer?.cornerCurve = .continuous
        host.view.layer?.masksToBounds = true
        panel.setContentSize(NSSize(width: 720, height: 58))
        NotificationCenter.default.addObserver(self, selector: #selector(resized), name: NSWindow.didResizeNotification, object: panel)
        NotificationCenter.default.addObserver(self, selector: #selector(panelHidden), name: NSWindow.didResignKeyNotification, object: panel)
    }

    /// Keeps the top edge fixed as results and answers grow the panel downward.
    @objc private func resized() {
        guard let screen = panel.screen ?? NSScreen.main else { return }
        var size = panel.frame.size
        if size.width < 100 || size.height < 58 { size = NSSize(width: 720, height: 58) }
        let top = screen.visibleFrame.maxY - screen.visibleFrame.height * 0.22
        let x = screen.visibleFrame.midX - size.width / 2
        let frame = NSRect(x: x, y: top - size.height, width: size.width, height: size.height)
        if panel.frame != frame {
            panel.setFrame(frame, display: true)
            panel.invalidateShadow()
        }
    }

    @objc private func panelHidden() { hiddenAt = Date() }

    private func buildMenu() {
        statusItem = NSStatusBar.system.statusItem(withLength: NSStatusItem.squareLength)
        statusItem.button?.image = Self.sparkImage()
        rebuildMenu()
        // Published fires before the value is stored, so rebuild on the next turn of the run loop.
        languageWatch = Settings.shared.$language.dropFirst().sink { [weak self] _ in
            DispatchQueue.main.async { self?.rebuildMenu() }
        }
    }

    @objc private func uninstall() { Uninstaller.confirmAndRun() }

    @objc private func openReleases() { NSWorkspace.shared.open(UpdateChecker.releasesPage) }

    /// Opens the GitHub bug form with the version, system and model filled in (no addresses or keys).
    @objc private func reportBug() {
        let settings = Settings.shared
        var model = settings.title(of: settings.choice)
        if let c = settings.connection { model += " / " + c.model }
        #if arch(arm64)
        let chip = "Apple Silicon"
        #else
        let chip = "Intel"
        #endif
        let version = Bundle.main.object(forInfoDictionaryKey: "CFBundleShortVersionString") as? String ?? "?"
        var url = URLComponents(string: "https://github.com/AlbertS15/Lumi/issues/new")!
        url.queryItems = [
            URLQueryItem(name: "template", value: "bug_report.yml"),
            URLQueryItem(name: "version", value: version),
            URLQueryItem(name: "os", value: "macOS \(ProcessInfo.processInfo.operatingSystemVersionString), \(chip)"),
            URLQueryItem(name: "model", value: model),
        ]
        if let link = url.url { NSWorkspace.shared.open(link) }
    }

    /// Lumi used to be called ClaudeLight (same bundle id, so settings carry over). Two copies would both
    /// grab the hotkey, so the old one is quit and its app moved to the Trash, where it can be restored.
    private static func retireClaudeLight() {
        let me = Bundle.main.bundleURL.standardizedFileURL
        for app in NSRunningApplication.runningApplications(withBundleIdentifier: Bundle.main.bundleIdentifier ?? "")
        where app.bundleURL?.standardizedFileURL != me {
            app.terminate()
        }
        let old = ["/Applications/ClaudeLight.app", NSHomeDirectory() + "/Applications/ClaudeLight.app"]
            .map { URL(fileURLWithPath: $0) }
            .filter { FileManager.default.fileExists(atPath: $0.path) }
        if !old.isEmpty {
            // Give the old process a moment to quit before its bundle moves.
            DispatchQueue.main.asyncAfter(deadline: .now() + 1.5) { NSWorkspace.shared.recycle(old) }
        }
    }

    /// An app without a Dock icon has no menu bar of its own; this hidden one makes ⌘Q, ⌘C and ⌘V work in its windows.
    private func buildMainMenu() {
        let main = NSMenu()
        let appItem = NSMenuItem()
        let appMenu = NSMenu()
        appMenu.addItem(withTitle: S.quitApp, action: #selector(NSApplication.terminate(_:)), keyEquivalent: "q")
        appItem.submenu = appMenu
        main.addItem(appItem)
        let editItem = NSMenuItem()
        let editMenu = NSMenu(title: "Edit")
        editMenu.addItem(withTitle: "Cut", action: #selector(NSText.cut(_:)), keyEquivalent: "x")
        editMenu.addItem(withTitle: "Copy", action: #selector(NSText.copy(_:)), keyEquivalent: "c")
        editMenu.addItem(withTitle: "Paste", action: #selector(NSText.paste(_:)), keyEquivalent: "v")
        editMenu.addItem(withTitle: "Select All", action: #selector(NSText.selectAll(_:)), keyEquivalent: "a")
        editItem.submenu = editMenu
        main.addItem(editItem)
        NSApp.mainMenu = main
    }

    private func rebuildMenu() {
        let menu = NSMenu()
        if let version = UpdateChecker.shared.newVersion {
            menu.addItem(withTitle: "⬆︎ " + S.updateAvailable(version), action: #selector(openReleases), keyEquivalent: "")
            menu.addItem(.separator())
        }
        menu.addItem(withTitle: S.menuOpenSearch(Hotkey.current.label), action: #selector(togglePanel), keyEquivalent: "")
        menu.addItem(withTitle: S.menuWindow, action: #selector(showWelcome), keyEquivalent: "")
        let login = NSMenuItem(title: S.menuLaunchAtLogin, action: #selector(toggleLogin(_:)), keyEquivalent: "")
        login.state = SMAppService.mainApp.status == .enabled ? .on : .off
        menu.addItem(login)
        loginItem = login
        let models = NSMenu()
        models.delegate = self
        let modelItem = NSMenuItem(title: S.model, action: nil, keyEquivalent: "")
        modelItem.submenu = models
        menu.addItem(modelItem)
        menu.addItem(.separator())
        menu.addItem(withTitle: S.menuReportBug, action: #selector(reportBug), keyEquivalent: "")
        menu.addItem(withTitle: S.uninstall, action: #selector(uninstall), keyEquivalent: "")
        menu.addItem(withTitle: S.menuQuit, action: #selector(NSApplication.terminate(_:)), keyEquivalent: "q")
        for item in menu.items where item.action != #selector(NSApplication.terminate(_:)) { item.target = self }
        statusItem.menu = menu
    }

    /// The menu bar Lumi, a template image (eyes cut out) so it follows the menu bar's colour.
    static func sparkImage() -> NSImage {
        let image = NSImage(size: NSSize(width: 18, height: 14), flipped: true) { _ in
            NSColor.black.setFill()
            for p in Mascot.pixels(withHat: false) where !p.isEye {
                NSRect(x: 2 + CGFloat(p.x), y: 1 + CGFloat(p.y), width: 1, height: 1).fill()
            }
            return true
        }
        image.isTemplate = true
        image.accessibilityDescription = "Lumi"
        return image
    }

    @objc private func pickModel(_ item: NSMenuItem) {
        Settings.shared.choice = Choice(stored: item.representedObject as? String ?? "")
    }

    @objc private func pickRole(_ item: NSMenuItem) {
        Settings.shared.roleID = item.representedObject as? String ?? RolePresets.builtIn[0].id
    }

    @objc private func addConnection() {
        showWelcome()
        welcome.startAdding()
    }

    @objc private func toggleLogin(_ item: NSMenuItem) {
        do {
            if SMAppService.mainApp.status == .enabled {
                try SMAppService.mainApp.unregister()
            } else {
                try SMAppService.mainApp.register()
            }
        } catch {
            NSSound.beep()
        }
        syncLoginItem()
    }

    private func registerHotKey() {
        var spec = EventTypeSpec(eventClass: OSType(kEventClassKeyboard), eventKind: UInt32(kEventHotKeyPressed))
        InstallEventHandler(GetApplicationEventTarget(), { _, _, data in
            guard let data else { return noErr }
            let delegate = Unmanaged<AppDelegate>.fromOpaque(data).takeUnretainedValue()
            DispatchQueue.main.async { delegate.togglePanel() }
            return noErr
        }, 1, &spec, Unmanaged.passUnretained(self).toOpaque(), nil)

        welcome.applyHotkey = { [weak self] key in
            guard let self else { return false }
            let ok = self.setHotkey(key)
            self.rebuildMenu()
            return ok
        }
        _ = setHotkey(Hotkey.current)
    }

    /// Swaps the registered shortcut; nil just lets go of it. False when another app already holds the new one.
    private func setHotkey(_ key: Hotkey?) -> Bool {
        if let hotKey { UnregisterEventHotKey(hotKey) }
        if let isoHotKey { UnregisterEventHotKey(isoHotKey) }
        hotKey = nil
        isoHotKey = nil
        guard let key else { return true }
        let id = EventHotKeyID(signature: OSType(0x434C4C54), id: 1) // 'CLLT'
        let status = RegisterEventHotKey(key.keyCode, key.modifiers, id, GetApplicationEventTarget(), 0, &hotKey)
        // Option + the key left of 1: ANSI keyboards report it as Grave, ISO (European) ones as Section.
        if key == .standard {
            RegisterEventHotKey(UInt32(kVK_ISO_Section), key.modifiers, id, GetApplicationEventTarget(), 0, &isoHotKey)
        }
        debugLog("hotkey \(key.label), status \(status)")
        return status == noErr
    }

    @objc func togglePanel() {
        debugLog("toggle, visible=\(panel.isVisible)")
        panel.isVisible ? hidePanel() : showPanel()
    }

    private func showPanel() {
        // A fresh start after a few minutes away, like Spotlight; a quick reopen keeps the answer.
        if Date().timeIntervalSince(hiddenAt) > 300 { model.resetIfStale() }
        resized()
        NSApp.activate(ignoringOtherApps: true)
        panel.makeKeyAndOrderFront(nil)
        NotificationCenter.default.post(name: .launcherShown, object: nil)
    }

    private func hidePanel() {
        panel.orderOut(nil)
        hiddenAt = Date()
    }
}

let app = NSApplication.shared
let delegate = AppDelegate()
app.delegate = delegate
app.run()
