import Foundation

// Drive the same process routing and decoder as Overview, with a fixture engine.
@main struct SourceChecks {
    struct Request:Decodable {
        let op:String?
        let cancel:Bool?
        let selected:Stream?
        let download:Bool?
    }
    struct Reply:Encodable { let sources:[Stream] }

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
        do {
            if let op=input.op,op != "prepare" {
                let item=FilmInfo(id:"zona/movies/test",title:"Test",original:"",poster:"",backdrop:"",overview:"",
                                  series:false,anime:op=="sources",year:2021,episodes:0,season:0,liberty:0,shiki:0,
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
            let info=FilmInfo(id:"/movies/test",title:"Test",original:"",poster:"",backdrop:"",overview:"",
                                  series:false,anime:false,year:2021,episodes:0,season:0,liberty:0,shiki:0,
                                  minutes:150,rating:0,genres:[],countries:[])
            let rows:[Stream]
            if let row=input.selected {
                let mark=Mark(film:Film(id:info.id,title:info.title,year:info.year,poster:nil,info:info),season:1,episode:1)
                rows=[try await row.prepared(for:mark,download:input.download ?? false)]
            } else {
                rows=try await Lookup(op:"sources",film:info).run().sources ?? []
            }
            print(String(decoding:try JSONEncoder().encode(Reply(sources:rows)),as:UTF8.self))
        } catch {
            print(#"{"error":"unavailable"}"#)
        }
    }
}
