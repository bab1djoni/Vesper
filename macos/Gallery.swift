import SwiftUI

struct Frames:View {
    let images:[URL]
    @Binding var selected:Int?
    @State private var anchor=0
    var body:some View {
        VStack(alignment:.leading,spacing:12) {
            HStack {
                Text("Кадры").font(.display(18))
                Text(String(images.count)).foregroundStyle(Color.muted)
                Spacer()
                if images.count>3 {
                    Button {anchor=max(0,anchor-3)}label:{Image(systemName:"chevron.left").frame(width:30,height:30)}.disabled(anchor==0)
                    Button {anchor=min(images.count-1,anchor+3)}label:{Image(systemName:"chevron.right").frame(width:30,height:30)}.disabled(anchor>=images.count-1)
                }
            }.buttonStyle(.plain)
            ScrollViewReader{proxy in
                ScrollView(.horizontal){
                    LazyHStack(spacing:12){
                        ForEach(images.indices,id:\.self) { i in
                            Button {selected=i;anchor=i} label:{
                                Artwork(url:images[i],wide:true).frame(width:210,height:119).clipShape(.rect(cornerRadius:10)).contentShape(Rectangle())
                            }.buttonStyle(.plain).id(i).help("Открыть кадр \(i+1)")
                        }
                    }
                }.scrollIndicators(.hidden)
                 .onChange(of:anchor){withAnimation(.snappy){proxy.scrollTo(anchor,anchor:.leading)}}
                 .onChange(of:selected){if let selected{anchor=selected}}
            }
        }
    }
}
struct Lightbox:View {
    let images:[URL]
    @Binding var selected:Int?
    func move(_ step:Int){
        guard let selected,!images.isEmpty else{return}
        self.selected=(selected+step+images.count)%images.count
    }
    var body:some View {
        if let n=selected, images.indices.contains(n) {
            VStack {
                HStack{
                    Text("Кадр \(n+1) из \(images.count)").font(.headline)
                    Spacer()
                    Button("Закрыть"){selected=nil}.keyboardShortcut(.cancelAction)
                }
                HStack{
                    if images.count>1 {Button{move(-1)}label:{Image(systemName:"chevron.left")}.keyboardShortcut(.leftArrow,modifiers:[])}
                    Artwork(url:images[n],wide:true,fit:true)
                    if images.count>1 {Button{move(1)}label:{Image(systemName:"chevron.right")}.keyboardShortcut(.rightArrow,modifiers:[])}
                }
            }.buttonStyle(ActionStyle()).padding(34).background(Color.black.opacity(0.98))
        }
    }
}

struct EpisodeGrid:View {
    let film:Film
    let seasons:[Int],episodes:[Int]
    @Binding var season:Int
    @Binding var episode:Int
    @Environment(Library.self) var library
    @State var group=0
    @State var manual=false
    @State var s=""
    @State var e=""
    @State var bad=false
    var body:some View {
        VStack(alignment:.leading,spacing:13){
            if film.serial && !seasons.isEmpty {
                ScrollView(.horizontal) {
                    HStack {ForEach(seasons,id:\.self){ n in
                        Chip("Сезон \(n)",selected:season==n){if season != n {season=n;episode=1;group=0;manual=false}}
                    }}
                }.scrollIndicators(.hidden)
            }
            ranges
            numbers
            Button {manual.toggle();s=String(season);e=String(episode)}label:{
                Label(film.serial ? "Указать сезон и серию вручную":"Указать серию вручную",systemImage:manual ? "chevron.up":"chevron.down")
            }.buttonStyle(.plain).foregroundStyle(Color.lilac)
            if manual {
                HStack {
                    if film.serial {Text("Сезон");TextField("",text:$s).frame(width:70)}
                    Text("Серия")
                    TextField("",text:$e).frame(width:75).onSubmit{jump()}
                    Button("Перейти"){jump()}.buttonStyle(ActionStyle())
                    if bad {Text("Проверьте номер").foregroundStyle(Color.coral)}
                }.textFieldStyle(.roundedBorder)
            }
        }
    }
    @ViewBuilder var ranges:some View {
        if episodes.count>50 {
            ScrollView(.horizontal) {
                HStack {
                    ForEach(0..<((episodes.count+49)/50),id:\.self){n in
                        Chip(rangeText(n),selected:group==n){group=n}
                    }
                }
            }
        }
    }
    func rangeText(_ n:Int)->String{
        let first=episodes[n*50]
        let last=episodes[min(n*50+49,episodes.count-1)]
        return String(first)+"–"+String(last)
    }
    @ViewBuilder var numbers:some View {
            if !episodes.isEmpty {
                LazyVGrid(columns:[GridItem(.adaptive(minimum:56,maximum:80),spacing:8)],alignment:.leading,spacing:8){
                    ForEach(Array(episodes.dropFirst(group*50).prefix(50)),id:\.self){n in
                        let mark=library.history.first{$0.film.id==film.id && $0.season==season && $0.episode==n}
                        Button{episode=n}label:{
                            Text(String(n)).font(.system(size:14,weight:.semibold)).frame(maxWidth:.infinity).frame(height:38)
                                .foregroundStyle(episode==n ? Color.dusk:.white)
                                .background(episode==n ? Color.lilac : Color.panel,in:.rect(cornerRadius:9))
                                .overlay(alignment:.bottom){
                                    if let mark,mark.duration>0 {ProgressView(value:min(1,mark.seconds/mark.duration)).tint(Color.coral).padding(.horizontal,6)}
                                }
                        }.buttonStyle(.plain).help("Серия \(n)")
                    }
                }.onChange(of:episodes,initial:true){group=(episodes.firstIndex(of:episode) ?? 0)/50}
            }
    }
    func jump(){
        guard let a=Int(s),let b=Int(e),(1...999).contains(a),(1...99999).contains(b) else {bad=true;return}
        if a != season {season=a}
        episode=b;group=(episodes.firstIndex(of:b) ?? 0)/50;manual=false;bad=false
    }
}
