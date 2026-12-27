import SwiftUI

struct Overview:View {
    let initial:Mark
    let instant:Bool
    let back:()->Void
    let downloadsOpen:()->Void
    @Environment(Library.self) var library
    @Environment(Transfers.self) var downloads
    @State var season=1
    @State var episode=1
    @State var detail=Detail()
    @State var siteFilm:Film?
    @State var images:[URL]=[]
    @State var selectedImage:Int?
    @State var expanded=false
    @State var initialized=false
    @State var waiting=false
    enum SourceSearch { case searching, complete, failed }
    @State var sourceSearch = SourceSearch.searching
    var search:Bool {sourceSearch == .searching}
    @State var loading=true
    @State var refresh=0
    @State var tab=0
    @State var torrents=Torrents()
    @State var streams:[Stream]=[]
    @State var origin=""
    @State var voice=""
    @State var height=0
    @State var allVariants=false
    @State var torrentStudio=""
    @State var torrentQuality=0
    @State var playback:Playback?
    @State var full=false
    @State var notice=""
    @State var preparation:Task<Void,Never>?
    @State var resolvedEpisode: String?
    @State var scrollRequest=""
    var film:Film {initial.film}
    var mark:Mark {
        let target=Mark(film:film,season:season,episode:episode)
        return library.history.first{$0.id==target.id} ?? target
    }
    var site:URL? {siteFilm?.player(season:season,episode:episode)}
    var studios:[String] {
        let ids = film.multiple ? ["animego","aniliberty","animevost","tsm","animedia","sameband","anidub"] : ["animego","aniliberty","animevost","anidub"]
        return ids.compactMap{Stream.names[$0]}
    }
    var sources:[Stream] {streams.filter{origin.isEmpty || $0.origin==origin}}
    var dubbed:[Stream] {sources.filter{voice.isEmpty || $0.studio==voice}}
    var variants:[Stream] {dubbed.filter{height==0 || $0.tier==height}}
    var grouped:[Stream] {
        let list=variants
        guard !film.anime, list.count>3 else {return list}
        var seen=Set<String>()
        return list.filter{seen.insert($0.studio.lowercased()+"|"+String($0.tier)).inserted}
    }
    var rows:[Stream] {allVariants ? variants : grouped}
    var onlineReady:Bool {!rows.isEmpty || site != nil}
    var releases:[Release] {
        torrents.list.filter{ (!library.hideEmpty || $0.seeds != 0) && (torrentStudio.isEmpty || ($0.studios ?? []).contains(torrentStudio)) && (torrentQuality==0 || $0.height==torrentQuality) }
    }
    var episodes:[Int] {
        if !detail.episodes.isEmpty {return detail.episodes}
        return film.anime || season==1 ? film.publishedEpisodes : []
    }
    var title:String {mark.resume>0 ? "Продолжить с "+clock(mark.resume) : "Смотреть"}
    var body:some View {
        GeometryReader { geo in
            ScrollViewReader{ proxy in
                ScrollView {
                    VStack(alignment:.leading,spacing:full ? 0:23){
                        if !full {
                            HStack {
                                Button(action:back){Label("Назад",systemImage:"arrow.left")}.keyboardShortcut("[")
                                Spacer()
                                Button(action:downloadsOpen){Label("Загрузки",systemImage:"arrow.down.to.line")}
                            }.buttonStyle(ActionStyle())
                            header
                            if !images.isEmpty {Frames(images:images,selected:$selectedImage)}
                            if film.multiple {
                                Text(film.serial ? "Сезоны и серии":"Серии").font(.display(18))
                                EpisodeGrid(film:film,seasons:detail.seasons,episodes:episodes,season:$season,episode:$episode)
                            }
                            choices.id("sources")
                            if !notice.isEmpty {Text(notice).foregroundStyle(Color.coral)}
                        }
                        stage.frame(height:full ? geo.size.height:min(geo.size.height-52,min(1180,geo.size.width-76)*9/16))
                            .clipShape(.rect(cornerRadius:full ? 0:16)).id("player")
                    }.frame(maxWidth:full ? .infinity:1180,alignment:.leading)
                        .padding(.horizontal,full ? 0:38).padding(.top,full ? 0:34).padding(.bottom,full ? 0:42)
                        .frame(maxWidth:.infinity)
                }.scrollIndicators(full ? .hidden : .automatic)
                .onChange(of:scrollRequest){
                    guard !scrollRequest.isEmpty else{return}
                    withAnimation(.easeOut(duration:0.23)){proxy.scrollTo(scrollRequest,anchor:scrollRequest=="player" ? .center:.top)}
                    scrollRequest=""
                }
                .onChange(of:playback?.id){if playback != nil {scrollRequest="player"}}
                .onChange(of:full){if !full && playback != nil {scrollRequest="player"}}
            }
        }.background(Color.dusk)
        .overlay(BackGesture(allowed:!full && selectedImage==nil,back:back))
        .overlay {Lightbox(images:images,selected:$selectedImage)}
        .onChange(of:selectedImage){if selectedImage != nil {waiting=false}}
        .onAppear {
            guard !initialized else { return }
            season = initial.season
            episode = initial.episode
            tab = initial.continuation?.tab ?? 0
            initialized = true
            waiting = instant
        }
        .onChange(of:torrents.busy) {
            if !torrents.busy && waiting && tab == 2 { quick() }
        }
        .onChange(of:torrentStudio) {torrents.stopChecks()}
        .onChange(of:torrentQuality) {torrents.stopChecks()}
        .onChange(of:library.hideEmpty) {torrents.stopChecks()}
        .onReceive(NotificationCenter.default.publisher(for:NSApplication.willTerminateNotification)){_ in torrents.stopChecks()}
        .onReceive(NotificationCenter.default.publisher(for:NSWindow.didEnterFullScreenNotification)){_ in if playback != nil {full=true}}
        .onReceive(NotificationCenter.default.publisher(for:NSWindow.didExitFullScreenNotification)){_ in full=false}
        .onDisappear{preparation?.cancel();torrents.reset();playback?.engine?.stop()}
        .onExitCommand {
            if selectedImage != nil {selectedImage=nil}
            else if playback == nil {back()}
        }
        .task(id:film.id){
            let response=try? await Lookup(op:"gallery",film:film.record).run()
            if !Task.isCancelled {images=response?.images ?? []}
        }
        .task(id:"\(initialized)-\(season)"){if initialized {await loadDetail()}}
        .task(id:"\(initialized)-\(season)-\(episode)-\(refresh)") {if initialized {await resolve()}}
    }
    var header:some View {
        HStack(alignment:.top,spacing:30){
            Artwork(url:film.poster).frame(width:194,height:286).clipShape(.rect(cornerRadius:14))
            VStack(alignment:.leading,spacing:13){
                Text(film.title.clean).font(.display(29)).fixedSize(horizontal:false,vertical:true)
                if !film.original.isEmpty && film.title != film.original {Text(film.original.clean).foregroundStyle(Color.muted).font(.system(size:15))}
                HStack(spacing:16) {
                    Metadata(film:film)
                    if let n=film.info?.minutes,n>0 {Text("\(n) мин").foregroundStyle(Color.muted)}
                    Text(film.countries.prefix(3).joined(separator:", ")).foregroundStyle(Color.muted).lineLimit(1)
                }
                if !film.categories.isEmpty {Text(film.categories.joined(separator:"   ·   ")).foregroundStyle(Color.lilac).font(.headline)}
                let summary=(film.summary.isEmpty ? detail.summary:film.summary).clean
                if !summary.isEmpty {
                    Text(summary).font(.system(size:15)).lineSpacing(4).foregroundStyle(.white.opacity(0.9)).lineLimit(expanded ? nil:3)
                        .fixedSize(horizontal:false,vertical:true).textSelection(.enabled)
                    if summary.count>155 {
                        Button(expanded ? "Свернуть":"Развернуть"){expanded.toggle()}.buttonStyle(.plain).foregroundStyle(Color.lilac)
                    }
                }
                if waiting {HStack{ProgressView().controlSize(.small);Text("Подбираем видео…");Button("Отменить"){waiting=false}}}
                ViewThatFits(in:.horizontal){
                    HStack {quickActions}
                    VStack(alignment:.leading){quickActions}
                }.padding(.top,6)
            }.frame(maxWidth:.infinity,alignment:.leading)
        }
    }
    @ViewBuilder var quickActions:some View {
        Button {quick()}label:{Label(title,systemImage:"play.fill")}.buttonStyle(ActionStyle(primary:true))
        Button {scrollRequest="sources"}label:{Label("Источники",systemImage:"arrow.down")}.buttonStyle(ActionStyle())
        Favorite(film:film)
    }
    var choices:some View {
        VStack(alignment:.leading,spacing:14){
            HStack {
                Text("Способ просмотра").font(.display(19))
                Spacer()
                if film.multiple {Text(mark.part).foregroundStyle(Color.muted)}
            }
            HStack(spacing:9){
                Chip("Провайдеры",selected:tab==0){switchSource(0)}
                if !film.anime {Chip("Плеер сайта",selected:tab==1){switchSource(1)}}
                Chip("Торренты",selected:tab==2){switchSource(2)}
            }
            VStack(alignment:.leading,spacing:13) {
                if tab==0 {online}
                else if tab==1 {
                    if let site {Button("Открыть плеер"){start(Playback(mark:mark,url:site))}.buttonStyle(ActionStyle(primary:true))}
                    else if loading {ProgressView().controlSize(.small)}
                    else { Text("Для этой карточки плеер недоступен. Выберите другой источник.") }
                } else {torrentList}
            }.padding(17).frame(maxWidth:.infinity,alignment:.leading).background(Color.panel,in:.rect(cornerRadius:15))
        }
    }
    var emptySourcesMessage:String {
        switch sourceSearch {
        case .searching: return "Проверяем источники…"
        case .failed: return "Не удалось проверить источники. Обновите список."
        case .complete:
            return origin.isEmpty ? "Не нашли видео. Попробуйте другой способ просмотра." : "У этой студии нет доступной версии. Выберите другую или обновите список."
        }
    }
    @ViewBuilder var online:some View {
        HStack {
            Text(film.anime ? "Студия озвучки":"Источники видео").font(.headline)
            if search { ProgressView().controlSize(.small) }
            Spacer()
            Button {refresh+=1}label:{Label("Обновить список",systemImage:"arrow.clockwise")}.buttonStyle(.plain).foregroundStyle(Color.lilac)
        }
        if film.anime || !streams.isEmpty {
            let origins=film.anime ? studios : Set(streams.map(\.origin)).sorted()
            scrollChips([""]+origins,current:origin,all:film.anime ? "Все студии":"Все источники"){
                origin=$0;voice="";height=0;waiting=false
            }
        }
        if sources.isEmpty {
            Text(emptySourcesMessage).foregroundStyle(Color.muted)
        } else {
            let voices=Set(sources.map(\.studio)).sorted()
            if !film.anime && voices.count>1 {scrollChips([""]+voices,current:voice,all:"Все озвучки"){voice=$0;height=0;waiting=false}}
            let levels=Set(dubbed.map(\.tier).filter{$0>0}).sorted(by:>)
            if levels.count>1 {
                scrollChips([""]+levels.map{String($0)+"p"},current:height==0 ? "":String(height)+"p",all:"Любое качество"){height=Int($0.dropLast()) ?? 0;waiting=false}
            }
            if grouped.count < variants.count {
                Button(allVariants ? "Свернуть варианты" : "Все варианты (\(variants.count))"){allVariants.toggle()}
                    .buttonStyle(.plain).foregroundStyle(Color.lilac)
            }
            if rows.isEmpty {Text("Для этой серии выбранный вариант недоступен").foregroundStyle(Color.muted)}
            ScrollView {
                LazyVStack(spacing:7){
                    ForEach(rows){row in
                        HStack(spacing:14){
                            Text(row.quality).font(.headline).foregroundStyle(Color.lilac).frame(width:66)
                            Text(row.origin).font(.headline)
                            if let note=row.note,!note.isEmpty {Text(note).font(.caption).foregroundStyle(Color.coral)}
                            if row.studio != row.origin { Text(row.studio).foregroundStyle(Color.muted).lineLimit(2) }
                            Spacer()
                            Button{choose(row)}label:{Label("Смотреть",systemImage:"play.fill")}.buttonStyle(.plain)
                            Button{choose(row,save:true)}label:{Image(systemName:"arrow.down.to.line").padding(8)}.buttonStyle(.plain).help("Скачать")
                        }.padding(.horizontal,13).frame(height:50).background(Color.dusk.opacity(0.58),in:.rect(cornerRadius:10))
                    }
                }
            }.frame(height:min(278,CGFloat(rows.count)*57))
        }
    }
    func scrollChips(_ values:[String],current:String,all:String,choose:@escaping(String)->Void)->some View {
        ScrollView(.horizontal){
            HStack {ForEach(values,id:\.self){v in Chip(v.isEmpty ? all:v,selected:v==current){choose(v)}}}
        }.scrollIndicators(.hidden)
    }

    @ViewBuilder var torrentChecks:some View {
        if let verified=torrents.verified {
            HStack {
                if torrents.checking { ProgressView().controlSize(.small) }
                Text("Проверено \(torrents.checked) из \(torrents.checkTotal) · Доступно \(verified.count)")
                Spacer()
                if torrents.checking {
                    Button("Остановить"){ torrents.stopChecks(showAll:false) }.buttonStyle(ActionStyle())
                }
                Button("Показать все"){ torrents.stopChecks() }.buttonStyle(ActionStyle())
            }
            if !torrents.checking && verified.isEmpty {
                Text("Не удалось подтвердить загрузку. Можно открыть любую раздачу из полного списка.").foregroundStyle(Color.muted)
            }
        } else if !releases.isEmpty && !torrents.busy {
            HStack(spacing:14) {
                Button("Проверить раздачи") {
                    waiting=false
                    torrents.check(releases,for:mark)
                }.buttonStyle(ActionStyle())
                Text("Проверим до 6 раздач. В списке останутся те, где загрузился первый фрагмент видео.")
                    .font(.caption).foregroundStyle(Color.muted).fixedSize(horizontal:false,vertical:true)
            }
        }
    }

    @ViewBuilder var torrentList:some View {
        HStack {
            Switcher(title:"Скрыть без сидов",on:Binding(get:{library.hideEmpty},set:{library.hideEmpty=$0}))
            Spacer()
            if torrents.busy || !torrents.files.isEmpty {Button("Отменить"){waiting=false;torrents.reset()}.buttonStyle(ActionStyle())}
            else {Button("Обновить список"){findTorrents()}.buttonStyle(ActionStyle())}
        }
        Text("При проверке, просмотре и скачивании раздачи другие участники видят ваш IP-адрес.")
            .font(.caption).foregroundStyle(Color.muted)
        if !torrents.status.isEmpty {HStack{if torrents.busy {ProgressView().controlSize(.small)};Text(torrents.status)}}
        if !torrents.files.isEmpty {
            ForEach(torrents.files){file in Chip(file.name.clean,wide:true){torrents.choose(file.index)}}
        } else if !torrents.list.isEmpty {
            let studios=Set(torrents.list.flatMap{$0.studios ?? []}).sorted()
            if !studios.isEmpty {scrollChips([""]+studios,current:torrentStudio,all:"Все озвучки"){torrentStudio=$0}}
            let levels=Set(torrents.list.map(\.height).filter{$0>0}).sorted(by:>)
            if levels.count>1 {scrollChips([""]+levels.map{String($0)+"p"},current:torrentQuality==0 ? "":String(torrentQuality)+"p",all:"Любое качество"){torrentQuality=Int($0.dropLast()) ?? 0}}
            if releases.isEmpty {Text("Измените фильтры, чтобы увидеть раздачи")}
            torrentChecks
            let visible = torrents.verified ?? releases
            ScrollView {
                LazyVStack(spacing:7){
                    ForEach(visible){ row in
                        HStack{
                            Button {begin(row,false)}label:{
                                HStack{
                                    Image(systemName:"play.circle.fill").font(.title2).foregroundStyle(Color.coral)
                                    VStack(alignment:.leading,spacing:5) {
                                        Text(row.title.clean).lineLimit(2)
                                        Text(row.description).foregroundStyle(Color.lilac).font(.caption)
                                    }.multilineTextAlignment(.leading)
                                    Spacer()
                                }.contentShape(Rectangle())
                            }.buttonStyle(.plain)
                            Button{begin(row,true)}label:{Image(systemName:"arrow.down.to.line").padding(11)}.buttonStyle(.plain).help("Скачать исходный файл")
                        }.padding(12).background(Color.dusk,in:.rect(cornerRadius:10)).disabled(torrents.busy)
                    }
                }
            }.frame(height:min(330,CGFloat(visible.count)*85))
        }
    }
    @ViewBuilder var stage:some View {
        ZStack {
            if let playback {
                Screen(playback:playback,available:playback.streams.isEmpty ? [] : streams,selected:{ row in
                    updateStream(row)
                    if film.anime {origin=row.origin;height=0}
                },interacting:selectedImage==nil,otherSources:{
                    switchSource(0)
                    scrollRequest="sources"
                }){self.playback=nil;full=false;scrollRequest="sources"}.id(playback.id)
            } else {
                Artwork(url:film.backdrop ?? detail.image ?? images.first,wide:true,fallback:film.poster)
                Color.black.opacity(0.52)
                if tab==2 && mark.continuation?.tab != 2 {Text("Выберите раздачу выше").font(.headline)}
                else if onlineReady || search || tab == 2 {
                    Button(action:quick){Label(title,systemImage:"play.fill")}.buttonStyle(ActionStyle(primary:true))
                } else {Text("Видео недоступно")}
                if mark.duration>0 { VStack{Spacer();ProgressView(value:min(1,mark.seconds/mark.duration)).tint(Color.coral).padding(20)} }
            }
        }
    }
    func switchSource(_ next:Int) {
        guard next != tab else {return}
        preparation?.cancel();notice=""
        waiting=false
        if tab==2 {torrents.stopChecks();torrents.cancelPlayback()}
        playback=nil
        full=false
        scrollRequest=""
        notice=""
        tab=next
    }
    func start(_ p:Playback){
        waiting=false;notice=""
        playback=p
        if NSApp.keyWindow?.styleMask.contains(.fullScreen)==true {full=true}
    }
    func quick(){
        if playback != nil {waiting=false;scrollRequest="player";return}
        let saved = mark.continuation
        if tab == 2 {
            scrollRequest = "sources"
            guard case let .torrent(id, _, _, _) = saved else { waiting = false; return }
            if torrents.busy { waiting = torrents.list.isEmpty; return }
            waiting = false
            let i = PlaybackCore.call("selection.release", [
                "id": id, "rows": torrents.list.map { ["id":$0.id] }
            ])["index"] as? Int ?? -1
            guard torrents.list.indices.contains(i) else {
                notice = "Прошлая раздача недоступна. Выберите другую."
                return
            }
            begin(torrents.list[i], false, resume:saved)
            return
        }
        if tab == 0 {
            if let saved, case let .provider(name, _, _, _) = saved,
               voice.isEmpty && height == 0 && (origin.isEmpty || origin == (Stream.names[name] ?? name.clean)) {
                if let stream = Stream.resume(saved, in:streams, complete:sourceSearch == .complete) {
                    choose(stream)
                } else if search {
                    waiting = true
                } else {
                    waiting = false
                    notice = "Прошлая озвучка у провайдера недоступна. Выберите другую."
                    scrollRequest = "sources"
                }
                return
            }
            if let first = Stream.quickPick(rows,complete:sourceSearch == .complete) { choose(first); return }
            if search { waiting = true; return }
        }
        if let site { tab = 1; start(Playback(mark:mark,url:site)); return }
        if loading { waiting = true; return }
        waiting = false
        scrollRequest = "sources"
    }
    func choose(_ row:Stream,save:Bool=false){
        preparation?.cancel()
        if row.needsPreparation() {
            let current=mark
            waiting=false
            notice="Подключаемся…"
            preparation=Task {
                do {
                    let ready=try await row.prepared(for:current,download:save)
                    guard !Task.isCancelled,mark.id==current.id else {return}
                    notice=""
                    if !save {updateStream(ready)}
                    open(ready,save:save)
                } catch {
                    guard !Task.isCancelled,mark.id==current.id else {return}
                    notice="Эта версия недоступна. Выберите другую."
                }
            }
            return
        }
        notice=""
        open(row,save:save)
    }
    func updateStream(_ row:Stream) {
        if let index=streams.firstIndex(where:{$0.id==row.id}) {streams[index]=row}
    }
    func open(_ row:Stream,save:Bool) {
        if save {downloads.save(mark,url:row.url,key:row.id,folder:library.folder,height:row.height);downloadsOpen()}
        else {
            if film.anime {origin=row.origin}
            start(Playback(mark:mark,url:row.url,streams:streams))
        }
    }
    func begin(_ release:Release,_ save:Bool, resume:WatchSource? = nil) {
        preparation?.cancel()
        waiting=false;notice=""
        let chosen=mark
        var resumeFile:Int?
        if case let .torrent(_, file, _, _) = resume { resumeFile = file }
        let selected = torrentStudio
        torrents.run(chosen,release:release,download:save,resumeFile:resumeFile){p in
            if save {downloads.save(chosen,url:p.url,key:release.id,folder:library.folder,engine:p.engine);downloadsOpen()}
            else if tab==2 && chosen.id==mark.id {
                var movie = p
                movie.studio = selected.isEmpty ? release.studios?.first : selected
                if selected.isEmpty, case let .torrent(id, file, _, _) = p.mark.source,
                   let previous = resume?.audio(for:id, file:file) {
                    movie.studio = previous.voice ?? movie.studio
                    movie.track = previous.track
                }
                start(movie)
            }
        }
    }
    func findTorrents(usePrepared:Bool=false){
        Torrents.warm()
        torrentStudio="";torrentQuality=0
        torrents.reset();torrents.run(mark,usePrepared:usePrepared)
    }
    func loadDetail() async {
        loading=true
        if film.serial {detail.episodes=[]}
        defer{ if !Task.isCancelled {loading=false;if waiting && (tab==1 || tab==0 && !search) {quick()}} }
        if film.anime {
            if let d=try? await Catalog.detail(film),!Task.isCancelled {detail=d}
            return
        }
        if film.info?.mobile == true {
            if let d=try? await Catalog.detail(film,season:film.serial ? season:nil),!Task.isCancelled {detail=d}
            return
        }
        var card=film
        if !film.valid {
            guard let path=try? await Lookup(op:"path",film:film.record).run().path,!Task.isCancelled else{return}
            card=Film(id:path,title:film.title,year:film.year,poster:film.poster)
        }
        guard card.valid else{return}
        siteFilm=card
        if waiting && tab == 1 { quick() }
        if let d=try? await Catalog.detail(card,season:film.serial ? season:nil),!Task.isCancelled {
            detail=d
            if film.serial && d.seasons.isEmpty,let main=try? await Catalog.detail(card),!Task.isCancelled {detail.seasons=main.seasons}
        }
    }
    func resolve() async {
        preparation?.cancel()
        let newEpisode=resolvedEpisode != mark.id
        if playback?.mark.id != mark.id {playback=nil}
        if resolvedEpisode != nil && resolvedEpisode != mark.id {
            waiting = false
            if let saved = mark.continuation { tab = saved.tab; origin = "" }
        }
        resolvedEpisode = mark.id
        if playback != nil {waiting=false}
        streams=[];sourceSearch = .searching;notice="";height=0;voice="";allVariants=false
        if newEpisode {findTorrents(usePrepared:refresh==0)}
        let current=mark
        if waiting && tab==2 && !torrents.busy {quick()}
        var outcome = SourceSearch.complete
        if refresh==0, let warm=SourcePreview.take(current) {
            receive(warm,current)
        } else {
            do {
                _=try await Lookup(op:"sources",film:film.record,season:season,episode:episode,refresh:!newEpisode).run {result in
                    await receive(result.sources ?? [],current)
                }
            } catch {
                // A failed search can leave playable previews, but cannot confirm a missing quality.
                outcome = .failed
            }
        }
        guard !Task.isCancelled, mark.id==current.id else{return}
        sourceSearch = outcome
        if !film.anime && sources.isEmpty {origin=""}
        if waiting && tab == 0 {quick()}
    }
    func receive(_ batch:[Stream],_ current:Mark) {
        guard mark.id==current.id && !Task.isCancelled else{return}
        let next=Stream.options(batch,previous:streams,anime:film.anime)
        if !film.anime && !rows.isEmpty && (!origin.isEmpty || !voice.isEmpty || height != 0) {
            let filters=Stream.filters(in:next,origin:origin,voice:voice,height:height)
            if filters != (origin,voice,height) {
                (origin,voice,height)=filters
                waiting=false
            }
        }
        streams=next
        if waiting && tab==0 && !rows.isEmpty {quick()}
    }
}
