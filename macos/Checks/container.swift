import AppKit
import VLCKit

@main struct ContainerCheck {
    @MainActor static func main() async throws {
        _ = NSApplication.shared
        let view = VLCVideoView(frame: NSRect(x:0,y:0,width:640,height:360))
        let window = NSWindow(contentRect:view.frame,styleMask:[.borderless],backing:.buffered,defer:false)
        window.contentView=view
        window.alphaValue=0
        window.orderBack(nil)
        let session = ContainerMovie.Coordinator()
        let control = Transport()
        control.muted = true
        session.attach(view, media: URL(fileURLWithPath:CommandLine.arguments[1]), start:1,
                       control:control, studio:nil, silent:true)
        defer { session.stop(); window.orderOut(nil) }
        guard let player = session.player else { throw Failure.missingPlayer }
        for _ in 0..<80 {
            try await Task.sleep(for:.milliseconds(125))
            if control.seconds>1.3 && player.videoSize.width==3840 && control.audio.count==2 && !control.captions.isEmpty { break }
        }
        print("Video",player.videoSize,"time",control.seconds,"audio",control.audio.map(\.name),"subs",control.captions.map(\.name))
        guard player.videoSize.width == 3840, control.audio.count==2,
              control.captions.count == 1, control.audioIndex == control.audio[1].id, control.seconds>1.3 else {throw Failure.tracks}
        let other = control.audio.first{$0.id != control.audioIndex}!.id
        control.send("audio",Double(other))
        control.send("subtitle",-1)
        control.seek(8)
        try await Task.sleep(for:.seconds(1))
        guard control.seconds >= 7.8, control.audioIndex==other, control.captionIndex == -1 else {throw Failure.seek}
        control.send("subtitle", Double(control.captions[0].id))
        control.seek(2)
        try await Task.sleep(for:.seconds(1))
        guard (1.7...4).contains(control.seconds), control.captionIndex==control.captions[0].id else {throw Failure.seek}
        print("PASS MKV 4K • seek in both directions • two audio tracks • captions • dummy audio")
    }
    enum Failure:Error {case missingPlayer,tracks,seek}
}
