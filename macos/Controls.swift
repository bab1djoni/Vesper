import SwiftUI

private struct Rail: View {
    let fraction: Double
    var buffer = 0.0
    var duration = 0.0
    let change: (Double) -> Void
    @State private var drag: Double?
    @State private var hover: Double?

    var body: some View {
        GeometryReader { geo in
            let width = max(1,geo.size.width)
            let value = drag ?? min(1,max(fraction,0))
            let filled = value * width
            let active = drag != nil || hover != nil
            ZStack(alignment:.leading) {
                Capsule().fill(.white.opacity(0.28)).frame(height:5)
                Capsule().fill(.white.opacity(0.47)).frame(width:width * min(max(buffer,0),1),height:5)
                Capsule().fill(Color.lilac).frame(width:filled,height:5)
                Circle().fill(Color.lilac).frame(width:13,height:13).shadow(radius:2).scaleEffect(active ? 1.18 : 1)
                    .offset(x:filled-6.5)
                if duration > 0, let point = drag ?? hover {
                    Text(clock(point*duration)).font(.system(size:13,weight:.semibold).monospacedDigit())
                        .padding(.vertical,6).frame(width:84).background(Color.panel,in:.rect(cornerRadius:8))
                        .offset(x:min(max(point*width-42,0),max(0,width-84)),y:-32)
                }
            }.frame(width:width,height:28,alignment:.leading).contentShape(Rectangle())
                .onContinuousHover { phase in
                    if case let .active(point) = phase { hover = min(1,max(0,point.x/width)) } else { hover = nil }
                }
                .gesture(DragGesture(minimumDistance:0).onChanged {
                    let p = min(1,max(0,$0.location.x / width))
                    drag = p
                    if duration == 0 { change(p) }
                }.onEnded {
                    change(min(1,max(0,$0.location.x / width)))
                    drag = nil
                })
        }.frame(height:28)
    }
}

private struct IconControl: View {
    let icon: String
    let title: String
    var primary = false
    let action: () -> Void
    @State private var hover = false
    var body: some View {
        Button(action:action) {
            Image(systemName:icon).font(.system(size:primary ? 19 : 21,weight:.medium))
                .frame(width:44,height:44)
                .foregroundStyle(primary ? Color.dusk : .white)
                .background(primary ? (hover ? Color.lilac : .white) : .clear,in:Circle())
                .background(!primary && hover ? Color.white.opacity(0.18) : .clear,in:.rect(cornerRadius:11))
                .contentShape(Rectangle())
        }.buttonStyle(.plain).onHover { hover=$0 }.help(title).accessibilityLabel(title)
    }
}

struct PlayerControls: View {
    let control: Transport
    let item: Playback
    let url: URL
    let change: (URL)->Void
    let back: ()->Void
    var nativeOptions:Bool {control.audio.count>1 || !control.captions.isEmpty || item.streams.count>1}
    var webOptions: Bool { item.web && control.hasTracks }
    var quality: String {
        if let n = item.variants.first(where: { $0.value == url })?.key { return String(n)+"p" }
        return "Качество"
    }
    var body: some View {
        VStack(spacing:0) {
            HStack(spacing:13) {
                IconControl(icon:"arrow.left",title:"Вернуться к описанию",action:back)
                VStack(alignment:.leading,spacing:4) {
                    Text(item.mark.film.title.clean).font(.system(size:21,weight:.semibold)).lineLimit(1)
                    if !item.mark.part.isEmpty { Text(item.mark.part).font(.system(size:14,weight:.medium)).foregroundStyle(Color.muted) }
                }
                Spacer()
                if let path = Bundle.main.path(forResource:"logo",ofType:"svg"),let logo = NSImage(contentsOfFile:path) {
                    Image(nsImage:logo).resizable().scaledToFit().frame(width:114)
                }
            }.padding(.horizontal,26).padding(.top,30).padding(.bottom,52)
                .background(LinearGradient(colors:[.black.opacity(0.84),.clear],startPoint:.top,endPoint:.bottom))
            Spacer(minLength:0)
            if control.showMenu && !control.failed {
                menu.frame(maxWidth:.infinity,alignment:.trailing).padding(.trailing,34)
            }
            if !control.failed && (control.ready || webOptions) {
                VStack(spacing:5) {
                    if control.duration > 0 {
                        Rail(fraction:control.seconds/control.duration,buffer:control.buffered/control.duration,duration:control.duration) {
                            control.seek($0*control.duration)
                        }.accessibilityLabel("Позиция видео")
                    }
                    HStack(spacing:5) {
                        if control.ready {
                            IconControl(icon:control.ended ? "arrow.counterclockwise" : control.paused ? "play.fill" : "pause.fill",
                                        title:control.paused ? "Продолжить (пробел)" : "Пауза (пробел)", primary:true,action:control.toggle)
                                .padding(.trailing,6)
                            IconControl(icon:"gobackward.10",title:"Назад на 10 секунд") { control.seek(control.seconds-10) }
                            IconControl(icon:"goforward.10",title:"Вперёд на 10 секунд") { control.seek(control.seconds+10) }
                            IconControl(icon:control.muted ? "speaker.slash.fill" : "speaker.wave.2.fill",title:"Звук (M)",action:control.mute)
                            Rail(fraction:control.muted ? 0 : control.volume,change:control.sound)
                                .frame(width:89).accessibilityLabel("Громкость")
                            HStack(spacing:6) {
                                Text(clock(control.seconds))
                                Text("/  "+clock(control.duration)).foregroundStyle(Color.muted)
                            }.font(.system(size:14,weight:.medium).monospacedDigit()).padding(.leading,16)
                        }
                        Spacer()
                        if webOptions || nativeOptions || item.variants.count > 1 {
                            Button { control.menu(!control.showMenu) } label:{
                                Label(webOptions || !item.streams.isEmpty ? "Качество и озвучка" : nativeOptions ? "Дорожки" : quality,systemImage:"slider.horizontal.3")
                                    .font(.system(size:14,weight:.semibold)).padding(.horizontal,14).frame(height:40)
                                    .background(control.showMenu ? Color(0x39304E) : .white.opacity(0.13),in:.rect(cornerRadius:11))
                            }.buttonStyle(.plain).padding(.trailing,12)
                        }
                        IconControl(icon:"arrow.up.left.and.arrow.down.right",title:"Полный экран (F)") {
                            NSApp.keyWindow?.toggleFullScreen(nil)
                        }
                    }
                }.padding(.horizontal,34).padding(.bottom,25).padding(.top,44)
                    .background(LinearGradient(colors:[.clear,.black.opacity(0.75),.black.opacity(0.93)],startPoint:.top,endPoint:.bottom))
            }
        }
    }

    var menu: some View {
        VStack(alignment:.leading,spacing:12) {
            HStack {
                Text(item.web ? "Качество и озвучка" : nativeOptions ? "Настройки видео" : "Качество").font(.system(size:18,weight:.bold))
                Spacer()
                Button { control.menu(false) } label: { Image(systemName:"xmark").padding(6) }.buttonStyle(.plain).help("Закрыть")
            }
            if item.web {
                let qualities = control.tracks.filter(\.quality)
                if control.tracks.isEmpty { Text("Загружаем варианты…").foregroundStyle(Color.muted) }
                if !qualities.isEmpty {
                    ScrollView(.horizontal) {
                        HStack(spacing:6) {
                            ForEach(qualities) { track in
                                Button { control.send("choose",Double(track.id)) } label:{
                                    Text(track.label.clean).font(.system(size:13,weight:.semibold))
                                        .padding(.horizontal,10).padding(.vertical,8)
                                        .foregroundStyle(track.active ? Color.dusk : .white)
                                        .background(track.active ? Color.lilac : Color.panel,in:Capsule())
                                }.buttonStyle(.plain)
                            }
                        }
                    }.scrollIndicators(.hidden)
                }
                let voices = control.tracks.filter{ !$0.quality }
                if !voices.isEmpty {
                    ScrollView {
                        VStack(spacing:4) {
                            ForEach(voices) { row in
                                option(row.label.clean,row.active) { control.send("choose",Double(row.id)); control.menu(false) }
                            }
                        }
                    }.frame(height:min(235,CGFloat(voices.count)*43))
                }
            } else if nativeOptions {
                MediaOptions(control:control,change:change,item:item,url:url)
            } else {
                ForEach(item.variants.keys.sorted(by:>),id:\.self) { n in
                    if let target = item.variants[n] {
                        option(String(n)+"p",target == url) { if target == url { control.menu(false) } else { change(target) } }
                    }
                }
            }
        }.padding(18).frame(width:item.web || nativeOptions ? 400 : 245)
            .background(Color(0x17151F).opacity(0.98),in:.rect(cornerRadius:19))
            .overlay { RoundedRectangle(cornerRadius:19).stroke(.white.opacity(0.15)) }.shadow(radius:16)
    }
    func option(_ title:String,_ active:Bool,action:@escaping ()->Void) -> some View {
        Button(action:action) {
            HStack {
                Image(systemName:active ? "checkmark.circle.fill" : "circle")
                Text(title).multilineTextAlignment(.leading).lineLimit(2)
                Spacer()
            }.padding(10).foregroundStyle(active ? Color.lilac : .white)
                .background(active ? Color(0x39304E) : Color.panel,in:.rect(cornerRadius:10))
        }.buttonStyle(.plain)
    }
}
