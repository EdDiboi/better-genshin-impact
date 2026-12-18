#import <ScreenCaptureKit/ScreenCaptureKit.h>

// Start a loopback listener for this launcher session. Each capture connection selects the visible window
// whose title is in `titles` and whose WindowServer bounds contain the requested Win32 client.
NSDictionary<NSString *, NSString *> *StartCaptureServer(NSArray<NSString *> *titles, BOOL diagnostics, NSError **error);

// Whether BetterGI currently holds a control connection.
BOOL CaptureServerHasControlClient(void);

// Send a one-byte command to every connected BetterGI: 'Q' saves and exits with the pause code, 'S' starts capture,
// 'T' runs the task arguments in yaagl-task.json, 'D' repaints its windows after a display change.
BOOL CaptureServerSendCommand(uint8_t command);

// Verify the production pixel-buffer transport independently of desktop recording consent.
BOOL VerifyCaptureFramePacking(void);
