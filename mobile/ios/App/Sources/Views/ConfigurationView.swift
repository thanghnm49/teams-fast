import SwiftUI

/// Shown when the Entra ids are missing or invalid: explains how to provide them.
struct ConfigurationView: View {
    let message: String

    var body: some View {
        ScrollView {
            VStack(alignment: .leading, spacing: 16) {
                Image(systemName: "gearshape.2")
                    .font(.largeTitle)
                    .foregroundStyle(.secondary)
                Text("TeamsFast is not configured")
                    .font(.title2.bold())
                Text(message)
                    .foregroundStyle(.red)
                Text("The app needs the ids of your Microsoft Entra app registration:")
                VStack(alignment: .leading, spacing: 6) {
                    Text("1. Copy Config/Secrets.example.xcconfig to Config/Secrets.xcconfig (it is gitignored).")
                    Text("2. Set TEAMSFAST_CLIENT_ID to the application (client) ID.")
                    Text("3. Set TEAMSFAST_TENANT_ID to your directory (tenant) ID or verified domain.")
                    Text("4. In Entra, add the iOS platform with bundle id com.teamsfast.app (redirect msauth.com.teamsfast.app://auth).")
                    Text("5. Run xcodegen generate and build again.")
                }
                .font(.callout)
                Text("Multi-tenant authorities (common, organizations, consumers) are not supported.")
                    .font(.footnote)
                    .foregroundStyle(.secondary)
            }
            .padding(24)
            .frame(maxWidth: .infinity, alignment: .leading)
        }
    }
}
