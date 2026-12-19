import SwiftUI

// Lifetime of the shared range cache follows the selected URL. Closing stdin
// lets the helper dispose its listener and temporary file on every exit path.
struct CachedMovie: View {
    private struct CacheReply: Decodable { let url: URL? }
    let url: URL
    let start: Double
    let control: Transport
    @State private var address: URL?
    @State private var direct = false
    @State private var position: Double?

    var body: some View {
        Group {
            if direct {
                if url.host?.hasSuffix(".okcdn.ru") == true {
                    RelayedMovie(url:url,start:position ?? start,control:control)
                } else {
                    NativeMovie(url:url,start:position ?? start,control:control)
                }
            } else if let address {
                NativeMovie(url:address,start:start,control:control,onError:{
                    position = control.seconds > 0 ? control.seconds : start
                    direct = true
                })
            } else { Color.black }
        }
        .task(id:direct) {
            guard !direct else { return }
            do {
                let root = AppPaths.current.cache
                try FileManager.default.createDirectory(at:root,withIntermediateDirectories:true)
                let usage = try root.resourceValues(forKeys:[.volumeAvailableCapacityKey])
                let policy = PlaybackCore.call("downloads.cache",["free":max(0,usage.volumeAvailableCapacity ?? 0)])
                guard let capacity = policy["capacity"] as? NSNumber, capacity.intValue > 0 else {
                    direct=true
                    return
                }
                let worker = try EngineProcess(directory:root)
                defer {worker.stop()}
                try worker.send(["op":"rewind","origin":url.absoluteString,"budget":capacity])
                for try await line in worker.output.fileHandleForReading.bytes.lines {
                    try Task.checkCancellation()
                    let response = try JSONDecoder().decode(CacheReply.self,from:Data(line.utf8))
                    guard let local=response.url,local.scheme=="http",local.host=="127.0.0.1",local.port != nil else {break}
                    address = local
                    while worker.process.isRunning { try await Task.sleep(for:.seconds(1)) }
                    break
                }
            } catch {}
            if !Task.isCancelled { direct = true }
        }
    }
}
