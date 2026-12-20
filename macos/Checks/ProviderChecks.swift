import Foundation

// Drive the same process routing and decoder as Overview, with a fixture engine.
@main struct SourceChecks {
    struct Request:Decodable {
        let selected:Stream?
        let download:Bool?
    }
    struct Reply:Encodable { let sources:[Stream] }

    static func main() async throws {
        let input=try JSONDecoder().decode(Request.self,from:FileHandle.standardInput.readDataToEndOfFile())
        do {
            let rows:[Stream]
            if let row=input.selected {
                rows=[try await row.prepared(download:input.download ?? false)]
            } else {
                let film=FilmInfo(id:"/movies/test",title:"Test",original:"",poster:"",backdrop:"",overview:"",
                                  series:false,anime:false,year:2021,episodes:0,season:0,liberty:0,shiki:0,
                                  minutes:150,rating:0,genres:[],countries:[])
                rows=try await Lookup(op:"sources",film:film).run().sources ?? []
            }
            print(String(decoding:try JSONEncoder().encode(Reply(sources:rows)),as:UTF8.self))
        } catch {
            print(#"{"error":"unavailable"}"#)
        }
    }
}
