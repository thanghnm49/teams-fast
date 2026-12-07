import Foundation
import TFCore
import TFGraph

/// Batches presence lookups (getPresencesByUserId, at most 650 ids per request) for the users currently visible in the UI.
/// Polls only while the app is in the foreground; there is no presence push.
public actor PresenceTracker {
    private let source: DirectorySource
    private let interval: TimeInterval
    private let sleep: GraphClient.Sleep

    private var watched: [String: String] = [:]
    private var known: [String: PresenceInfo] = [:]
    private var subscribers: [UUID: AsyncStream<[PresenceInfo]>.Continuation] = [:]
    private var loop: Task<Void, Never>?
    private var loopGeneration = 0
    private var foreground = true
    /// False after Graph refused presence (403): Presence.Read.All is not granted.
    public private(set) var isEnabled = true

    public init(source: DirectorySource, interval: TimeInterval = 60, sleep: @escaping GraphClient.Sleep = GraphClient.systemSleep) {
        self.source = source
        self.interval = interval
        self.sleep = sleep
    }

    /// Presence updates, as batches of the people whose presence was just read.
    public func updates() -> AsyncStream<[PresenceInfo]> {
        let id = UUID()
        let (stream, continuation) = AsyncStream<[PresenceInfo]>.makeStream(of: [PresenceInfo].self, bufferingPolicy: .unbounded)
        subscribers[id] = continuation
        continuation.onTermination = { [weak self] _ in
            Task { await self?.removeSubscriber(id) }
        }
        return stream
    }

    private func removeSubscriber(_ id: UUID) {
        subscribers.removeValue(forKey: id)
    }

    /// Adds people to the watch list and reads their presence soon.
    public func watch(_ userIds: [String]) {
        var added = false
        for id in userIds where !id.isEmpty {
            let key = id.lowercased()
            if watched[key] == nil {
                watched[key] = id
                added = true
            }
        }
        if added, loop != nil {
            restartLoop()
        }
    }

    /// Replaces the watch list (the people on screen now).
    public func setWatched(_ userIds: [String]) {
        let keys = Set(userIds.filter { !$0.isEmpty }.map { $0.lowercased() })
        let before = Set(watched.keys)
        watched = [:]
        for id in userIds where !id.isEmpty {
            watched[id.lowercased()] = id
        }
        if !keys.isSubset(of: before), loop != nil {
            restartLoop()
        }
    }

    public func presence(for userId: String) -> PresenceInfo? {
        known[userId.lowercased()]
    }

    public func setForeground(_ value: Bool) {
        guard foreground != value else { return }
        foreground = value
        if value, loop != nil {
            restartLoop()
        }
    }

    public func start() {
        guard loop == nil else { return }
        restartLoop()
    }

    public func stop() {
        loop?.cancel()
        loop = nil
        loopGeneration += 1
    }

    /// One lookup of everything watched. Throws what Graph throws, except that a 403 disables presence.
    @discardableResult
    public func refreshOnce() async throws -> [PresenceInfo] {
        guard isEnabled, !watched.isEmpty else { return [] }
        let ids = Array(watched.values)
        do {
            let result = try await source.presences(userIds: ids)
            let list = result.compactMap { GraphMapper.toPresence($0) }
            for item in list {
                known[item.userId.lowercased()] = item
            }
            if !list.isEmpty {
                for continuation in subscribers.values {
                    continuation.yield(list)
                }
            }
            return list
        } catch let error as GraphServiceError where error.isForbidden {
            isEnabled = false
            return []
        }
    }

    private func restartLoop() {
        loop?.cancel()
        loopGeneration += 1
        let generation = loopGeneration
        loop = Task { [weak self] in
            await self?.run(generation: generation)
        }
    }

    private func run(generation: Int) async {
        while !Task.isCancelled && generation == loopGeneration {
            if foreground {
                do {
                    try await refreshOnce()
                } catch is CancellationError {
                    return
                } catch {
                    // Offline or sign-in needed: try again at the next interval.
                }
            }
            if Task.isCancelled || generation != loopGeneration { return }
            do {
                try await sleep(interval)
            } catch {
                return
            }
        }
    }
}
