import SwiftUI
import CoreText

final class Delegate: NSObject, NSApplicationDelegate {
    func applicationDidFinishLaunching(_ notification: Notification) {
        NSApp.activate(ignoringOtherApps: true)
    }
    func applicationShouldTerminateAfterLastWindowClosed(_ sender: NSApplication) -> Bool { true }
}

@main struct Vesper: App {
    @NSApplicationDelegateAdaptor(Delegate.self) var delegate
    @State var library = Library()
    @State var downloads = Transfers()
    init() {
        if let url = Bundle.main.url(forResource: "unbounded", withExtension: "ttf") {
            CTFontManagerRegisterFontsForURL(url as CFURL, .process, nil)
        }
    }
    var body: some Scene {
        Window("Vesper", id: "main") {
            Cinema().environment(library).environment(downloads).environment(\.locale, Locale(identifier: "ru_RU"))
                .preferredColorScheme(.dark).tint(Color.lilac)
                .frame(minWidth: 920, minHeight: 640)
        }.windowStyle(.hiddenTitleBar).defaultSize(width: 1320, height: 865)
    }
}

struct Cinema:View {
    @Environment(Library.self) var library
    @Environment(Transfers.self) var downloads
    @State var shelf=Shelf.home
    @State var active:Mark?
    @State var instant=false
    @State var query=""
    @State var pages:[Shelf:Page]=[:]
    @State var showDownloads=false
    @FocusState var focus:Bool
    @State private var prior=Shelf.home
    func navigate(_ target:Shelf){
        if target != .home {SourcePreview.stop()}
        focus=false
        if target != shelf,let old=pages[shelf] {old.restoreY=old.offset}
        if target != .search {query=""}
        active=nil
        shelf=target
        if pages[target]==nil {pages[target]=Page()}
    }
    func select(_ f:Film,_ mark:Mark?,_ watch:Bool){
        SourcePreview.stop()
        focus=false
        instant=watch
        active=mark ?? library.history.first{$0.film.id==f.id} ?? Mark(film:f,season:f.anime ? max(1,f.info?.season ?? 1) : 1,episode:1)
    }
    var body:some View {
        GeometryReader { geo in
            let compact=geo.size.width<1100
            ZStack {
                HStack(spacing:0) {
                    sidebar(compact)
                    VStack(spacing:0) {
                        toolbar.padding(.horizontal,32).padding(.vertical,21)
                        if shelf == .settings { Settings(showDownloads:$showDownloads) }
                        else if let page=pages[shelf] {
                            Browse(shelf:shelf,page:page,width:geo.size.width-(compact ? 76:216)-66,query:shelf == .search ? query : "",open:select).id(shelf)
                        }
                    }.frame(maxWidth:.infinity,maxHeight:.infinity,alignment:.top)
                }.disabled(active != nil).allowsHitTesting(active==nil).opacity(active==nil ? 1:0)
                if let active {
                    Overview(initial:active,instant:instant,back:{self.active=nil},downloadsOpen:{showDownloads=true}).id(active.id)
                }
            }.background(Color.dusk)
        }.ignoresSafeArea().foregroundStyle(.white)
            .onAppear {Palette.current.name=library.theme;navigate(.home)}
            .background {
                Button("") { navigate(.home) }.keyboardShortcut(.home,modifiers:.command).hidden()
                Button("") { if shelf == .search { navigate(prior) } else { navigate(.home) } }
                    .keyboardShortcut(.leftArrow,modifiers:.command).disabled(active != nil || focus).hidden()
            }
            .onChange(of:library.theme){Palette.current.name=library.theme}
            .onReceive(NotificationCenter.default.publisher(for:NSApplication.willTerminateNotification)){ _ in SourcePreview.stop();downloads.stopAll() }
            .sheet(isPresented:$showDownloads){ TransferList().environment(library).environment(downloads) }
            .alert("Vesper",isPresented:Binding(get:{library.issue != nil},set:{_ in library.issue=nil})){
                Button("Закрыть"){library.issue=nil}
            }message:{ Text(library.issue ?? "") }
    }
    func sidebar(_ compact:Bool)->some View {
        VStack(alignment:.leading,spacing:7){
            if let logo=NSImage(named:"logo") {
                Image(nsImage:logo).resizable().scaledToFit().frame(width:150)
                    .frame(width:compact ? 42:150,alignment:.leading).clipped()
                    .padding(.leading,compact ? 4:8).padding(.bottom,25)
            }
            ForEach([Shelf.home,.movies,.shows,.saved,.recent,.settings]){ item in
                if item == .settings {Spacer()}
                if item == .saved {Divider().padding(.vertical,9)}
                NavButton(item:item,selected:shelf==item,compact:compact){navigate(item)}
            }
        }.padding(.horizontal,compact ? 12:16).padding(.top,49).padding(.bottom,25)
         .frame(width:compact ? 76:216).background(Color.drawer)
    }
    var toolbar:some View {
        HStack(spacing:12){
            HStack(spacing:11){
                Image(systemName:"magnifyingglass").foregroundStyle(focus ? Color.lilac:Color.muted)
                TextField("Поиск фильмов, сериалов и аниме…",text:$query).textFieldStyle(.plain)
                    .font(.system(size:15)).focused($focus)
                    .onChange(of:query){
                        if !query.isEmpty {
                            if pages[.search]==nil {pages[.search]=Page()}
                            if shelf != .search {prior=shelf;if let old=pages[shelf] {old.restoreY=old.offset}}
                            shelf = .search
                        } else if shelf == .search {navigate(prior)}
                    }
                    .onExitCommand {if !query.isEmpty {query=""} else {focus=false}}
                    .onSubmit { if !query.isEmpty { pages[.search]?.refresh() } }
                if query.isEmpty {
                    Button("⌘ K"){focus=true}.keyboardShortcut("k").buttonStyle(.plain).padding(5)
                        .background(.white.opacity(0.08),in:.rect(cornerRadius:5)).foregroundStyle(Color.muted)
                } else {
                    Button { query="" } label:{Image(systemName:"xmark.circle.fill")}.buttonStyle(.plain).help("Очистить поиск")
                }
            }.padding(.horizontal,16).frame(height:46).background(Color.panel,in:.rect(cornerRadius:12))
                .overlay{RoundedRectangle(cornerRadius:12).stroke(focus ? Color.lilac : .white.opacity(0.09))}
            Button {showDownloads=true} label:{
                Label(downloads.running>0 ? "Загрузки · \(downloads.running)" : "Загрузки",systemImage:"arrow.down.to.line")
            }.buttonStyle(ActionStyle()).keyboardShortcut("j")
            if ![Shelf.settings,.saved,.recent].contains(shelf){
                Button {pages[shelf]?.refresh()} label:{Image(systemName:"arrow.clockwise")}.buttonStyle(ActionStyle()).help("Обновить").keyboardShortcut("r")
            }
        }.background { Button(""){focus=true}.keyboardShortcut("f").hidden() }
    }
}

struct NavButton:View {
    let item:Shelf,selected:Bool,compact:Bool
    let action:()->Void
    @State private var hover=false
    var body:some View {
        Button(action:action){
            HStack(spacing:13) {
                Image(systemName:item == .saved ? "bookmark":item.symbol).font(.system(size:17,weight:.medium)).frame(width:22)
                if !compact { Text(item.rawValue).font(.system(size:15,weight:.semibold));Spacer() }
            }.padding(.horizontal,13).frame(maxWidth:.infinity).frame(height:46)
                .foregroundStyle(selected ? Color.coral : .white.opacity(0.88))
                .background(selected ? Color.coral.opacity(0.14):.white.opacity(hover ? 0.06:0),in:.rect(cornerRadius:11))
                .contentShape(Rectangle())
        }.buttonStyle(.plain).onHover{hover=$0}.help(item.rawValue)
    }
}

@Observable @MainActor final class Page {
    var items=[Film]()
    var filter=Criteria()
    var anime=false
    var panel=false
    static let aheadScreens = CGFloat(PlaybackCore.call("provider.catalog")["aheadScreens"] as? Int ?? 1)
    var more=true
    var busy=false
    var failed=false
    var loaded=0
    var revision=0
    var key=""
    var position=ScrollPosition(edge:.top)
    @ObservationIgnored var offset:CGFloat=0
    var restoreY:CGFloat=0
    @ObservationIgnored var continuation:Task<Void,Never>?
    var slide=0
    var token=UUID()
    var forceRefresh=false
    var names=Set<String>()
    var signatures=Set<[String]>()
    func refresh(){forceRefresh=true;revision+=1}
    func requestNext(_ section:String,_ term:String) {
        guard loaded>0, more, !busy, !failed, continuation==nil else {return}
        continuation=Task {
            defer {continuation=nil}
            if !Task.isCancelled {await load(section,term,next:true)}
        }
    }
    private func preview(_ result:Lookup.Result, for request:UUID) {
        guard token==request && loaded==0 && result.preview==true else {return}
        var seen=Set<String>()
        let cards=Film.newCards((result.items ?? []).map(\.card),seen:&seen)
        if cards.count > items.count {items=cards}
    }
    func load(_ section:String,_ term:String,next:Bool=false) async {
        let requestKey=section+"|"+term+"|"+String(filter.pageRules.hashValue)
        let force=forceRefresh && !next
        if next {
            guard !busy && more && !failed && requestKey==key else{return}
        } else {
            if key==requestKey && loaded>0 && !force {return}
            continuation?.cancel()
            forceRefresh=false
            if key != requestKey {
                key=requestKey
                items=[];loaded=0;more=true;slide=0
                names=[];signatures=[]
                offset=0;position.scrollTo(edge:.top)
            }
        }
        let current=UUID()
        token=current
        busy=true;failed=false
        defer{if current==token{busy=false}}
        do {
            if !next && !force {
                if section=="search" {try await Task.sleep(for:.milliseconds(320))}
                else if filter.count>0 {try await Task.sleep(for:.milliseconds(180))}
            }
            var nextPage=next ? loaded+1 : 1
            var unique=next ? names : []
            var visited=next ? signatures : []
            for attempt in 1...16 {
                let r=try await Lookup(op:"catalog",section:section,query:term,page:nextPage,filter:filter.pageRules,refresh:force).run { result in
                    if result.preview==true && !Task.isCancelled {await self.preview(result,for:current)}
                }
                guard r.preview != true else {throw URLError(.badServerResponse)}
                try Task.checkCancellation()
                guard token==current else{return}
                let rows=r.items ?? []
                let repeated = !rows.isEmpty && !visited.insert(rows.map(\.id)).inserted
                var batch=Film.newCards(rows.map(\.card),seen:&unique)
                let canContinue=r.hasMore==true && nextPage<2000 && !repeated && (attempt<16 || !batch.isEmpty)
                if !canContinue || !batch.isEmpty {
                    if !next {
                        if loaded==0 && !items.isEmpty {
                            // Keep visible preview cards in place, using the final metadata.
                            let order=Dictionary(items.enumerated().map {($1.id,$0)},uniquingKeysWith:min)
                            batch.sort {order[$0.id,default:Int.max] < order[$1.id,default:Int.max]}
                        }
                        items=[];slide=0
                    }
                    loaded=nextPage
                    names=unique;signatures=visited
                    items+=batch
                    more=canContinue
                    return
                }
                nextPage+=1
            }
        } catch { if current==token && !Task.isCancelled {failed=true} }
    }
}

private struct PosterBatch:Hashable {
    let row,columns,count:Int
    let request:String
}

struct Browse:View {
    let shelf:Shelf
    @Bindable var page:Page
    let width:CGFloat
    let query:String
    let open:(Film,Mark?,Bool)->Void
    @Environment(Library.self) var library
    var anime:Bool {shelf == .anime || page.anime}
    var section:String {
        switch shelf {
        case .shows:return anime ? "anime-series":"series"
        case .movies:return anime ? "anime-movies":"movies"
        case .search:return "search"
        case .anime:return "anime"
        default:return "home"
        }
    }
    var local:Bool {shelf == .recent || shelf == .saved}
    var requestID:String {"\(section)|\(query)|\(page.filter.pageRules.hashValue)|\(page.revision)"}
    private struct Selection:Equatable {
        let films:[Film], filter:Criteria, watched:Set<String>, retry:Int
    }
    @State private var filtered=[Film]()
    @State private var filterFailed=false
    @State private var filterRetry=0
    var body:some View {
        let films=shelf == .saved ? library.favorites : page.items
        let active = !local && (page.filter.fresh || page.filter.sort != 0)
        let selection = active ? Selection(films:films,filter:Criteria(sort:page.filter.sort,fresh:page.filter.fresh),
            watched:page.filter.fresh ? library.completedIDs(in:films) : [], retry:filterRetry) : nil
        let items=active ? filtered : films
        let saved=Set(library.favorites.map(\.id))
        let columns=max(1,Int((width+18)/168))
        let cellWidth=max(1,(width-CGFloat(columns-1)*18)/CGFloat(columns))
        let history=shelf == .recent ? library.history : []
        let count=shelf == .recent ? history.count:items.count
        let rows=(count+columns-1)/columns
        ScrollView {
            LazyVStack(alignment:.leading,spacing:19) {
                if shelf == .home {
                    if !library.watching.isEmpty {watching}
                    if !library.favorites.isEmpty {favorites}
                    if !items.isEmpty {
                        let group=Array(items.prefix(6))
                        let film=group[page.slide % group.count]
                        Hero(film:film,index:$page.slide,count:group.count,open:open)
                    }
                }
                heading
                if page.panel {
                    FilterPanel(anime:anime,list:page.items,draft:page.filter,apply:{ value in
                        if value != page.filter { page.filter=value }
                    },close:{page.panel=false}).id(section)
                }
                // Keep one lazy container. Each child has the same number of columns
                // and a predictable height, even before its posters finish loading.
                ForEach(0..<rows,id:\.self) { row in
                    let start=row*columns
                    let end=min(start+columns,count)
                    Group {
                        if shelf == .recent {
                            HStack(alignment:.top,spacing:18) {
                                ForEach(history[start..<end]) { mark in
                                    Card(film:mark.film,mark:mark){open(mark.film,mark,false)}.frame(width:cellWidth)
                                }
                            }
                        } else {
                            CatalogRow(films:items[start..<end],width:cellWidth,saved:saved){open($0,nil,false)}
                        }
                    }
                    .task(id:PosterBatch(row:row,columns:columns,count:count,request:requestID)) {
                        let first=(row+2)*columns
                        guard first<count else {return}
                        let urls=(first..<min(first+columns,count)).compactMap { i in
                            shelf == .recent ? history[i].film.poster : items[i].poster
                        }
                        await Pictures.prefetch(urls)
                    }
                }
                if page.busy && !local && !filterFailed {
                    HStack(spacing:10) {
                        ProgressView().controlSize(.small)
                        Text(page.loaded == 0 ? "Загружаем каталог…" : "Загружаем ещё…")
                            .foregroundStyle(Color.muted)
                    }.frame(maxWidth:.infinity).padding(.vertical,20)
                } else if active && filterFailed {
                    VStack {Text("Не удалось применить фильтры каталога");Button("Повторить"){
                        filterRetry+=1
                    }.buttonStyle(ActionStyle())}.frame(maxWidth:.infinity)
                } else if page.failed {
                    VStack {Text("Не удалось загрузить каталог");Button("Повторить"){
                        if page.loaded>0 && page.more {
                            page.failed=false;page.requestNext(section,query)
                        } else {page.refresh()}
                    }.buttonStyle(ActionStyle())}.frame(maxWidth:.infinity)
                } else if shelf == .recent ? library.history.isEmpty : items.isEmpty && (local || !page.more) {
                    let hint=shelf == .saved ? "Нажмите на закладку на постере, чтобы добавить фильм или сериал." :
                        shelf == .recent ? "Здесь появятся фильмы и серии, которые вы смотрели." : "Ничего не найдено. Измените запрос или фильтры."
                    Label(hint,systemImage:shelf == .saved ? "bookmark" : shelf.symbol)
                        .font(.system(size:15)).foregroundStyle(Color.muted)
                        .frame(maxWidth:.infinity,alignment:.leading).padding(.top,2)
                }
            }.padding(.horizontal,33).padding(.bottom,32)
        }.scrollPosition($page.position)
            .task {
                let saved=page.restoreY
                page.restoreY=0
                if saved>0 && page.loaded>0 {
                    try? await Task.sleep(for:.milliseconds(75))
                    if !Task.isCancelled {page.position.scrollTo(y:saved)}
                }
            }
            .onScrollGeometryChange(for:CGFloat.self) { max(0,$0.contentOffset.y) } action: { _,offset in
                page.offset=offset
            }
            .onScrollGeometryChange(for:CGFloat.self) { g in
                let remaining=g.contentSize.height-g.visibleRect.maxY
                let scrolling = g.visibleRect.minY > 0
                let ahead = scrolling ? Page.aheadScreens * g.containerSize.height : 0
                return remaining <= ahead ? g.contentSize.height : 0
            } action: { _,height in
                if height>0 && !local && !filterFailed {page.requestNext(section,query)}
            }
            .onDisappear {page.continuation?.cancel()}
            .task(id:selection) {
                filterFailed=false
                guard let selection else {filtered=[];return}
                if selection.films.isEmpty {filtered=[];return}
                do {
                    let cards=try await selection.filter.apply(selection.films,watched:selection.watched)
                    if !Task.isCancelled {filtered=cards}
                } catch {
                    if !Task.isCancelled {filterFailed=true}
                }
            }
            .task(id:requestID){
                if !local {
                    await page.load(section,query)
                    guard !Task.isCancelled && !page.failed else {return}
                    if page.loaded == 1 && shelf != .search {
                        page.requestNext(section,query)
                    }
                    if shelf == .home {
                        SourcePreview.schedule(page.items,continuing:library.watching)
                    }
                }
            }
    }
    var heading:some View {
        HStack(spacing:18) {
            Text(shelf == .home ? "В каталоге" : shelf.rawValue).font(.display(shelf == .home ? 21 : 25))
            if page.busy && !page.items.isEmpty && page.loaded == 0 {
                ProgressView().controlSize(.small).accessibilityLabel("Загружаем каталог")
            }
            if shelf == .shows || shelf == .movies {
                Switcher(title:"Аниме",on:Binding(get:{page.anime},set:{ value in
                    page.anime=value;page.filter=Criteria()
                }))
            }
            Spacer()
            if !local {
                Button {withAnimation(.snappy(duration:0.2)){page.panel.toggle()}}label:{
                    Label(page.filter.count>0 ? "Фильтры · \(page.filter.count)" : "Фильтры",systemImage:"slider.horizontal.3")
                }.buttonStyle(ActionStyle(primary:page.panel))
                if page.filter.count>0 {Button("Сбросить"){page.filter=Criteria();page.panel=false}.buttonStyle(.plain)}
            }
        }
    }
    var favorites:some View {
        VStack(alignment:.leading,spacing:14){
            Text("Избранное").font(.display(20))
            ScrollView(.horizontal){
                LazyHStack(spacing:16){
                    ForEach(library.favorites){f in Card(film:f,mark:nil){open(f,nil,false)}.frame(width:141)}
                }
            }.scrollIndicators(.hidden)
        }
    }
    var watching:some View {
        VStack(alignment:.leading,spacing:14) {
            Text("Продолжить просмотр").font(.display(20))
            ScrollView(.horizontal){
                LazyHStack(spacing:16){
                    ForEach(library.watching){ m in
                        Button{open(m.film,m,true)}label:{
                            Artwork(url:m.film.backdrop ?? m.film.poster,wide:true,fallback:m.film.poster)
                                .frame(width:270,height:145)
                                .overlay(LinearGradient(colors:[.clear,.black.opacity(0.92)],startPoint:.top,endPoint:.bottom))
                                .overlay(alignment:.bottomLeading){
                                    VStack(alignment:.leading,spacing:6) {
                                        Label(m.film.title.clean,systemImage:"play.fill").font(.headline).lineLimit(1)
                                        Text([m.part,clock(m.resume)].filter{!$0.isEmpty}.joined(separator:" · ")).font(.caption)
                                        if m.duration>0 {ProgressView(value:min(1,m.resume/m.duration)).tint(Color.coral)}
                                    }.padding(14)
                                }.clipShape(.rect(cornerRadius:12)).contentShape(Rectangle())
                        }.buttonStyle(.plain).contextMenu{Button("Удалить из истории"){library.forget(m)}}
                    }
                }
            }.scrollIndicators(.hidden)
        }
    }
}

struct Hero:View {
    let film:Film
    @Binding var index:Int
    let count:Int
    let open:(Film,Mark?,Bool)->Void
    @Environment(Library.self) var library
    var body:some View {
        ZStack(alignment:.bottomLeading) {
            BannerArtwork(film:film).id(film.id).allowsHitTesting(false)
            LinearGradient(colors:[.black.opacity(0.85),.black.opacity(0.58),.clear],startPoint:.leading,endPoint:.trailing)
            LinearGradient(colors:[.clear,.black.opacity(0.73)],startPoint:.center,endPoint:.bottom)
            VStack(alignment:.leading,spacing:12) {
                Metadata(film:film)
                Text(film.title.clean).font(.display(37)).lineLimit(2).minimumScaleFactor(0.67)
                if !film.original.isEmpty && film.original != film.title {
                    Text(film.original.clean).foregroundStyle(Color.muted).font(.system(size:15)).lineLimit(1)
                }
                if !film.summary.isEmpty { Text(film.summary.clean).font(.system(size:16)).lineSpacing(4).lineLimit(3) }
                HStack(spacing:11){
                    Button {open(film,nil,true)}label:{
                        Label(library.watching.contains{$0.film.id==film.id} ? "Продолжить":"Смотреть",systemImage:"play.fill").frame(minWidth:110)
                    }.buttonStyle(ActionStyle(primary:true))
                    Favorite(film:film)
                    Button("Подробнее"){open(film,nil,false)}.buttonStyle(.plain).font(.headline).padding(.horizontal,10)
                }.padding(.top,8)
            }.frame(maxWidth:580,alignment:.leading).padding(34)
        }.frame(height:390).clipShape(.rect(cornerRadius:17))
        .overlay(alignment:.bottomTrailing) {
            HStack(spacing:5) {
                ForEach(0..<count,id:\.self) { i in
                    Button {index=i} label:{
                        Capsule().fill(i==index ? Color.lilac : .white.opacity(0.5)).frame(width:i==index ? 22:7,height:7)
                            .padding(.vertical,10).contentShape(Rectangle())
                    }.buttonStyle(.plain).help("Карточка \(i+1)")
                }
            }.padding(23)
        }
    }
}
