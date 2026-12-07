import SwiftUI
import TFCore
import TFSync

struct HomeView: View {
    @EnvironmentObject private var model: AppModel
    @ObservedObject var session: AccountSession

    @State private var path: [String] = []
    @State private var showNewChat = false
    /// Chats just created by the new-chat sheet: the chat list learns about them a moment later.
    @State private var created: [String: Chat] = [:]

    var body: some View {
        NavigationStack(path: $path) {
            content
                .navigationBarTitleDisplayMode(.inline)
                .navigationDestination(for: String.self) { id in
                    if let chat = session.chat(id: id) ?? created[id] {
                        ConversationView(chat: chat, session: session)
                    } else {
                        ContentUnavailableView("Chat not found", systemImage: "bubble.left")
                    }
                }
                .sheet(isPresented: $showNewChat) {
                    NewChatView(session: session) { chat in
                        created[chat.id] = chat
                        path.append(chat.id)
                    }
                }
                .toolbar {
                    ToolbarItem(placement: .topBarLeading) {
                        Button {
                            showNewChat = true
                        } label: {
                            Image(systemName: "square.and.pencil")
                        }
                        .accessibilityLabel("New chat")
                    }
                    ToolbarItem(placement: .principal) {
                        VStack(spacing: 0) {
                            Text("Chats").font(.headline)
                            Text(session.profile?.displayName ?? session.account.displayName)
                                .font(.caption)
                                .foregroundStyle(.secondary)
                        }
                    }
                    ToolbarItem(placement: .topBarTrailing) {
                        accountMenu
                    }
                }
                .safeAreaInset(edge: .top, spacing: 0) {
                    banners
                }
        }
    }

    @ViewBuilder
    private var content: some View {
        if session.chats.isEmpty {
            if session.hasLoadedOnce {
                ContentUnavailableView("No chats", systemImage: "bubble.left", description: Text("Your chats will appear here."))
            } else {
                ProgressView("Loading chats")
                    .frame(maxWidth: .infinity, maxHeight: .infinity)
            }
        } else {
            List(session.chats) { chat in
                NavigationLink(value: chat.id) {
                    ChatRow(
                        title: session.title(for: chat),
                        preview: chat.lastMessagePreview ?? "",
                        time: chat.lastMessageAt,
                        isUnread: session.isUnread(chat),
                        presence: session.presence(forChat: chat))
                }
            }
            .listStyle(.plain)
            .refreshable {
                session.refresh()
            }
        }
    }

    @ViewBuilder
    private var banners: some View {
        VStack(spacing: 0) {
            if session.isSynthetic {
                BannerView(text: "Synthetic data - dev preview, not your Teams account", color: .orange)
            }
            if model.needsReauthentication {
                HStack {
                    Text("Please sign in again to keep syncing.")
                        .font(.footnote)
                    Spacer()
                    Button("Sign in") {
                        Task { await model.reauthenticate() }
                    }
                    .buttonStyle(.borderedProminent)
                    .controlSize(.small)
                    .disabled(model.isBusy)
                }
                .padding(.horizontal, 12)
                .padding(.vertical, 6)
                .background(Color.red.opacity(0.15))
            } else if let text = connectionText {
                BannerView(text: text, color: .gray)
            }
            if let message = model.errorMessage {
                BannerView(text: message, color: .red)
            }
        }
    }

    private var connectionText: String? {
        switch session.connection {
        case .offline: return "Offline - showing saved chats"
        case .throttled: return "Microsoft is slowing requests down - retrying"
        default: return nil
        }
    }

    private var accountMenu: some View {
        Menu {
            if !session.isSynthetic {
                ForEach(model.accounts) { account in
                    Button {
                        model.switchAccount(to: account)
                    } label: {
                        if account.id == session.account.id {
                            Label(account.displayName, systemImage: "checkmark")
                        } else {
                            Text(account.displayName)
                        }
                    }
                }
                Divider()
                Button("Add account") {
                    Task { await model.addAccount() }
                }
                Button("Sign out", role: .destructive) {
                    model.signOut(session.account)
                }
            } else {
                Text(session.account.displayName)
            }
        } label: {
            Image(systemName: "person.crop.circle")
                .accessibilityLabel("Account")
        }
    }
}

struct BannerView: View {
    let text: String
    let color: Color

    var body: some View {
        Text(text)
            .font(.footnote)
            .frame(maxWidth: .infinity)
            .padding(.vertical, 4)
            .background(color.opacity(0.2))
    }
}

struct ChatRow: View {
    let title: String
    let preview: String
    let time: Date?
    let isUnread: Bool
    var presence: PresenceInfo?

    var body: some View {
        HStack(spacing: 12) {
            AvatarCircle(name: title, size: 44, presence: presence)

            VStack(alignment: .leading, spacing: 2) {
                Text(title)
                    .font(.headline)
                    .fontWeight(isUnread ? .bold : .regular)
                    .lineLimit(1)
                Text(preview)
                    .font(.subheadline)
                    .foregroundStyle(.secondary)
                    .lineLimit(1)
            }

            Spacer(minLength: 8)

            VStack(alignment: .trailing, spacing: 6) {
                if let time {
                    Text(Self.format(time))
                        .font(.caption)
                        .foregroundStyle(.secondary)
                }
                if isUnread {
                    Circle()
                        .fill(Color.accentColor)
                        .frame(width: 10, height: 10)
                        .accessibilityLabel("Unread")
                } else {
                    Color.clear.frame(width: 10, height: 10)
                }
            }
        }
        .padding(.vertical, 2)
        .accessibilityElement(children: .combine)
        .accessibilityLabel(accessibilityText)
    }

    private var accessibilityText: String {
        var parts = [title]
        if isUnread { parts.append("unread") }
        if let presence, presence.dot != .unknown { parts.append(presence.accessibleName) }
        if !preview.isEmpty { parts.append(preview) }
        return parts.joined(separator: ", ")
    }

    static func format(_ date: Date) -> String {
        if Calendar.current.isDateInToday(date) {
            return date.formatted(date: .omitted, time: .shortened)
        }
        return date.formatted(.dateTime.day().month(.abbreviated))
    }
}
