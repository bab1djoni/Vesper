import AVFoundation
import SwiftUI

enum DownloadSpace {
    static func allows(free:Int64, bytes:Int64, remux:Bool=false) -> Bool {
        guard free>=0,bytes>=0 else {return false}
        let result=PlaybackCore.call("downloads.space",["free":free,"bytes":bytes,"remux":remux])
        return result["allowed"] as? Bool == true
    }

    static func require(_ folder:URL, bytes:Int64, remux:Bool=false) throws {
        // Some network volumes do not report available space.
        let volume=URL(fileURLWithPath:folder.path,isDirectory:true)
        guard let free=try? volume.resourceValues(forKeys:[.volumeAvailableCapacityKey]).volumeAvailableCapacity,free>=0 else {return}
        if !allows(free:Int64(free),bytes:bytes,remux:remux){throw CocoaError(.fileWriteOutOfSpace)}
    }
}

final class FileTransfer:NSObject,URLSessionDataDelegate,@unchecked Sendable {
    private let folder:URL
    private let file:FileHandle
    private let url:URL
    private let progress:@Sendable(Int64,Int64)->Void
    private var completion:CheckedContinuation<Void,Error>?
    private var size:Int64=0
    private var signature=Data()
    private var last=Date.distantPast
    private var error:Error?
    init(_ url:URL,to target:URL,progress:@escaping @Sendable(Int64,Int64)->Void)throws{
        self.url=url;self.progress=progress
        folder=target.deletingLastPathComponent()
        try Data().write(to:target,options:.withoutOverwriting)
        file=try FileHandle(forWritingTo:target)
    }
    func start() async throws {
        let config=URLSessionConfiguration.ephemeral
        config.timeoutIntervalForRequest=60
        config.urlCache=nil
        let session=URLSession(configuration:config,delegate:self,delegateQueue:nil)
        defer {session.invalidateAndCancel();try? file.close()}
        let task=session.dataTask(with:url)
        try await withTaskCancellationHandler {
            try await withCheckedThrowingContinuation { (c:CheckedContinuation<Void,Error>) in
                completion=c
                task.resume()
                if Task.isCancelled { task.cancel() }
            }
        } onCancel:{task.cancel()}
    }
    func urlSession(_ session:URLSession,task:URLSessionTask,willPerformHTTPRedirection response:HTTPURLResponse,newRequest request:URLRequest,completionHandler:@escaping(URLRequest?)->Void) {
        completionHandler(request.url?.scheme=="https" && request.url?.host==url.host ? request:nil)
    }
    private static let directLimit = (PlaybackCore.call("downloads.limits")["direct"] as? NSNumber)?.int64Value ?? 0

    static func allows(_ url:URL, bytes:Int64, expected:Int64) -> Bool {
        if url.scheme=="http", url.host=="127.0.0.1", expected>0 {
            return bytes <= expected
        }
        return bytes <= directLimit && expected <= directLimit
    }
    func urlSession(_ session:URLSession,dataTask:URLSessionDataTask,didReceive response:URLResponse,
                    completionHandler:@escaping(URLSession.ResponseDisposition)->Void) {
        do {
            guard let http=response as? HTTPURLResponse,http.statusCode==200,
                  Self.allows(url,bytes:0,expected:http.expectedContentLength) else {throw URLError(.badServerResponse)}
            try DownloadSpace.require(folder,bytes:max(0,http.expectedContentLength))
            completionHandler(.allow)
        } catch {self.error=error;completionHandler(.cancel)}
    }
    func urlSession(_ session:URLSession,dataTask:URLSessionDataTask,didReceive data:Data){
        do {
            guard let http=dataTask.response as? HTTPURLResponse,http.statusCode==200,
                http.mimeType != "text/html",
                Self.allows(url,bytes:size+Int64(data.count),expected:http.expectedContentLength)
                else {throw URLError(.badServerResponse)}
            if url.scheme=="https" && signature.count<16 {
                signature.append(data.prefix(16-signature.count))
                if signature.count==16 {
                    let isWebM=signature.starts(with:[0x1a,0x45,0xdf,0xa3])
                    let isMP4=signature[4..<8].elementsEqual("ftyp".utf8)
                    guard url.pathExtension.lowercased()=="webm" ? isWebM : isMP4 else {throw URLError(.cannotDecodeContentData)}
                }
            }
            if http.expectedContentLength<=0 && (size==0 || size >> 22 != (size+Int64(data.count)) >> 22) {
                try DownloadSpace.require(folder,bytes:0)
            }
            try file.write(contentsOf:data)
            size+=Int64(data.count)
            if Date().timeIntervalSince(last)>0.3 {
                progress(size,http.expectedContentLength);last=Date()
            }
        } catch {self.error=error;dataTask.cancel()}
    }
    func urlSession(_ session:URLSession,task:URLSessionTask,didCompleteWithError failure:Error?) {
        let expected=task.response?.expectedContentLength ?? -1
        if let e=error ?? failure {completion?.resume(throwing:e)}
        else if size<1024 || expected>0 && size != expected {completion?.resume(throwing:URLError(.cannotDecodeContentData))}
        else {progress(size,expected);completion?.resume()}
        completion=nil
    }
}

@Observable @MainActor final class Job:Identifiable {
    let id=UUID()
    let title:String
    let key:String
    var state="Подключение…"
    private var phase = "Preparing"
    var percent = 0.0
    var bytes:Int64=0
    var total:Int64=0
    var file:URL?
    var task:Task<Void,Never>?
    var engine:EngineProcess?
    var remuxer:Process?
    var scratch:URL?
    init(_ title:String,key:String){self.title=title;self.key=key}
    func cancel(){
        task?.cancel();engine?.stop()
        if let remuxer,remuxer.isRunning {remuxer.terminate()}
        // App termination need not wait for the task's defer to run.
        if let scratch {try? FileManager.default.removeItem(at:scratch)}
    }
    private func transition(_ next:String,_ received:Int64=0,_ expected:Int64=0) -> [String:Any]? {
        let reply = PlaybackCore.call("downloads.transition",[
            "state":phase,"next":next,"received":received,"total":expected
        ])
        guard reply["accepted"] as? Bool == true else {return nil}
        phase = next
        return reply
    }
    func finalizing() {
        if transition("Finalizing") != nil { state="Сохранение файла…" }
    }
    func finish(at target:URL?=nil, error:Error?=nil) {
        let next = target != nil ? "Completed" : (Task.isCancelled ? "Canceled":"Failed")
        guard transition(next) != nil else { return }
        file = target
        state = target != nil ? "Загружено" : (Task.isCancelled ? "Отменено":"Не удалось скачать видео")
        if next=="Failed",let issue=error as? CocoaError,issue.code == .fileWriteOutOfSpace {
            state="Недостаточно места на диске"
        }
    }
    func update(_ n:Int64,_ length:Int64) {
        guard let reply=transition("Downloading",n,length) else {return}
        guard let received=reply["received"] as? NSNumber,let expected=reply["total"] as? NSNumber,
              let ratio=reply["percent"] as? NSNumber else {return}
        bytes=received.int64Value
        total=expected.int64Value
        percent=ratio.doubleValue
        state=ByteCountFormatter.string(fromByteCount:bytes,countStyle:.file)
        if total>0 {state+=" из "+ByteCountFormatter.string(fromByteCount:total,countStyle:.file)}
    }
}

@Observable @MainActor final class Transfers {
    var jobs=[Job]()
    var running:Int { jobs.filter{$0.task != nil}.count }
    func stopAll(){for job in jobs where job.task != nil {job.cancel()}}
    func save(_ mark:Mark,url:URL,key:String,folder:URL,height:Int=0,engine:EngineProcess?=nil) {
        let admission=PlaybackCore.call("downloads.begin",[
            "torrent":engine != nil,"film":mark.film.id,"season":mark.season,"episode":mark.episode,
            "source":key,"active":jobs.compactMap { $0.task != nil ? $0.key : nil }
        ])
        guard admission["accepted"] as? Bool == true,let identifier=admission["key"] as? String else {
            engine?.stop()
            return
        }
        let title=[mark.film.title.clean,mark.part].filter{!$0.isEmpty}.joined(separator:" · ")
        let job=Job(title,key:identifier)
        job.engine=engine
        jobs.insert(job,at:0)
        job.task=Task {
            let fm=FileManager.default
            let scratch=folder.appendingPathComponent(".vesper-"+job.id.uuidString)
            defer {job.engine?.stop();job.engine=nil;job.task=nil}
            do {
                try Task.checkCancellation()
                guard AppPaths.current.allowsDownload(to:folder) else {throw URLError(.noPermissionsToReadFile)}
                try fm.createDirectory(at:folder,withIntermediateDirectories:true)
                try fm.createDirectory(at:scratch,withIntermediateDirectories:false)
                job.scratch=scratch
                defer {try? fm.removeItem(at:scratch); job.scratch=nil}
                let temp=scratch.appendingPathComponent("video.part")
                let raw=url
                let ext=raw.pathExtension.lowercased()
                let format=["mkv","mp4","m4v","webm","avi","ts","m2ts","mov","mpg","mpeg"].contains(ext) ? ext : "mp4"
                guard raw.scheme=="https" || engine != nil && raw.scheme=="http" && raw.host=="127.0.0.1" else {throw URLError(.badURL)}
                if ext=="m3u8" {
                    try await savePlaylist(raw, height:height, in:scratch, job:job)
                }else{
                    let download=try FileTransfer(raw,to:temp){n,length in Task{@MainActor in if job.task != nil {job.update(n,length)}}}
                    try await download.start()
                    job.finalizing()
                }
                try Task.checkCancellation()
                let safe=String(title.replacingOccurrences(of:"[/\\\\:\\x00-\\x1f]",with:"-",options:.regularExpression).prefix(70))
                var target=folder.appendingPathComponent(safe+"."+format)
                var n=1
                while fm.fileExists(atPath:target.path){n+=1;target=folder.appendingPathComponent(safe+" (\(n))."+format)}
                try fm.moveItem(at:temp,to:target)
                job.finish(at:target)
            }catch{job.finish(error:error)}
        }
    }

    private struct DownloadReply: Decodable {
        let bytes: Int64?
        let done, remux: Bool?
    }

    private func savePlaylist(_ source:URL, height:Int, in folder:URL, job:Job) async throws {
        try DownloadSpace.require(folder,bytes:0)
        let worker=try EngineProcess(directory:folder)
        job.engine=worker
        defer {worker.stop();job.engine=nil}
        try worker.send(["op":"save","origin":source.absoluteString,"height":max(0,height)])
        for try await line in worker.output.fileHandleForReading.bytes.lines {
            try Task.checkCancellation()
            let reply=try JSONDecoder().decode(DownloadReply.self,from:Data(line.utf8))
            if let bytes=reply.bytes {
                job.update(bytes,0)
                if reply.done != true {try DownloadSpace.require(folder,bytes:0)}
            }
            if reply.done == true {
                job.finalizing()
                if reply.remux == true {try await remux(in:folder,job:job)}
                return
            }
        }
        throw URLError(.cannotCreateFile)
    }

    // Only the native libVLC helper reads input.ts. Both filenames are fixed
    // and isolated inside the newly created per-job directory.
    private func remux(in folder:URL,job:Job) async throws {
        let input=folder.appendingPathComponent("input.ts")
        guard let length=try input.resourceValues(forKeys:[.fileSizeKey]).fileSize,length>0 else {throw URLError(.cannotDecodeContentData)}
        try DownloadSpace.require(folder,bytes:Int64(length),remux:true)
        guard let helper=Bundle.main.url(forAuxiliaryExecutable:"vesper-remux") else {throw URLError(.fileDoesNotExist)}
        let process=Process()
        process.executableURL=helper
        process.currentDirectoryURL=folder
        process.environment=["HOME":folder.path,"TMPDIR":folder.path]
        process.standardError=FileHandle.nullDevice
        try process.run()
        job.remuxer=process
        defer {if process.isRunning {process.terminate()};job.remuxer=nil}
        while process.isRunning {try await Task.sleep(for:.milliseconds(100))}
        try Task.checkCancellation()
        guard process.terminationStatus==0 else {throw URLError(.cannotCreateFile)}
        let output=folder.appendingPathComponent("output.mp4")
        try await Self.validateRemux(output)
        try Task.checkCancellation()
        try FileManager.default.moveItem(at:output,to:folder.appendingPathComponent("video.part"))
    }

    nonisolated static func validateRemux(_ output:URL) async throws {
        let invalid = URLError(.cannotDecodeContentData)
        let file = try FileHandle(forReadingFrom:output)
        defer {try? file.close()}
        let end = try file.seekToEnd()
        var offset:UInt64 = 0
        var movie = false, media = false
        while offset < end {
            try Task.checkCancellation()
            try file.seek(toOffset:offset)
            guard let header = try file.read(upToCount:16), header.count >= 8 else {throw invalid}
            let type = String(decoding:header[4..<8],as:UTF8.self)
            var size = header.prefix(4).reduce(UInt64(0)) { ($0 << 8) | UInt64($1) }
            let headerSize:UInt64 = size == 1 ? 16 : 8
            if size == 1 {
                guard header.count == 16 else {throw invalid}
                size = header.suffix(8).reduce(UInt64(0)) { ($0 << 8) | UInt64($1) }
            }
            guard size >= headerSize, size <= end-offset, (offset == 0) == (type == "ftyp") else {throw invalid}
            if type == "ftyp", size-headerSize < 8 {throw invalid}
            if type == "moov" {
                guard !movie, size > headerSize else {throw invalid}
                movie = true
            }
            if type == "mdat", size > headerSize {media = true}
            offset += size
        }
        guard movie, media else {throw invalid}
        let asset = AVURLAsset(url:output)
        guard try await !asset.loadTracks(withMediaType:.video).isEmpty else {throw invalid}
    }
}

struct FolderControls:View {
    @Environment(Library.self) var library
    var body:some View {
        VStack(alignment:.leading,spacing:12) {
            Text(library.folder.path).foregroundStyle(Color.muted).textSelection(.enabled).lineLimit(2)
            HStack {
                Button("Изменить…"){
                    let dialog=NSOpenPanel()
                    dialog.canChooseFiles=false;dialog.canChooseDirectories=true
                    dialog.directoryURL=AppPaths.current.downloadRoot
                    dialog.prompt="Выбрать"
                    dialog.message = AppPaths.current.installed ? "Выберите доступную для записи папку" : "Выберите папку в каталоге Vesper"
                    if dialog.runModal() == .OK,let url=dialog.url?.resolvingSymlinksInPath() {
                        if AppPaths.current.allowsDownload(to:url) {library.folder=url}
                        else {library.issue=dialog.message}
                    }
                }
                Button("По умолчанию"){library.folder=Library.defaultFolder}
                Button("Открыть папку"){
                    do{try FileManager.default.createDirectory(at:library.folder,withIntermediateDirectories:true);NSWorkspace.shared.open(library.folder)}
                    catch{library.issue="Не удалось открыть папку загрузок."}
                }
            }.buttonStyle(ActionStyle())
        }
    }
}
struct TransferList:View {
    @Environment(Transfers.self) var transfers
    @Environment(\.dismiss) var dismiss
    var body:some View {
        VStack(alignment:.leading,spacing:18){
            HStack {
                Text("Загрузки").font(.display(22))
                Spacer()
                Button("Закрыть"){dismiss()}.keyboardShortcut(.cancelAction).buttonStyle(ActionStyle())
            }
            FolderControls()
            Divider()
            if transfers.jobs.isEmpty {ContentUnavailableView("Загрузок пока нет",systemImage:"arrow.down.circle")}
            ScrollView {
                ForEach(transfers.jobs){job in
                    HStack {
                        VStack(alignment:.leading,spacing:7){
                            Text(job.title).font(.headline)
                            Text(job.state).foregroundStyle(Color.muted)
                            if job.task != nil && job.total>0 {ProgressView(value:job.percent,total:100)}
                        }
                        Spacer()
                        if job.task != nil {Button("Отменить"){job.cancel()}}
                        if let file=job.file {Button("Показать в Finder"){NSWorkspace.shared.activateFileViewerSelecting([file])}}
                    }.padding().background(Color.panel,in:.rect(cornerRadius:12))
                }
            }
        }.buttonStyle(ActionStyle()).padding(26).frame(width:680,height:490).background(Color.dusk).preferredColorScheme(.dark)
    }
}
struct Settings:View {
    @Environment(Library.self) var library
    @Binding var showDownloads:Bool
    var body:some View {
        ScrollView{
            VStack(alignment:.leading,spacing:22){
                Text("Настройки").font(.display(26))
                Text("Оформление").font(.title2.bold())
                LazyVGrid(columns:[GridItem(.adaptive(minimum:160))],spacing:12){
                    ForEach(Array(Palette.current.names.enumerated()),id:\.offset){i,name in
                        let p=Palette.current.values[i]
                        Button{library.theme=name}label:{
                            VStack(alignment:.leading,spacing:14){
                                HStack{
                                    ForEach([1,2,3,4],id:\.self){n in Circle().fill(Color(p[n])).frame(width:21,height:21)}
                                    Spacer()
                                    if library.theme==name {Image(systemName:"checkmark.circle.fill").foregroundStyle(Color(p[3]))}
                                }
                                Text(name).font(.headline)
                            }.padding(14).background(Color(p[0]),in:.rect(cornerRadius:13))
                                .overlay{RoundedRectangle(cornerRadius:13).stroke(library.theme==name ? Color.lilac : .white.opacity(0.13))}
                        }.buttonStyle(.plain)
                    }
                }
                Divider()
                Text("Загрузки").font(.title2.bold())
                FolderControls()
                Button("Список загрузок"){showDownloads=true}.buttonStyle(ActionStyle())
                Divider()
                Text("Торренты").font(.title2.bold())
                Switcher(title:"Скрыть раздачи без сидов",on:Binding(get:{library.hideEmpty},set:{library.hideEmpty=$0}))
                Text("При просмотре через торренты другие участники видят ваш IP-адрес.").foregroundStyle(Color.muted)
                Divider()
                Text("Данные приложения").font(.title2.bold())
                Button("Показать в Finder"){NSWorkspace.shared.activateFileViewerSelecting([AppPaths.current.data])}.buttonStyle(ActionStyle())
                Text("Vesper для macOS · Apple Silicon").foregroundStyle(Color.muted)
            }.frame(maxWidth:740,alignment:.leading).padding(32).frame(maxWidth:.infinity,alignment:.leading)
        }
    }
}
