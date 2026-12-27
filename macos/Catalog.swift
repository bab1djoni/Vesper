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
    var publishedEpisodes: [Int] {
        guard let n=info?.episodes, (1...99999).contains(n) else {return []}
        return Array(1...n)
    }
    var liberty: Int { info?.liberty ?? (anime ? Int(id.dropFirst(7)) ?? 0 : 0) }
    var numericRating: Double { Double(rating.replacingOccurrences(of:",",with:".")) ?? 0 }
    var serial: Bool { !anime && (info?.series ?? id.hasPrefix("/tvseries/")) }
    var kind: String { anime ? "Аниме" : serial ? "Сериал" : "Фильм" }
    var valid: Bool { id.range(of: #"^/(?:(?:movies|tvseries)/[a-z0-9][a-z0-9-]{0,110}|anime/[1-9][0-9]{0,8})$"#, options: .regularExpression) != nil }
    func player(season: Int, episode: Int) -> URL? {
        guard valid, !anime, serial == id.hasPrefix("/tvseries/") else { return nil }
        let request: [String:Any] = ["kind":"player", "path":id,
                                     "season":serial ? season : 0, "episode":serial ? episode : 0]
        guard let address = PlaybackCore.call("catalog.plan",request)["url"] as? String,
              !address.isEmpty else { return nil }
        return URL(string:address)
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

// Swift retains the native tasks while Rust assigns each release a ticket.
// A refresh can supersede an earlier lookup without cancelling its readers.
final class ReleaseDocument: Sendable {
    static let shared = ReleaseDocument()
    private let requests = RequestPool<Data>()

    func cached(_ id:Int) async -> Data? {
        guard let payload=await requests.cached(String(id)) else {return nil}
        return Data(payload.utf8)
    }

    func load(_ id:Int,refresh:Bool=false,fetch:@Sendable @escaping (Int) async throws -> Data = { id in
        struct Release:Encodable { let op="release", id:Int }
        return try await EngineSession.single(Release(id:id))
    }) async throws -> Data {
        guard id>0 else {throw URLError(.badURL)}
        return try await requests.load(String(id),refresh:refresh,kind:"release",
            decode:{ Data($0.utf8) },encode:{ String(decoding:$0,as:UTF8.self) }) {
            let data=try await fetch(id)
            struct Release:Decodable {let id:Int}
            guard data.count <= 4<<20,try JSONDecoder().decode(Release.self,from:data).id==id else {
                throw URLError(.badServerResponse)
            }
            return data
        }
    }
}
enum Catalog {
    static func trusted(_ raw: String?, _ domains: [String]) -> URL? {
        guard let raw, let u = URL(string: raw), u.scheme == "https", u.port == nil || u.port == 443,
              u.user == nil, u.password == nil, let host = u.host?.lowercased(),
              domains.contains(where: { host == $0 || host.hasSuffix("." + $0) }) else { return nil }
        return u
    }

    static func artworkURL(_ url: URL) -> URL? {
        guard let target = PlaybackCore.call("poster.resolve", ["url":url.absoluteString])["url"] as? String else { return nil }
        return URL(string:target)
    }

    private struct Browse<T:Encodable>:Encodable { let op="browse", request:T }

    static func call<Request:Encodable, Reply:Decodable>(_ request:Request) async throws -> Reply {
        try JSONDecoder().decode(Reply.self,from:await EngineSession.single(Browse(request:request)))
    }

    static func detail(_ film: Film, season: Int? = nil) async throws -> Detail {
        if film.anime, film.liberty == 0, let info=film.info, info.shiki>0, info.id=="anime-\(info.shiki)" {
            return Detail(summary:film.summary,image:film.backdrop,episodes:film.publishedEpisodes)
        }
        guard film.valid || film.info?.mobile == true else { throw URLError(.badURL) }
        if !film.anime {
            struct Request:Encodable {let op="guide", profile="swift", film:FilmInfo, season:Int?}
            struct Result:Decodable {let overview:String, backdrop:String, seasons:[Int], numbers:[Int]}
            let data=try await EngineSession.single(Request(film:film.record,season:season),timeout:8)
            let row=try JSONDecoder().decode(Result.self,from:data)
            return Detail(summary:row.overview,image:trusted(row.backdrop,["imgzona.video","zonapic.com"]),
                          seasons:row.seasons,episodes:row.numbers)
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
    var mobile: Bool?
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
