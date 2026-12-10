#import <Cocoa/Cocoa.h>
#import <WebKit/WebKit.h>
#import "WebWindow.h"

// Same title as the WebView2 window in the Windows build.
static NSString *const RepositoryTitle = @"Genshin Copilot Scripts | BetterGI 脚本本地中央仓库";

@interface RepositoryWindow : NSObject <NSWindowDelegate, WKNavigationDelegate, WKUIDelegate>
@property(nonatomic, readonly) NSWindow *window;
@property(nonatomic, readonly) uint16_t port;
@end

static RepositoryWindow *current;

// Links that leave the page open in the default browser, as they do from the Windows WebView2 window.
static BOOL openExternally(NSURL *url, uint16_t port) {
    if (!url || ([url.host isEqualToString:@"127.0.0.1"] && url.port.intValue == port)) return NO;
    if ([url.scheme isEqualToString:@"http"] || [url.scheme isEqualToString:@"https"]) [NSWorkspace.sharedWorkspace openURL:url];
    return YES;
}

// The companion normally runs without a menu bar. While the window is open it needs Edit shortcuts for the search box.
static void installEditMenu(void) {
    if (NSApp.mainMenu) return;
    NSMenu *bar = [NSMenu new];
    NSMenuItem *appItem = [bar addItemWithTitle:@"" action:nil keyEquivalent:@""];
    appItem.submenu = [NSMenu new];
    [appItem.submenu addItemWithTitle:@"Close Window" action:@selector(performClose:) keyEquivalent:@"w"];
    NSMenuItem *editItem = [bar addItemWithTitle:@"Edit" action:nil keyEquivalent:@""];
    NSMenu *edit = [[NSMenu alloc] initWithTitle:@"Edit"];
    [edit addItemWithTitle:@"Undo" action:NSSelectorFromString(@"undo:") keyEquivalent:@"z"];
    [edit addItemWithTitle:@"Redo" action:NSSelectorFromString(@"redo:") keyEquivalent:@"Z"];
    [edit addItem:NSMenuItem.separatorItem];
    [edit addItemWithTitle:@"Cut" action:@selector(cut:) keyEquivalent:@"x"];
    [edit addItemWithTitle:@"Copy" action:@selector(copy:) keyEquivalent:@"c"];
    [edit addItemWithTitle:@"Paste" action:@selector(paste:) keyEquivalent:@"v"];
    [edit addItemWithTitle:@"Select All" action:@selector(selectAll:) keyEquivalent:@"a"];
    editItem.submenu = edit;
    NSApp.mainMenu = bar;
}

@implementation RepositoryWindow {
    WKWebView *_web;
}

- (instancetype)initWithPort:(uint16_t)port {
    if (!(self = [super init])) return nil;
    _port = port;
    NSRect screen = NSScreen.mainScreen.visibleFrame;
    // Like the Windows build: 70% of the screen, centred, unless the user moved or resized it before.
    NSRect frame = NSInsetRect(screen, screen.size.width * 0.15, screen.size.height * 0.15);
    _window = [[NSWindow alloc] initWithContentRect:frame
                                          styleMask:NSWindowStyleMaskTitled | NSWindowStyleMaskClosable
                                                    | NSWindowStyleMaskMiniaturizable | NSWindowStyleMaskResizable
                                            backing:NSBackingStoreBuffered
                                              defer:NO];
    _window.releasedWhenClosed = NO;
    _window.title = RepositoryTitle;
    _window.delegate = self;
    _window.minSize = NSMakeSize(800, 500);
    [_window setFrameAutosaveName:@"BetterGIScriptRepository"];

    WKWebViewConfiguration *configuration = [WKWebViewConfiguration new];
    _web = [[WKWebView alloc] initWithFrame:_window.contentView.bounds configuration:configuration];
    _web.navigationDelegate = self;
    _web.UIDelegate = self;
    _window.contentView = _web;
    NSURL *url = [NSURL URLWithString:[NSString stringWithFormat:@"http://127.0.0.1:%u/", port]];
    [_web loadRequest:[NSURLRequest requestWithURL:url]];
    return self;
}

- (void)webView:(WKWebView *)webView decidePolicyForNavigationAction:(WKNavigationAction *)action
    decisionHandler:(void (^)(WKNavigationActionPolicy))decisionHandler {
    decisionHandler(openExternally(action.request.URL, _port) ? WKNavigationActionPolicyCancel : WKNavigationActionPolicyAllow);
}

- (WKWebView *)webView:(WKWebView *)webView createWebViewWithConfiguration:(WKWebViewConfiguration *)configuration
      forNavigationAction:(WKNavigationAction *)action windowFeatures:(WKWindowFeatures *)features {
    if (!openExternally(action.request.URL, _port)) [webView loadRequest:action.request];
    return nil;
}

- (void)webView:(WKWebView *)webView runJavaScriptAlertPanelWithMessage:(NSString *)message
    initiatedByFrame:(WKFrameInfo *)frame completionHandler:(void (^)(void))completionHandler {
    NSAlert *alert = [NSAlert new];
    alert.messageText = message;
    [alert beginSheetModalForWindow:_window completionHandler:^(NSModalResponse r) { (void)r; completionHandler(); }];
}

- (void)webView:(WKWebView *)webView runJavaScriptConfirmPanelWithMessage:(NSString *)message
    initiatedByFrame:(WKFrameInfo *)frame completionHandler:(void (^)(BOOL))completionHandler {
    NSAlert *alert = [NSAlert new];
    alert.messageText = message;
    [alert addButtonWithTitle:@"确定"];
    [alert addButtonWithTitle:@"取消"];
    [alert beginSheetModalForWindow:_window completionHandler:^(NSModalResponse r) {
        completionHandler(r == NSAlertFirstButtonReturn);
    }];
}

- (void)windowWillClose:(NSNotification *)notification {
    _web.navigationDelegate = nil;
    _web.UIDelegate = nil;
    if (current == self) current = nil;
    // Back to a background companion without a Dock icon.
    [NSApp setActivationPolicy:NSApplicationActivationPolicyAccessory];
}

@end

void ShowScriptRepositoryWindow(uint16_t port) {
    if (current && current.port != port) [current.window close];
    if (!current) {
        [NSApp setActivationPolicy:NSApplicationActivationPolicyRegular];
        installEditMenu();
        current = [[RepositoryWindow alloc] initWithPort:port];
    }
    [current.window makeKeyAndOrderFront:nil];
    [NSApp activateIgnoringOtherApps:YES];
}
