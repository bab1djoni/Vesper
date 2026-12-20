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
    private static var prepared = [String:(Date,[Release],[String:Any])]()
    static func prepare(_ mark:Mark) async {
        if let result=prepared[mark.id],Date().timeIntervalSince(result.0)<120 {return}
        let request=Torrents()
        request.run(mark)
        await withTaskCancellationHandler {
            await request.task?.value
        } onCancel: { Task { @MainActor in request.reset() } }
        guard !Task.isCancelled, !request.list.isEmpty else {return}
        prepared=prepared.filter { Date().timeIntervalSince($0.value.0)<120 }
        if prepared.count>=12,let oldest=prepared.min(by:{$0.value.0<$1.value.0})?.key {prepared[oldest]=nil}
        prepared[mark.id]=(Date(),request.list,request.selections)
    }

    func run(_ mark:Mark, release:Release? = nil, download:Bool = false, resumeFile:Int? = nil,
             usePrepared:Bool=false, ready:((Playback)->Void)? = nil) {
        let selection = release.flatMap{ selections[$0.id] }
        cancelRequest()
        if usePrepared,release==nil,let (date,matches,keys)=Self.prepared[mark.id],
           Date().timeIntervalSince(date)<120 {
            selections=keys
            list=matches
            return
        }
        openingPlayback = release != nil && !download
        busy = true
        status = release == nil ? "Ищем раздачи…" : "Подключаемся к пирам…"
        let f = mark.film
        let query:[String:Any] = ["title":f.title,"year":f.year,"season":f.multiple ? mark.season : 0,
                                  "episode":f.multiple ? mark.episode : 0,"anime":f.anime,"liberty":f.liberty,"shiki":f.info?.shiki ?? 0,"original":f.original]
        var command:[String:Any] = ["op":release == nil ? "search" : "play","query":query,"stream":true,"allowFileChoice":true]
        if let release,let selection { command["id"] = release.id; command["selection"] = selection }
        task = Task {
            defer { if !Task.isCancelled { busy = false; session = nil; openingPlayback = false } }
            do {
                let document = release == nil && f.anime && f.liberty>0
                    ? try? await ReleaseDocument.shared.load(f.liberty) : nil
                try Task.checkCancellation()
                let p = try EngineProcess()
                session = p
                try p.send(command,release:document)
                for try await line in p.output.fileHandleForReading.bytes.lines {
                    try Task.checkCancellation()
                    let data = Data(line.utf8)
                    let result = try JSONDecoder().decode(Reply.self,from:data)
                    if let matches = result.results {
                        let raw = try JSONSerialization.jsonObject(with:data) as? [String:Any]
                        let items = raw?["results"] as? [[String:Any]] ?? []
                        for item in items { if let id = item["id"] as? String { selections[id] = item } }
                        list = matches
                        status = matches.isEmpty ? "Раздач не найдено" : ""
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
