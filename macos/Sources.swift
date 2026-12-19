import Foundation

struct Stream: Codable, Identifiable, Hashable {
    let provider, voice, key: String
    let height: Int
    let url: URL
    var note:String?
    var watchSource: WatchSource { .provider(name:provider,voice:voice,height:height) }

    static func resume(_ source: WatchSource, in rows: [Stream], complete: Bool) -> Stream? {
        guard case let .provider(name, voice, height) = source else { return nil }
        if let match = rows.first(where: { $0.watchSource == source }) { return match }
        guard complete else { return nil }
        return rows.filter { $0.provider == name && $0.voice == voice }
            .min { abs($0.height - height) < abs($1.height - height) }
    }
    var id: String { [provider,voice,key,String(height)].joined(separator:"|") }
    var studio: String {
        if let name = Self.names[provider] { return name }
        return voice.isEmpty ? provider : voice.clean
    }
    var origin: String { Self.names[provider] ?? provider.clean }
    var tier:Int {
        switch height {
        case 1800...:2160
        case 1260...:1440
        case 900...:1080
        case 600...:720
        case 420...:480
        case 300...:360
        case 200...:240
        case 1...:144
        default:0
        }
    }
    var quality: String { height > 0 ? String(height)+"p" : "Авто" }
    static let names = ["aniliberty":"AniLiberty","animevost":"AnimeVost","tsm":"TSM","animedia":"AniMedia","sameband":"Студийная Банда","anidub":"AniDUB"]
}
struct Criteria: Codable, Hashable {
    var start = 0, end = 0, rating = 0, sort = 0
    var fresh = false
    var include:[String] = [], exclude:[String] = [], yes:[String] = [], no:[String] = []
    var count:Int { include.count + exclude.count + yes.count + no.count + [start>0 || end>0,rating>0,fresh,sort>0].filter{$0}.count }
    func apply(_ list:[Film],watched:Set<String>) -> [Film] {
        if count==0 {return list}
        let filtered = list.filter { f in
            (!fresh || !watched.contains(f.id)) && f.numericRating >= Double(rating)
                && f.year >= start && (end == 0 || f.year > 0 && f.year <= end)
                && (include.isEmpty || f.categories.contains(where:include.contains))
                && !f.categories.contains(where:exclude.contains)
                && (yes.isEmpty || f.countries.contains(where:yes.contains))
                && !f.countries.contains(where:no.contains)
        }
        switch sort {
        case 1:return filtered.sorted{$0.year > $1.year}
        case 2:return filtered.sorted{$0.numericRating > $1.numericRating}
        case 3:return filtered.sorted{$0.title.localizedStandardCompare($1.title) == .orderedAscending}
        default:return filtered
        }
    }
}
struct Lookup: Encodable {
    let op:String
    var film:FilmInfo?
    var season=1,episode=1
    var section:String?
    var query:String?
    var page=1
    var filter:Criteria?
    var url:URL?
    var file:String?
    var refresh=false
    struct Result:Decodable {
        var items:[FilmInfo]?
        var hasMore:Bool?
        var preview:Bool?
        var images:[URL]?
        var sources:[Stream]?
        var path:String?
        var bytes:Int64?
        var done:Bool?
        var error:String?
    }
    func run(directory:URL? = nil, update:(@Sendable (Result) async -> Void)? = nil) async throws -> Result {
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
        p.currentDirectoryURL=directory ?? root
        p.environment=["TMPDIR":(directory ?? root).path,"HOME":root.path,"VESPER_CATALOG_CACHE":cache.path,"LANG":"ru_RU.UTF-8"]
        let data=try JSONEncoder().encode(self)+Data([10])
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
