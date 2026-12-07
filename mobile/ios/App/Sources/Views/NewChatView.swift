import SwiftUI
import TFCore

/// Search the directory, pick one or more people and start a chat (one person: the existing 1:1 chat is reused by Graph).
struct NewChatView: View {
    @ObservedObject var session: AccountSession
    let onCreated: (Chat) -> Void

    @Environment(\.dismiss) private var dismiss
    @State private var query = ""
    @State private var results: [Person] = []
    @State private var selected: [Person] = []
    @State private var topic = ""
    @State private var isSearching = false
    @State private var isCreating = false
    @State private var errorText: String?

    var body: some View {
        NavigationStack {
            List {
                if !selected.isEmpty {
                    Section("To") {
                        ForEach(selected) { person in
                            HStack {
                                Text(person.displayName)
                                Spacer()
                                Button {
                                    selected.removeAll { $0.id == person.id }
                                } label: {
                                    Image(systemName: "xmark.circle.fill").foregroundStyle(.secondary)
                                }
                                .buttonStyle(.borderless)
                                .accessibilityLabel("Remove \(person.displayName)")
                            }
                        }
                    }
                }
                if selected.count > 1 {
                    Section {
                        TextField("Group name (optional)", text: $topic)
                    }
                }
                Section("People") {
                    if isSearching && results.isEmpty {
                        ProgressView()
                    } else if results.isEmpty {
                        Text(query.trimmingCharacters(in: .whitespacesAndNewlines).count < 2 ? "Type at least two letters." : "No one found.")
                            .foregroundStyle(.secondary)
                    }
                    ForEach(results) { person in
                        Button {
                            toggle(person)
                        } label: {
                            HStack(spacing: 10) {
                                AvatarCircle(name: person.displayName, size: 32)
                                    .accessibilityHidden(true)
                                VStack(alignment: .leading, spacing: 0) {
                                    Text(person.displayName).foregroundStyle(.primary)
                                    if let detail = person.jobTitle ?? person.email ?? person.userPrincipalName {
                                        Text(detail).font(.caption).foregroundStyle(.secondary)
                                    }
                                }
                                Spacer()
                                if selected.contains(where: { $0.id == person.id }) {
                                    Image(systemName: "checkmark").foregroundStyle(Color.accentColor)
                                }
                            }
                        }
                        .accessibilityAddTraits(selected.contains(where: { $0.id == person.id }) ? .isSelected : [])
                    }
                }
                if let errorText {
                    Section { Text(errorText).foregroundStyle(.red) }
                }
            }
            .navigationTitle("New chat")
            .navigationBarTitleDisplayMode(.inline)
            .searchable(text: $query, placement: .navigationBarDrawer(displayMode: .always), prompt: "Search people")
            .task(id: query) { await search() }
            .toolbar {
                ToolbarItem(placement: .cancellationAction) {
                    Button("Cancel") { dismiss() }
                }
                ToolbarItem(placement: .confirmationAction) {
                    Button("Start chat") { Task { await create() } }
                        .disabled(selected.isEmpty || isCreating)
                }
            }
        }
    }

    private func toggle(_ person: Person) {
        if let index = selected.firstIndex(where: { $0.id == person.id }) {
            selected.remove(at: index)
        } else {
            selected.append(person)
        }
    }

    private func search() async {
        let text = query.trimmingCharacters(in: .whitespacesAndNewlines)
        guard text.count >= 2 else {
            results = []
            isSearching = false
            return
        }
        isSearching = true
        do {
            // Debounce: a new keystroke cancels this task during the sleep.
            try await Task.sleep(nanoseconds: 300_000_000)
            let found = try await session.searchPeople(text)
            results = found
            errorText = nil
        } catch is CancellationError {
            return
        } catch {
            errorText = "Search failed. Check your connection and try again."
        }
        isSearching = false
    }

    private func create() async {
        guard !selected.isEmpty, !isCreating else { return }
        isCreating = true
        defer { isCreating = false }
        do {
            let chat = try await session.createChat(with: selected, topic: topic)
            dismiss()
            onCreated(chat)
        } catch {
            errorText = "The chat could not be created."
        }
    }
}
