import SwiftUI
@preconcurrency import VLCKit

// Only local torrent sessions use VLC. Keep the original container and all its tracks.
struct ContainerMovie: NSViewRepresentable {
    let url: URL
    let start: Double
    let control: Transport
    let studio: String?
    var track: SavedAudio?
    var engine: EngineProcess?

    static func vlcVolume(_ level: Double) -> Int32 {
        // VLC 3's AUHAL output cubes its volume before passing it to Core Audio.
        guard level.isFinite, level > 0 else { return 0 }
        return Int32((cbrt(min(level, 1)) * 100).rounded())
    }

    @MainActor final class Coordinator {
        var player: VLCMediaPlayer?
        var observer: Task<Void, Never>?
        var started = false
        var tracks = 0

        func attach(_ view: VLCVideoView, media: URL, start: Double, control: Transport,
                    studio: String?, track: SavedAudio? = nil, silent: Bool = false, engine: EngineProcess? = nil) {
            let options = ["--no-video-title-show", "--no-osd", "--no-snapshot-preview",
                           "--no-sub-autodetect-file", "--audio-language=rus,ru", "--sub-language=rus,ru"]
                + (silent ? ["--aout=dummy"] : [])
            let player = VLCMediaPlayer(options: options)
            self.player = player
            player.drawable = view
            let source = VLCMedia(url: media)
            if start > 0 { source.addOption(":start-time=\(start)") }
            player.media = source
            player.audio?.volume = silent || control.muted ? 0 : ContainerMovie.vlcVolume(control.volume)
            control.command = { [weak player] action, value in
                guard let player else { return }
                switch action {
                case "sound": player.audio?.volume = silent ? 0 : ContainerMovie.vlcVolume(value)
                case "pause": if player.isPlaying { player.pause() }
                case "play": player.play()
                case "seek": player.time = VLCTime(int: Int32(clamping: Int(value * 1000)))
                case "audio": player.currentAudioTrackIndex = Int32(value)
                case "subtitle": player.currentVideoSubTitleIndex = Int32(value)
                default: break
                }
            }
            player.play()
            let generation = control.generation
            observer = Task { @MainActor [weak self, weak player] in
                while !Task.isCancelled {
                    try? await Task.sleep(for: .milliseconds(250))
                    guard let self, let player, !Task.isCancelled, generation == control.generation else { return }
                    if let engine { control.torrentStatus = engine.progress }
                    let state = player.state
                    if state == .error { control.failed = true; return }
                    if state == .playing || player.isPlaying { self.started = true }
                    let length = Double(source.length.intValue) / 1000
                    if state == .ended || (self.started && state == .stopped) {
                        if length > 0 && control.seconds >= length - 2 { control.tick(length, length, length, true, false) }
                        else { control.failed = true }
                        continue
                    }
                    guard self.started else { continue }
                    self.updateTracks(player, control, studio, track)
                    let time = max(0, Double(player.time.intValue) / 1000)
                    engine?.setDuration(length)
                    let end = max(time, (engine?.fraction ?? 0)*length)
                    control.tick(time, length, end, state == .paused, state == .buffering && !player.isPlaying)
                }
            }
        }

        func updateTracks(_ player: VLCMediaPlayer, _ control: Transport, _ studio: String?, _ track: SavedAudio?) {
            func choices(_ ids: [Any], _ names: [Any]) -> [AudioChoice] {
                zip(ids, names).compactMap { key, title in
                    guard let id = (key as? NSNumber)?.intValue, id >= 0, let text = title as? String else { return nil }
                    let name = text.replacingOccurrences(of: "Track ", with: "Дорожка ")
                        .replacingOccurrences(of: "Russian", with: "Русский")
                        .replacingOccurrences(of: "English", with: "Английский")
                    return AudioChoice(id: id, name: name.clean)
                }
            }
            let count = player.audioTrackIndexes.count + player.videoSubTitlesIndexes.count
            if count != tracks {
                let first = control.audio.isEmpty
                let firstCaption = control.captions.isEmpty
                tracks = count
                control.audio = choices(player.audioTrackIndexes, player.audioTrackNames)
                control.captions = choices(player.videoSubTitlesIndexes, player.videoSubTitlesNames)
                if first || (track != nil && control.chosenAudio == nil),
                   let preferred = AudioChoice.preferred(control.audio, studio, saved:track) {
                    player.currentAudioTrackIndex = Int32(preferred.id)
                }
                if firstCaption, !control.captions.isEmpty {
                    player.currentVideoSubTitleIndex = Int32(AudioChoice.preferred(control.captions, nil)?.id ?? -1)
                }
            }
            control.audioIndex = Int(player.currentAudioTrackIndex)
            control.captionIndex = Int(player.currentVideoSubTitleIndex)
        }

        func stop() {
            observer?.cancel()
            player?.drawable = nil
            player?.stop()
            player = nil
        }
    }

    func makeCoordinator() -> Coordinator { Coordinator() }
    func makeNSView(context: Context) -> VLCVideoView {
        let view = VLCVideoView(frame: .zero)
        view.backColor = .black
        context.coordinator.attach(view, media: url, start: start, control: control, studio: studio, track: track, engine: engine)
        return view
    }
    func updateNSView(_ view: VLCVideoView, context: Context) {}
    static func dismantleNSView(_ view: VLCVideoView, coordinator: Coordinator) { coordinator.stop() }
}
