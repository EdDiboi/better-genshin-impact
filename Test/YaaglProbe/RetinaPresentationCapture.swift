import CoreGraphics
import Darwin
import Foundation
import ScreenCaptureKit

let fixtureTitle = "BetterGI YAAGL test window"

func frontFixture() -> (CGWindowID, CGRect, Bool)? {
    guard let windows = CGWindowListCopyWindowInfo([.optionOnScreenOnly, .excludeDesktopElements], kCGNullWindowID) as? [[String: Any]] else { return nil }
    func bounds(_ entry: [String: Any]) -> CGRect? {
        guard let box = entry[kCGWindowBounds as String] as? [String: Any] else { return nil }
        return CGRect(dictionaryRepresentation: box as CFDictionary)
    }
    guard let target = windows.first(where: { ($0[kCGWindowName as String] as? String) == fixtureTitle }),
          let id = target[kCGWindowNumber as String] as? NSNumber, let frame = bounds(target) else { return nil }
    let center = CGPoint(x: frame.midX, y: frame.midY)
    let visible = windows.first {
        (($0[kCGWindowAlpha as String] as? NSNumber)?.doubleValue ?? 1) > 0 && bounds($0)?.contains(center) == true
    }
    return (id.uint32Value, frame, (visible?[kCGWindowNumber as String] as? NSNumber)?.uint32Value == id.uint32Value)
}

func centerRGB(_ image: CGImage) -> String {
    let center = CGRect(x: image.width / 2, y: image.height / 2, width: 1, height: 1)
    guard let pixel = image.cropping(to: center) else { return "no-pixel" }
    var rgba = [UInt8](repeating: 0, count: 4)
    let ok = rgba.withUnsafeMutableBytes { bytes -> Bool in
        let format = CGBitmapInfo.byteOrder32Big.rawValue | CGImageAlphaInfo.premultipliedLast.rawValue
        guard let cg = CGContext(data: bytes.baseAddress, width: 1, height: 1, bitsPerComponent: 8, bytesPerRow: 4,
                                 space: CGColorSpaceCreateDeviceRGB(), bitmapInfo: format) else { return false }
        cg.draw(pixel, in: CGRect(x: 0, y: 0, width: 1, height: 1))
        return true
    }
    return ok ? "\(rgba[0]),\(rgba[1]),\(rgba[2])" : "no-context"
}

@available(macOS 15.2, *)
func observe() async throws {
    guard CGPreflightScreenCaptureAccess() else { print("QA observer lacks Screen Recording consent."); return }
    let start = ProcessInfo.processInfo.systemUptime
    var resizeAt: Double?
    var next: Double = 0
    var observations = 0
    while ProcessInfo.processInfo.systemUptime - start < 50 {
        let now = ProcessInfo.processInfo.systemUptime
        if let (id, frame, visible) = frontFixture(), abs(frame.width - 480) < 1 {
            if resizeAt == nil { resizeAt = now }
            if now >= next {
                let content = try await SCShareableContent.excludingDesktopWindows(true, onScreenWindowsOnly: true)
                guard let current = content.windows.first(where: { $0.windowID == id && $0.title == fixtureTitle }) else { continue }
                let filter = SCContentFilter(desktopIndependentWindow: current)
                let config = SCStreamConfiguration()
                config.width = max(1, Int(frame.width))
                config.height = max(1, Int(frame.height))
                config.showsCursor = false
                config.ignoreShadowsSingleWindow = true
                let fresh = try await SCScreenshotManager.captureImage(contentFilter: filter, configuration: config)
                var displayed = "occluded-or-moved"
                if visible, let (checkID, checkFrame, stillVisible) = frontFixture(), checkID == id && checkFrame == frame && stillVisible {
                    let region = CGRect(x: floor(frame.midX), y: floor(frame.midY), width: 2, height: 2)
                    displayed = centerRGB(try await SCScreenshotManager.captureImage(in: region))
                }
                print("QA observer resize +\(String(format: "%.3f", now - (resizeAt ?? now)))s, id \(id), bounds \(frame), fresh window \(current.frame), filter \(filter.contentRect), independent window center RGB \(centerRGB(fresh)), visible display center RGB \(displayed).")
                fflush(stdout)
                observations += 1
                if observations >= 5 { return }
                next = now + [0.35, 1.0, 2.0, 3.0][observations - 1]
            }
        } else if resizeAt != nil && now - (resizeAt ?? now) > 9 { return }
        try await Task.sleep(nanoseconds: 50_000_000)
    }
}

if #available(macOS 15.2, *) {
    do { try await observe() } catch { print("QA observer failed: \(error)") }
}
