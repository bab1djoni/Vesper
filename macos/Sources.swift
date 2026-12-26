import Foundation

// A duration or a loaded iframe alone does not mean the playback clock is moving.
struct SitePlaybackWatch {
    private var lastProgress: ContinuousClock.Instant
    private var lastPosition: Double?

    init(now: ContinuousClock.Instant = .now) { lastProgress = now }

    mutating func stalled(ready: Bool, waiting: Bool, paused: Bool, position: Double,
                          now: ContinuousClock.Instant = .now) -> Bool {
        if ready && !waiting && (paused || position != lastPosition) {
            lastProgress = now
        }
        lastPosition = position
        return lastProgress.duration(to: now) >= .seconds(12)
    }
}

struct Playback: Identifiable {
    let id = UUID()
    let mark: Mark
    let url: URL
    var engine: EngineProcess?
    var studio: String?
    var track: SavedAudio?
    var variants: [Int:URL] = [:]
    var streams:[Stream] = []
    static func browserVideo(_ url:URL) -> Bool {
        guard url.scheme=="https",let host=url.host else {return false}
        return host=="upload.wikimedia.org" && url.pathExtension.lowercased()=="webm"
    }
    private static let playerHost = (PlaybackCore.call("provider.catalog")["player"] as? String)
        .flatMap { URL(string:$0)?.host }
    var web: Bool { engine == nil && url.host != nil && url.host == Self.playerHost }
}

struct Stream: Codable, Identifiable, Hashable {
    let provider, voice, key: String
    let height: Int
    let url: URL
    var note:String?
    var master:String?

    // Keep the original deadline when a preview is decoded or another batch arrives.
    var expiresAt:Date?
    static let directNames = ["ok":"ОК","rutube":"RUTUBE","mosfilm":"Мосфильм","archive":"Internet Archive","commons":"Wikimedia Commons"]

    func dated(at now:Date) -> Stream {
        guard expiresAt == nil else {return self}
        let name=Self.directNames.first(where:{$0.value==provider})?.key ?? provider
        let ttl=PlaybackCore.call("provider.policy",["provider":name])["ttl"] as! Int
        var row=self
        row.expiresAt=now.addingTimeInterval(Double(ttl))
        return row
    }

    func needsPreparation(at now:Date = Date()) -> Bool {
        master != nil || (expiresAt ?? .distantPast) <= now
    }

    func prepared(for mark:Mark? = nil, download:Bool=false) async throws -> Stream {
        guard provider=="anidub",let master else {
            guard needsPreparation() else {return self}
            guard let mark else {throw URLError(.badURL)}
            let rows=try await SourcePreview.collect(mark,refresh:true)
            guard let row=rows.last(where:{$0.id==id && !$0.needsPreparation()}) else {
                throw URLError(.resourceUnavailable)
            }
            return row
        }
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
        if provider=="animego" { return voice.clean }
        if let name = Self.names[provider] { return name }
        return voice.isEmpty ? provider : voice.clean
    }
    var origin: String { Self.names[provider] ?? provider.clean }
    var tier:Int {
        PlaybackCore.call("selection.tier", ["height":height])["height"] as? Int ?? 0
    }
    var quality: String { provider=="animego" ? "Авто" : height > 0 ? String(height)+"p" : "Авто" }
    static let names = ["animego":"Плеер сайта","aniliberty":"AniLiberty","animevost":"AnimeVost","tsm":"TSM","animedia":"AniMedia","sameband":"Студийная Банда","anidub":"AniDUB"]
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
    var latest=Calendar.current.component(.year,from:Date())+2
    struct Result:Decodable {
        var items:[FilmInfo]?
        var hasMore:Bool?
        var preview:Bool?
        var images:[URL]?
        var sources:[Stream]?
        var path:String?
        var error:String?
    }
    private func providerCommand() throws -> Data? {
        let request:[String:Any]
        if op=="prepare" {
            guard let selected,selected.provider=="anidub",let master=selected.master else {throw URLError(.badURL)}
            request=["op":"provider","mode":"refresh","provider":"anidub","master":master,
                     "height":selected.height,"userAgent":download ? "Vesper/2.5.10 Windows" : "Vesper/2.5.10"]
        } else if op=="sources",let film,!film.anime {
            let video:[String:Any]=["filmId":film.id,"title":film.title,"original":film.original,
                "year":film.year,"poster":film.poster,"minutes":film.minutes,
                "season":film.series ? season:0,"episode":film.series ? episode:0]
            request=["op":"provider","mode":"resolve","provider":"desktop","query":video]
        } else {return nil}
        let data=try JSONSerialization.data(withJSONObject:request)
        guard data.count < 65536 else {throw URLError(.dataLengthExceedsMaximum)}
        return data
    }

    private func providerResult(_ data:Data) throws -> Result {
        struct Reply:Decodable {
            struct Row:Decodable {
                let provider,voice,url:String
                let height:Int
                var key,master:String?
                var rank,seconds:Int?
            }
            let streams:[Row]
        }
        let rows=try JSONDecoder().decode(Reply.self,from:data).streams
        guard rows.count<=64 else {throw URLError(.badServerResponse)}
        let items=rows.compactMap { row -> Stream? in
            guard let url=URL(string:row.url),url.scheme=="https",url.user==nil,url.password==nil,
                  url.fragment==nil,(url.port ?? 443)==443,(1...4320).contains(row.height) else {return nil}
            if let selected {
                guard rows.count==1,row.provider=="anidub",row.master==selected.master,
                      row.voice==selected.voice,row.height==selected.height,let master=row.master,
                      PlaybackCore.call("provider.url",["provider":row.provider,"url":row.url,"master":master])["allowed"] as? Bool == true else {return nil}
                return Stream(provider:row.provider,voice:row.voice,key:selected.key,height:row.height,url:url,master:master)
            }
            guard let provider=Stream.directNames[row.provider],let key=row.key,!key.isEmpty,
                  PlaybackCore.call("provider.url",["provider":row.provider,"url":row.url])["allowed"] as? Bool == true else {return nil}
            var note:String?
            if let film,row.rank==2,let seconds=row.seconds {
                let minutes=(seconds+30)/60
                note="\(minutes) мин вместо \(film.minutes) мин"
            }
            return Stream(provider:provider,voice:row.voice,key:key,height:row.height,url:url,note:note)
        }
        return Result(sources:items)
    }

    func run(update:(@Sendable (Result) async -> Void)? = nil) async throws -> Result {
        let command=try providerCommand()
        var request=self
        if (op=="sources" || op=="gallery"),let film,film.anime,film.liberty>0 {
            request.release=try? await ReleaseDocument.shared.load(film.liberty,refresh:refresh)
        }
        let data=try command ?? JSONEncoder().encode(request)
        var last:Result?
        try await EngineSession.request(data) { bytes in
            var result=try command==nil ? JSONDecoder().decode(Result.self,from:bytes) : providerResult(bytes)
            if result.error != nil {throw URLError(.badServerResponse)}
            if op=="sources",let rows=result.sources {
                let now=Date()
                result.sources=rows.map{$0.dated(at:now)}
            }
            last=result
            await update?(result)
        }
        guard let last,last.preview != true else {throw URLError(.cannotParseResponse)}
        return last
    }
}

// One low-priority worker. Never open a torrent session or start a player here.
@MainActor enum SourcePreview {
    private static let anime = RequestScope()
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
                    guard let rows=try? await collect(mark,refresh:false),!rows.isEmpty,
                          !Task.isCancelled,let bytes=try? JSONEncoder().encode(rows) else {continue}
                    anime.call("put",mark.id,["kind":"preview",
                        "providers":Array(Set(rows.map(\.provider))),
                        "payload":String(decoding:bytes,as:UTF8.self)])
                }
            }
        }
    }

    static func collect(_ mark:Mark,refresh:Bool) async throws -> [Stream] {
        let collector=Collector()
        let request=Lookup(op:"sources",film:mark.film.record,season:mark.season,episode:mark.episode,refresh:refresh)
        _=try await request.run { response in
            if let batch=response.sources {await collector.add(batch)}
        }
        try Task.checkCancellation()
        return collector.rows
    }

    @MainActor private final class Collector {
        var rows=[Stream]()
        func add(_ batch:[Stream]) {rows+=batch}
    }

    static func take(_ mark:Mark)->[Stream]? {
        guard let payload = anime.call("get",mark.id)["payload"] as? String else {return nil}
        return try? JSONDecoder().decode([Stream].self,from:Data(payload.utf8))
    }
}
