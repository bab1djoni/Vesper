import AVKit
import SwiftUI

struct AudioChoice: Identifiable {
    let id:Int
    let name:String
    var target:URL?
    var option:AVMediaSelectionOption?
}
private struct Embedded:Decodable {
    let id:Int,language:String,title:String,active:Bool
}
extension Transport {
    func loadAudio(_ url:URL,player:AVPlayer,token:UUID) async {
        guard let item=player.currentItem else {return}
        if url.host=="127.0.0.1" && url.lastPathComponent=="index.m3u8" {
            var base=url.deletingLastPathComponent()
            if base.lastPathComponent.hasPrefix("audio-") {base=base.deletingLastPathComponent()}
            guard let (data,_)=try? await Catalog.session.data(from:base.appendingPathComponent("tracks.json")),
                  let list=try? JSONDecoder().decode([Embedded].self,from:data),generation==token else { return }
            audio=list.enumerated().map { n,row in
                let lang=language(row.language)
                let name=[lang,row.title.clean].filter{!$0.isEmpty}.joined(separator:" · ")
                let target=base.appendingPathComponent("audio-\(row.id)/index.m3u8")
                return AudioChoice(id:row.id,name:"\(n+1). "+(name.isEmpty ? "Дорожка" : name),target:target)
            }
            audioIndex=audio.first(where:{$0.target==url})?.id ?? list.first(where:{$0.active})?.id ?? -1
            return
        }
        for kind in [AVMediaCharacteristic.audible,.legible] {
            guard let group=try? await item.asset.loadMediaSelectionGroup(for:kind),generation==token else {continue}
            let options=group.options.enumerated().map { n,opt in
                AudioChoice(id:n,name:"\(n+1). "+opt.displayName(with:Locale(identifier:"ru_RU")).clean,option:opt)
            }
            let choice=options.first(where:{$0.option==item.currentMediaSelection.selectedMediaOption(in:group)})?.id ?? -1
            if kind == .audible {
                audio=options;audioIndex=choice;audioGroup=group
            } else {
                captions=options;captionIndex=choice;captionGroup=group
            }
        }
        selectOption = { [weak player] option,group in player?.currentItem?.select(option,in:group) }
    }
    private func language(_ code:String)->String {
        let map=["rus":"Русский","eng":"Английский","jpn":"Японский","ukr":"Украинский","und":""]
        return map[code] ?? Locale(identifier:"ru_RU").localizedString(forLanguageCode:code)?.capitalized ?? code
    }
}

struct MediaOptions:View {
    let control:Transport
    let change:(URL)->Void
    let item:Playback
    let url:URL
    @State private var subtitles=false
    var body:some View {
        VStack(alignment:.leading,spacing:9) {
            if !item.streams.isEmpty {
                Text("Источник, качество и озвучка").font(.headline)
                ScrollView {
                    LazyVStack(spacing:4) {
                        ForEach(item.streams) { row in
                            let label = [row.quality,row.origin,row.studio == row.origin ? "" : row.studio].filter{!$0.isEmpty}.joined(separator:" · ")
                            Chip(label,selected:row.url==url,wide:true){ if row.url != url {change(row.url)} else {control.menu(false)} }
                        }
                    }
                }.frame(height:min(185,CGFloat(item.streams.count)*39))
            }
            if control.audio.count>1 || !control.captions.isEmpty {
                HStack {
                    Chip("Озвучка",selected:!subtitles){ subtitles=false }
                    if !control.captions.isEmpty { Chip("Субтитры",selected:subtitles){subtitles=true} }
                }
                let choices=subtitles ? control.captions : control.audio
                ScrollView {
                    VStack(spacing:5) {
                        if subtitles { Chip("Выключены",selected:control.captionIndex == -1,wide:true){select(nil)} }
                        ForEach(choices) { row in
                            Chip(row.name,selected:row.id==(subtitles ? control.captionIndex : control.audioIndex),wide:true){select(row)}
                        }
                    }
                }.frame(height:min(160,CGFloat(choices.count+(subtitles ? 1:0))*42))
            }
        }
    }
    func select(_ row:AudioChoice?) {
        if let target=row?.target {
            if control.audioIndex != row?.id { change(target) }
        } else if let group=subtitles ? control.captionGroup : control.audioGroup {
            control.selectOption?(row?.option,group)
            if subtitles {control.captionIndex=row?.id ?? -1} else {control.audioIndex=row?.id ?? -1}
        }
        control.menu(false)
    }
}
