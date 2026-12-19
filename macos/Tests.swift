import Foundation
@main struct Checks {
    static func main() async throws {
        let snippet = #"""
        <li class="results-item-wrap"><meta itemprop="image" content="https://img2.zonapic.com/a.jpg">
        <a href="/tvseries/test-1"><div class="results-item-title" itemprop="name">Тест &amp; Я</div>
        <span class="results-item-rating"><span>8.2</span></span><span class="results-item-year">2026</span></a></li>
        """#
        let list = Catalog.cards(snippet + snippet)
        precondition(list.count == 1 && list[0].title == "Тест & Я" && list[0].rating == "8.2")
        let series = list[0]
        precondition(series.player(season: 2, episode: 3)?.path == "/tvseries/test-1/season-2/episode-3")
        precondition(series.player(season: 0, episode: 1) == nil)
        let detail = Catalog.parseDetail(#"<a href="/tvseries/test-1/season-2"><span class="entity-episode-link" data-episode="8">"#, film: series)
        precondition(detail.seasons == [2] && detail.episodes == [8])
        precondition(Catalog.trusted("https://aniliberty.top.example.org", ["aniliberty.top"]) == nil)
        precondition(Catalog.trusted("http://aniliberty.top", ["aniliberty.top"]) == nil)
        precondition(Catalog.trusted("https://img1.zonapic.com/p.jpg", ["zonapic.com"]) != nil)
        precondition(Catalog.allowsArtwork(URL(string:"https://pic.rtbcdn.ru/video/preview.jpg")!))
        for bad in ["http://pic.rtbcdn.ru/p", "https://pic.rtbcdn.ru.example.org/p",
                    "https://pic.rtbcdn.ru:8080/p", "https://user@pic.rtbcdn.ru/p", "https://pic.rtbcdn.ru/p#x"] {
            precondition(!Catalog.allowsArtwork(URL(string:bad)!))
        }
        let same = Film(id:"num-tv-2",title:"ТЕСТ я",year:series.year,poster:nil,info:series.record)
        precondition(series.catalogKey == same.catalogKey)
        let movie = Film(id:"/movies/test",title:same.title,year:same.year,poster:nil)
        precondition(series.catalogKey != movie.catalogKey)
        precondition(series.record.card.id == series.id)
        let anime = Film(id:"/anime/77",title:"Сериал",year:2026,poster:nil)
        precondition(anime.record.card.liberty == 77 && anime.record.card.multiple)
        let episodes: [Catalog.Row] = [
            ["release_id": 77, "ordinal": 2], ["release_id": 77, "ordinal": 1],
            ["release_id": 77, "ordinal": 1], ["release_id": 77, "ordinal": 2.5],
            ["release_id": 67, "ordinal": 3], ["ordinal": 4], ["release_id": 77, "ordinal": 0]
        ]
        precondition(Catalog.episodeNumbers(episodes, release: 77) == [1, 2])
        print("Offline checks passed")
        guard CommandLine.arguments.contains("--live") else { return }
        await withTaskGroup(of: String.self) { group in
            for shelf in [Shelf.movies, .shows, .anime, .search] {
                group.addTask {
                    do {
                        let films = try await Catalog.list(shelf, query: shelf == .search ? "Москва" : "")
                        guard let first = films.first else { return shelf.rawValue + " empty" }
                        let detail = try await Catalog.detail(first)
                        return "\(shelf.rawValue) \(films.count), overview \(detail.summary.count), seasons \(detail.seasons.count), episodes \(detail.episodes.count)"
                    } catch { return "\(shelf.rawValue) \(error.localizedDescription)" }
                }
            }
            for await status in group { print(status) }
        }
    }
}
