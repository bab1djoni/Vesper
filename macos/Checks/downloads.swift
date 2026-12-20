import Foundation

@main struct DownloadCheck {
    @MainActor static func main() async throws {
        let job=Job("Test",key:"test")
        job.update(1,2)
        job.finalizing()
        job.update(2,2)
        precondition(job.state=="Сохранение файла…" && job.bytes==1)
        print("PASS late progress during finalization")
        precondition(DownloadSpace.allows(free:100,bytes:100))
        precondition(!DownloadSpace.allows(free:99,bytes:100))
        precondition(!DownloadSpace.allows(free:104,bytes:100,remux:true))
        let failed=Job("Test",key:"disk")
        failed.finish(error:CocoaError(.fileWriteOutOfSpace))
        precondition(failed.state=="Недостаточно места на диске")
        print("PASS download and remux disk checks")
        let limit:Int64 = 64 << 30
        let torrent = URL(string:"http://127.0.0.1:12345/video.mkv")!
        let direct = URL(string:"https://example.org/video.mp4")!
        precondition(FileTransfer.allows(torrent, bytes:limit+1, expected:limit+1))
        precondition(!FileTransfer.allows(torrent, bytes:limit+2, expected:limit+1))
        precondition(!FileTransfer.allows(torrent, bytes:limit+1, expected:-1))
        precondition(FileTransfer.allows(direct, bytes:limit, expected:limit))
        precondition(!FileTransfer.allows(direct, bytes:limit+1, expected:-1))
        precondition(!FileTransfer.allows(direct, bytes:1, expected:limit+1))
        print("PASS torrent and direct download limits")

        let video = URL(fileURLWithPath:CommandLine.arguments[1])
        try await Transfers.validateRemux(video)
        let data = try Data(contentsOf:video)
        let audio = try Data(contentsOf:URL(fileURLWithPath:CommandLine.arguments[2]))
        let bad = video.deletingLastPathComponent().appendingPathComponent(UUID().uuidString+".mp4")
        defer { try? FileManager.default.removeItem(at:bad) }
        for bytes in [data.prefix(16),data.dropLast(),data + Data([0]),audio] {
            try bytes.write(to:bad)
            do {
                try await Transfers.validateRemux(bad)
                fatalError("Accepted invalid video")
            } catch is URLError {}
        }
        print("PASS complete, truncated and audio-only remux")
    }
}
