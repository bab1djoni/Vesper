import Foundation

enum Shelf: String, CaseIterable, Identifiable {
    case home = "Главная", movies = "Фильмы", shows = "Сериалы", anime = "Аниме"
    case settings = "Настройки"
    case saved = "Избранное", recent = "История", search = "Поиск"
    var id: String { rawValue }
    var symbol: String {
        switch self {
        case .settings: return "gearshape"
        case .home: return "house"
        case .movies: return "film"
        case .shows: return "tv"
        case .anime: return "sparkles"
        case .saved: return "heart"
        case .recent: return "clock"
        case .search: return "magnifyingglass"
        }
    }
}

struct Film: Identifiable, Codable, Hashable {
    let id: String
    let title: String
    let year: Int
    let poster: URL?
    var rating = ""
    var summary = ""
    var info: FilmInfo?
    var anime: Bool { info?.anime ?? id.hasPrefix("/anime/") }
    var multiple: Bool { info?.series ?? (serial || anime) }
    var backdrop: URL? { info.flatMap{ URL(string:$0.backdrop) } }
    var original: String { info?.original ?? "" }
    var categories: [String] {
        (info?.genres ?? []).map{["Короткий метр":"Короткометражка","Реалити":"Реальное ТВ"][$0] ?? $0}
    }
    var countries: [String] { (info?.countries ?? []).map{$0=="Южная Корея" ? "Корея Южная" : $0} }
    static func newCards(_ films:[Film], seen:inout Set<String>) -> [Film] {
        guard !films.isEmpty else {return []}
        let rows:[[String:Any]] = films.map {
            ["id":$0.id,"title":$0.title,"series":$0.multiple,"year":$0.year,
             "anime":$0.anime,"liberty":$0.liberty,"shiki":$0.info?.shiki ?? 0]
        }
        guard let keys = PlaybackCore.call("catalog.keys",["rows":rows])["keys"] as? [[String]],
              keys.count == films.count else {return []}
        return zip(films,keys).compactMap { film, values in
            guard seen.isDisjoint(with:values) else {return nil}
            seen.formUnion(values)
            return film
        }
    }
    var liberty: Int { info?.liberty ?? (anime ? Int(id.dropFirst(7)) ?? 0 : 0) }
    var numericRating: Double { Double(rating.replacingOccurrences(of:",",with:".")) ?? 0 }
    var serial: Bool { !anime && (info?.series ?? id.hasPrefix("/tvseries/")) }
    var kind: String { anime ? "Аниме" : serial ? "Сериал" : "Фильм" }
    var valid: Bool { id.range(of: #"^/(?:(?:movies|tvseries)/[a-z0-9][a-z0-9-]{0,110}|anime/[1-9][0-9]{0,8})$"#, options: .regularExpression) != nil }
    func player(season: Int, episode: Int) -> URL? {
        guard valid, !anime, !serial || ((1...999).contains(season) && (1...99999).contains(episode)) else { return nil }
        return URL(string: "https://w1.zona.im" + id + (serial ? "/season-\(season)/episode-\(episode)" : ""))
    }
}

struct Detail {
    var summary = ""
    var image: URL?
    var seasons: [Int] = []
    var episodes: [Int] = []
}

struct Criteria: Codable, Hashable {
    var pageRules:Criteria {
        var rules=self
        rules.sort=0
        rules.fresh=false
        return rules
    }
    var start = 0, end = 0, rating = 0, sort = 0
    var fresh = false
    var include:[String] = [], exclude:[String] = [], yes:[String] = [], no:[String] = []
    var count:Int { include.count + exclude.count + yes.count + no.count + [start>0 || end>0,rating>0,fresh,sort>0].filter{$0}.count }

    func apply(_ list:[Film], watched:Set<String>) async throws -> [Film] {
        guard fresh || sort != 0, !list.isEmpty else {return list}
        let rows:[[String:Any]]=list.map {
            ["title":$0.title,"year":$0.year,"rating":$0.numericRating,"watched":fresh && watched.contains($0.id)]
        }
        let reply=PlaybackCore.call("catalog.order",["rows":rows,"sort":sort==3 ? 0 : sort])
        guard let indices=reply["indices"] as? [Int],indices.allSatisfy(list.indices.contains) else {
            throw URLError(.cannotParseResponse)
        }
        let result=indices.map{list[$0]}
        return sort == 3 ? result.sorted{$0.title.localizedStandardCompare($1.title) == .orderedAscending} : result
    }
}

// Share responses in RAM across helpers, including overlapping preview and foreground loads.
actor ReleaseDocument {
    static let shared = ReleaseDocument()
    private var documents:[Int:(started:ContinuousClock.Instant,task:Task<Data,Error>)]=[:]

    func load(_ id:Int,refresh:Bool=false,fetch:@Sendable @escaping (Int) async throws -> Data = { id in
        try await Catalog.get(Catalog.liberty + "/api/v1/anime/releases/" + String(id),timeout:4)
    }) async throws -> Data {
        guard id>0 else {throw URLError(.badURL)}
        let started=ContinuousClock.now
        documents=documents.filter { $0.value.started.duration(to:started) < .seconds(120) }
        if !refresh,let current=documents[id] {return try await current.task.value}
        if documents[id]==nil,documents.count>=3,
           let oldest=documents.min(by:{$0.value.started<$1.value.started})?.key {
            documents[oldest]=nil
        }
        let task=Task {
            let data=try await fetch(id)
            struct Release:Decodable {let id:Int}
            guard data.count <= 4<<20,try JSONDecoder().decode(Release.self,from:data).id==id else {
                throw URLError(.badServerResponse)
            }
            return data
        }
        documents[id]=(started,task)
        do {return try await task.value}
        catch {
            if documents[id]?.started==started {documents[id]=nil}
            throw error
        }
    }
}

enum Catalog {
    static let site = "https://w140.zona.plus"
    static let liberty = "https://aniliberty.top"
    static let genres = ["Все жанры":"", "Драма":"drama", "Комедия":"komediia", "Триллер":"triller",
                         "Боевик":"boevik", "Фантастика":"fantastika", "Детектив":"detektiv",
                         "Ужасы":"uzhasy", "Приключения":"prikliucheniia", "Мультфильм":"multfilm"]
    static let session: URLSession = {
        let c = URLSessionConfiguration.ephemeral
        c.timeoutIntervalForRequest = 12
        c.timeoutIntervalForResource = 25
        c.httpShouldSetCookies = false
        c.urlCache = nil
        c.httpAdditionalHeaders = ["User-Agent":"Vesper/1.8.6 macOS"]
        return URLSession(configuration: c)
    }()

    static func trusted(_ raw: String?, _ domains: [String]) -> URL? {
        guard let raw, let u = URL(string: raw), u.scheme == "https", u.port == nil || u.port == 443,
              u.user == nil, u.password == nil, let host = u.host?.lowercased(),
              domains.contains(where: { host == $0 || host.hasSuffix("." + $0) }) else { return nil }
        return u
    }

    static func allowsArtwork(_ url: URL) -> Bool {
        if url.host?.lowercased() == "pic.rtbcdn.ru" {
            return url.scheme == "https" && url.user == nil && url.password == nil &&
                url.port == nil && url.fragment == nil && url.absoluteString.count <= 400
        }
        let domains = ["zonapic.com","imgzona.video","aniliberty.top","shikimori.io",
                       "smotret-anime.org","shikimori.one","rutube.ru","rutube.video"]
        return trusted(url.absoluteString, domains) != nil
    }

    static func get(_ address: String,timeout:TimeInterval=12) async throws -> Data {
        guard let url = trusted(address, ["w140.zona.plus","aniliberty.top"]) else { throw URLError(.badURL) }
        let (bytes, response) = try await session.bytes(for:URLRequest(url:url,timeoutInterval:timeout))
        guard let http = response as? HTTPURLResponse, http.statusCode == 200,
              http.url?.scheme == "https", http.url?.host == url.host else { throw URLError(.badServerResponse) }
        var data = Data()
        for try await byte in bytes {
            guard data.count < 4 * 1024 * 1024 else { throw URLError(.dataLengthExceedsMaximum) }
            data.append(byte)
        }
        return data
    }

    static func call<Request:Encodable, Reply:Decodable>(_ request:Request) async throws -> Reply {
        let limit=16 << 20
        let input=Pipe(), output=Pipe(), process=Process()
        guard let helper=Bundle.main.url(forAuxiliaryExecutable:"vesper-engine") else {throw URLError(.fileDoesNotExist)}
        process.executableURL=helper
        process.arguments=["browse"]
        process.standardInput=input
        process.standardOutput=output
        process.standardError=FileHandle.nullDevice
        let data=try JSONEncoder().encode(request)
        guard data.count <= limit else {throw URLError(.dataLengthExceedsMaximum)}
        try Task.checkCancellation()
        try process.run()
        let deadline=DispatchWorkItem { if process.isRunning {process.terminate()} }
        DispatchQueue.global().asyncAfter(deadline:.now()+6,execute:deadline)
        defer {
            deadline.cancel()
            if process.isRunning {process.terminate()}
        }
        return try await withTaskCancellationHandler {
            try Task.checkCancellation()
            try input.fileHandleForWriting.write(contentsOf:data)
            try input.fileHandleForWriting.close()
            var reply=Data()
            while let chunk=try output.fileHandleForReading.read(upToCount:65536), !chunk.isEmpty {
                guard chunk.count <= limit-reply.count else {throw URLError(.dataLengthExceedsMaximum)}
                reply.append(chunk)
            }
            process.waitUntilExit()
            try Task.checkCancellation()
            guard process.terminationStatus==0 else {throw URLError(.cannotParseResponse)}
            return try JSONDecoder().decode(Reply.self,from:reply)
        } onCancel: {if process.isRunning {process.terminate()}}
    }

    static func cards(_ html: String) async throws -> [Film] {
        struct Request:Encodable {let op="zona.list", profile="swift", html:String}
        struct Card:Decodable {let path:String, title:String, year:Int, poster:String, ratingText:String}
        struct Result:Decodable {let cards:[Card]}
        let result:Result=try await call(Request(html:html))
        return result.cards.map { row in
            Film(id:row.path,title:row.title,year:row.year,poster:trusted(row.poster,["zonapic.com"]),rating:row.ratingText)
        }.filter(\.valid)
    }

    static func parseDetail(_ html: String, film: Film) async throws -> Detail {
        struct Request:Encodable {let op="zona.detail", profile="swift", html:String, path:String, series:Bool}
        struct Result:Decodable {let overview:String, backdrop:String, seasons:[Int], numbers:[Int]}
        let row:Result=try await call(Request(html:html,path:film.id,series:film.serial))
        return Detail(summary:row.overview,image:trusted(row.backdrop,["imgzona.video","zonapic.com"]),
                      seasons:row.seasons,episodes:row.numbers)
    }

    static func list(_ shelf: Shelf, page: Int = 1, query: String = "", genre: String = "", year: Int = 0) async throws -> [Film] {
        let term = query.addingPercentEncoding(withAllowedCharacters: .alphanumerics) ?? ""
        if shelf == .anime {
            let path = term.isEmpty ? "anime/releases/latest?limit=28&page=\(page)" : "app/search/releases?query=" + term
            return try await animeList(path)
        }
        if shelf == .search {
            guard !term.isEmpty else { return [] }
            async let anime = try? animeList("app/search/releases?query=" + term)
            async let movies = try? get(site + "/search/" + term)
            let (a, m) = await (anime, movies)
            try Task.checkCancellation()
            if m == nil && a == nil { throw URLError(.cannotConnectToHost) }
            if let m { return try await cards(String(decoding:m,as:UTF8.self)) + (a ?? []) }
            return a ?? []
        }
        let section = shelf == .shows ? "/tvseries" : "/movies"
        var filters = [String]()
        if let slug = genres[genre], !slug.isEmpty { filters.append("genre-" + slug) }
        if year > 0 { filters.append("year-\(year)") }
        let path = filters.isEmpty ? "" : "/filter/" + filters.joined(separator: "/")
        let data = try await get(site + section + path + (page > 1 ? "?page=\(page)" : ""))
        return try await cards(String(decoding: data, as: UTF8.self))
    }

    static func animeList(_ path: String) async throws -> [Film] {
        struct Request:Encodable {let op="anime.liberty", profile="swift", body:String}
        struct Card:Decodable {let liberty:Int, title:String, year:Int, poster:String, overview:String}
        struct Result:Decodable {let items:[Card]}
        let data=try await get(liberty + "/api/v1/" + path)
        let result:Result=try await call(Request(body:String(decoding:data,as:UTF8.self)))
        return result.items.map { row in
            Film(id:"/anime/\(row.liberty)",title:row.title,year:row.year,
                 poster:trusted(row.poster,["aniliberty.top"]),summary:row.overview)
        }
    }

    static func detail(_ film: Film, season: Int? = nil) async throws -> Detail {
        guard film.valid else { throw URLError(.badURL) }
        if !film.anime {
            let suffix = season.map { "/season-\($0)" } ?? ""
            let html = try await get(site + film.id + suffix)
            return try await parseDetail(String(decoding: html, as: UTF8.self), film: film)
        }
        let data = try await ReleaseDocument.shared.load(film.liberty)
        try Task.checkCancellation()
        return Detail(summary:film.summary, episodes:try await episodeNumbers(data,release:film.liberty))
    }

    static func episodeNumbers(_ data:Data, release:Int) async throws -> [Int] {
        struct Request:Encodable {let op="anime.detail", liberty:Int, body:String}
        struct Result:Decodable {let episodes:[Int]}
        let result:Result=try await call(Request(liberty:release,body:String(decoding:data,as:UTF8.self)))
        return result.episodes
    }
}

struct FilmInfo: Codable,Hashable {
    let id,title,original,poster,backdrop,overview:String
    let series,anime:Bool
    let year,episodes,season,liberty,shiki,minutes:Int
    let rating:Double
    let genres,countries:[String]
    var card: Film {
        let local = anime && liberty > 0 ? "/anime/\(liberty)" : id.hasPrefix("zona/") ? String(id.dropFirst(4)) : id
        return Film(id:local,title:title,year:year,poster:URL(string:poster),rating:rating>0 ? String(format:"%.1f",rating) : "",summary:overview,info:self)
    }
}
extension Film {
    var record:FilmInfo {
        info ?? FilmInfo(id:anime ? "anime-lib-\(liberty)" : "zona"+id,title:title,original:original,poster:poster?.absoluteString ?? "",backdrop:"",overview:summary,series:multiple,anime:anime,year:year,episodes:0,season:1,liberty:liberty,shiki:0,minutes:0,rating:numericRating,genres:[],countries:[])
    }
}
