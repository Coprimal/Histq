// swift-tools-version: 6.0
// Measures the Rust core against today's Swift core for core/spike/run-gate.sh. Throwaway: goes away in phase 4. It
// reads Packages/HistqCore by path and never edits it.
import PackageDescription

// `core/spike/run-gate.sh --build` writes the library and its module there.
let library = Context.packageDirectory + "/../../out/spike/apple"

let package = Package(
    name: "CoreSpike",
    platforms: [.macOS(.v15)],
    products: [
        .executable(name: "CoreSpike", targets: ["CoreSpike"]),
    ],
    dependencies: [
        .package(path: "../../../Packages/HistqCore"),
    ],
    targets: [
        .executableTarget(
            name: "CoreSpike",
            dependencies: [.product(name: "HistqCore", package: "HistqCore")],
            swiftSettings: [.swiftLanguageMode(.v6), .unsafeFlags(["-I", library])],
            linkerSettings: [.unsafeFlags([library + "/libhistq_spike.a"])]
        ),
    ]
)
