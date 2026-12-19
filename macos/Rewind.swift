import SwiftUI

// Lifetime of the shared range cache follows the selected URL. Closing stdin
// lets the helper dispose its listener and temporary file on every exit path.
struct CachedMovie: View {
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
                let helper = Process(), input = Pipe(), output = Pipe()
                let root = AppPaths.current.cache
                try FileManager.default.createDirectory(at:root,withIntermediateDirectories:true)
                helper.executableURL = Bundle.main.url(forAuxiliaryExecutable:"vesper-sources")
                helper.environment = ["HOME":root.path,"TMPDIR":root.path,"VESPER_CATALOG_CACHE":root.path]
                helper.currentDirectoryURL = root
                helper.standardInput = input
                helper.standardOutput = output
                helper.standardError = FileHandle.nullDevice
                try helper.run()
                defer { try? input.fileHandleForWriting.close() }
                try input.fileHandleForWriting.write(contentsOf:JSONEncoder().encode(Lookup(op:"rewind",url:url))+Data([10]))
                for try await line in output.fileHandleForReading.bytes.lines {
                    try Task.checkCancellation()
                    let response = try JSONDecoder().decode(Lookup.Result.self,from:Data(line.utf8))
                    guard let path=response.path, let local=URL(string:path),
                          local.scheme=="http", local.host=="127.0.0.1", local.port != nil else { break }
                    address = local
                    while helper.isRunning { try await Task.sleep(for:.seconds(1)) }
                    break
                }
            } catch {}
            if !Task.isCancelled { direct = true }
        }
    }
}
