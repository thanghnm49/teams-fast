import Foundation
import CryptoKit

public enum CacheProtectorError: Error, Equatable, Sendable {
    case invalidKeyLength
    case unsupportedPayload
    case authenticationFailed
}

/// Symmetric protection for data written to the local cache (port of ICacheProtector).
public protocol CacheProtector: Sendable {
    func protect(_ plaintext: Data) throws -> Data
    func unprotect(_ protectedData: Data) throws -> Data
}

/// AES-256-GCM protection for cached rows. Layout: version(1) | nonce(12) | tag(16) | ciphertext, the same as the desktop cache.
/// The key comes from a `KeyStore` and is never written to disk by this type.
public struct AESGCMCacheProtector: CacheProtector {
    private static let version: UInt8 = 1
    private static let nonceSize = 12
    private static let tagSize = 16

    private let key: SymmetricKey

    public init(key: Data) throws {
        guard key.count == 32 else { throw CacheProtectorError.invalidKeyLength }
        self.key = SymmetricKey(data: key)
    }

    public static func generateKey() -> Data {
        SymmetricKey(size: .bits256).withUnsafeBytes { Data($0) }
    }

    public func protect(_ plaintext: Data) throws -> Data {
        let box = try AES.GCM.seal(plaintext, using: key)
        var output = Data()
        output.reserveCapacity(1 + Self.nonceSize + Self.tagSize + plaintext.count)
        output.append(Self.version)
        output.append(contentsOf: box.nonce)
        output.append(box.tag)
        output.append(box.ciphertext)
        return output
    }

    public func unprotect(_ protectedData: Data) throws -> Data {
        let bytes = [UInt8](protectedData)
        let header = 1 + Self.nonceSize + Self.tagSize
        guard bytes.count >= header, bytes[0] == Self.version else {
            throw CacheProtectorError.unsupportedPayload
        }

        let nonceBytes = Data(bytes[1..<(1 + Self.nonceSize)])
        let tagBytes = Data(bytes[(1 + Self.nonceSize)..<header])
        let ciphertext = Data(bytes[header...])
        do {
            let nonce = try AES.GCM.Nonce(data: nonceBytes)
            let box = try AES.GCM.SealedBox(nonce: nonce, ciphertext: ciphertext, tag: tagBytes)
            return try AES.GCM.open(box, using: key)
        } catch {
            throw CacheProtectorError.authenticationFailed
        }
    }
}
