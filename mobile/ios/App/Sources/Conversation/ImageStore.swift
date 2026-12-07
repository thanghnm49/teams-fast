import Foundation
import CryptoKit
import ImageIO
import TFStorage

#if canImport(UIKit)
import UIKit

/// Inline message images: an in-memory cache (NSCache), an encrypted disk cache (the same AES-GCM protector as the message cache,
/// so no picture is ever written in the clear), and a memo of pixel sizes so a row keeps its height when its picture is
/// decoded, evicted and realized again.
///
/// Downloads go through `GraphClient.getContent`, which attaches the token only on graph.microsoft.com hops.
final class ImageStore: @unchecked Sendable {
    typealias Loader = @Sendable (URL, Int) async throws -> Data

    static let maxDownloadBytes = 12 * 1024 * 1024
    static let maxPixel = 1400
    static let retryAfterFailure: TimeInterval = 60

    private let loader: Loader
    private let directory: URL?
    private let protector: CacheProtector?
    private let memory = NSCache<NSString, UIImage>()
    private let lock = NSLock()
    private var sizes: [String: (width: Int, height: Int)] = [:]
    private var inflight: [String: Task<UIImage?, Never>] = [:]
    private var failures: [String: Date] = [:]

    init(loader: @escaping Loader, directory: URL?, protector: CacheProtector?) {
        self.loader = loader
        self.directory = directory
        self.protector = protector
        memory.countLimit = 150
        memory.totalCostLimit = 96 * 1024 * 1024
        if let directory {
            try? FileManager.default.createDirectory(at: directory, withIntermediateDirectories: true)
        }
    }

    // MARK: Synchronous lookups (used while a row is built)

    func cachedImage(_ key: String) -> UIImage? {
        memory.object(forKey: key as NSString)
    }

    func pixelSize(_ key: String) -> (width: Int, height: Int)? {
        lock.lock(); defer { lock.unlock() }
        return sizes[key]
    }

    // MARK: Loading

    func image(for key: String, url: URL) async -> UIImage? {
        if let hit = cachedImage(key) { return hit }
        switch claim(key: key, url: url) {
        case .blocked:
            return nil
        case .join(let task), .started(let task):
            let result = await task.value
            finish(key: key, success: result != nil)
            return result
        }
    }

    private enum Claim {
        case blocked
        case join(Task<UIImage?, Never>)
        case started(Task<UIImage?, Never>)
    }

    private func claim(key: String, url: URL) -> Claim {
        lock.lock(); defer { lock.unlock() }
        if let existing = inflight[key] { return .join(existing) }
        if let failed = failures[key], Date().timeIntervalSince(failed) < Self.retryAfterFailure { return .blocked }
        let task = Task<UIImage?, Never> { [self] in await self.fetch(key: key, url: url) }
        inflight[key] = task
        return .started(task)
    }

    private func finish(key: String, success: Bool) {
        lock.lock(); defer { lock.unlock() }
        inflight[key] = nil
        if success {
            failures[key] = nil
        } else {
            failures[key] = Date()
        }
    }

    private func fetch(key: String, url: URL) async -> UIImage? {
        if let data = readDisk(key), let image = decode(data, key: key) {
            return image
        }
        do {
            let data = try await loader(url, Self.maxDownloadBytes)
            guard let image = decode(data, key: key) else { return nil }
            writeDisk(key, data)
            return image
        } catch {
            return nil
        }
    }

    private func decode(_ data: Data, key: String) -> UIImage? {
        guard let image = Self.downsample(data, maxPixel: Self.maxPixel), let cg = image.cgImage else { return nil }
        remember(key: key, width: cg.width, height: cg.height)
        memory.setObject(image, forKey: key as NSString, cost: cg.width * cg.height * 4)
        return image
    }

    private func remember(key: String, width: Int, height: Int) {
        lock.lock(); defer { lock.unlock() }
        sizes[key] = (width, height)
    }

    static func downsample(_ data: Data, maxPixel: Int) -> UIImage? {
        let sourceOptions = [kCGImageSourceShouldCache: false] as CFDictionary
        guard let source = CGImageSourceCreateWithData(data as CFData, sourceOptions) else { return nil }
        let options = [
            kCGImageSourceCreateThumbnailFromImageAlways: true,
            kCGImageSourceCreateThumbnailWithTransform: true,
            kCGImageSourceShouldCacheImmediately: true,
            kCGImageSourceThumbnailMaxPixelSize: maxPixel,
        ] as CFDictionary
        guard let cg = CGImageSourceCreateThumbnailAtIndex(source, 0, options) else { return nil }
        return UIImage(cgImage: cg)
    }

    // MARK: Encrypted disk cache

    private func fileURL(_ key: String) -> URL? {
        guard let directory else { return nil }
        let digest = SHA256.hash(data: Data(key.utf8)).map { String(format: "%02x", $0) }.joined()
        return directory.appendingPathComponent(digest + ".img")
    }

    private func readDisk(_ key: String) -> Data? {
        guard let url = fileURL(key), let protector, let stored = try? Data(contentsOf: url) else { return nil }
        return try? protector.unprotect(stored)
    }

    private func writeDisk(_ key: String, _ data: Data) {
        guard let url = fileURL(key), let protector, let sealed = try? protector.protect(data) else { return }
        try? sealed.write(to: url, options: .atomic)
    }

    /// Removes every cached picture of this account (sign-out).
    func removeAll() {
        memory.removeAllObjects()
        if let directory { try? FileManager.default.removeItem(at: directory) }
    }
}
#endif
