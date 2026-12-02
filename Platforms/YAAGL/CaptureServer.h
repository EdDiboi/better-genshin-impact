#import <ScreenCaptureKit/ScreenCaptureKit.h>

// Start a loopback listener scoped to one selected macOS window and launcher lifetime.
NSDictionary<NSString *, NSString *> *StartCaptureServer(SCWindow *window, BOOL diagnostics, NSError **error);

// Verify the production pixel-buffer transport independently of desktop recording consent.
BOOL VerifyCaptureFramePacking(void);
