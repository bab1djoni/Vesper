import Foundation

// Drive the same process routing and decoder as Overview, with a fixture engine.
@main struct SourceChecks {
    struct Request:Decodable {
        let op:String?
        let cancel:Bool?
        let selected:Stream?
        let download:Bool?
    }
    struct Reply:Encodable { let sources:[Stream]; var previews:[[Stream]]? }
    actor Previews {
        var rows=[[Stream]]()
        func add(_ batch:[Stream]) { rows.append(batch) }
    }

    @MainActor static func checkTorrentProgress() async throws {
        let worker=try EngineProcess(torrent:true)
        defer {worker.stop()}
        try worker.send(["op":"play"])
        var updates=[String]()
        worker.onProgress={updates.append($0)}
        for try await _ in worker.output.fileHandleForReading.bytes.lines {
            print(updates.joined(separator:","))
            return
        }
    }

    @MainActor static func checkProbes() async throws {
        let torrents = Torrents()
        let mark = Mark(film:Film(id:"/movies/test",title:"Test",year:2021,poster:nil),season:1,episode:1)
        torrents.run(mark)
        while torrents.busy { try await Task.sleep(for:.milliseconds(10)) }
        let rows = torrents.list
        precondition(rows.count == 9 && torrents.verified == nil && !torrents.checking)
        torrents.check([rows[0],rows[1]] + rows,for:mark)
        precondition(torrents.checkTotal == 6 && !torrents.busy && torrents.verified?.isEmpty == true)
        while torrents.verified?.isEmpty == true && torrents.checking { try await Task.sleep(for:.milliseconds(10)) }
        precondition(torrents.checking && torrents.verified?.first?.id == "2")
        while torrents.checking { try await Task.sleep(for:.milliseconds(10)) }
        precondition(torrents.checked == 6 && torrents.verified?.map(\.id) == ["2","1"])
        precondition(torrents.status.isEmpty && torrents.list.count == 9)
        torrents.stopChecks()
        precondition(torrents.verified == nil)
        torrents.check(Array(rows.suffix(3)),for:mark)
        try await Task.sleep(for:.milliseconds(550))
        torrents.stopChecks(showAll:false)
        precondition(!torrents.checking && torrents.verified?.isEmpty == true)
        torrents.reset()
        precondition(torrents.verified == nil && torrents.list.isEmpty)
        print("passed")
    }

    static func main() async throws {
        if CommandLine.arguments.count == 2 {
            let data=try Data(contentsOf:URL(fileURLWithPath:CommandLine.arguments[1]))
            let cases=try JSONSerialization.jsonObject(with:data) as! [[String:Any]]
            for item in cases {
                let body=try JSONSerialization.data(withJSONObject:item["request"]!)
                var count=0
                try await EngineSession.request(body) { bytes in
                    let reply=try JSONSerialization.jsonObject(with:bytes) as! NSDictionary
                    precondition(reply.isEqual(item["reply"]!))
                    count+=1
                }
                precondition(count==1)
            }
            return
        }
        let input=try JSONDecoder().decode(Request.self,from:FileHandle.standardInput.readDataToEndOfFile())
        if input.op == "torrent-progress" {
            try await checkTorrentProgress()
            return
        }
        if input.op == "torrent-probes" {
            try await checkProbes()
            return
        }
        do {
            if let op=input.op,op != "prepare" {
                let item=FilmInfo(id:"zona/movies/test",title:"Test",original:"",poster:"",backdrop:"",overview:"",
                                  series:false,anime:op=="sources",year:2021,episodes:0,season:0,liberty:op=="sources" ? 7:0,shiki:0,
                                  minutes:150,rating:0,genres:[],countries:[])
                let task=Task {try await Lookup(op:op,film:item,section:"movies").run()}
                if input.cancel==true {
                    try await Task.sleep(for:.milliseconds(500))
                    task.cancel()
                }
                let result=try await task.value
                switch op {
                case "path":
                    let next=try await Lookup(op:op,film:item,section:"movies").run()
                    precondition(result.path==next.path)
                    print(result.path ?? "")
                case "catalog":print(result.items?.first?.title ?? "")
                case "gallery":print(result.images?.count ?? 0)
                default:print(String(decoding:try JSONEncoder().encode(Reply(sources:result.sources ?? [])),as:UTF8.self))
                }
                return
            }
            let anime=input.selected?.provider=="animego"
            let info=FilmInfo(id:anime ? "/anime/7":"/movies/test",title:"Test",original:"",poster:"",backdrop:"",overview:"",
                                  series:anime,anime:anime,year:2021,episodes:0,season:anime ? 2:0,liberty:anime ? 7:0,shiki:0,
                                  minutes:150,rating:0,genres:[],countries:[])
            let rows:[Stream]
            let previews=Previews()
            if let row=input.selected {
                let mark=Mark(film:info.card,season:anime ? 2:1,episode:anime ? 3:1)
                rows=[try await row.prepared(for:mark,download:input.download ?? false)]
            } else {
                let result=try await Lookup(op:"sources",film:info).run { update in
                    if update.preview==true {await previews.add(update.sources ?? [])}
                }
                rows=result.sources ?? []
            }
            print(String(decoding:try JSONEncoder().encode(Reply(sources:rows,previews:await previews.rows)),as:UTF8.self))
        } catch {
            print(#"{"error":"unavailable"}"#)
        }
    }
}
