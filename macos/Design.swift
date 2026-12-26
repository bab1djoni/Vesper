import SwiftUI
import ImageIO

@Observable final class Palette {
    static let current = Palette()
    let names = ["Сумерки","Чёрная","Синяя","Серая","Тёплая","Индиго"]
    let values = [
        [0x100F16,0x17151F,0x201E2A,0xCDBBFF,0xFF947F,0x39304E],
        [0x0B0C10,0x101218,0x16181F,0xE8E8EC,0xD4B483,0x2A2C34],
        [0x0F172A,0x1E293B,0x243044,0xC7D8F0,0x75D5EF,0x1E3A5F],
        [0x2C2C2E,0x3A3A3C,0x48484A,0xD8DCE4,0xA5E5D2,0x3A3A4A],
        [0x2B261D,0x231E17,0x3A342A,0xF3D2A2,0xFFB569,0x5A4A36],
        [0x12121C,0x1A1A2E,0x22223A,0xC8C8F0,0xBCACFF,0x2A2A4E]]
    var name="Сумерки"
    var colors:[Int]{values[names.firstIndex(of:name) ?? 0]}
}
extension Color {
    init(_ rgb: Int) {
        self.init(red: Double(rgb >> 16) / 255, green: Double((rgb >> 8) & 255) / 255, blue: Double(rgb & 255) / 255)
    }
    static var dusk:Color{Color(Palette.current.colors[0])}
    static var drawer:Color{Color(Palette.current.colors[1])}
    static var panel:Color{Color(Palette.current.colors[2])}
    static var lilac:Color{Color(Palette.current.colors[3])}
    static var coral:Color{Color(Palette.current.colors[4])}
    static var marked:Color{Color(Palette.current.colors[5])}
    static let muted = Color(0xC4BFD2)
}

extension Font {
    static func display(_ size: Double) -> Font { .custom("Unbounded", size: size).weight(.bold) }
}

struct ActionStyle: ButtonStyle {
    var primary = false
    @State private var hovered = false
    func makeBody(configuration: Configuration) -> some View {
        configuration.label.font(.system(size: 14, weight: .semibold))
            .padding(.horizontal, 17).frame(height: 40)
            .foregroundStyle(primary ? Color.dusk : .white)
            .background(primary ? Color.coral : Color.white.opacity(0.10), in: RoundedRectangle(cornerRadius:10))
            .brightness(hovered ? 0.08 : 0).opacity(configuration.isPressed ? 0.68 : 1)
            .contentShape(Rectangle()).onHover { hovered = $0 }
    }
}

enum Pictures {
    private static let requests = RequestPool<CGImage?>()
    private static let artworkCache: URLCache = {
        let path=AppPaths.current.cache.appendingPathComponent("artwork")
        return URLCache(memoryCapacity:2<<20,diskCapacity:32<<20,directory:path)
    }()
    private static func session(timeout: TimeInterval) -> URLSession {
        let config=URLSessionConfiguration.ephemeral
        config.urlCache=artworkCache
        config.requestCachePolicy = .returnCacheDataElseLoad
        config.httpShouldSetCookies=false
        config.httpMaximumConnectionsPerHost=4
        config.timeoutIntervalForResource=timeout
        return URLSession(configuration:config)
    }
    private static let standard = session(timeout:18)
    private static let mirrored = session(timeout:2.2)
    static let cache: NSCache<NSString, CGImage> = {
        let c = NSCache<NSString, CGImage>()
        c.totalCostLimit = 36 << 20
        return c
    }()
    static func fetch(_ url:URL,limit:Int) async -> CGImage? {
        let key="\(limit)|"+url.absoluteString
        if let hit=cache.object(forKey:key as NSString) {return hit}
        return try? await requests.load(key) {
            if let hit=cache.object(forKey:key as NSString) {return hit}
            guard let image = try await load(url, limit:limit, cache:artworkCache, download:{ target, mirrors in
                try await (mirrors ? mirrored : standard).data(from:target)
            }) else { return nil }
            cache.setObject(image, forKey:key as NSString, cost:image.bytesPerRow * image.height)
            return image
        }
    }
    static func prefetch(_ urls:[URL]) async {
        // Skip rows crossed during a fast fling.
        do {try await Task.sleep(for:.milliseconds(55))} catch {return}
        await withTaskGroup(of:Void.self){group in
            for url in urls {
                group.addTask(priority:.utility){ _=await fetch(url,limit:480) }
            }
        }
    }
    static func load(_ url: URL, limit: Int, cache: URLCache,
                     download: (URL, Bool) async throws -> (Data, URLResponse)) async throws -> CGImage? {
        try Task.checkCancellation()
        guard Catalog.artworkURL(url) != nil else { return nil }
        let original = URLRequest(url:url)
        if let hit = cache.cachedResponse(for:original) {
            if let image = decode(hit.data, hit.response, limit:limit) { return image }
            cache.removeCachedResponse(for:original)
        }
        let addresses = PlaybackCore.call("poster.sources", ["url":url.absoluteString])["urls"] as? [String] ?? []
        let sources = addresses.compactMap(URL.init(string:))
        let mirrors = sources.count > 1
        // URLCache keys responses by their actual origin. Search every cached
        // mirror before opening a connection, even if the preferred host changed.
        for target in sources where target != url {
            try Task.checkCancellation()
            let request = URLRequest(url:target)
            if let hit = cache.cachedResponse(for:request) {
                if let image = decode(hit.data, hit.response, limit:limit) { return image }
                cache.removeCachedResponse(for:request)
            }
        }
        for target in sources {
            try Task.checkCancellation()
            let start = DispatchTime.now().uptimeNanoseconds
            let result = try? await download(target, mirrors)
            let elapsed = (DispatchTime.now().uptimeNanoseconds - start) / 1_000_000
            try Task.checkCancellation()
            let image = result.flatMap { decode($0.0, $0.1, limit:limit) }
            if mirrors {
                _ = PlaybackCore.call("poster.report", ["url":target.absoluteString, "elapsedMs":elapsed, "ok":image != nil])
            }
            if let image { return image }
            if result != nil { cache.removeCachedResponse(for:URLRequest(url:target)) }
        }
        return nil
    }

    private static func decode(_ data: Data, _ response: URLResponse, limit: Int) -> CGImage? {
        guard (response as? HTTPURLResponse)?.statusCode == 200, data.count < 10<<20,
              let source = CGImageSourceCreateWithData(data as CFData, nil),
              let image = CGImageSourceCreateThumbnailAtIndex(source, 0, [
                kCGImageSourceCreateThumbnailFromImageAlways: true,
                kCGImageSourceShouldCacheImmediately: true,
                kCGImageSourceThumbnailMaxPixelSize: limit,
                kCGImageSourceCreateThumbnailWithTransform: true
              ] as CFDictionary) else { return nil }
        return image
    }
}

struct Artwork: View {
    let url: URL?
    var wide = false
    var fallback: URL?
    var fit = false
    @State private var image: CGImage?
    var body: some View {
        (fit ? Color.black : Color.panel).overlay {
            if let image { Image(decorative:image,scale:1).resizable().aspectRatio(contentMode:fit ? .fit:.fill) }
            else if !wide { Image(systemName: "film").font(.largeTitle).foregroundStyle(Color.muted) }
        }.clipped().allowsHitTesting(false).task(id:url) {
            let limit=fit ? 2048 : wide ? 1280 : 480
            for case let candidate? in [url,fallback] {
                if let picture=await Pictures.fetch(candidate,limit:limit),!Task.isCancelled {
                    image=picture
                    return
                }
            }
            if !Task.isCancelled {image=nil}
        }.onDisappear {image=nil}
    }
}

struct BannerArtwork:View {
    let film:Film
    @State private var image:CGImage?
    var body:some View {
        Color.panel.overlay {
            if let image {
                Image(decorative:image,scale:1).resizable().scaledToFill()
            } else {
                Artwork(url:film.poster,fit:true).frame(width:245).frame(maxWidth:.infinity,alignment:.trailing)
            }
        }.clipped().task(id:film.id){
            var best=0.0
            if let url=film.backdrop,let still=await Pictures.fetch(url,limit:2400),!Task.isCancelled {
                best=await Self.score(still)
                if best>0 {image=still}
                if best>0.85 {return}
            }
            guard !Task.isCancelled,let gallery=try? await Lookup(op:"gallery",film:film.record).run().images else {return}
            for url in gallery.filter({$0 != film.backdrop}).prefix(3) {
                guard !Task.isCancelled else {return}
                guard let still=await Pictures.fetch(url,limit:2400) else {continue}
                let score=await Self.score(still)
                if score>best && !Task.isCancelled {best=score;image=still}
            }
        }
    }
    // Prefer detailed, well-lit landscape frames from this title. The left
    // side is under the caption, so measure detail in the exposed area.
    nonisolated static func score(_ image:CGImage) async -> Double {
        guard image.width*10 >= image.height*13 else {return 0}
        let w=160,h=90
        var pixels=[UInt8](repeating:0,count:w*h)
        let drawn=pixels.withUnsafeMutableBytes { bytes in
            guard let c=CGContext(data:bytes.baseAddress,width:w,height:h,bitsPerComponent:8,bytesPerRow:w,
                                  space:CGColorSpaceCreateDeviceGray(),bitmapInfo:CGImageAlphaInfo.none.rawValue) else {return false}
            c.interpolationQuality = .high
            c.draw(image,in:CGRect(x:0,y:0,width:w,height:h))
            return true
        }
        guard drawn else {return 0}
        var detail=0,lit=0
        for y in 12..<78 {
            for x in 68..<152 {
                let i=y*w+x,value=Int(pixels[i])
                detail+=min(50,abs(value-Int(pixels[i-1]))+abs(value-Int(pixels[i-w])))
                if value>30 && value<239 {lit+=1}
            }
        }
        let samples=Double(66*84)
        let quality=min(1,Double(image.width)/1920)
        return quality*(0.2+0.4*Double(lit)/samples+0.4*min(1,Double(detail)/samples/16))
    }
}

struct Metadata: View {
    let film: Film
    var body: some View {
        HStack(spacing: 12) {
            if !film.rating.isEmpty {
                Label(film.rating, systemImage: "star.fill").foregroundStyle(Color.coral)
            }
            if film.year > 0 { Text(String(film.year)) }
            Text(film.kind)
        }.font(.system(size: 14, weight: .semibold)).foregroundStyle(Color.muted)
    }
}

struct Favorite: View {
    @Environment(Library.self) var library
    let film: Film
    var body: some View {
        let saved = library.contains(film)
        Button { library.toggle(film) } label: {
            Label(saved ? "В избранном" : "В избранное", systemImage:saved ? "bookmark.fill" : "bookmark").foregroundStyle(saved ? Color.coral : .white)
        }.buttonStyle(ActionStyle()).help(saved ? "Убрать из избранного" : "В избранное")
    }
}

struct Card: View {
    @Environment(Library.self) var library
    let film: Film
    let mark: Mark?
    let open: () -> Void
    @State private var hover = false
    var body: some View {
        Button(action: open) {
            VStack(alignment: .leading, spacing: 7) {
                Artwork(url: film.poster).aspectRatio(0.68, contentMode: .fit)
                    .overlay(alignment: .topLeading) {
                        if !film.rating.isEmpty {
                            HStack(spacing:4){Image(systemName:"sparkle").foregroundStyle(Color.coral);Text(film.rating)}.font(.system(size: 12,weight: .bold)).padding(.horizontal,8).padding(.vertical,4)
                                .background(.black.opacity(0.78), in: RoundedRectangle(cornerRadius:6)).padding(9)
                        }
                    }
                    .overlay(alignment: .topTrailing) {
                        if library.contains(film) || hover {
                            Button { library.toggle(film) } label: {
                                Image(systemName:library.contains(film) ? "bookmark.fill":"bookmark")
                                    .foregroundStyle(library.contains(film) ? Color.coral : .white)
                                    .frame(width:30,height:30).background(Color.black.opacity(0.78),in:.rect(cornerRadius:8))
                            }.buttonStyle(.plain).padding(7).help(library.contains(film) ? "Убрать из избранного":"В избранное")
                        }
                    }
                    .overlay(alignment: .bottom) {
                        if let mark, mark.duration > 0 {
                            ProgressView(value: min(mark.seconds/mark.duration,1)).tint(Color.coral).padding(.horizontal,9).padding(.bottom,5)
                        }
                    }
                    .clipShape(.rect(cornerRadius: 9))
                    .overlay { RoundedRectangle(cornerRadius: 9).strokeBorder(hover ? Color.lilac : .white.opacity(0.09), lineWidth: hover ? 2 : 1) }
                Text(film.title.clean).multilineTextAlignment(.leading).lineLimit(2,reservesSpace:true).font(.system(size: 15, weight: .semibold)).foregroundStyle(hover ? Color.lilac : .white)
                if let mark {
                    Text([mark.part, mark.finished ? "Просмотрено" : clock(mark.seconds)].filter{ !$0.isEmpty }.joined(separator:" · "))
                        .foregroundStyle(Color.muted)
                } else {
                    Text(film.year > 0 ? "\(String(film.year))  ·  \(film.kind)" : film.kind).foregroundStyle(Color.muted)
                }
            }.lineLimit(1).contentShape(Rectangle())
        }.buttonStyle(.plain).onHover { hover = $0 }.help(film.title)
        .contextMenu {
            Button(library.contains(film) ? "Убрать из избранного" : "В избранное") { library.toggle(film) }
            if let mark { Button("Удалить из истории") { library.forget(mark) } }
        }
    }
}

func clock(_ seconds: Double) -> String {
    let n = Int(min(max(seconds,0), 9999999))
    return n >= 3600 ? String(format:"%d:%02d:%02d",n/3600,n/60%60,n%60) : String(format:"%d:%02d",n/60,n%60)
}

struct Chip:View {
    let label:String
    var selected:Bool
    var excluded:Bool
    var wide:Bool
    let action:()->Void
    @State private var hovered=false
    init(_ label:String,selected:Bool=false,excluded:Bool=false,wide:Bool=false,action:@escaping ()->Void){
        self.label=label;self.selected=selected;self.excluded=excluded;self.wide=wide;self.action=action
    }
    var body:some View {
        Button(action:action){
            HStack(spacing:6){
                if excluded {Image(systemName:"minus.circle.fill")}
                else if selected && wide {Image(systemName:"checkmark")}
                Text(label).lineLimit(1).minimumScaleFactor(0.82)
                if wide {Spacer(minLength:0)}
            }.font(.system(size:13,weight:.semibold)).padding(.horizontal,12).frame(height:34)
                .foregroundStyle(excluded ? Color.coral : selected ? Color.dusk : .white)
                .background(excluded ? Color.coral.opacity(0.18) : selected ? Color.lilac : .white.opacity(hovered ? 0.16 : 0.07),in:.rect(cornerRadius:9))
                .contentShape(Rectangle())
        }.buttonStyle(.plain).onHover{hovered=$0}.help(label)
    }
}

// A single display list per row keeps SwiftUI from laying out eight separate
// stacks of poster overlays while scrolling. Buttons retain focus and menus.
struct CatalogRow: View {
    let films: ArraySlice<Film>
    let width: CGFloat
    let saved: Set<String>
    let open: (Film)->Void
    @Environment(Library.self) private var library
    @State private var hovered: String?
    @State private var images: [URL:CGImage] = [:]
    private var posterHeight:CGFloat { (width/0.68).rounded() }

    var body: some View {
        let urls=films.compactMap(\.poster)
        let accent=Color.coral, focus=Color.lilac, panel=Color.panel
        let height=posterHeight
        HStack(spacing:18) {
            ForEach(films) { f in
                let favorite=saved.contains(f.id)
                let title=f.title.clean
                let label=favorite ? "Убрать из избранного":"В избранное"
                Button {open(f)} label: {
                    Text(title).lineLimit(2).multilineTextAlignment(.leading)
                        .font(.system(size:15,weight:.semibold))
                        .foregroundStyle(hovered==f.id ? focus:.white)
                        .frame(width:width,height:40,alignment:.topLeading)
                        .padding(.top,height+7).padding(.bottom,19)
                        .contentShape(Rectangle())
                }.buttonStyle(.plain)
                    .accessibilityValue(f.year>0 ? "\(String(f.year)), \(f.kind), \(f.rating)" : f.kind)
                    .help(title)
                    .contextMenu {Button(label){library.toggle(f)}}
                    .overlay(alignment:.topTrailing) {
                        if favorite || hovered==f.id {
                            Button {library.toggle(f)} label:{
                                Image(systemName:favorite ? "bookmark.fill":"bookmark")
                                    .foregroundStyle(favorite ? accent : .white).frame(width:30,height:30)
                                    .background(.black.opacity(0.78),in:.rect(cornerRadius:8))
                            }.buttonStyle(.plain).padding(7).help(label).accessibilityLabel(label)
                        }
                    }
                    .onHover { inside in
                        if inside {hovered=f.id} else if hovered==f.id {hovered=nil}
                    }
            }
        }.background {
            Canvas { context,_ in
                for (i,f) in films.enumerated() {
                    let x=CGFloat(i)*(width+18)
                    let rect=CGRect(x:x,y:0,width:width,height:height)
                    let path=Path(roundedRect:rect,cornerRadius:9)
                    let hover=hovered==f.id
                    if let url=f.poster, let image=images[url] {
                        var clipped=context
                        clipped.clip(to:path)
                        let scale=max(width/CGFloat(image.width),height/CGFloat(image.height))
                        let w=CGFloat(image.width)*scale, h=CGFloat(image.height)*scale
                        clipped.draw(Image(decorative:image,scale:1),in:CGRect(x:rect.midX-w/2,y:rect.midY-h/2,width:w,height:h))
                    } else {
                        context.fill(path,with:.color(panel))
                        context.draw(Text(Image(systemName:"film")).font(.largeTitle).foregroundColor(.muted),at:CGPoint(x:rect.midX,y:rect.midY))
                    }
                    context.stroke(path,with:.color(hover ? focus:.white.opacity(0.1)),lineWidth:hover ? 2:1)
                    if !f.rating.isEmpty {
                        let rating=context.resolve((Text(Image(systemName:"sparkle")).foregroundColor(accent)+Text(" "+f.rating).foregroundColor(.white)).font(.system(size:12,weight:.bold)))
                        let size=rating.measure(in:rect.size)
                        let pill=CGRect(x:x+9,y:9,width:size.width+16,height:23)
                        context.fill(Path(roundedRect:pill,cornerRadius:6),with:.color(.black.opacity(0.78)))
                        context.draw(rating,at:CGPoint(x:pill.midX,y:pill.midY))
                    }
                    let info=f.year>0 ? "\(String(f.year))  ·  \(f.kind)":f.kind
                    context.draw(Text(info).foregroundColor(.muted).font(.system(size:13)),in:CGRect(x:x,y:height+49,width:width,height:17))
                }
            }.allowsHitTesting(false)
        }.task(id:urls) {
            var hits=[URL:CGImage]()
            for url in urls {hits[url]=Pictures.cache.object(forKey:("480|"+url.absoluteString) as NSString)}
            images=hits
            await withTaskGroup(of:(URL,CGImage?).self){group in
                for url in urls where hits[url]==nil {group.addTask{(url,await Pictures.fetch(url,limit:480))}}
                for await (url,image) in group where !Task.isCancelled {
                    if let image {images[url]=image}
                }
            }
        }.onDisappear {images=[:]}
    }
}
