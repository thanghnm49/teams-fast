import Foundation
import TFCore

/// Reads the Entra ids that Config/Secrets.xcconfig injects into Info.plist and validates them with `TFCore.AppConfig`.
enum AppSettings {
    /// The App Group shared with the NotificationService extension (the cache database lives there when the entitlement is available).
    static let appGroup = "group.com.teamsfast.app"

    static func load(bundle: Bundle = .main) -> Result<AppConfig, ConfigurationError> {
        let info = bundle.infoDictionary ?? [:]
        let bundleId = bundle.bundleIdentifier ?? "com.teamsfast.app"
        do {
            let config = try AppConfig.validated(
                clientId: info["TeamsFastClientId"] as? String,
                tenantId: info["TeamsFastTenantId"] as? String,
                redirectUri: "msauth.\(bundleId)://auth")
            return .success(config)
        } catch let error as ConfigurationError {
            return .failure(error)
        } catch {
            return .failure(ConfigurationError(error.localizedDescription))
        }
    }
}
