import Foundation
import Observation

struct Release: Decodable, Identifiable {
    let id, title, audio, codec: String
    let studios:[String]?
    let height, seeds: Int
    let bytes: Int64
    var description: String {
        [height > 0 ? "\(height)p" : "",codec,(studios?.isEmpty == false ? studios?.joined(separator:", ") : nil) ?? audio,bytes > 0 ? ByteCountFormatter.string(fromByteCount:bytes,countStyle:.file) : "", seeds < 0 ? "Сиды неизвестны" : "Сидов · \(seeds)"]
            .filter{ !$0.isEmpty }.joined(separator:"   ·   ").clean
    }
}
extension String {
    var clean: String {
        guard localizedCaseInsensitiveContains("zona") || localizedCaseInsensitiveContains("зона.") else {return self}
        return replacingOccurrences(of:#"(?i)\S*(?:zona|зона\.\w+)\S*"#,with:"",options:.regularExpression) }
}
struct VideoFile: Decodable, Identifiable {
    let index: Int
    var id: Int { index }
    let name: String
}
struct TorrentReply: Decodable {
    let results: [Release]?
    let files: [VideoFile]?
    let url: URL?
    private let error: String?

    var openFailure: String? {
        // The engine also sends "episode" when it offers a choice of files.
        if let files, !files.isEmpty { return nil }
        switch error {
        case "metadata": return "Не удалось прочитать список файлов раздачи. Сиды из каталога могут быть недоступны. Попробуйте другую раздачу."
        case "episode": return "Не удалось выбрать видеофайл. Откройте раздачу ещё раз или выберите другую."
        case "unavailable": return "Раздача недоступна. Обновите список и выберите другую."
        case "network": return "Не удалось связаться с каталогом раздач. Проверьте подключение и повторите попытку."
        case "storage": return "Не удалось создать кэш видео. Проверьте свободное место на диске."
        case "local": return "Не удалось запустить локальный видеопоток. Повторите попытку."
        default: return nil
        }
    }
}
final class EngineProcess {
    let process = Process()
    let input = Pipe()
    let output = Pipe()
    private var monitor: Task<Void,Never>?
    @MainActor private(set) var progress = ""
    @MainActor private(set) var fraction = 0.0
    @MainActor private var duration = 0
    @MainActor func setDuration(_ seconds:Double) {
        guard seconds.isFinite, seconds >= 1, seconds <= 604800 else { return }
        let ms = Int(seconds*1000)
        if duration == ms { return }
        duration = ms
        try? input.fileHandleForWriting.write(contentsOf:Data("\(ms)\n".utf8))
    }
    init(directory: URL? = nil, torrent: Bool = false) throws {
        guard let helper = Bundle.main.url(forAuxiliaryExecutable:"vesper-engine") else { throw URLError(.fileDoesNotExist) }
        process.executableURL = helper
        let folder = directory ?? AppPaths.current.data
        try FileManager.default.createDirectory(at:folder,withIntermediateDirectories:true)
        process.currentDirectoryURL = folder
        process.standardInput = input
        process.standardOutput = output
        var env = ProcessInfo.processInfo.environment
        env["VESPER_PEER_CACHE"] = AppPaths.current.cache.appendingPathComponent("peers-v1").path
        let stats = torrent ? Pipe() : nil
        if let stats {
            env["VESPER_PROGRESS"] = "1"
            process.standardError = stats
        } else { process.standardError = FileHandle.nullDevice }
        process.environment = env
        try process.run()
        if let stats {
            monitor = Task { @MainActor [weak self] in
                do {
                    for try await line in stats.fileHandleForReading.bytes.lines {
                        guard let self, !Task.isCancelled else { return }
                        guard let row = try? JSONSerialization.jsonObject(with:Data(line.utf8)) as? [String:Any],
                              let message = row["torrent"] as? String else { continue }
                        progress = message
                        let length = row["length"] as? Double ?? 0
                        fraction = length > 0 ? (row["end"] as? Double ?? 0)/length : 0
                        onProgress?(message)
                    }
                } catch {}
            }
        }
    }
    func send(_ object: [String:Any], release:Data?=nil) throws {
        var command=object
        if let release {command["releaseBytes"]=release.count}
        try input.fileHandleForWriting.write(contentsOf:try JSONSerialization.data(withJSONObject:command) + Data([10]))
        if let release {try input.fileHandleForWriting.write(contentsOf:release)}
    }
    @MainActor var onProgress: ((String)->Void)?
    func stop() {
        monitor?.cancel()
        try? input.fileHandleForWriting.close()
        if process.isRunning { process.terminate() }
    }
    deinit { stop() }
}

@Observable @MainActor final class Torrents {
    var list: [Release] = []
    var files: [VideoFile] = []
    var status = ""
    var busy = false
    var session: EngineProcess?
    private var selections: [String:Any] = [:]
    private var task: Task<Void,Never>?
    private var selectedIndex: Int?
    private var openingPlayback = false
    func cancelPlayback() {
        guard openingPlayback else {return}
        cancelRequest()
    }
    private func cancelRequest() {
        selectedIndex = nil
        openingPlayback = false
        task?.cancel()
        task = nil
        session?.stop()
        session = nil
        files = []
        busy = false
        status = ""
    }
    func reset() {
        cancelRequest()
        list = []
        selections = [:]
    }
    func choose(_ index:Int) {
        selectedIndex = index
        files = []
        busy = true
        status = "Открываем файл…"
        do { try session?.send(["fileIndex":index]) } catch { reset(); status = "Выберите раздачу ещё раз" }
    }
    private struct SearchResult: Sendable {
        let data:Data
        let matches:[Release]
        init(_ data:Data) throws {
            guard let matches=try JSONDecoder().decode(TorrentReply.self,from:data).results else {
                throw URLError(.badServerResponse)
            }
            self.data=data
            self.matches=matches
        }
    }

    private static let searches = RequestPool<SearchResult>()
    private static func query(_ mark:Mark) -> [String:Any] {
        let f = mark.film
        return ["title":f.title,"year":f.year,"season":f.multiple ? mark.season : 0,
                                  "episode":f.multiple ? mark.episode : 0,"anime":f.anime,"liberty":f.liberty,"shiki":f.info?.shiki ?? 0,"original":f.original]
    }

    private static func search(_ mark:Mark,refresh:Bool) async throws -> SearchResult {
        let context=PlaybackCore.call("request.context",["film":mark.film.id,"query":query(mark)])
        guard let key=context["key"] as? String else {throw URLError(.badURL)}
        return try await searches.load(key,refresh:refresh,kind:"torrent",
            decode:{try? SearchResult(Data($0.utf8))},
            encode:{ $0.matches.isEmpty ? nil : String(decoding:$0.data,as:UTF8.self) }) {
            try await fetch(mark)
        }
    }

    private static func fetch(_ mark:Mark) async throws -> SearchResult {
        let f=mark.film
        let document = f.anime && f.liberty>0 ? try? await ReleaseDocument.shared.load(f.liberty) : nil
        try Task.checkCancellation()
        let worker=try EngineProcess()
        defer {worker.stop()}
        return try await withTaskCancellationHandler {
            try worker.send(["op":"search","query":query(mark),"stream":true,"allowFileChoice":true],release:document)
            for try await line in worker.output.fileHandleForReading.bytes.lines {
                try Task.checkCancellation()
                return try SearchResult(Data(line.utf8))
            }
            throw URLError(.cannotLoadFromNetwork)
        } onCancel: { Task { @MainActor in worker.stop() } }
    }

    private static var warmup: Task<Void,Never>?
    private static var lastWarm: ContinuousClock.Instant?
    static func warm() {
        if let lastWarm, lastWarm.duration(to:.now) < .seconds(90) { return }
        lastWarm = .now
        warmup = Task.detached {
            do {
                let worker = try EngineProcess()
                defer { worker.stop() }
                try worker.send(["op":"warm"])
                for try await _ in worker.output.fileHandleForReading.bytes.lines { break }
            } catch {}
        }
    }

    static func prepare(_ mark:Mark) async {
        _ = try? await search(mark,refresh:false)
    }

    func run(_ mark:Mark, release:Release? = nil, download:Bool = false, resumeFile:Int? = nil,
             usePrepared:Bool=false, ready:((Playback)->Void)? = nil) {
        let selection = release.flatMap{ selections[$0.id] }
        cancelRequest()
        openingPlayback = release != nil && !download
        busy = true
        status = release == nil ? "Ищем раздачи…" : "Подключаемся к пирам…"
        var command:[String:Any] = ["op":"play","query":Self.query(mark),"stream":true,"allowFileChoice":true]
        if let release,let selection { command["id"] = release.id; command["selection"] = selection }
        task = Task {
            defer { if !Task.isCancelled { busy = false; session = nil; openingPlayback = false } }
            do {
                if release == nil {
                    let result = try await Self.search(mark,refresh:!usePrepared)
                    try Task.checkCancellation()
                    let raw = try JSONSerialization.jsonObject(with:result.data) as? [String:Any]
                    selections = [:]
                    for item in raw?["results"] as? [[String:Any]] ?? [] {
                        if let id = item["id"] as? String {selections[id]=item}
                    }
                    list = result.matches
                    status = list.isEmpty ? "Раздач не найдено" : ""
                    return
                }
                try Task.checkCancellation()
                let p = try EngineProcess(torrent:true)
                session = p
                p.onProgress = { [weak self, weak p] message in
                    guard let self, let p, session === p, files.isEmpty else { return }
                    status = message
                }
                let space = try? AppPaths.current.data.resourceValues(forKeys:[.volumeAvailableCapacityKey])
                let policy = PlaybackCore.call("downloads.cache",["free":max(0,space?.volumeAvailableCapacity ?? 0)])
                command["budget"] = max(32 << 20, (policy["capacity"] as? NSNumber)?.intValue ?? 0)
                try p.send(command)
                for try await line in p.output.fileHandleForReading.bytes.lines {
                    try Task.checkCancellation()
                    let data = Data(line.utf8)
                    let result = try JSONDecoder().decode(TorrentReply.self,from:data)
                    if let message = result.openFailure {
                        files = []
                        status = message
                        return
                    }
                    if let options = result.files {
                        if !download, selectedIndex == nil, let resumeFile, options.contains(where: { $0.index == resumeFile }) {
                            choose(resumeFile)
                        } else {
                            files = options
                            status = "Выберите видеофайл"
                            busy = false
                        }
                        continue
                    }
                    if let release, let url = result.url, url.scheme == "http", url.host == "127.0.0.1", url.port != nil {
                        status = ""
                        var current = mark
                        if case let .torrent(id, previous?, _, _) = mark.source,
                           id == release.id, let selectedIndex {
                            let plan = PlaybackCore.call("library.torrentPosition", [
                                "saved":previous, "selected":selectedIndex, "position":mark.seconds
                            ])
                            current.seconds = plan["position"] as? Double ?? 0
                        }
                        current.source = .torrent(release:release.id,file:selectedIndex)
                        ready?(Playback(mark:current,url:url,engine:p))
                        return
                    }
                    break
                }
                throw URLError(.cannotLoadFromNetwork)
            } catch {
                if !Task.isCancelled { status = release == nil ? "Поиск недоступен. Повторите попытку." : "Не удалось открыть раздачу. Попробуйте другую." }
            }
        }
    }
}
