import Foundation

struct Stream: Codable, Identifiable, Hashable {
    let provider, voice, key: String
    let height: Int
    let url: URL
    var note:String?
    var master:String?

    func prepared(download:Bool=false) async throws -> Stream {
        guard provider=="anidub",let master else {return self}
        let result=try await Lookup(op:"prepare",selected:self,download:download).run()
        guard let row=result.sources?.first,row.id==id,row.master==master,row.url.scheme=="https" else {
            throw URLError(.badServerResponse)
        }
        return row
    }
    var watchSource: WatchSource {
        .provider(name:provider, voice:voice, height:height, key:key == provider ? nil : key)
    }

    static func resume(_ source: WatchSource, in rows: [Stream], complete: Bool) -> Stream? {
        guard case let .provider(name, voice, height, key) = source else { return nil }
        let candidates: [[String:Any]] = rows.map {
            ["provider":$0.provider, "voice":$0.voice, "height":$0.height, "key":$0.key]
        }
        var saved: [String:Any] = ["provider":name, "voice":voice, "height":height]
        saved["key"] = key
        let i = PlaybackCore.call("selection.resume", [
            "saved":saved, "rows":candidates, "complete":complete
        ])["index"] as? Int ?? -1
        return rows.indices.contains(i) ? rows[i] : nil
    }
    var id: String { [provider,voice,key,String(height)].joined(separator:"|") }
    var studio: String {
        if let name = Self.names[provider] { return name }
        return voice.isEmpty ? provider : voice.clean
    }
    var origin: String { Self.names[provider] ?? provider.clean }
    var tier:Int {
        PlaybackCore.call("selection.tier", ["height":height])["height"] as? Int ?? 0
    }
    var quality: String { height > 0 ? String(height)+"p" : "Авто" }
    static let names = ["aniliberty":"AniLiberty","animevost":"AnimeVost","tsm":"TSM","animedia":"AniMedia","sameband":"Студийная Банда","anidub":"AniDUB"]
}
struct Lookup: Encodable {
    let op:String
    var film:FilmInfo?
    var season=1,episode=1
    var section:String?
    var query:String?
    var page=1
    var filter:Criteria?
    var refresh=false
    var selected:Stream?
    var download=false
    var release:Data?
    struct Result:Decodable {
        var items:[FilmInfo]?
        var hasMore:Bool?
        var preview:Bool?
        var images:[URL]?
        var sources:[Stream]?
        var path:String?
        var error:String?
    }
    func run(update:(@Sendable (Result) async -> Void)? = nil) async throws -> Result {
        let p=Process(), input=Pipe(), output=Pipe()
        let root=AppPaths.current.data
        let cache=AppPaths.current.cache
        try FileManager.default.createDirectory(at:root,withIntermediateDirectories:true)
        try FileManager.default.createDirectory(at:cache,withIntermediateDirectories:true)
        guard let helper = Bundle.main.url(forAuxiliaryExecutable:"vesper-sources") else { throw URLError(.fileDoesNotExist) }
        p.executableURL = helper
        p.standardInput=input
        p.standardOutput=output
        p.standardError=FileHandle.nullDevice
        p.currentDirectoryURL=root
        p.environment=["TMPDIR":root.path,"HOME":root.path,"VESPER_CATALOG_CACHE":cache.path,"LANG":"ru_RU.UTF-8"]
        var request=self
        if (op=="sources" || op=="gallery"),let film,film.anime,film.liberty>0 {
            request.release=try? await ReleaseDocument.shared.load(film.liberty,refresh:refresh)
        }
        let data=try JSONEncoder().encode(request)+Data([10])
        try Task.checkCancellation()
        try p.run()
        return try await withTaskCancellationHandler {
            defer { if p.isRunning { p.terminate() } }
            try Task.checkCancellation()
            try input.fileHandleForWriting.write(contentsOf:data)
            try input.fileHandleForWriting.close()
            var last:Result?
            for try await line in output.fileHandleForReading.bytes.lines {
                try Task.checkCancellation()
                let result=try JSONDecoder().decode(Result.self,from:Data(line.utf8))
                if result.error != nil {throw URLError(.badServerResponse)}
                last=result
                await update?(result)
            }
            try Task.checkCancellation()
            guard let last else {throw URLError(.cannotParseResponse)}
            return last
        } onCancel: {if p.isRunning {p.terminate()} }
    }
}

// One low-priority worker. Never open a torrent session or start a player here.
@MainActor enum SourcePreview {
    private static var anime = [String:(Date,[Stream])]()
    private static var worker:Task<Void,Never>?

    static func stop() { worker?.cancel(); worker=nil }

    static func schedule(_ cards:[Film], continuing:[Mark]) {
        stop()
        var queue=Array(continuing.prefix(6))
        for film in cards.prefix(6) where !queue.contains(where:{$0.film.id==film.id}) {
            queue.append(Mark(film:film,season:film.anime ? max(1,film.info?.season ?? 1):1,episode:1))
        }
        worker=Task(priority:.utility) {
            for mark in queue {
                try? await Task.sleep(for:.milliseconds(350))
                guard !Task.isCancelled else {return}
                await Torrents.prepare(mark)
                guard !Task.isCancelled else {return}
                if mark.film.anime && take(mark)==nil {
                    let collector=Collector()
                    let request=Lookup(op:"sources",film:mark.film.record,season:mark.season,episode:mark.episode)
                    _=try? await request.run { response in
                        if let batch=response.sources {await collector.add(batch)}
                    }
                    guard !Task.isCancelled else {return}
                    if !collector.rows.isEmpty {
                        if anime.count>=12,let oldest=anime.min(by:{$0.value.0<$1.value.0})?.key {anime[oldest]=nil}
                        anime[mark.id]=(Date(),collector.rows)
                    }
                }
            }
        }
    }

    @MainActor private final class Collector {
        var rows=[Stream]()
        func add(_ batch:[Stream]) {rows+=batch}
    }

    static func take(_ mark:Mark)->[Stream]? {
        guard let (time,rows)=anime[mark.id],Date().timeIntervalSince(time)<120 else {return nil}
        return rows
    }
}
