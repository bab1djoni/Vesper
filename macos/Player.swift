import SwiftUI
import AVKit
@preconcurrency import WebKit

struct Track: Decodable, Identifiable, Equatable {
    let id: Int
    let label: String
    let quality: Bool
    let active: Bool
}

@MainActor @Observable final class Transport {
    var audio=[AudioChoice](); var captions=[AudioChoice]()
    var chosenAudio: SavedAudio?
    var audioIndex = -1; var captionIndex = -1
    var audioGroup:AVMediaSelectionGroup?; var captionGroup:AVMediaSelectionGroup?
    @ObservationIgnored var selectOption:((AVMediaSelectionOption?,AVMediaSelectionGroup)->Void)?
    var seconds = 0.0
    var duration = 0.0
    var buffered = 0.0
    @ObservationIgnored var diskRange: ClosedRange<Double>?
    var volume = 1.0
    var muted = false
    var paused = true
    var waiting = true
    var failed = false
    var ready = false
    var webStalled = false
    var siteSlow = false
    var torrentStatus = ""
    var switching = false
    var siteChoice: WatchSource?
    var hasTracks = false
    var tracks = [Track]()
    var showMenu = false
    var ended: Bool { duration > 0 && seconds >= duration - 0.4 && paused }
    var generation = UUID()
    @ObservationIgnored private var seekStarted: ContinuousClock.Instant?
    @ObservationIgnored var command: ((String,Double)->Void)?
    @ObservationIgnored var progress: ((Double,Double)->Void)?
    func send(_ action:String,_ value:Double = 0) { command?(action,value) }
    func toggle() {
        let command = PlaybackCore.call("transport.toggle", [
            "ended":ended, "paused":paused, "playing":!paused
        ])["action"] as? String
        switch command {
        case "replay": seek(0); send("play")
        case "play": send("play")
        case "pause": send("pause")
        default: break
        }
    }
    func seek(_ target:Double) {
        guard duration > 0, target.isFinite else { return }
        let reply = PlaybackCore.call("transport.seek", [
            "position":PlaybackCore.millis(target), "duration":PlaybackCore.millis(duration)
        ])
        guard let value = reply["target"] as? NSNumber else { return }
        seconds = value.doubleValue / 1000
        seekStarted = .now
        send("seek",seconds)
        if ready && !switching && seconds > 0 { progress?(seconds,duration) }
    }
    func sound(_ value:Double) {
        volume = min(max(value,0),1)
        muted = volume == 0
        send("sound",volume)
    }
    func mute() {
        if volume == 0 { sound(0.5); return }
        muted.toggle()
        send("sound",muted ? 0 : volume)
    }
    func menu(_ open:Bool) {
        showMenu = open
        if hasTracks { send(open ? "options" : "close") }
    }
    func tick(_ time:Double,_ length:Double,_ buffer:Double,_ stopped:Bool,_ loading:Bool) {
        guard time.isFinite, time >= 0, time < 1000000 else { return }
        var sample: [String:Any] = [
            "position":PlaybackCore.millis(time), "waiting":loading, "switching":switching
        ]
        if let seekStarted {
            sample["pending"] = PlaybackCore.millis(seconds)
            let elapsed = seekStarted.duration(to:.now).components
            sample["sinceSeek"] = elapsed.seconds * 1000 + elapsed.attoseconds / 1_000_000_000_000_000
        }
        let plan = PlaybackCore.call("transport.progress", sample)
        if plan["hold"] as? Bool == true { return }
        seekStarted = nil
        seconds = time
        duration = length.isFinite && length > 0 && length < 1000000 ? length : 0
        buffered = buffer.isFinite ? buffer : 0
        paused = stopped
        waiting = loading
        ready = true
        if plan["valid"] as? Bool == true { progress?(seconds,duration) }
    }
    func reload() {
        menu(false)
        tracks = []
        seekStarted = nil
        webStalled = false
        siteSlow = false
        switching = false
        hasTracks = false
        audio=[]; captions=[];audioIndex = -1;captionIndex = -1; audioGroup=nil; captionGroup=nil; selectOption=nil
        failed = false
        waiting = true
        ready = false
        paused = true
        command = nil
        generation = UUID()
    }
}

struct Screen: View {
    let playback: Playback
    var available:[Stream]=[]
    var selected:((Stream)->Void)?
    var interacting=true
    var otherSources: (() -> Void)?
    let close: () -> Void
    @Environment(Library.self) var library
    @State var control = Transport()
    @State var last: Mark?
    @State var saved = Date.distantPast
    @State var source: URL?
    @State private var switchedStream:Stream?
    @State var resume: Double?
    @State private var keyMonitor: Any?
    @State var shown = true
    @State var changeTask:Task<Void,Never>?
    @State var changeFailed=false
    @State var hideTask: Task<Void,Never>?

    var activeStream:Stream? {
        switchedStream ?? playback.streams.first{$0.url==playback.url}
    }
    var withOptions:Playback {
        var item=playback
        if !available.isEmpty {item.streams=available}
        if let activeStream {item.streams=activeStream.pinned(in:item.streams)}
        return item
    }
    func wake() {
        shown = true
        hideTask?.cancel()
        hideTask = Task {
            try? await Task.sleep(for:.milliseconds(3800))
            if !Task.isCancelled { shown = false }
        }
    }
    func provider(for url:URL) -> WatchSource? {
        if let activeStream,activeStream.url==url {return activeStream.watchSource}
        return available.first { $0.url == url }?.watchSource
            ?? playback.streams.first { $0.url == url }?.watchSource
    }
    func record(_ seconds:Double,_ duration:Double) {
        var item = playback.mark
        item.providerTrack = nil
        if playback.web {
            item.source = control.siteChoice ?? .site(voice:nil,quality:nil)
        } else if case let .torrent(id,file,_,_) = item.source, playback.engine != nil {
            let track = control.chosenAudio ?? playback.track
            let voice = track?.label ?? control.audio.first { $0.id == control.audioIndex }?.name ?? playback.studio
            item.source = .torrent(release:id,file:file,voice:voice,track:track)
        } else if playback.engine == nil {
            item.source = provider(for:source ?? playback.url)
            if case let .provider(_, _, _, key?) = item.source, !key.isEmpty {
                item.providerTrack = control.chosenAudio
            }
        }
        let audioChanged = last?.providerTrack != item.providerTrack
        if !audioChanged && last?.seconds == seconds && last?.source == item.source { return }
        item.seconds = seconds
        item.duration = duration
        last = item
        let plan = PlaybackCore.call("transport.progress", [
            "position":PlaybackCore.millis(seconds), "elapsed":PlaybackCore.millis(Date().timeIntervalSince(saved))
        ])
        if audioChanged || plan["due"] as? Bool == true {
            library.record(item)
            saved = Date()
        }
    }
    func flush() { if let last { library.record(last) } }
    func leave() { changeTask?.cancel(); flush(); close() }
    func change(_ url:URL) {
        changeTask?.cancel()
        let row=withOptions.streams.first(where:{$0.url==url})
        guard let row,row.needsPreparation() else {activate(url,row);return}
        changeTask=Task {
            do {
                let ready=try await row.prepared(for:playback.mark)
                if !Task.isCancelled {activate(ready.url,ready)}
            } catch {
                if !Task.isCancelled {changeFailed=true}
            }
        }
    }
    func activate(_ url:URL,_ row:Stream?) {
        if let row {selected?(row)}
        let bookmark = last?.resume ?? playback.mark.resume
        let plan = PlaybackCore.call("transport.resume", [
            "position":control.ready && !control.ended ? PlaybackCore.millis(control.seconds) : -1,
            "bookmark":PlaybackCore.millis(bookmark)
        ])
        resume = (plan["target"] as? NSNumber).map { $0.doubleValue / 1000 } ?? bookmark
        if playback.engine == nil {
            control.chosenAudio = (last ?? playback.mark).providerAudio(for:row?.watchSource ?? provider(for:url))
        }
        switchedStream = row
        source = url
        control.reload()
        wake()
    }
    func key(_ event:NSEvent) -> NSEvent? {
        guard interacting,event.window?.sheetParent==nil,event.window == NSApp.keyWindow, event.window?.firstResponder is NSTextView == false, event.modifierFlags.intersection([.command,.control,.option]).isEmpty else {return event}
        switch event.keyCode {
        case 53:
            if control.showMenu { control.menu(false) }
            else if NSApp.keyWindow?.styleMask.contains(.fullScreen) == true { NSApp.keyWindow?.toggleFullScreen(nil) }
            else { leave() }
        case 49: control.toggle()
        case 115: control.seek(0)
        case 119: control.seek(control.duration)
        case 123: control.seek(control.seconds-10)
        case 124: control.seek(control.seconds+10)
        case 125: control.sound(control.volume-0.05)
        case 126: control.sound(control.volume+0.05)
        case 46: control.mute()
        case 3,103: NSApp.keyWindow?.toggleFullScreen(nil)
        default: return event
        }
        wake()
        return nil
    }
    @ViewBuilder private func siteActions(_ url: URL) -> some View {
        HStack(spacing:12) {
            Button("Повторить") { change(url) }.buttonStyle(ActionStyle(primary:true))
            if let otherSources {
                Button("Другие источники") { leave(); otherSources() }.buttonStyle(ActionStyle())
            }
        }
    }

    private func monitorPlayback() async {
        let generation = control.generation
        if playback.web {
            var watch = SitePlaybackWatch()
            while !Task.isCancelled && !control.failed && control.generation == generation {
                do { try await Task.sleep(for:.seconds(1)) } catch { return }
                guard !Task.isCancelled, control.generation == generation else { return }
                control.siteSlow = watch.stalled(ready:control.ready, waiting:control.waiting,
                                                 paused:control.paused, position:control.seconds)
            }
        } else {
            try? await Task.sleep(for:.seconds(playback.engine == nil ? 38 : 75))
            if !Task.isCancelled && control.generation == generation && !control.ready { control.failed = true }
        }
    }

    var body: some View {
        let url = source ?? playback.url
        let start = resume ?? playback.mark.resume
        let visible = shown || control.paused || control.showMenu || control.failed || !control.ready
        ZStack {
            Color.black
            if !control.failed {
                Group {
                    if playback.engine != nil {
                        ContainerMovie(url:url,start:start,control:control,studio:playback.studio,
                                       track:control.chosenAudio ?? playback.track,engine:playback.engine)
                    } else if playback.web || Playback.browserVideo(url) { WebMovie(url:url,start:start,control:control,restore:control.siteChoice ?? playback.mark.continuation) }
                    else if activeStream?.nativeMaster==true {NativeMovie(url:url,start:start,control:control)}
                    else { CachedMovie(url:url,start:start,control:control) }
                }.id(control.generation).allowsHitTesting(false)
                if control.waiting && !control.showMenu && !control.webStalled && !control.siteSlow {
                    ProgressView(control.switching ? "Настраиваем дорожку…" : !control.torrentStatus.isEmpty ? control.torrentStatus : control.ready ? "Буферизация…" : "Открываем видео…").tint(.white)
                        .padding(22).background(Color.dusk.opacity(0.82),in:.rect(cornerRadius:18))
                } else if control.paused && !control.showMenu && !control.siteSlow {
                    Image(systemName:control.ended ? "arrow.counterclockwise" : "play.fill")
                        .font(.system(size:31,weight:.semibold)).frame(width:84,height:84)
                        .background(Color.dusk.opacity(0.8),in:Circle())
                }
                Color.clear.contentShape(Rectangle()).onTapGesture(count:2) { NSApp.keyWindow?.toggleFullScreen(nil) }
                    .onTapGesture { if control.showMenu { control.menu(false) } else { control.toggle() }; wake() }
            } else {
                VStack(spacing:16) {
                    if playback.web {
                        Text("Не удалось загрузить плеер сайта").font(.display(20))
                        siteActions(url)
                    } else {
                        Text("Видео недоступно").font(.display(20))
                        Text(playback.engine == nil ? "Проверьте соединение или выберите другой источник." : "Попробуйте другую раздачу или другое качество.")
                        Button("Повторить") { change(url) }.buttonStyle(ActionStyle(primary:true))
                    }
                }
            }
            PlayerControls(control:control,item:withOptions,url:url,change:change,back:leave)
                .opacity(visible ? 1 : 0).allowsHitTesting(visible)
                .animation(.easeOut(duration:0.18),value:visible)
            if (control.siteSlow || control.webStalled && control.hasTracks) && !control.showMenu && !control.failed {
                VStack(spacing:12) {
                    Text(control.ready ? "Видео остановилось" : "Ждём ответа плеера сайта").font(.display(18))
                    if control.hasTracks {
                        Button("Выбрать озвучку или качество") { control.menu(true); wake() }
                            .buttonStyle(ActionStyle())
                    }
                    if playback.web { siteActions(url) }
                }.padding(22).background(Color.dusk.opacity(0.94),in:.rect(cornerRadius:18))
            }
        }.frame(maxWidth:.infinity,maxHeight:.infinity)
        .onContinuousHover { phase in if case .active = phase { wake() } }
        .onChange(of:control.paused) { wake() }
        .task(id:control.generation) { await monitorPlayback() }
        .onAppear {
            if playback.engine == nil && control.chosenAudio == nil {
                control.chosenAudio = playback.mark.providerAudio(for:provider(for:source ?? playback.url))
            }
            control.progress = record
            if interacting {keyMonitor = NSEvent.addLocalMonitorForEvents(matching:.keyDown,handler:key)}
            wake()
        }
        .onChange(of:interacting) {
            if let keyMonitor {NSEvent.removeMonitor(keyMonitor);self.keyMonitor=nil}
            if interacting {keyMonitor=NSEvent.addLocalMonitorForEvents(matching:.keyDown,handler:key)}
        }
        .alert("Выбранное качество недоступно",isPresented:$changeFailed) {Button("Закрыть") {}}
        .onDisappear {
            changeTask?.cancel()
            if let keyMonitor { NSEvent.removeMonitor(keyMonitor) }
            hideTask?.cancel()
            control.command = nil
            control.progress = nil
            flush()
            playback.engine?.stop()
        }
        .onReceive(NotificationCenter.default.publisher(for:NSApplication.willTerminateNotification)) { _ in flush(); playback.engine?.stop() }
    }
}

struct RelayedMovie:View {
    let url:URL
    let start:Double
    let control:Transport
    @State private var relay:EngineProcess?
    @State private var local:URL?
    var body:some View {
        Color.black.overlay {
            if let local {NativeMovie(url:local,start:start,control:control)}
        }.task {
            do {
                let engine=try EngineProcess()
                relay=engine
                try engine.send(["op":"movie","origin":url.absoluteString])
                for try await line in engine.output.fileHandleForReading.bytes.lines {
                    try Task.checkCancellation()
                    let reply=try JSONDecoder().decode([String:String].self,from:Data(line.utf8))
                    guard let text=reply["url"],let address=URL(string:text),address.scheme=="http",
                        address.host=="127.0.0.1",address.port != nil else {throw URLError(.badURL)}
                    local=address
                    return
                }
                throw URLError(.badServerResponse)
            } catch {if !Task.isCancelled {control.failed=true}}
        }.onDisappear {relay?.stop();relay=nil}
    }
}

struct NativeMovie: NSViewRepresentable {
    let url: URL
    let start: Double
    let control: Transport
    var onError: (() -> Void)?
    @MainActor final class Coordinator {
        var observer: Task<Void,Never>?
        var status: NSKeyValueObservation?
        var started = false
    }
    func makeCoordinator() -> Coordinator { Coordinator() }
    func makeNSView(context: Context) -> AVPlayerView {
        let v = AVPlayerView()
        let player = AVPlayer(url:url)
        player.currentItem?.preferredForwardBufferDuration = playbackBuffer(url)
        player.volume = Float(control.muted ? 0 : control.volume)
        v.controlsStyle = .none
        v.player = player
        let c = context.coordinator
        let token = control.generation
        control.command = { [weak player] action,value in
            switch action {
            case "sound": player?.volume = Float(value)
            case "play": player?.play()
            case "pause": player?.pause()
            case "seek": player?.seek(to:CMTime(seconds:value,preferredTimescale:600),toleranceBefore:.zero,toleranceAfter:.zero)
            default: break
            }
        }
        // A periodic media-time observer stops firing while paused or buffering.
        Task { await control.loadAudio(url,player:player,token:token) }
        c.observer = Task { @MainActor [weak player,weak c] in
            while !Task.isCancelled {
                try? await Task.sleep(for:.milliseconds(250))
                guard !Task.isCancelled, let player, let item = player.currentItem,
                      let c, token == control.generation else { return }
                guard c.started else { continue }
                let time = player.currentTime()
                let buffered = item.loadedTimeRanges.map{ $0.timeRangeValue }.first{ $0.containsTime(time) }?.end.seconds ?? 0
                var end = buffered
                if onError != nil, let disk = control.diskRange, disk.contains(time.seconds) {
                    end = max(disk.upperBound, buffered)
                }
                control.tick(time.seconds,item.duration.seconds,end,player.timeControlStatus == .paused,player.timeControlStatus == .waitingToPlayAtSpecifiedRate)
            }
        }
        c.status = player.currentItem?.observe(\.status,options:[.initial,.new]) { [weak player,weak c] item,_ in
            DispatchQueue.main.async {
                guard let player, let c, token == control.generation else { return }
                if item.status == .failed { if let onError { onError() } else { control.failed = true } }
                if item.status == .readyToPlay && !c.started {
                    c.started = true
                    if start > 0 { player.seek(to:CMTime(seconds:start,preferredTimescale:600),toleranceBefore:.zero,toleranceAfter:.zero) }
                    if onError != nil && start == 0 { player.playImmediately(atRate:1) }
                    else { player.play() }
                }
            }
        }
        return v
    }
    func updateNSView(_ v: AVPlayerView,context:Context) {}
    static func dismantleNSView(_ v:AVPlayerView, coordinator:Coordinator) {
        coordinator.status?.invalidate()
        coordinator.observer?.cancel()
        v.player?.pause()
        v.player = nil
    }
}

struct WebMovie: NSViewRepresentable {
    let url: URL
    let start: Double
    let control: Transport
    var restore: WatchSource? = nil
    @MainActor class Coordinator: NSObject, WKNavigationDelegate, WKScriptMessageHandler {
        private var stationarySince: ContinuousClock.Instant?
        let owner: WebMovie
        let generation: UUID
        init(_ movie:WebMovie) { owner = movie; generation = movie.control.generation }
        let frames = ["kinoserial.online","muvanime.vip","sci-fi-online.vip"]
        func webView(_ webView:WKWebView,decidePolicyFor action:WKNavigationAction,decisionHandler:@escaping(WKNavigationActionPolicy)->Void) {
            guard let frame = action.targetFrame, let u = action.request.url else { decisionHandler(.cancel);return }
            let allowed = frame.isMainFrame ? (Playback.browserVideo(owner.url) ? u.absoluteString=="about:blank" : u == owner.url) :
                (u.absoluteString == "about:blank" || (u.scheme == "https" && frames.contains(u.host ?? "")))
            decisionHandler(allowed ? .allow : .cancel)
        }
        func webView(_ webView:WKWebView,didFailProvisionalNavigation navigation:WKNavigation!,withError error:Error) {
            if (error as NSError).code != NSURLErrorCancelled && generation == owner.control.generation { owner.control.failed = true }
        }
        func webView(_ webView:WKWebView,didFail navigation:WKNavigation!,withError error:Error) {
            self.webView(webView,didFailProvisionalNavigation:navigation,withError:error)
        }
        func webViewWebContentProcessDidTerminate(_ webView:WKWebView) { if generation == owner.control.generation { owner.control.failed = true } }
        func userContentController(_ controller:WKUserContentController,didReceive message:WKScriptMessage) {
            let control = owner.control
            let frame = message.frameInfo
            let permitted = Playback.browserVideo(owner.url) ? frame.isMainFrame : frame.securityOrigin.protocol == "https" && frames.contains(frame.securityOrigin.host)
            guard generation == control.generation, permitted,
                  let data = message.body as? [String:Any], let state = data["state"] as? [Double],state.count == 6 else {return}
            control.command = { [weak web=message.webView] action,value in
                web?.callAsyncJavaScript("window.vesper(action,value)",arguments:["action":action,"value":value], in:frame,in:.defaultClient,completionHandler:nil)
            }
            if let initial = data["initialVolume"] as? Double {
                let current = control.muted ? 0 : control.volume
                if initial != current { control.send("sound",current) }
            }
            control.hasTracks = state[5] == 1
            control.switching = data["switching"] as? Bool == true
            if control.switching {
                control.waiting = true
                control.buffered = 0
            } else if !Playback.browserVideo(owner.url) && state[4] == 0 {
                func label(_ key:String) -> String? {
                    guard let text = data[key] as? String, !text.isEmpty, text.utf8.count <= 512 else { return nil }
                    return text
                }
                control.siteChoice = .site(voice:label("voice"),quality:label("quality"))
            }
            if let rows = data["rows"] as? String, rows.utf8.count < 65536,
               let tracks = try? JSONDecoder().decode([Track].self,from:Data(rows.utf8)),tracks != control.tracks { control.tracks = tracks }
            // Some streams report ready and playing even when the playback clock has stopped.
            if control.hasTracks && state[1] > 0 && state[3] == 0 && state[4] == 0 &&
                state[0] == control.seconds && state[2] > state[0] + 1 {
                if stationarySince == nil { stationarySince = .now }
            } else {
                stationarySince = nil
            }
            control.webStalled = data["timedOut"] as? Bool == true || (stationarySince.map { $0.duration(to: .now) >= .seconds(5) } ?? false)
            if state[1] > 0 { control.tick(state[0],state[1],state[2],state[3] == 1,state[4] == 1) }
        }
    }
    func makeCoordinator()->Coordinator { Coordinator(self) }
    func makeNSView(context:Context)->WKWebView {
        let conf = WKWebViewConfiguration()
        conf.websiteDataStore = .nonPersistent()
        conf.mediaTypesRequiringUserActionForPlayback = []
        let bridge = conf.userContentController
        bridge.add(context.coordinator,contentWorld:.defaultClient,name:"clock")
        let script = (try? String(contentsOf:Bundle.main.url(forResource:"player",withExtension:"js")!,encoding:.utf8)) ?? ""
        let direct=Playback.browserVideo(url)
        if !direct, let file=Bundle.main.url(forResource:"dash",withExtension:"js"),
           let dash=try? String(contentsOf:file,encoding:.utf8) {
            bridge.addUserScript(WKUserScript(source:dash,injectionTime:.atDocumentStart,forMainFrameOnly:false))
        }
        var selection = [String:String]()
        if !direct, case let .site(voice,quality) = restore {
            selection["voice"] = voice
            selection["quality"] = quality
        }
        let track = selection.isEmpty ? "null" : String(decoding:(try? JSONEncoder().encode(selection)) ?? Data("null".utf8),as:UTF8.self)
        let config = "const savedTrack=\(track), directVideo=\(direct), resumeAt=\(start), initialVolume=\(control.muted ? 0 : control.volume);\n"
        bridge.addUserScript(WKUserScript(source:config+script,injectionTime:.atDocumentStart,forMainFrameOnly:false,in:.defaultClient))
        let web = WKWebView(frame:.zero,configuration:conf)
        web.navigationDelegate = context.coordinator
        web.underPageBackgroundColor = .black
        if direct {
            let video=url.absoluteString.replacingOccurrences(of:"&",with:"&amp;").replacingOccurrences(of:"\"",with:"&quot;").replacingOccurrences(of:"<",with:"&lt;")
            let html="""
            <!doctype html><meta charset="utf-8"><style>body{margin:0;background:#000;overflow:hidden}video{width:100vw;height:100vh;object-fit:contain}</style>
            <video playsinline preload="auto" src="\(video)"></video>
            """
            web.loadHTMLString(html,baseURL:nil)
        } else {web.load(URLRequest(url:url))}
        return web
    }
    func updateNSView(_ web:WKWebView,context:Context) {}
    static func dismantleNSView(_ web: WKWebView,coordinator:Coordinator) {
        web.pauseAllMediaPlayback(completionHandler:nil)
        web.configuration.userContentController.removeAllScriptMessageHandlers()
        web.navigationDelegate = nil
        web.stopLoading()
        web.loadHTMLString("",baseURL:nil)
    }
}

private func playbackBuffer(_ url:URL)->TimeInterval { url.host=="127.0.0.1" ? 12 : 20 }
