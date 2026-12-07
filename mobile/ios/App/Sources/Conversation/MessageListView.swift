import SwiftUI
import TFCore

#if canImport(UIKit)
import UIKit

/// The message list. Why a `UICollectionView` wrapper and not `LazyVStack` + `ScrollViewReader`:
/// - A chat has to keep the reader's place when older messages are inserted above (history paging) and when a row above
///   changes height (an inline image finishing its download). With `LazyVStack` the content offset cannot be read or set,
///   so the position jumps; `ScrollViewReader.scrollTo` only targets ids and cannot restore a pixel offset.
/// - `BottomPinTracker` needs the scroll offset, the content height and the viewport height on every change, and needs to know
///   whether the user's finger caused the scroll. `UIScrollViewDelegate` gives exactly that; iOS 17 `ScrollView` does not.
/// - Rows are still plain SwiftUI views (`UIHostingConfiguration`), so bubbles, menus and Dynamic Type stay SwiftUI.
/// The model is the single source of rows; this view only applies snapshots and reports scroll metrics back.
struct MessageListView: UIViewControllerRepresentable {
    @ObservedObject var model: ConversationViewModel

    func makeUIViewController(context: Context) -> MessageListController {
        let controller = MessageListController(model: model)
        model.scrollToEndHandler = { [weak controller] animated in
            controller?.scrollToEnd(animated: animated)
        }
        return controller
    }

    func updateUIViewController(_ controller: MessageListController, context: Context) {
        controller.apply(rows: model.rows, version: model.rowsVersion)
    }
}

final class MessageListController: UIViewController, UICollectionViewDelegate {
    /// Distance from the top (points) at which older history is requested.
    static let loadOlderDistance: CGFloat = 240

    private let model: ConversationViewModel
    private var collectionView: UICollectionView!
    private var dataSource: UICollectionViewDiffableDataSource<Int, String>!
    private var rowsById: [String: ConversationRow] = [:]
    private var ids: [String] = []
    private var appliedVersion = -1

    private var lastOffset: CGFloat = 0
    private var lastContentHeight: CGFloat = 0
    private var lastBoundsHeight: CGFloat = 0
    private var lastWidth: CGFloat = 0
    private var isReporting = false
    private var isApplying = false
    private var userDriven = false

    init(model: ConversationViewModel) {
        self.model = model
        super.init(nibName: nil, bundle: nil)
    }

    @available(*, unavailable)
    required init?(coder: NSCoder) {
        fatalError("init(coder:) is not supported")
    }

    /// Width the rows lay out in; never zero (rows are created before the first layout pass).
    private var contentWidth: CGFloat {
        max(collectionView?.bounds.width ?? 0, 320)
    }

    override func viewDidLoad() {
        super.viewDidLoad()

        var configuration = UICollectionLayoutListConfiguration(appearance: .plain)
        configuration.showsSeparators = false
        configuration.backgroundColor = .clear
        let layout = UICollectionViewCompositionalLayout.list(using: configuration)

        let list = UICollectionView(frame: view.bounds, collectionViewLayout: layout)
        list.autoresizingMask = [.flexibleWidth, .flexibleHeight]
        list.backgroundColor = .clear
        list.delegate = self
        list.allowsSelection = false
        list.alwaysBounceVertical = true
        list.keyboardDismissMode = .interactive
        list.contentInsetAdjustmentBehavior = .never
        // The status-bar "scroll to top" tap is a scroll the user did not cause by dragging; leave the pin logic alone.
        list.scrollsToTop = false
        view.addSubview(list)
        collectionView = list

        let registration = UICollectionView.CellRegistration<UICollectionViewListCell, String> { [weak self] cell, _, id in
            guard let self, let row = self.rowsById[id] else { return }
            cell.backgroundConfiguration = UIBackgroundConfiguration.clear()
            let width = self.contentWidth
            let model = self.model
            cell.contentConfiguration = UIHostingConfiguration {
                RowContentView(row: row, model: model, width: width)
            }
            .margins(.all, 0)
        }
        dataSource = UICollectionViewDiffableDataSource<Int, String>(collectionView: list) { collectionView, indexPath, id in
            collectionView.dequeueConfiguredReusableCell(using: registration, for: indexPath, item: id)
        }
    }

    // MARK: Applying rows

    func apply(rows: [ConversationRow], version: Int) {
        loadViewIfNeeded()
        guard version != appliedVersion else { return }
        appliedVersion = version

        var seen = Set<String>()
        var unique: [ConversationRow] = []
        for row in rows where seen.insert(row.id).inserted {
            unique.append(row)
        }

        let previousRows = rowsById
        var changed: [String] = []
        for row in unique {
            if let old = previousRows[row.id], old != row { changed.append(row.id) }
        }

        // Remember which row is at the top of the screen and how far it sits below the top edge.
        let anchor = ids.isEmpty ? nil : captureAnchor()

        rowsById = Dictionary(uniqueKeysWithValues: unique.map { ($0.id, $0) })
        ids = unique.map(\.id)

        var snapshot = NSDiffableDataSourceSnapshot<Int, String>()
        snapshot.appendSections([0])
        snapshot.appendItems(ids)
        if !changed.isEmpty { snapshot.reconfigureItems(changed) }

        isApplying = true
        dataSource.apply(snapshot, animatingDifferences: false)
        collectionView.layoutIfNeeded()
        if let anchor { restore(anchor) }
        isApplying = false

        if let animated = model.takePendingScroll() {
            scrollToEnd(animated: animated)
        }
        reportMetrics()
        model.listDidApply()
    }

    private struct Anchor {
        let id: String
        let delta: CGFloat
    }

    private func captureAnchor() -> Anchor? {
        let top = collectionView.contentOffset.y
        for indexPath in collectionView.indexPathsForVisibleItems.sorted() {
            guard let id = dataSource.itemIdentifier(for: indexPath),
                  let attributes = collectionView.layoutAttributesForItem(at: indexPath),
                  attributes.frame.maxY > top else { continue }
            return Anchor(id: id, delta: attributes.frame.minY - top)
        }
        return nil
    }

    /// Puts the anchor row back where it was, so rows inserted above it (or growing above it) do not move what the reader looks at.
    private func restore(_ anchor: Anchor) {
        guard let index = ids.firstIndex(of: anchor.id),
              let attributes = collectionView.layoutAttributesForItem(at: IndexPath(item: index, section: 0)) else { return }
        let maxOffset = max(0, collectionView.contentSize.height - collectionView.bounds.height)
        let target = min(max(0, attributes.frame.minY - anchor.delta), maxOffset)
        if abs(target - collectionView.contentOffset.y) > 0.5 {
            collectionView.setContentOffset(CGPoint(x: 0, y: target), animated: false)
        }
    }

    func scrollToEnd(animated: Bool) {
        loadViewIfNeeded()
        collectionView.layoutIfNeeded()
        let y = max(0, collectionView.contentSize.height - collectionView.bounds.height)
        collectionView.setContentOffset(CGPoint(x: 0, y: y), animated: animated)
    }

    // MARK: Scroll metrics

    override func viewDidLayoutSubviews() {
        super.viewDidLayoutSubviews()
        let width = collectionView.bounds.width
        if abs(width - lastWidth) > 0.5 {
            let hadWidth = lastWidth > 0
            lastWidth = width
            if hadWidth, !ids.isEmpty {
                // Rotation or split view: rows were sized for the old width.
                let all = ids
                DispatchQueue.main.async { [weak self] in
                    guard let self, !self.ids.isEmpty else { return }
                    var snapshot = self.dataSource.snapshot()
                    snapshot.reconfigureItems(all.filter { snapshot.itemIdentifiers.contains($0) })
                    self.dataSource.apply(snapshot, animatingDifferences: false)
                }
            }
        }
        reportMetrics()
    }

    func scrollViewDidScroll(_ scrollView: UIScrollView) {
        reportMetrics()
    }

    func scrollViewWillBeginDragging(_ scrollView: UIScrollView) {
        userDriven = true
        model.setDragging(true)
    }

    func scrollViewDidEndDragging(_ scrollView: UIScrollView, willDecelerate decelerate: Bool) {
        if !decelerate {
            userDriven = false
            model.setDragging(false)
        }
    }

    func scrollViewDidEndDecelerating(_ scrollView: UIScrollView) {
        userDriven = false
        model.setDragging(false)
    }

    private func reportMetrics() {
        guard !isReporting, !isApplying, let list = collectionView, list.bounds.height > 0 else { return }
        isReporting = true
        defer { isReporting = false }

        let offset = list.contentOffset.y
        let contentHeight = list.contentSize.height
        let boundsHeight = list.bounds.height
        let scrollable = max(0, contentHeight - boundsHeight)

        let action = model.handleScroll(
            offset: Double(offset), scrollable: Double(scrollable),
            verticalChange: Double(offset - lastOffset),
            extentChange: Double(contentHeight - lastContentHeight),
            viewportChange: Double(boundsHeight - lastBoundsHeight))
        lastOffset = offset
        lastContentHeight = contentHeight
        lastBoundsHeight = boundsHeight

        if action == .scrollToEnd {
            let y = max(0, contentHeight - boundsHeight)
            list.setContentOffset(CGPoint(x: 0, y: y), animated: false)
            lastOffset = list.contentOffset.y
        }

        // Older history: when the reader nears the top, or when everything loaded so far fits on the screen.
        if (userDriven || contentHeight <= boundsHeight + 1), offset < Self.loadOlderDistance, !ids.isEmpty {
            model.loadOlderIfNeeded()
        }
    }
}
#endif
