import AppKit
import Vision

// Read only the disposable hosted desktop, so a pending first-run system consent dialog can be identified.
let image = URL(fileURLWithPath: CommandLine.arguments[1])
let request = VNRecognizeTextRequest()
request.recognitionLevel = .accurate
try VNImageRequestHandler(url: image).perform([request])
for result in request.results ?? [] {
    if let line = result.topCandidates(1).first { print(line.string) }
}
