import CoreGraphics
import Foundation

let expected = CommandLine.arguments[1]
let end = Date().addingTimeInterval(45)
while Date() < end {
    let info = CGWindowListCopyWindowInfo([.optionOnScreenOnly, .excludeDesktopElements], kCGNullWindowID) as? [[String: Any]] ?? []
    let matches = info.filter { ($0[kCGWindowName as String] as? String) == expected && ($0[kCGWindowLayer as String] as? Int) == 0 }
    if matches.count == 1, let id = matches[0][kCGWindowNumber as String] {
        print("WindowServer sees exactly one visible normal-layer window titled \(expected), ID \(id).")
        exit(0)
    }
    Thread.sleep(forTimeInterval: 0.2)
}
exit(1)
