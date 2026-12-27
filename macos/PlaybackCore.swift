import Foundation

enum PlaybackCore {
    static func millis(_ seconds: Double) -> Int64 {
        Int64(exactly: (seconds * 1000).rounded()) ?? 0
    }

    static func call(_ op: String, _ fields: [String: Any] = [:], content:Data? = nil) -> [String: Any] {
        var request = fields
        request["op"] = op
        guard let data = try? JSONSerialization.data(withJSONObject: request),
              let reply = data.withUnsafeBytes({ bytes in
                  let input = bytes.bindMemory(to: UInt8.self).baseAddress
                  if let content {
                      return content.withUnsafeBytes { file in
                          vesper_storage_save(input, bytes.count, file.bindMemory(to: UInt8.self).baseAddress, file.count)
                      }
                  }
                  return vesper_decide(input, bytes.count)
              }) else {
            if op.hasPrefix("storage.") { return ["error":"storage"] }
            assertionFailure("Invalid playback request \(op)")
            return [:]
        }
        defer { vesper_release(reply) }
        let bytes = Data(bytes: reply, count: strlen(reply))
        guard let result = try? JSONSerialization.jsonObject(with: bytes) as? [String: Any] else {
            assertionFailure("Invalid playback response \(op)")
            return [:]
        }
        return result
    }
}

final class RequestScope: Sendable {
    private let id = PlaybackCore.call("request.open")["scope"] as! Int

    @discardableResult
    func call(_ action:String, _ key:String, _ fields:[String:Any] = [:]) -> [String:Any] {
        var request = fields
        request["scope"] = id
        request["key"] = key
        return PlaybackCore.call("request."+action,request)
    }

    deinit { call("clear","") }
}

// Native continuations are keyed by Rust ticket. A cancelled view returns
// immediately, even when another view is still waiting for the same task.
actor RequestPool<Output: Sendable> {
    private struct Flight {
        let task: Task<Void,Never>
        var waiters: [UUID:CheckedContinuation<Output,Error>] = [:]
    }
    private var running: [Int:Flight] = [:]
    private let requests = RequestScope()

    func cached(_ key:String) -> String? {
        requests.call("get",key)["payload"] as? String
    }

    func load(_ key:String, refresh:Bool=false, kind:String="",
              decode:@Sendable (String)->Output? = { _ in nil },
              encode:@Sendable @escaping (Output)->String? = { _ in nil },
              fetch:@Sendable @escaping () async throws -> Output) async throws -> Output {
        try Task.checkCancellation()
        let decision = requests.call("begin",key,["refresh":refresh])
        guard let ticket = decision["ticket"] as? Int else {throw URLError(.cannotParseResponse)}
        if let content = decision["payload"] as? String, let value = decode(content) {return value}
        if decision["status"] as? String == "start" {
            running[ticket] = Flight(task: Task {
                let result: Result<Output,Error>
                do {
                    let output = try await fetch()
                    try Task.checkCancellation()
                    result = .success(output)
                } catch { result = .failure(error) }
                guard let flight = running.removeValue(forKey:ticket) else {return}
                var fields:[String:Any] = ["ticket":ticket,"keep":false]
                if case .success(let value) = result, let payload = encode(value) {
                    fields["kind"] = kind
                    fields["platform"] = "mac"
                    fields["keep"] = true
                    fields["payload"] = payload
                }
                requests.call("finish",key,fields)
                for waiter in flight.waiters.values { waiter.resume(with:result) }
            })
        }
        let client=UUID()
        let output:Output = try await withTaskCancellationHandler {
            try await withCheckedThrowingContinuation { continuation in
                guard running[ticket] != nil else {
                    continuation.resume(throwing:URLError(.cannotParseResponse))
                    return
                }
                running[ticket]?.waiters[client] = continuation
            }
        } onCancel: { Task { await self.leave(key,ticket,client) } }
        try Task.checkCancellation()
        return output
    }

    private func leave(_ key:String, _ ticket:Int, _ client:UUID) {
        guard let waiter = running[ticket]?.waiters.removeValue(forKey:client) else {return}
        let result = requests.call("leave",key,["ticket":ticket])
        if result["cancel"] as? Bool == true {
            running.removeValue(forKey:ticket)?.task.cancel()
        }
        waiter.resume(throwing:CancellationError())
    }
}
