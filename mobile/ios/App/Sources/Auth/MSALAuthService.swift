import Foundation
import MSAL
import TFCore
import UIKit

enum AuthServiceError: LocalizedError {
    case noPresentingViewController
    case accountNotFound
    case emptyResult

    var errorDescription: String? {
        switch self {
        case .noPresentingViewController: return "There is no window to show the sign-in page."
        case .accountNotFound: return "The account is no longer available on this device. Please sign in again."
        case .emptyResult: return "Sign-in did not return a result."
        }
    }
}

/// MSAL for iOS: multiple accounts, interactive sign-in (with claims challenges), silent token acquisition, sign-out.
/// Tokens live in the MSAL keychain cache (group `com.microsoft.identity.universalstorage`); this class never stores or logs them.
final class MSALAuthService: @unchecked Sendable {
    /// Keychain group from the entitlements. MSAL prefixes the team id itself.
    static let keychainGroup = "com.microsoft.identity.universalstorage"

    private let config: AppConfig
    private let application: MSALPublicClientApplication

    init(config: AppConfig) throws {
        guard let authorityURL = URL(string: config.authorityURLString) else {
            throw ConfigurationError("The tenant id does not form a valid authority URL.")
        }
        let authority = try MSALAADAuthority(url: authorityURL)
        let msalConfig = MSALPublicClientApplicationConfig(clientId: config.clientId, redirectUri: config.redirectUri, authority: authority)
        // "CP1" declares Continuous Access Evaluation support: Graph may answer with claims challenges.
        msalConfig.clientApplicationCapabilities = ["CP1"]
        msalConfig.cacheConfig.keychainSharingGroup = Self.keychainGroup
        self.application = try MSALPublicClientApplication(configuration: msalConfig)
        self.config = config
    }

    /// Completes an interactive sign-in that returned through the app's URL scheme. Call from `.onOpenURL`.
    static func handleOpenURL(_ url: URL) -> Bool {
        MSALPublicClientApplication.handleMSALResponse(url, sourceApplication: nil)
    }

    // MARK: Accounts

    func cachedAccounts() -> [Account] {
        let accounts = (try? application.allAccounts()) ?? []
        return accounts.map(Self.toAccount)
    }

    private func msalAccount(homeAccountId: String) throws -> MSALAccount {
        let accounts = try application.allAccounts()
        guard let account = accounts.first(where: { $0.identifier == homeAccountId }) else {
            throw AuthServiceError.accountNotFound
        }
        return account
    }

    static func toAccount(_ account: MSALAccount) -> Account {
        let id = account.identifier ?? account.username ?? ""
        let claims = account.accountClaims as? [String: Any]
        let name = claims?["name"] as? String
        return Account(
            id: id,
            username: account.username ?? "",
            displayName: name ?? account.username ?? "Account",
            tenantId: account.homeAccountId?.tenantId ?? "",
            userId: account.homeAccountId?.objectId ?? "")
    }

    // MARK: Tokens

    private static func claimsRequest(from json: String) throws -> MSALClaimsRequest {
        var error: NSError?
        let request = MSALClaimsRequest(jsonString: json, error: &error)
        if let error { throw error }
        guard let request else { throw AuthServiceError.emptyResult }
        return request
    }

    /// Interactive sign-in through the system web session (MFA, Conditional Access, claims challenges).
    @MainActor
    func signInInteractive(claims: String?, selectAccount: Bool, preferredHomeAccountId: String?) async throws -> Account {
        let presenter = try Self.presentingViewController()
        let webParameters = MSALWebviewParameters(authPresentationViewController: presenter)
        let parameters = MSALInteractiveTokenParameters(scopes: config.scopes, webviewParameters: webParameters)
        parameters.promptType = selectAccount ? .selectAccount : .default
        if let claims, !claims.isEmpty {
            parameters.claimsRequest = try Self.claimsRequest(from: claims)
        }
        if let id = preferredHomeAccountId, !selectAccount, let account = try? msalAccount(homeAccountId: id) {
            parameters.account = account
        }

        let application = self.application
        let result: MSALResult = try await withCheckedThrowingContinuation { continuation in
            application.acquireToken(with: parameters) { result, error in
                if let result {
                    continuation.resume(returning: result)
                } else {
                    continuation.resume(throwing: error ?? AuthServiceError.emptyResult)
                }
            }
        }
        return Self.toAccount(result.account)
    }

    /// Silent acquisition. Throws `AuthenticationRequiredError` when the user has to interact (expired or revoked session, claims).
    func acquireTokenSilent(homeAccountId: String, claims: String?, forceRefresh: Bool) async throws -> String {
        let account: MSALAccount
        do {
            account = try msalAccount(homeAccountId: homeAccountId)
        } catch {
            throw AuthenticationRequiredError(claims: claims, message: "Your session needs to be renewed. Please sign in again.")
        }

        let parameters = MSALSilentTokenParameters(scopes: config.scopes, account: account)
        parameters.forceRefresh = forceRefresh
        if let claims, !claims.isEmpty {
            parameters.claimsRequest = try Self.claimsRequest(from: claims)
        }

        let application = self.application
        do {
            let result: MSALResult = try await withCheckedThrowingContinuation { continuation in
                application.acquireTokenSilent(with: parameters) { result, error in
                    if let result {
                        continuation.resume(returning: result)
                    } else {
                        continuation.resume(throwing: error ?? AuthServiceError.emptyResult)
                    }
                }
            }
            return result.accessToken
        } catch {
            let nsError = error as NSError
            if nsError.domain == MSALErrorDomain && nsError.code == MSALError.interactionRequired.rawValue {
                throw AuthenticationRequiredError(claims: claims, message: "Your session needs to be renewed. Please sign in again.")
            }
            throw error
        }
    }

    /// Removes the account's tokens from this device.
    func signOut(homeAccountId: String) throws {
        let account = try msalAccount(homeAccountId: homeAccountId)
        try application.remove(account)
    }

    /// True when the user dismissed the sign-in page.
    static func isUserCancellation(_ error: Error) -> Bool {
        let nsError = error as NSError
        return nsError.domain == MSALErrorDomain && nsError.code == MSALError.userCanceled.rawValue
    }

    // MARK: UI

    @MainActor
    private static func presentingViewController() throws -> UIViewController {
        let scenes = UIApplication.shared.connectedScenes.compactMap { $0 as? UIWindowScene }
        let scene = scenes.first(where: { $0.activationState == .foregroundActive }) ?? scenes.first
        let window = scene?.windows.first(where: { $0.isKeyWindow }) ?? scene?.windows.first
        guard var top = window?.rootViewController else {
            throw AuthServiceError.noPresentingViewController
        }
        while let presented = top.presentedViewController {
            top = presented
        }
        return top
    }
}

/// Token provider for one account; this is what the Graph client uses.
struct MSALTokenProvider: AccessTokenProvider {
    let service: MSALAuthService
    let homeAccountId: String

    func accessToken(claims: String?, forceRefresh: Bool) async throws -> String {
        try await service.acquireTokenSilent(homeAccountId: homeAccountId, claims: claims, forceRefresh: forceRefresh)
    }
}
