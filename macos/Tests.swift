import Foundation

extension Catalog {
    static func parseDetail(_ html: String, film: Film) async throws -> Detail {
        struct Request:Encodable {let op="zona.detail", profile="swift", html:String, path:String, series:Bool}
        struct Result:Decodable {let overview:String, backdrop:String, seasons:[Int], numbers:[Int]}
        let row:Result=try await call(Request(html:html,path:film.id,series:film.serial))
        return Detail(summary:row.overview,image:trusted(row.backdrop,["imgzona.video","zonapic.com"]),
                      seasons:row.seasons,episodes:row.numbers)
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
}

@main struct Checks {
    static func checkSitePlaybackWatch() {
        let start = ContinuousClock.now
        var watch = SitePlaybackWatch(now: start)
        func stalled(_ time: Int, ready: Bool = false, waiting: Bool = true,
                     paused: Bool = false, position: Double = 0) -> Bool {
            watch.stalled(ready: ready, waiting: waiting, paused: paused, position: position,
                          now: start.advanced(by: .seconds(time)))
        }
        precondition(!stalled(11))
        precondition(stalled(12)) // No response from the site.
        precondition(stalled(13, ready:true)) // Duration is available, still buffering.
        precondition(!stalled(14, ready:true, waiting:false, position:1))
        precondition(stalled(26, ready:true, waiting:false, position:1))
        precondition(!stalled(27, ready:true, waiting:false, paused:true, position:1))
        precondition(!stalled(50, ready:true, waiting:false, paused:true, position:1))
        precondition(stalled(62, ready:true, position:1))
        precondition(!stalled(63, ready:true, waiting:false, position:2))
    }

    static func checkTorrentReplies() throws {
        func reply(_ json: String) throws -> TorrentReply {
            try JSONDecoder().decode(TorrentReply.self, from: Data(json.utf8))
        }
        let metadata = try reply(#"{"error":"metadata"}"#)
        precondition(metadata.openFailure == "Не удалось прочитать список файлов раздачи. Сиды из каталога могут быть недоступны. Попробуйте другую раздачу.")
        let choose = try reply(#"{"error":"episode","files":[{"index":3,"name":"S01E02.mkv","size":1000}]}"#)
        precondition(choose.openFailure == nil && choose.files?.first?.index == 3)
        let missing = try reply(#"{"error":"episode"}"#)
        precondition(missing.openFailure != nil && missing.openFailure != metadata.openFailure)
        let stream = try reply(#"{"url":"http://127.0.0.1:1234/test.mkv"}"#)
        precondition(stream.openFailure == nil && stream.url?.port == 1234)
        let search = try reply(#"{"results":[{"id":"a","title":"Test","audio":"RU","codec":"H264","height":720,"seeds":11,"bytes":1000}],"sources":[]}"#)
        precondition(search.openFailure == nil && search.results?.first?.id == "a")
    }

    static func checkMirrors() async throws {
        let poster = URL(string:"https://img1.zonapic.com/images/film_240/1/1000.jpg")!
        let cache = URLCache(memoryCapacity:1<<20, diskCapacity:0)
        let png = Data(base64Encoded:"iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=")!
        var tried = Set<URL>()
        let image = try await Pictures.load(poster, limit:80, cache:cache) { url, mirrors in
            precondition(mirrors && url.path == poster.path && tried.insert(url).inserted)
            if tried.count == 1 { throw URLError(.timedOut) }
            let response = HTTPURLResponse(url:url, statusCode:200, httpVersion:nil, headerFields:nil)!
            let bytes = tried.count == 2 ? Data("not an image".utf8) : png
            cache.storeCachedResponse(CachedURLResponse(response:response,data:bytes), for:URLRequest(url:url))
            return (bytes, response)
        }
        precondition(image?.width == 1 && tried.count == 3)
        let cached = try await Pictures.load(poster, limit:80, cache:cache) { _,_ in
            preconditionFailure("Expected a cached mirror before any network request")
        }
        precondition(cached?.width == 1)
    }

    static func main() async throws {
        checkSitePlaybackWatch()
        try checkTorrentReplies()
        let stream=Stream(provider:"animego",voice:"JAM CLUB",key:"animego",height:1080,
                          url:URL(string:"https://test.ya-low1.site/ab/Abc12345678/master.m3u8")!)
        precondition(stream.origin=="Плеер сайта" && stream.studio=="JAM CLUB" && stream.quality=="Авто")
        precondition(!Playback.browserVideo(stream.url) && stream.nativeMaster)
        let low=Stream(provider:"RUTUBE",voice:"voice",key:"42",height:720,
                       url:URL(string:"https://cache.rtbcdn.ru/720.m3u8")!)
        let high=Stream(provider:"RUTUBE",voice:"voice",key:"42",height:1080,
                        url:URL(string:"https://cache.rtbcdn.ru/1080.m3u8")!)
        precondition(!low.nativeMaster)
        let preview=Stream.options([low],previous:[],anime:false)
        var short=low
        short.rank=2
        precondition(Stream.quickPick([short],complete:false)==nil)
        precondition(Stream.quickPick([short,high],complete:false)==high)
        precondition(Stream.quickPick([short],complete:true)==short)
        precondition(Stream.resume(short.watchSource,in:[short],complete:false)==short)
        precondition(Stream.resume(high.watchSource,in:preview,complete:false)==nil)
        precondition(Stream.resume(high.watchSource,in:preview,complete:true)==low)
        let full=Stream.options([high,low,low],previous:preview,anime:false)
        precondition(full==[high,low] && Stream.resume(low.watchSource,in:full,complete:false)==low)
        precondition(Stream.options([high],previous:full,anime:false)==[high])
        precondition(Stream.options([stream],previous:preview,anime:true)==[stream,low])
        let alias=Stream(provider:"Мосфильм",voice:"voice",key:"42",height:720,url:low.url)
        let updated=Stream.options([high,alias],previous:preview,anime:false)
        precondition(low.pinned(in:updated)==[low,high] && low.pinned(in:full)==full)
        precondition(Stream.filters(in:full,origin:alias.origin,voice:alias.studio,height:720)==("",low.studio,720))
        precondition(Stream.filters(in:[high],origin:high.origin,voice:"other",height:720)==(high.origin,"",0))
        precondition(Stream.filters(in:updated,origin:alias.origin,voice:alias.studio,height:720)==(alias.origin,alias.studio,720))
        let now=Date(timeIntervalSinceReferenceDate:1000)
        for (provider,ttl) in [("animedia",45.0),("aniliberty",120.0),("RUTUBE",300.0)] {
            let row=Stream(provider:provider,voice:"voice",key:"test",height:720,
                           url:URL(string:"https://example.org/media")!).dated(at:now)
            let preview=try JSONDecoder().decode(Stream.self,from:JSONEncoder().encode(row))
            let restored=preview.dated(at:now.addingTimeInterval(30))
            precondition(!restored.needsPreparation(at:now.addingTimeInterval(ttl-1)))
            precondition(restored.needsPreparation(at:now.addingTimeInterval(ttl)))
        }
        let cache=ReleaseDocument()
        let missing=await cache.cached(42)
        precondition(missing==nil)
        actor Requests {
            var count=0
            func fetch(_ id:Int) async throws -> Data {
                count+=1
                try await Task.sleep(for:.milliseconds(15))
                return Data(#"{"id":\#(id)}"#.utf8)
            }
        }
        let requests=Requests()
        let fetch:@Sendable (Int) async throws -> Data = {try await requests.fetch($0)}
        async let detailDoc=cache.load(42,fetch:fetch)
        async let playerDoc=cache.load(42,fetch:fetch)
        async let torrentDoc=cache.load(42,fetch:fetch)
        let docs=try await [detailDoc,playerDoc,torrentDoc]
        let count=await requests.count
        precondition(Set(docs).count==1 && count==1)
        let cached = try await cache.load(42,fetch:fetch)
        let ready=await cache.cached(42)
        precondition(ready==cached)
        let warmCount = await requests.count
        precondition(warmCount==1 && cached==docs[0])
        _=try await cache.load(42,refresh:true,fetch:fetch)
        do {
            _=try await cache.load(43) {_ in docs[0]}
            preconditionFailure("Accepted unrelated release")
        } catch is URLError {}
        _=try await cache.load(43,fetch:fetch)
        let total=await requests.count
        precondition(total==3)

        // Cancellation must reach the native transport and cannot poison a retry.
        let pool = RequestPool<Int>()
        let (events, signal) = AsyncStream<String>.makeStream()
        var iterator = events.makeAsyncIterator()
        let waiting = Task {
            try await pool.load("poster") {
                signal.yield("started")
                defer { signal.yield("stopped") }
                try await Task.sleep(for:.seconds(5))
                return 1
            }
        }
        let started = await iterator.next()
        precondition(started=="started")
        waiting.cancel()
        do {
            _ = try await waiting.value
            preconditionFailure("Accepted a cancelled request")
        } catch is CancellationError {}
        let stopped = await iterator.next()
        precondition(stopped=="stopped")
        let retry = try await pool.load("poster") { 2 }
        precondition(retry==2)
        signal.finish()
        precondition(Criteria(start:2010,sort:2,fresh:true).pageRules == Criteria(start:2010))
        let snippet = #"""
        <li class="results-item-wrap"><meta itemprop="image" content="https://img2.zonapic.com/a.jpg">
        <a href="/tvseries/test-1"><div class="results-item-title" itemprop="name">Тест &amp; Я</div>
        <span class="results-item-rating"><span>8.2</span></span><span class="results-item-year">2026</span></a></li>
        """#
        let list = try await Catalog.cards(snippet + snippet)
        precondition(list.count == 1 && list[0].title == "Тест & Я" && list[0].rating == "8.2")
        let series = list[0]
        precondition(series.player(season: 2, episode: 3)?.path == "/tvseries/test-1/season-2/episode-3")
        precondition(series.player(season: 0, episode: 1) == nil)
        let detail = try await Catalog.parseDetail(#"<a href="/tvseries/test-1/season-2"><span class="entity-episode-link" data-episode="8">"#, film: series)
        precondition(detail.seasons == [2] && detail.episodes == [8])
        precondition(Catalog.trusted("https://aniliberty.top.example.org", ["aniliberty.top"]) == nil)
        precondition(Catalog.trusted("http://aniliberty.top", ["aniliberty.top"]) == nil)
        precondition(Catalog.trusted("https://img1.zonapic.com/p.jpg", ["zonapic.com"]) != nil)
        precondition(Catalog.artworkURL(URL(string:"https://api.anilibria.app/storage/releases/posters/7/test.jpg")!) != nil)
        precondition(Catalog.artworkURL(URL(string:"https://api.anilibria.app.example.org/storage/releases/posters/7/test.jpg")!) == nil)
        precondition(Catalog.artworkURL(URL(string:"https://api.anilibria.app/api/v1/anime/releases/7")!) == nil)
        precondition(Catalog.artworkURL(URL(string:"https://pic.rtbcdn.ru/video/preview.jpg")!) != nil)
        for bad in ["http://pic.rtbcdn.ru/p", "https://pic.rtbcdn.ru.example.org/p",
                    "https://pic.rtbcdn.ru:8080/p", "https://user@pic.rtbcdn.ru/p", "https://pic.rtbcdn.ru/p#x"] {
            precondition(Catalog.artworkURL(URL(string:bad)!) == nil)
        }
        let oldPoster = URL(string:"https://aniliberty.top/storage/releases/posters/7/test.jpg")!
        precondition(Catalog.artworkURL(oldPoster)?.absoluteString == "https://api.anilibria.app/storage/releases/posters/7/test.jpg")
        try await checkMirrors()
        let same = Film(id:"num-tv-2",title:"ТЕСТ я",year:series.year,poster:nil,info:series.record)
        var seen=Set<String>()
        precondition(Film.newCards([series,same],seen:&seen)==[series])
        let movie = Film(id:"/movies/test",title:same.title,year:same.year,poster:nil)
        let spaced=Film(id:"a",title:"А Б",year:2024,poster:nil)
        let joined=Film(id:"b",title:"АБ",year:2024,poster:nil)
        precondition(Film.newCards([movie,spaced,joined],seen:&seen)==[movie,spaced,joined])
        precondition(series.record.card.id == series.id)
        let backup=FilmInfo(id:"anime-9101",title:"Тест",original:"",poster:"",backdrop:"",overview:"Описание",series:true,anime:true,year:2024,episodes:2,season:1,liberty:0,shiki:9101,minutes:0,rating:0,genres:[],countries:[])
        let fallback=try await Catalog.detail(backup.card)
        precondition(fallback.episodes == [1,2] && fallback.summary=="Описание")
        let anime = Film(id:"/anime/77",title:"Сериал",year:2026,poster:nil)
        precondition(anime.record.card.liberty == 77 && anime.record.card.multiple)
        let episodes: [[String:Any]] = [
            ["release_id": 77, "ordinal": 2], ["release_id": 77, "ordinal": 1],
            ["release_id": 77, "ordinal": 1], ["release_id": 77, "ordinal": 2.5],
            ["release_id": 67, "ordinal": 3], ["ordinal": 4], ["release_id": 77, "ordinal": 0]
        ]
        let numbers = try await Catalog.episodeNumbers(JSONSerialization.data(withJSONObject:[
            "id":77, "is_blocked_by_geo":false, "is_blocked_by_copyrights":false, "episodes":episodes
        ] as [String:Any]),release:77)
        precondition(numbers == [1, 2])
        let earlier = Film(id:"/movies/earlier",title:"Фильм 10",year:2020,poster:nil,rating:"8.5")
        let later = Film(id:"/movies/later",title:"Фильм 2",year:2023,poster:nil,rating:"7.5")
        var criteria = Criteria(sort:1)
        let newest = try await criteria.apply([earlier,later],watched:[])
        precondition(newest == [later,earlier])
        criteria.sort=3
        let localized = try await criteria.apply([earlier,later],watched:[])
        precondition(localized == [later,earlier])
        criteria.fresh=true
        let unseen = try await criteria.apply([earlier,later],watched:[later.id])
        precondition(unseen == [earlier])
        print("Offline checks passed")
        guard CommandLine.arguments.contains("--live") else { return }
        let passed = await withTaskGroup(of: (String,Bool).self) { group in
            for section in ["movies", "series", "anime", "search"] {
                group.addTask {
                    do {
                        let page = try await Lookup(op:"catalog", section:section,
                            query:section == "search" ? "Москва" : "", refresh:true).run()
                        let films = (page.items ?? []).map(\.card)
                        guard !films.isEmpty else { throw URLError(.zeroByteResource) }
                        guard var card = films.first(where: { $0.valid || $0.anime || $0.info?.mobile == true || $0.id.hasPrefix("num-") }) else {
                            return ("\(section) \(films.count), no catalog detail", section == "search")
                        }
                        if !card.valid, !card.anime, card.info?.mobile != true {
                            guard let path = try await Lookup(op:"path",film:card.record).run().path else {
                                throw URLError(.cannotParseResponse)
                            }
                            card = Film(id:path,title:card.title,year:card.year,poster:card.poster)
                        }
                        let detail = try await Catalog.detail(card)
                        if card.info?.mobile == true, card.serial && (detail.seasons.isEmpty || detail.episodes.isEmpty) {
                            throw URLError(.cannotParseResponse)
                        }
                        return ("\(section) \(films.count), overview \(detail.summary.count), seasons \(detail.seasons.count), episodes \(detail.episodes.count)", true)
                    } catch {
                        return ("\(section) failed \(error)", false)
                    }
                }
            }
            var ok = true
            for await (status, success) in group {
                print(status)
                ok = ok && success
            }
            return ok
        }
        if !passed { exit(1) }
    }
}
