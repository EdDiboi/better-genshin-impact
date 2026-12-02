#import <ScreenCaptureKit/ScreenCaptureKit.h>

// Start a loopback listener scoped to one selected macOS window and launcher lifetime.
NSDictionary<NSString *, NSString *> *StartCaptureServer(SCWindow *window, NSError **error);
