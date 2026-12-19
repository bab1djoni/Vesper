import Foundation
import Observation

struct AppPaths {
    static let current = AppPaths(bundle: Bundle.main.bundleURL)
    let data, cache, downloadRoot, defaultFolder: URL
    let installed: Bool

    init(bundle: URL) {
        let parent = bundle.deletingLastPathComponent()
        installed = parent.lastPathComponent == "Applications"
        if installed {
            data = URL.applicationSupportDirectory.appendingPathComponent("Vesper")
            cache = URL.cachesDirectory.appendingPathComponent("tv.vesper.desktop")
            downloadRoot = URL.downloadsDirectory
            defaultFolder = downloadRoot.appendingPathComponent("Vesper")
        } else {
            data = parent.appendingPathComponent(".vesper")
            cache = data.appendingPathComponent("cache")
            downloadRoot = parent
            defaultFolder = parent.appendingPathComponent("Загрузки")
        }
    }

    func allowsDownload(to url: URL) -> Bool {
        let folder = url.resolvingSymlinksInPath().standardizedFileURL
        let base = downloadRoot.resolvingSymlinksInPath().standardizedFileURL
        guard folder.isFileURL, !folder.pathComponents.contains(where:{ $0.lowercased().hasSuffix(".app") }) else { return false }
        if folder.path.hasPrefix(base.path + "/") { return true }
        return installed && FileManager.default.isWritableFile(atPath:folder.path) &&
            (try? folder.resourceValues(forKeys:[.isDirectoryKey]).isDirectory) == true
    }
}

struct SavedAudio: Codable, Equatable {
    let id: Int
    let label: String
}

// Store stable choices only. Playback URLs expire, and torrent URLs are process-local.
enum WatchSource: Codable, Equatable {
    case provider(name: String, voice: String, height: Int, key: String? = nil)
    case site(voice: String?, quality: String?)
    case torrent(release: String, file: Int?, voice: String? = nil, track: SavedAudio? = nil)

    func audio(for release: String, file: Int?) -> (voice:String?, track:SavedAudio?)? {
        guard case let .torrent(id, index, voice, track) = self, release == id, file == index else { return nil }
        return (voice, track)
    }

    var tab: Int {
        let route = switch self {
        case .provider: "provider"
        case .site: "site"
        case .torrent: "torrent"
        }
        return PlaybackCore.call("selection.route", ["route":route])["index"] as? Int ?? 0
    }
}

struct Mark: Codable, Identifiable {
    let film: Film
    let season, episode: Int
    var seconds: Double = 0
    var duration: Double = 0
    var source: WatchSource?
    var providerTrack: SavedAudio?

    func providerAudio(for selected: WatchSource?) -> SavedAudio? {
        guard case let .provider(name, voice, _, key?) = continuation, !key.isEmpty,
              case let .provider(next, dub, _, publication) = selected,
              name == next, voice == dub, key == publication else { return nil }
        return providerTrack
    }

    var continuation: WatchSource? { resume > 0 ? source : nil }
    var id: String { "\(film.id):\(season):\(episode)" }
    fileprivate var progress: [String:Any] {
        guard seconds.isFinite, duration.isFinite else { return [:] }
        return PlaybackCore.call("library.progress", ["kind":"macos", "position":seconds, "duration":duration])
    }
    fileprivate var row: [String:Any] {
        ["id":film.id, "season":season, "episode":episode, "position":seconds, "duration":duration]
    }
    var finished: Bool { progress["finished"] as? Bool == true }
    var resume: Double { progress["resume"] as? Double ?? 0 }
    var part: String {
        if film.anime && film.multiple { return "Серия \(episode)" }
        return film.serial ? "Сезон \(season) · Серия \(episode)" : ""
    }
}

@Observable @MainActor final class Library {
    private struct Store: Codable {
        var theme: String?
        var hideEmpty: Bool?
        var folder: String?
        var favorites = [Film]()
        var history = [Mark]()
    }
    private var store = Store()
    private let file: URL
    var issue: String?
    private var readable = true
    var theme: String {
        get { store.theme ?? "Сумерки" }
        set { store.theme = newValue; save() }
    }
    var hideEmpty: Bool {
        get { store.hideEmpty ?? true }
        set { store.hideEmpty = newValue; save() }
    }
    var folder: URL {
        get {
            if let path = store.folder, AppPaths.current.allowsDownload(to: URL(fileURLWithPath:path)) {
                return URL(fileURLWithPath:path)
            }
            return Self.defaultFolder
        }
        set { store.folder = newValue.path; save() }
    }
    static var defaultFolder:URL { AppPaths.current.defaultFolder }
    var favorites: [Film] { store.favorites }
    var history: [Mark] { store.history }
    private(set) var watching = [Mark]()
    private func refreshWatching() {
        let reply = PlaybackCore.call("library.history", ["rows":history.map(\.row), "watching":true])
        watching = (reply["indices"] as? [Int] ?? []).map { history[$0] }
    }
    init(file: URL = AppPaths.current.data.appendingPathComponent("library.json")) {
        self.file = file
        guard FileManager.default.fileExists(atPath: file.path) else { return }
        do {
            store = try JSONDecoder().decode(Store.self, from: Data(contentsOf: file))
            refreshWatching()
        }
        catch is DecodingError {
            let backup = file.deletingLastPathComponent().appendingPathComponent("library.corrupt-\(UUID().uuidString).json")
            do {
                try FileManager.default.copyItem(at:file,to:backup)
                issue = "Файл медиатеки повреждён. Сохранили копию рядом с ним под именем \(backup.lastPathComponent). Новая медиатека пока пуста."
            } catch {
                readable = false
                issue = "Не удалось создать копию медиатеки. Файл останется без изменений."
            }
        }
        catch {
            readable = false
            issue = "Не удалось прочитать медиатеку. Файл останется без изменений."
        }
    }
    func completedIDs(in films:[Film]) -> Set<String> {
        guard !history.isEmpty, !films.isEmpty else { return [] }
        let cards = films.map { film -> [String:Any] in
            ["id":film.id, "series":film.multiple, "anime":film.anime,
             "total":film.info?.episodes ?? 0, "season":max(1, film.info?.season ?? 1)]
        }
        let reply = PlaybackCore.call("library.completed", ["films":cards, "rows":history.map(\.row)])
        return Set(reply["ids"] as? [String] ?? [])
    }
    private func edited<T: Identifiable>(_ rows: [T], _ item: T, action: String) -> [T] where T.ID == String {
        let reply = PlaybackCore.call("library.edit", ["action":action, "key":item.id, "keys":rows.map(\.id)])
        guard let keep = reply["keep"] as? [Int], let insert = reply["insert"] as? Bool else {
            issue = "Не удалось обновить медиатеку."
            return rows
        }
        var result = keep.map { rows[$0] }
        if insert { result.insert(item, at:0) }
        return result
    }
    func contains(_ film: Film) -> Bool { favorites.contains { $0.id == film.id } }
    func toggle(_ film: Film) {
        store.favorites = edited(favorites, film, action:"favorite")
        save()
    }
    func forget(_ mark: Mark) {
        store.history = edited(history, mark, action:"forget")
        refreshWatching()
        save()
    }
    func record(_ mark: Mark) {
        guard mark.progress["save"] as? Bool == true else { return }
        store.history = edited(history, mark, action:"record")
        refreshWatching()
        save()
    }
    private func save() {
        guard readable else { return }
        do {
            try FileManager.default.createDirectory(at: file.deletingLastPathComponent(), withIntermediateDirectories: true)
            try JSONEncoder().encode(store).write(to: file, options: .atomic)
        } catch { issue = "Не удалось сохранить медиатеку. Проверьте права на папку данных." }
    }
}
