import Foundation

@main struct LibraryChecks {
    @MainActor static func main() throws {
        let dir = URL(fileURLWithPath:CommandLine.arguments[1]).appendingPathComponent(UUID().uuidString)
        let file = dir.appendingPathComponent("library.json")
        defer { try? FileManager.default.removeItem(at:dir) }
        let installed = AppPaths(bundle:URL(fileURLWithPath:"/Applications/Vesper.app"))
        precondition(installed.data.path == URL.applicationSupportDirectory.appendingPathComponent("Vesper").path)
        precondition(installed.cache.path == URL.cachesDirectory.appendingPathComponent("tv.vesper.desktop").path)
        precondition(installed.allowsDownload(to:installed.defaultFolder))
        precondition(installed.allowsDownload(to:dir.deletingLastPathComponent()))
        precondition(!installed.allowsDownload(to:URL(fileURLWithPath:"/Applications/Vesper.app/Contents")))
        let portable = AppPaths(bundle:dir.appendingPathComponent("Vesper.app"))
        precondition(portable.data.path == dir.appendingPathComponent(".vesper").path)
        precondition(portable.allowsDownload(to:portable.defaultFolder))
        precondition(!portable.allowsDownload(to:dir.appendingPathComponent("Vesper.app/Contents")))
        let library = Library(directory:dir)
        let film = Film(id:"/tvseries/test",title:"Тест",year:2025,poster:nil)
        library.toggle(film)
        var first = Mark(film:film,season:1,episode:1,seconds:10,duration:90)
        library.record(first)
        // Old marks were encoded without a source key.
        let legacy = Library(directory:dir)
        precondition(legacy.history.first?.seconds == 10 && legacy.history.first?.source == nil)
        let oldProvider = Data(#"{"provider":{"name":"source","voice":"Озвучка","height":720}}"#.utf8)
        let previous = try JSONDecoder().decode(WatchSource.self, from:oldProvider)
        precondition(previous == .provider(name:"source",voice:"Озвучка",height:720))
        first.source = .provider(name:"source",voice:"Озвучка",height:720,key:"123")
        precondition(legacy.history.first?.providerTrack == nil)
        first.providerTrack = SavedAudio(id:0,label:"Английский")
        first.seconds = 43
        library.record(first)
        let second = Mark(film:film,season:2,episode:1,seconds:80,duration:200,source:.site(voice:"Студия · 32 HLS",quality:"720p"))
        library.record(second)
        let reopened = Library(directory:dir)
        precondition(reopened.contains(film) && reopened.history.count == 2)
        let direct = reopened.history[1]
        precondition(direct.providerAudio(for:first.source) == first.providerTrack)
        precondition(direct.providerAudio(for:.provider(name:"source",voice:"Озвучка",height:1080,key:"123")) == first.providerTrack)
        precondition(direct.providerAudio(for:.provider(name:"other",voice:"Озвучка",height:720,key:"123")) == nil)
        precondition(direct.providerAudio(for:.provider(name:"source",voice:"Другая",height:720,key:"123")) == nil)
        precondition(direct.providerAudio(for:.provider(name:"source",voice:"Озвучка",height:720,key:"456")) == nil)
        precondition(direct.providerAudio(for:previous) == nil)
        precondition(reopened.watching.map(\.resume) == [80])
        precondition(reopened.watching.first?.continuation == second.source)
        precondition(reopened.history.map { $0.continuation?.tab } == [1,0])
        var torrent = second
        let oldTorrent = Data(#"{"torrent":{"release":"release","file":3}}"#.utf8)
        let decoded = try JSONDecoder().decode(WatchSource.self,from:oldTorrent)
        precondition(decoded == .torrent(release:"release",file:3))
        let manual = SavedAudio(id:4,label:"Оригинал")
        torrent.source = .torrent(release:"release",file:3,voice:"Русский",track:manual)
        reopened.record(torrent)
        let again = Library(directory:dir)
        precondition(again.history.count == 2 && again.watching.first?.continuation == torrent.source)
        let savedSource = again.watching.first?.continuation
        precondition(savedSource?.audio(for:"release",file:3)?.track == manual)
        precondition(savedSource?.audio(for:"release",file:2) == nil)
        precondition(savedSource?.audio(for:"other",file:3) == nil)
        precondition(again.history.last?.source == first.source && again.watching.first?.continuation?.tab == 2)
        // An invalid update must not discard the last known source.
        var invalidMark = torrent
        invalidMark.seconds = .nan
        reopened.record(invalidMark)
        precondition(reopened.watching.first?.continuation == torrent.source)
        var finished = torrent
        finished.seconds = 194
        reopened.record(finished)
        precondition(reopened.watching.isEmpty && reopened.history.first?.continuation == nil)
        precondition(Library(directory:dir).watching.isEmpty)
        reopened.forget(second)
        precondition(reopened.watching.map(\.resume) == [43])
        first.seconds = 89
        precondition(first.providerAudio(for:first.source) == nil)
        reopened.record(first)
        precondition(reopened.watching.isEmpty && reopened.history.first?.finished == true)
        precondition(reopened.history.first?.continuation == nil)
        precondition(reopened.completedIDs(in:[film]).isEmpty)
        let show = FilmInfo(id:"test",title:"Сезон",original:"",poster:"",backdrop:"",overview:"",
            series:true,anime:true,year:2025,episodes:2,season:1,liberty:10,shiki:1,minutes:20,rating:8,genres:[],countries:[]).card
        reopened.record(Mark(film:show,season:1,episode:1,seconds:98,duration:100))
        reopened.record(Mark(film:show,season:2,episode:2,seconds:98,duration:100))
        precondition(reopened.completedIDs(in:[show]).isEmpty)
        reopened.record(Mark(film:show,season:1,episode:2,seconds:98,duration:100))
        precondition(reopened.completedIDs(in:[show])==[show.id])
        reopened.toggle(film)
        precondition(Library(directory:dir).favorites.isEmpty)
        reopened.theme = "Индиго"
        precondition(reopened.hideEmpty)
        reopened.hideEmpty = false
        let preferences = Library(directory:dir)
        precondition(preferences.theme == "Индиго" && !preferences.hideEmpty)
        let oldData = Data(#"{"history":[],"favorites":[]}"#.utf8)
        try oldData.write(to:file)
        let oldLibrary = Library(directory:dir)
        precondition(oldLibrary.issue == nil && oldLibrary.theme == "Сумерки")
        let invalid = Data("invalid".utf8)
        try invalid.write(to:file)
        let broken = Library(directory:dir)
        broken.toggle(film)
        let backup = try FileManager.default.contentsOfDirectory(at:file.deletingLastPathComponent(),includingPropertiesForKeys:nil)
            .first { broken.issue?.contains($0.lastPathComponent)==true && $0.lastPathComponent.hasPrefix("library.corrupt-") }
        guard let backup else { fatalError("Нет резервной копии") }
        let bytes = try Data(contentsOf:backup)
        precondition(bytes == invalid && Library(directory:dir).contains(film))
        try FileManager.default.removeItem(at:backup)
        print("Проверки медиатеки прошли")
    }
}
