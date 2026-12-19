import Foundation

enum PlaybackCore {
    static func millis(_ seconds: Double) -> Int64 {
        Int64(exactly: (seconds * 1000).rounded()) ?? 0
    }

    static func call(_ op: String, _ fields: [String: Any] = [:]) -> [String: Any] {
        var request = fields
        request["op"] = op
        guard let data = try? JSONSerialization.data(withJSONObject: request),
              let reply = data.withUnsafeBytes({ bytes in
                  vesper_decide(bytes.bindMemory(to: UInt8.self).baseAddress, bytes.count)
              }) else {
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
