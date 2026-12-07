import SwiftUI
import TFCore

#if canImport(SafariServices)
import SafariServices

/// Links open here (http and https only; `ConversationViewModel.open` re-checks the URL policy first).
struct SafariView: UIViewControllerRepresentable {
    let url: URL

    func makeUIViewController(context: Context) -> SFSafariViewController {
        SFSafariViewController(url: url)
    }

    func updateUIViewController(_ controller: SFSafariViewController, context: Context) {}
}
#endif

/// One conversation: header, message list, jump button and composer.
struct ConversationView: View {
    @StateObject private var model: ConversationViewModel
    @Environment(\.scenePhase) private var scenePhase

    init(chat: Chat, session: AccountSession) {
        _model = StateObject(wrappedValue: ConversationViewModel(chat: chat, session: session))
    }

    var body: some View {
        VStack(spacing: 0) {
            ZStack(alignment: .bottomTrailing) {
                #if canImport(UIKit)
                MessageListView(model: model)
                #endif
                if !model.isLoaded {
                    ProgressView()
                        .frame(maxWidth: .infinity, maxHeight: .infinity)
                } else if model.rows.isEmpty {
                    ContentUnavailableView("No messages yet", systemImage: "bubble.left", description: Text("Say hello."))
                }
                if model.isLoadingOlder {
                    VStack {
                        ProgressView().padding(6).background(.regularMaterial, in: Capsule())
                        Spacer()
                    }
                    .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .top)
                    .padding(.top, 6)
                    .allowsHitTesting(false)
                    .accessibilityLabel("Loading older messages")
                }
                if model.showJumpButton {
                    jumpButton
                        .padding(12)
                }
            }
            ComposerView(model: model, composer: model.composer)
        }
        .navigationBarTitleDisplayMode(.inline)
        .toolbar {
            ToolbarItem(placement: .principal) { header }
        }
        .onAppear { model.start() }
        .onDisappear { model.stop() }
        .onChange(of: scenePhase) { _, phase in
            model.setSceneActive(phase == .active)
        }
        #if canImport(SafariServices)
        .sheet(item: $model.safariURL) { item in
            SafariView(url: item.url)
                .ignoresSafeArea()
        }
        #endif
        .confirmationDialog(
            "Delete this message?",
            isPresented: Binding(
                get: { model.deleteCandidate != nil },
                set: { if !$0 { model.deleteCandidate = nil } }),
            titleVisibility: .visible
        ) {
            Button("Delete", role: .destructive) {
                if let message = model.deleteCandidate { model.delete(message) }
            }
        } message: {
            Text("It will show as deleted for everyone in the chat.")
        }
        .alert(
            "TeamsFast",
            isPresented: Binding(
                get: { model.notice != nil },
                set: { if !$0 { model.notice = nil } })
        ) {
            Button("OK", role: .cancel) {}
        } message: {
            Text(model.notice ?? "")
        }
    }

    private var header: some View {
        VStack(spacing: 0) {
            HStack(spacing: 6) {
                Text(model.title)
                    .font(.headline)
                    .lineLimit(1)
                if let presence = model.presence, presence.dot != .unknown {
                    PresenceDot(info: presence, size: 9)
                }
            }
            if let presence = model.presence, presence.dot != .unknown {
                Text(presence.accessibleName)
                    .font(.caption2)
                    .foregroundStyle(.secondary)
            } else if model.chat.kind != .oneOnOne {
                Text(model.chat.membersSummary(myUserId: model.myUserId))
                    .font(.caption2)
                    .foregroundStyle(.secondary)
                    .lineLimit(1)
            }
        }
        .accessibilityElement(children: .combine)
        .accessibilityAddTraits(.isHeader)
    }

    private var jumpButton: some View {
        Button {
            model.jumpToLatest()
        } label: {
            HStack(spacing: 6) {
                Image(systemName: "arrow.down")
                if model.newMessageCount > 0 {
                    Text(model.newMessageCount == 1 ? "1 new message" : "\(model.newMessageCount) new messages")
                        .font(.footnote.weight(.semibold))
                }
            }
            .padding(.horizontal, 12)
            .padding(.vertical, 8)
            .background(.regularMaterial, in: Capsule())
            .overlay(Capsule().strokeBorder(Color.secondary.opacity(0.3)))
        }
        .buttonStyle(.plain)
        .accessibilityLabel(model.newMessageCount > 0 ? "Jump to latest, \(model.newMessageCount) new" : "Jump to latest")
    }
}
