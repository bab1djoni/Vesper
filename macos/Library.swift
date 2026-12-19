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

// Store stable choices only. Playback URLs expire, and torrent URLs are process-local.
enum WatchSource: Codable, Equatable {
    case provider(name: String, voice: String, height: Int)
    case site(voice: String?, quality: String?)
    case torrent(release: String, file: Int?, voice: String? = nil)

    var tab: Int {
        switch self {
        case .provider: 0
        case .site: 1
        case .torrent: 2
        }
    }
}

struct Mark: Codable, Identifiable {
    let film: Film
    let season, episode: Int
    var seconds: Double = 0
    var duration: Double = 0
    var source: WatchSource?
    var continuation: WatchSource? { resume > 0 ? source : nil }
    var id: String { "\(film.id):\(season):\(episode)" }
    var finished: Bool { duration > 0 && seconds >= duration * 0.97 }
    var resume: Double { finished ? 0 : seconds }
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
    var watching: [Mark] {
        var seen = Set<String>()
        return history.filter { seen.insert($0.film.id).inserted && $0.resume > 0 }
    }
    init(file: URL = AppPaths.current.data.appendingPathComponent("library.json")) {
        self.file = file
        guard FileManager.default.fileExists(atPath: file.path) else { return }
        do { store = try JSONDecoder().decode(Store.self, from: Data(contentsOf: file)) }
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
        let finished = Dictionary(grouping:history.filter(\.finished),by:{ $0.film.id })
        return Set(films.compactMap { film -> String? in
            guard let entries = finished[film.id] else {return nil}
            if !film.multiple {return film.id}
            guard film.anime, let info=film.info, info.episodes>0, info.episodes<=entries.count else {return nil}
            let numbers = Set(entries.filter {
                $0.season==max(1,info.season) && $0.episode>0 && $0.episode<=info.episodes
            }.map(\.episode))
            return numbers.count==info.episodes ? film.id : nil
        })
    }
    func contains(_ film: Film) -> Bool { favorites.contains { $0.id == film.id } }
    func toggle(_ film: Film) {
        if contains(film) { store.favorites.removeAll { $0.id == film.id } }
        else { store.favorites.insert(film, at: 0) }
        save()
    }
    func forget(_ mark: Mark) {
        store.history.removeAll { $0.id == mark.id }
        save()
    }
    func record(_ mark: Mark) {
        guard mark.seconds.isFinite, mark.seconds > 0, mark.duration.isFinite, mark.duration >= 0 else { return }
        store.history.removeAll { $0.id == mark.id }
        store.history.insert(mark, at: 0)
        if store.history.count > 500 { store.history.removeLast() }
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
