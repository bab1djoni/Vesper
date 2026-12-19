import SwiftUI

private final class FileTransfer:NSObject,URLSessionDataDelegate,@unchecked Sendable {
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
    func urlSession(_ session:URLSession,dataTask:URLSessionDataTask,didReceive data:Data){
        do {
            guard let http=dataTask.response as? HTTPURLResponse,http.statusCode==200,
                http.mimeType != "text/html",size+Int64(data.count) <= 64<<30 else {throw URLError(.badServerResponse)}
            if url.scheme=="https" && signature.count<16 {
                signature.append(data.prefix(16-signature.count))
                if signature.count==16 {
                    let isWebM=signature.starts(with:[0x1a,0x45,0xdf,0xa3])
                    let isMP4=signature[4..<8].elementsEqual("ftyp".utf8)
                    guard url.pathExtension.lowercased()=="webm" ? isWebM : isMP4 else {throw URLError(.cannotDecodeContentData)}
                }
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
    var bytes:Int64=0
    var total:Int64=0
    var file:URL?
    var task:Task<Void,Never>?
    var engine:EngineProcess?
    var scratch:URL?
    init(_ title:String,key:String){self.title=title;self.key=key}
    func cancel(){
        task?.cancel();engine?.stop()
        if let scratch {try? FileManager.default.removeItem(at:scratch)}
    }
    func update(_ n:Int64,_ length:Int64) {
        bytes=n;total=length
        state=ByteCountFormatter.string(fromByteCount:n,countStyle:.file)
        if length>0 {state+=" из "+ByteCountFormatter.string(fromByteCount:length,countStyle:.file)}
    }
}

@Observable @MainActor final class Transfers {
    var jobs=[Job]()
    var running:Int { jobs.filter{$0.task != nil}.count }
    func stopAll(){for job in jobs where job.task != nil {job.cancel()}}
    func save(_ mark:Mark,url:URL,key:String,folder:URL,engine:EngineProcess?=nil) {
        let identifier=mark.id+key
        if jobs.contains(where:{$0.key==identifier && $0.task != nil}){engine?.stop();return}
        let title=[mark.film.title.clean,mark.part].filter{!$0.isEmpty}.joined(separator:" · ")
        let job=Job(title,key:identifier)
        job.engine=engine
        jobs.insert(job,at:0)
        job.task=Task {
            let fm=FileManager.default
            let scratch=folder.appendingPathComponent(".vesper-"+job.id.uuidString)
            defer {job.engine?.stop();job.engine=nil;job.task=nil
                if job.scratch != nil {try? fm.removeItem(at:scratch);job.scratch=nil}
            }
            do {
                try Task.checkCancellation()
                guard AppPaths.current.allowsDownload(to:folder) else {throw URLError(.noPermissionsToReadFile)}
                try fm.createDirectory(at:folder,withIntermediateDirectories:true)
                try fm.createDirectory(at:scratch,withIntermediateDirectories:false)
                job.scratch=scratch
                let temp=scratch.appendingPathComponent("video.part")
                let raw=engine != nil && url.pathExtension=="m3u8" ? URL(string:String(url.absoluteString.dropLast("/index.m3u8".count))) ?? url : url
                let ext=raw.pathExtension.lowercased()
                let format=["mkv","mp4","m4v","webm","avi","ts","m2ts","mov","mpg","mpeg"].contains(ext) ? ext : "mp4"
                guard raw.scheme=="https" || engine != nil && raw.host=="127.0.0.1" else {throw URLError(.badURL)}
                if ext=="m3u8" {
                    let result=try await Lookup(op:"save",url:raw,file:temp.path).run(directory:scratch) { r in
                        if let bytes=r.bytes {await job.update(bytes,0)}
                    }
                    guard result.done==true else {throw URLError(.cannotCreateFile)}
                }else{
                    let download=try FileTransfer(raw,to:temp){n,length in Task{@MainActor in if job.task != nil {job.update(n,length)}}}
                    try await download.start()
                }
                try Task.checkCancellation()
                let safe=String(title.replacingOccurrences(of:"[/\\\\:\\x00-\\x1f]",with:"-",options:.regularExpression).prefix(70))
                var target=folder.appendingPathComponent(safe+"."+format)
                var n=1
                while fm.fileExists(atPath:target.path){n+=1;target=folder.appendingPathComponent(safe+" (\(n))."+format)}
                try fm.moveItem(at:temp,to:target)
                job.file=target;job.state="Загружено"
            }catch{job.state=Task.isCancelled ? "Отменено":"Не удалось скачать видео"}
        }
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
                    dialog.message = AppPaths.current.installed ? "Выберите папку внутри «Загрузок»" : "Выберите папку в каталоге Vesper"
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
                            if job.task != nil && job.total>0 {ProgressView(value:Double(job.bytes)/Double(job.total))}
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
