import Foundation

/// Why the Entra configuration is unusable. The message is shown on the configuration screen.
public struct ConfigurationError: Error, Equatable, Sendable, LocalizedError {
    public let message: String

    public init(_ message: String) {
        self.message = message
    }

    public var errorDescription: String? { message }
}

/// Validated application configuration (port of AppConfig.cs). No secrets: this is a public client.
public struct AppConfig: Equatable, Sendable {
    /// Delegated Graph scopes, identical to the desktop defaults (see GRAPH_API_MATRIX.md).
    public static let defaultScopes: [String] = [
        "User.Read",
        "User.ReadBasic.All",
        "Chat.ReadWrite",
        "Presence.Read.All",
        "Presence.ReadWrite",
        "Calendars.Read",
        "Files.ReadWrite",
    ]

    /// `msauth.<bundle id>://auth`, the redirect MSAL expects on iOS (the URL scheme is registered in Info.plist).
    public static let defaultRedirectUri = "msauth.com.teamsfast.app://auth"

    public let clientId: String
    public let tenantId: String
    public let redirectUri: String
    public let scopes: [String]

    public init(clientId: String, tenantId: String, redirectUri: String, scopes: [String]) {
        self.clientId = clientId
        self.tenantId = tenantId
        self.redirectUri = redirectUri
        self.scopes = scopes
    }

    /// Single-tenant authority: `common`, `organizations` and `consumers` are rejected by validation.
    public var authorityURLString: String {
        "https://login.microsoftonline.com/\(tenantId)"
    }

    public func hasScope(_ scope: String) -> Bool {
        scopes.contains { $0.caseInsensitiveCompare(scope) == .orderedSame }
    }

    // MARK: Validation

    private static let forbiddenTenants: Set<String> = ["common", "organizations", "consumers"]

    /// Validates raw values (as injected through Info.plist / xcconfig). `scopes` is a space, comma or semicolon separated list;
    /// nil or blank means the defaults.
    public static func validated(
        clientId rawClientId: String?,
        tenantId rawTenantId: String?,
        redirectUri rawRedirect: String? = nil,
        scopes rawScopes: String? = nil
    ) throws -> AppConfig {
        let clientId = (rawClientId ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
        guard isNonEmptyGuid(clientId) else {
            throw ConfigurationError("TEAMSFAST_CLIENT_ID must be the application (client) ID GUID of your Entra ID app registration.")
        }

        let tenantId = (rawTenantId ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
        let tenantIsGuid = UUID(uuidString: tenantId) != nil
        let tenantIsZero = tenantIsGuid && isZeroGuid(tenantId)
        if tenantId.isEmpty
            || tenantIsZero
            || forbiddenTenants.contains(tenantId.lowercased())
            || (!tenantIsGuid && !isDomain(tenantId)) {
            throw ConfigurationError("TEAMSFAST_TENANT_ID must be your directory (tenant) ID GUID or verified domain. Multi-tenant authorities are not allowed.")
        }

        var redirect = (rawRedirect ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
        if redirect.isEmpty {
            redirect = defaultRedirectUri
        }
        guard let redirectUrl = URL(string: redirect),
              let scheme = redirectUrl.scheme?.lowercased(),
              scheme.hasPrefix("msauth."),
              let host = redirectUrl.host, !host.isEmpty else {
            throw ConfigurationError("The redirect URI must look like msauth.<bundle id>://auth.")
        }

        let scopes = try parseScopes(rawScopes)
        return AppConfig(clientId: clientId.lowercased(), tenantId: tenantId, redirectUri: redirect, scopes: scopes)
    }

    static func parseScopes(_ raw: String?) throws -> [String] {
        let text = (raw ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
        if text.isEmpty {
            return defaultScopes
        }

        let separators = CharacterSet(charactersIn: " ,;\t\r\n")
        var seen = Set<String>()
        var result: [String] = []
        for part in text.components(separatedBy: separators) where !part.isEmpty {
            let lower = part.lowercased()
            if lower == "openid" || lower == "profile" || lower == "offline_access" {
                continue
            }
            if seen.insert(lower).inserted {
                result.append(part)
            }
        }

        if result.isEmpty {
            throw ConfigurationError("Scopes must contain at least one delegated Microsoft Graph scope.")
        }

        for scope in result {
            let isDefault = scope.lowercased().hasSuffix("/.default")
            let pattern = "^(https://graph\\.microsoft\\.com/)?[A-Za-z][A-Za-z0-9]*(\\.[A-Za-z0-9]+)*$"
            if isDefault || scope.range(of: pattern, options: .regularExpression) == nil {
                throw ConfigurationError("Scopes contain an invalid delegated scope: '\(scope)'.")
            }
        }

        return result
    }

    private static func isZeroGuid(_ s: String) -> Bool {
        guard let u = UUID(uuidString: s) else { return false }
        return u.uuidString == "00000000-0000-0000-0000-000000000000"
    }

    private static func isNonEmptyGuid(_ s: String) -> Bool {
        UUID(uuidString: s) != nil && !isZeroGuid(s)
    }

    private static func isDomain(_ s: String) -> Bool {
        let labels = s.split(separator: ".", omittingEmptySubsequences: false)
        if labels.count < 2 { return false }
        for label in labels {
            if label.isEmpty { return false }
            for ch in label.unicodeScalars {
                let ok = (ch.value >= 0x30 && ch.value <= 0x39)
                    || (ch.value >= 0x41 && ch.value <= 0x5A)
                    || (ch.value >= 0x61 && ch.value <= 0x7A)
                    || ch == "-"
                if !ok { return false }
            }
        }
        return true
    }
}
