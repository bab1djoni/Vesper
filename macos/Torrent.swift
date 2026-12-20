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
private struct Reply: Decodable {
    let results: [Release]?
    let files: [VideoFile]?
    let url: URL?
}
final class EngineProcess {
    let process = Process()
    let input = Pipe()
    let output = Pipe()
    init(directory: URL? = nil) throws {
        guard let helper = Bundle.main.url(forAuxiliaryExecutable:"vesper-engine") else { throw URLError(.fileDoesNotExist) }
        process.executableURL = helper
        let folder = directory ?? AppPaths.current.data
        try FileManager.default.createDirectory(at:folder,withIntermediateDirectories:true)
        process.currentDirectoryURL = folder
        process.standardInput = input
        process.standardOutput = output
        process.standardError = FileHandle.nullDevice
        try process.run()
    }
    func send(_ object: [String:Any], release:Data?=nil) throws {
        var command=object
        if let release {command["releaseBytes"]=release.count}
        try input.fileHandleForWriting.write(contentsOf:try JSONSerialization.data(withJSONObject:command) + Data([10]))
        if let release {try input.fileHandleForWriting.write(contentsOf:release)}
    }
    func stop() {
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
            guard let matches=try JSONDecoder().decode(Reply.self,from:data).results else {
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
                let p = try EngineProcess()
                session = p
                try p.send(command)
                for try await line in p.output.fileHandleForReading.bytes.lines {
                    try Task.checkCancellation()
                    let data = Data(line.utf8)
                    let result = try JSONDecoder().decode(Reply.self,from:data)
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
