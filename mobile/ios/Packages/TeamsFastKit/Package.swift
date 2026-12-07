// swift-tools-version:5.9
import PackageDescription

let package = Package(
    name: "TeamsFastKit",
    platforms: [.iOS(.v17), .macOS(.v14)],
    products: [
        .library(name: "TFCore", targets: ["TFCore"]),
        .library(name: "TFGraph", targets: ["TFGraph"]),
        .library(name: "TFStorage", targets: ["TFStorage"]),
        .library(name: "TFSync", targets: ["TFSync"]),
    ],
    dependencies: [
        // Pinned exactly. GRDB 7.x declares swift-tools-version 6.1, so this package needs Xcode 16.3 or newer.
        .package(url: "https://github.com/groue/GRDB.swift.git", exact: "7.12.1"),
    ],
    targets: [
        .target(name: "TFCore"),
        .target(name: "TFGraph", dependencies: ["TFCore"]),
        .target(
            name: "TFStorage",
            dependencies: [
                "TFCore",
                .product(name: "GRDB", package: "GRDB.swift"),
            ]
        ),
        .target(name: "TFSync", dependencies: ["TFCore", "TFGraph", "TFStorage"]),
        .testTarget(
            name: "TeamsFastKitTests",
            dependencies: ["TFCore", "TFGraph", "TFStorage", "TFSync"]
        ),
    ]
)
