#import <Foundation/Foundation.h>

// Show BetterGI's script repository page, served by BetterGI on this loopback port, in a native WebKit window.
// Wine has no WebView2, so this replaces the WebView2 window the Windows build opens. Call on the main thread.
void ShowScriptRepositoryWindow(uint16_t port);
