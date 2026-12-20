import Foundation

// A request leases one child until the final frame. Cancelling it cannot
// interrupt a different request, even if a timeout fires during handoff.
final class EngineSession: @unchecked Sendable {
    private actor Pool {
        static let shared = Pool()
        var idle: [UUID: EngineSession] = [:]

        func take() throws -> EngineSession {
            while let key = idle.keys.first, let worker = idle.removeValue(forKey: key) {
                if worker.process.isRunning { return worker }
            }
            return try EngineSession()
        }

        func park(_ session: EngineSession) {
            guard idle.count < 4, session.process.isRunning else { session.stop(); return }
            let key = UUID()
            idle[key] = session
            Task {
                try? await Task.sleep(for: .seconds(15))
                idle.removeValue(forKey: key)?.stop()
            }
        }
    }

    private let process = Process(), input = Pipe(), output = Pipe()
    private init() throws {
        let root = AppPaths.current.data, cache = AppPaths.current.cache
        try FileManager.default.createDirectory(at: root, withIntermediateDirectories: true)
        try FileManager.default.createDirectory(at: cache, withIntermediateDirectories: true)
        guard let helper = Bundle.main.url(forAuxiliaryExecutable: "vesper-engine") else {
            throw URLError(.fileDoesNotExist)
        }
        process.executableURL = helper
        process.arguments = ["session-v1"]
        process.standardInput = input
        process.standardOutput = output
        process.standardError = FileHandle.nullDevice
        process.currentDirectoryURL = root
        process.environment = ["TMPDIR":root.path, "HOME":root.path, "VESPER_CATALOG_CACHE":cache.path, "LANG":"ru_RU.UTF-8"]
        try process.run()
    }

    private func stop() {
        if process.isRunning { process.terminate() }
    }

    private final class Lease: @unchecked Sendable {
        private let lock = NSLock()
        private var session: EngineSession?
        init(_ worker: EngineSession) { session = worker }
        func finish(cancel: Bool) {
            lock.lock()
            defer { lock.unlock() }
            if cancel { session?.stop() }
            session = nil
        }
    }

    static func single<Request: Encodable>(_ command: Request, timeout: Int = 6) async throws -> Data {
        var reply: Data?
        try await request(JSONEncoder().encode(command), timeout: timeout) { bytes in
            guard reply == nil else { throw URLError(.cannotParseResponse) }
            reply = bytes
        }
        guard let reply else { throw URLError(.cannotParseResponse) }
        return reply
    }

    static func request(_ body: Data, timeout: Int = 40, receive: (Data) async throws -> Void) async throws {
        try Task.checkCancellation()
        guard body.count <= 16 << 20 else { throw URLError(.dataLengthExceedsMaximum) }
        let worker = try await Pool.shared.take()
        let lease = Lease(worker)
        let deadline = DispatchWorkItem { lease.finish(cancel: true) }
        DispatchQueue.global().asyncAfter(deadline: .now() + .seconds(timeout), execute: deadline)
        do {
            try await withTaskCancellationHandler {
                try Task.checkCancellation()
                var frame = Data(count: 4)
                withUnsafeBytes(of: UInt32(body.count).bigEndian) { frame.append(contentsOf: $0) }
                frame.append(body)
                try worker.input.fileHandleForWriting.write(contentsOf: frame)
                for try await line in worker.output.fileHandleForReading.bytes.lines {
                    try Task.checkCancellation()
                    if line == #"{"end":true}"# { return }
                    guard line.utf8.count <= 16 << 20 else { throw URLError(.dataLengthExceedsMaximum) }
                    try await receive(Data(line.utf8))
                }
                throw URLError(.cannotParseResponse)
            } onCancel: { lease.finish(cancel: true) }
            deadline.cancel()
            lease.finish(cancel: false)
            try Task.checkCancellation()
            await Pool.shared.park(worker)
        } catch {
            deadline.cancel()
            lease.finish(cancel: true)
            try Task.checkCancellation()
            throw error
        }
    }
}
