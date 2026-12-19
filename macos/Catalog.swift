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
    var catalogKey:String {
        let name=title.lowercased().replacingOccurrences(of:"ё",with:"е").filter{$0.isLetter || $0.isNumber}
        return name.isEmpty ? id : "\(multiple)-\(year)-"+name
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

extension String {
    func captures(_ pattern: String) -> [String] {
        guard let regex = try? NSRegularExpression(pattern: pattern, options: [.dotMatchesLineSeparators, .caseInsensitive]) else { return [] }
        return regex.matches(in: self, range: NSRange(startIndex..., in: self)).compactMap {
            guard $0.numberOfRanges > 1, let r = Range($0.range(at: 1), in: self) else { return nil }
            return String(self[r])
        }
    }

    var plain: String {
        var s = replacingOccurrences(of: "<[^>]*>", with: " ", options: .regularExpression)
        for (a,b) in [("&quot;","\""),("&#39;","'"),("&nbsp;"," "),("&laquo;","«"),("&raquo;","»"),("&mdash;","—"),("&amp;","&")] {
            s = s.replacingOccurrences(of: a, with: b)
        }
        return s.split(whereSeparator: { $0.isWhitespace }).joined(separator: " ")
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

    static func get(_ address: String) async throws -> Data {
        guard let url = trusted(address, ["w140.zona.plus","aniliberty.top"]) else { throw URLError(.badURL) }
        let (bytes, response) = try await session.bytes(from: url)
        guard let http = response as? HTTPURLResponse, http.statusCode == 200,
              http.url?.scheme == "https", http.url?.host == url.host else { throw URLError(.badServerResponse) }
        var data = Data()
        for try await byte in bytes {
            guard data.count < 4 * 1024 * 1024 else { throw URLError(.dataLengthExceedsMaximum) }
            data.append(byte)
        }
        return data
    }

    static func cards(_ html: String) -> [Film] {
        var seen = Set<String>()
        return html.captures(#"<li\b[^>]*\bresults-item-wrap\b[^>]*>(.*?)</li>"#).compactMap { block in
            guard let id = block.captures(#"href="(/(?:movies|tvseries)/[a-z0-9-]+)""#).first,
                  let title = block.captures(#"class="results-item-title"[^>]*>(.*?)</div>"#).first?.plain,
                  !title.isEmpty, let year = block.captures(#"results-item-year"[^>]*>\s*(\d{4})"#).first.flatMap(Int.init),
                  seen.insert(id).inserted else { return nil }
            let image = block.captures(#"itemprop="image"[^>]*content="([^"]+)""#).first
            let rating = block.captures(#"results-item-rating"[^>]*>\s*<span>\s*([\d.,]+)"#).first ?? ""
            let film = Film(id: id, title: title, year: year, poster: trusted(image, ["zonapic.com"]), rating: rating)
            return film.valid ? film : nil
        }
    }

    static func parseDetail(_ html: String, film: Film) -> Detail {
        let summary = html.captures(#"class="entity-desc-description[^"]*"[^>]*>(.*?)</div>"#).first?.plain ?? ""
        let image = html.captures(#"<video\b[^>]*poster="([^"]+)""#).first
        let seasons = html.captures("href=\"" + NSRegularExpression.escapedPattern(for: film.id) + #"/season-([1-9]\d{0,2})""#)
        let episodes = html.captures(#"entity-episode-link[^>]*data-episode="([1-9]\d{0,4})""#)
        return Detail(summary: summary, image: trusted(image, ["imgzona.video","zonapic.com"]),
                      seasons: Set(seasons.compactMap(Int.init)).sorted(), episodes: Set(episodes.compactMap(Int.init)).sorted())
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
            return (m.map { cards(String(decoding: $0, as: UTF8.self)) } ?? []) + (a ?? [])
        }
        let section = shelf == .shows ? "/tvseries" : "/movies"
        var filters = [String]()
        if let slug = genres[genre], !slug.isEmpty { filters.append("genre-" + slug) }
        if year > 0 { filters.append("year-\(year)") }
        let path = filters.isEmpty ? "" : "/filter/" + filters.joined(separator: "/")
        let data = try await get(site + section + path + (page > 1 ? "?page=\(page)" : ""))
        return cards(String(decoding: data, as: UTF8.self))
    }

    typealias Row = [String: Any]
    static func allowed(_ r: Row) -> Bool {
        r["is_blocked_by_geo"] as? Bool == false && r["is_blocked_by_copyrights"] as? Bool == false
            && (r["age_rating"] as? Row)?["is_adult"] as? Bool != true
    }

    static func animeList(_ path: String) async throws -> [Film] {
        let json = try JSONSerialization.jsonObject(with: await get(liberty + "/api/v1/" + path))
        guard let rows = json as? [Row] ?? (json as? Row)?["data"] as? [Row] else { throw URLError(.cannotParseResponse) }
        var seen = Set<Int>()
        return rows.compactMap { row -> Film? in
            guard allowed(row), let id = row["id"] as? Int, id > 0, seen.insert(id).inserted,
                  let title = (row["name"] as? Row)?["main"] as? String, !title.isEmpty else { return nil }
            let path = (row["poster"] as? Row)?["src"] as? String ?? ""
            let poster = path.hasPrefix("/storage/releases/posters/\(id)/") ? URL(string: liberty + path) : nil
            return Film(id: "/anime/\(id)", title: title, year: row["year"] as? Int ?? 0, poster: poster,
                        summary: (row["description"] as? String ?? "").plain)
        }
    }

    static func detail(_ film: Film, season: Int? = nil) async throws -> Detail {
        guard film.valid else { throw URLError(.badURL) }
        if !film.anime {
            let suffix = season.map { "/season-\($0)" } ?? ""
            let html = try await get(site + film.id + suffix)
            return parseDetail(String(decoding: html, as: UTF8.self), film: film)
        }
        let id = String(film.id.dropFirst(7))
        let data = try await get(liberty + "/api/v1/anime/releases/" + id)
        guard let row = try JSONSerialization.jsonObject(with: data) as? Row, allowed(row),
              row["id"] as? Int == Int(id), let episodes = row["episodes"] as? [Row] else { throw URLError(.cannotParseResponse) }
        return Detail(summary: film.summary, episodes: episodeNumbers(episodes, release: film.liberty))
    }

    // Only the engine resolves HLS. Other studios may offer an episode even
    // when this catalog entry has no stream for it.
    static func episodeNumbers(_ episodes: [Row], release: Int) -> [Int] {
        let numbers = episodes.compactMap { row -> Int? in
            guard row["release_id"] as? Int == release,
                  let ordinal = row["ordinal"] as? Int,
                  (1...99999).contains(ordinal) else { return nil }
            return ordinal
        }
        return Set(numbers).sorted()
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
