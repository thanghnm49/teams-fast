import Foundation
import SwiftUI
import TFCore
import TFGraph
import TFStorage
import TFSync

/// Top-level state: configuration, sign-in, the open account session, account switching.
@MainActor
final class AppModel: ObservableObject {
    enum Phase {
        case starting
        case configurationMissing(String)
        case signedOut
        case session(AccountSession)
    }

    @Published private(set) var phase: Phase = .starting
    @Published private(set) var accounts: [Account] = []
    @Published private(set) var isBusy = false
    @Published private(set) var needsReauthentication = false
    @Published var errorMessage: String?

    private static let lastAccountKey = "lastAccountId"

    private var auth: MSALAuthService?
    private var reauthClaims: String?
    private var sceneIsActive = true
    private var started = false
    private let keyStore: KeyStore = KeychainKeyStore()

    // MARK: Start-up

    func start() async {
        guard !started else { return }
        started = true

        let loaded = AppSettings.load()
        #if DEBUG
        var configIsValid = false
        if case .success = loaded { configIsValid = true }
        if DevPreview.shouldUse(configIsValid: configIsValid) {
            startPreview()
            return
        }
        #endif

        switch loaded {
        case .failure(let error):
            phase = .configurationMissing(error.message)
        case .success(let config):
            do {
                auth = try MSALAuthService(config: config)
            } catch {
                phase = .configurationMissing("The sign-in library could not start: \(error.localizedDescription)")
                return
            }
            refreshAccounts()
            let last = UserDefaults.standard.string(forKey: Self.lastAccountKey)
            if let account = accounts.first(where: { $0.id == last }) ?? accounts.first {
                open(account)
            } else {
                phase = .signedOut
            }
        }
    }

    #if DEBUG
    private func startPreview() {
        do {
            let session = try DevPreview.makeSession()
            accounts = [DevPreview.account]
            phase = .session(session)
            if sceneIsActive { session.activate() }
        } catch {
            phase = .configurationMissing("The dev preview could not start: \(error.localizedDescription)")
        }
    }
    #endif

    // MARK: Scene and URL callbacks

    func scenePhaseChanged(_ newPhase: ScenePhase) {
        switch newPhase {
        case .active:
            sceneIsActive = true
            if case .session(let session) = phase { session.activate() }
        case .background:
            sceneIsActive = false
            if case .session(let session) = phase { session.deactivate() }
        default:
            break
        }
    }

    /// Hands the MSAL redirect (`msauth.com.teamsfast.app://auth`) back to the sign-in session.
    func handleOpenURL(_ url: URL) {
        _ = MSALAuthService.handleOpenURL(url)
    }

    // MARK: Sign-in, accounts

    func signIn() async {
        await signIn(addingAccount: false)
    }

    func addAccount() async {
        await signIn(addingAccount: true)
    }

    private func signIn(addingAccount: Bool) async {
        guard let auth, !isBusy else { return }
        isBusy = true
        errorMessage = nil
        defer { isBusy = false }
        do {
            let account = try await auth.signInInteractive(claims: nil, selectAccount: addingAccount, preferredHomeAccountId: nil)
            refreshAccounts()
            open(account)
        } catch {
            report(error)
        }
    }

    /// After a claims challenge or expired session: interactive sign-in for the open account, then the sync resumes.
    func reauthenticate() async {
        guard let auth, !isBusy, case .session(let session) = phase else { return }
        isBusy = true
        errorMessage = nil
        defer { isBusy = false }
        do {
            _ = try await auth.signInInteractive(claims: reauthClaims, selectAccount: false, preferredHomeAccountId: session.account.id)
            reauthClaims = nil
            needsReauthentication = false
            session.resumeAfterAuthentication()
        } catch {
            report(error)
        }
    }

    func switchAccount(to account: Account) {
        guard auth != nil else { return }
        if case .session(let current) = phase, current.account.id == account.id { return }
        open(account)
    }

    /// Removes the account's tokens, its encrypted cache and its cache key from this device.
    func signOut(_ account: Account) {
        guard let auth else { return }
        var activeAccountId: String?
        if case .session(let session) = phase {
            activeAccountId = session.account.id
            if session.account.id == account.id {
                session.deactivate()
            }
        }

        do {
            try auth.signOut(homeAccountId: account.id)
        } catch {
            report(error)
        }
        try? CacheLocation.deleteDatabase(accountId: account.id, appGroup: AppSettings.appGroup)
        try? keyStore.deleteKey(for: account.id)
        refreshAccounts()

        if activeAccountId == account.id {
            needsReauthentication = false
            reauthClaims = nil
            UserDefaults.standard.removeObject(forKey: Self.lastAccountKey)
            if let next = accounts.first {
                open(next)
            } else {
                phase = .signedOut
            }
        }
    }

    // MARK: Private

    private func refreshAccounts() {
        accounts = auth?.cachedAccounts() ?? []
    }

    private func open(_ account: Account) {
        guard let auth else { return }
        if case .session(let previous) = phase {
            previous.deactivate()
        }

        let tokens = MSALTokenProvider(service: auth, homeAccountId: account.id)
        let client = GraphClient(transport: URLSessionTransport(), tokens: tokens)
        let storage = makeCache(for: account)
        let session = AccountSession(
            account: account, client: client, cache: storage.cache,
            imageDirectory: storage.imageDirectory, imageProtector: storage.protector)
        session.onAuthenticationRequired = { [weak self] claims in
            self?.reauthClaims = claims
            self?.needsReauthentication = true
        }
        needsReauthentication = false
        reauthClaims = nil
        UserDefaults.standard.set(account.id, forKey: Self.lastAccountKey)
        phase = .session(session)
        if sceneIsActive { session.activate() }
    }

    /// One encrypted SQLite file per account in the App Group container. If secure storage is unavailable the app keeps working with a
    /// cache that lives in memory only (nothing unencrypted is ever written).
    /// Inline pictures are cached on disk next to the database (same account folder, so sign-out removes both), encrypted with the same key.
    private func makeCache(for account: Account) -> (cache: CacheDatabase, protector: CacheProtector, imageDirectory: URL?) {
        do {
            let key = try keyStore.key(for: account.id)
            let protector = try AESGCMCacheProtector(key: key)
            let path = try CacheLocation.databasePath(accountId: account.id, appGroup: AppSettings.appGroup)
            let images = URL(fileURLWithPath: (path as NSString).deletingLastPathComponent, isDirectory: true)
                .appendingPathComponent("images", isDirectory: true)
            return (try CacheDatabase(path: path, protector: protector), protector, images)
        } catch {
            errorMessage = "Secure storage is unavailable, so chats are not cached on this device."
            // The in-memory database cannot fail to open; pictures then stay in memory only.
            let protector = try! AESGCMCacheProtector(key: AESGCMCacheProtector.generateKey())
            return (try! CacheDatabase(path: nil, protector: protector), protector, nil)
        }
    }

    private func report(_ error: Error) {
        if MSALAuthService.isUserCancellation(error) { return }
        errorMessage = error.localizedDescription
    }
}
