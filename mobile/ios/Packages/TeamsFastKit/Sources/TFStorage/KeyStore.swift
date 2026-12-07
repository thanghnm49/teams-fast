import Foundation
import Security

public enum KeyStoreError: Error, Equatable, Sendable {
    case keychain(Int32)
    case invalidKey
}

/// Where the 256-bit cache key of an account lives. The key never touches the database or the app's files.
public protocol KeyStore: Sendable {
    /// Returns the key for the account, creating and storing a new random one on first use.
    func key(for accountId: String) throws -> Data

    /// Forgets the account's key. The encrypted cache of that account becomes unreadable (sign-out wipe).
    func deleteKey(for accountId: String) throws
}

/// Keys in memory only. For tests and the debug dev preview.
public final class InMemoryKeyStore: KeyStore, @unchecked Sendable {
    private let lock = NSLock()
    private var keys: [String: Data] = [:]

    public init() {}

    public func key(for accountId: String) throws -> Data {
        lock.lock()
        defer { lock.unlock() }
        if let existing = keys[accountId] {
            return existing
        }
        let created = AESGCMCacheProtector.generateKey()
        keys[accountId] = created
        return created
    }

    public func deleteKey(for accountId: String) throws {
        lock.lock()
        defer { lock.unlock() }
        keys.removeValue(forKey: accountId)
    }
}

/// Keys in the iOS Keychain, readable after the first unlock and never migrated to another device
/// (`kSecAttrAccessibleAfterFirstUnlockThisDeviceOnly`), so the NotificationService extension can use them while the phone is locked.
///
/// `accessGroup` is the full keychain access group (`<team id>.com.teamsfast.app`). When nil the item goes to the app's default group,
/// which is the first `keychain-access-groups` entry of the entitlements, i.e. the same group the extension has.
public final class KeychainKeyStore: KeyStore, Sendable {
    public static let defaultService = "com.teamsfast.cache-key"

    private let service: String
    private let accessGroup: String?

    public init(service: String = KeychainKeyStore.defaultService, accessGroup: String? = nil) {
        self.service = service
        self.accessGroup = accessGroup
    }

    public func key(for accountId: String) throws -> Data {
        if let existing = try read(accountId) {
            return existing
        }

        let created = AESGCMCacheProtector.generateKey()
        var attributes = baseQuery(accountId)
        attributes[kSecValueData as String] = created
        attributes[kSecAttrAccessible as String] = kSecAttrAccessibleAfterFirstUnlockThisDeviceOnly
        let status = SecItemAdd(attributes as CFDictionary, nil)
        if status == errSecSuccess {
            return created
        }
        if status == errSecDuplicateItem, let existing = try read(accountId) {
            // Another process (the extension) created it first.
            return existing
        }
        throw KeyStoreError.keychain(status)
    }

    public func deleteKey(for accountId: String) throws {
        let status = SecItemDelete(baseQuery(accountId) as CFDictionary)
        if status != errSecSuccess && status != errSecItemNotFound {
            throw KeyStoreError.keychain(status)
        }
    }

    private func baseQuery(_ accountId: String) -> [String: Any] {
        var query: [String: Any] = [
            kSecClass as String: kSecClassGenericPassword,
            kSecAttrService as String: service,
            kSecAttrAccount as String: accountId,
        ]
        if let accessGroup {
            query[kSecAttrAccessGroup as String] = accessGroup
        }
        return query
    }

    private func read(_ accountId: String) throws -> Data? {
        var query = baseQuery(accountId)
        query[kSecReturnData as String] = true
        query[kSecMatchLimit as String] = kSecMatchLimitOne
        var result: CFTypeRef?
        let status = SecItemCopyMatching(query as CFDictionary, &result)
        if status == errSecItemNotFound {
            return nil
        }
        guard status == errSecSuccess else {
            throw KeyStoreError.keychain(status)
        }
        guard let data = result as? Data, data.count == 32 else {
            throw KeyStoreError.invalidKey
        }
        return data
    }
}
