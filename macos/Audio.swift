import AVKit
import SwiftUI

struct AudioChoice: Identifiable {
    let id:Int
    let name:String
    var option:AVMediaSelectionOption?
    static func preferred(_ rows:[AudioChoice], _ studio:String?, saved:SavedAudio? = nil) -> AudioChoice? {
        let candidates:[[String:Any]] = rows.map { ["id":$0.id, "label":$0.name, "name":$0.name] }
        var request:[String:Any] = ["rows":candidates, "studio":studio ?? ""]
        if let saved { request["saved"] = ["id":saved.id, "label":saved.label] as [String:Any] }
        let i = PlaybackCore.call("selection.audio", request)["index"] as? Int ?? -1
        return rows.indices.contains(i) ? rows[i] : nil
    }
}
extension Transport {
    func loadAudio(_ url:URL,player:AVPlayer,token:UUID) async {
        guard generation == token, let item=player.currentItem else {return}
        selectOption = { [weak player] option,group in player?.currentItem?.select(option,in:group) }
        for kind in [AVMediaCharacteristic.audible,.legible] {
            guard let group=try? await item.asset.loadMediaSelectionGroup(for:kind),generation==token else {continue}
            let options=group.options.enumerated().map { n,opt in
                AudioChoice(id:n,name:opt.displayName(with:Locale(identifier:"ru_RU")).clean,option:opt)
            }
            let preferred = AudioChoice.preferred(options, nil, saved:kind == .audible ? chosenAudio : nil)
            if let preferred { item.select(preferred.option, in:group) }
            let choice=options.first(where:{$0.option==item.currentMediaSelection.selectedMediaOption(in:group)})?.id ?? -1
            if kind == .audible {
                audio=options;audioIndex=choice;audioGroup=group
            } else {
                captions=options;captionIndex=choice;captionGroup=group
            }
        }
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
                            let label = row.option == nil ? row.name : "\(row.id + 1). "+row.name
                            Chip(label,selected:row.id==(subtitles ? control.captionIndex : control.audioIndex),wide:true){select(row)}
                        }
                    }
                }.frame(height:min(160,CGFloat(choices.count+(subtitles ? 1:0))*42))
            }
        }
    }
    func select(_ row:AudioChoice?) {
        let id = row?.id ?? -1
        if let group=subtitles ? control.captionGroup : control.audioGroup {
            control.selectOption?(row?.option,group)
        } else {
            control.send(subtitles ? "subtitle" : "audio", Double(id))
        }
        if subtitles { control.captionIndex=id }
        else {
            control.audioIndex=id
            if let row {
                control.chosenAudio = SavedAudio(id:id, label:row.name)
                if control.seconds > 0 { control.progress?(control.seconds, control.duration) }
            }
        }
        control.menu(false)
    }
}
