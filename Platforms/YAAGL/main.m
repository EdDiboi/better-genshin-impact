#import <Cocoa/Cocoa.h>
#import "CaptureServer.h"

static NSString *const fixtureTitle = @"BetterGI YAAGL test window";
static const int restartCode = 75;
static BOOL testing;
static NSTask *fixture, *betterGI;
static NSWindow *waitingWindow;
static NSTextField *waitingMessage;
static id waitingCloseObserver;

static void finish(int code, NSString *message) {
    if (fixture.running) [fixture terminate];
    if (message) {
        fprintf(stderr, "%s\n", message.UTF8String);
        if (!testing) {
            NSAlert *alert = [NSAlert new];
            alert.messageText = @"BetterGI for YAAGL";
            alert.informativeText = message;
            [NSApp activateIgnoringOtherApps:YES];
            [alert runModal];
        }
    }
    exit(code);
}

static NSURL *child(NSURL *directory, NSString *name) {
    return [directory URLByAppendingPathComponent:name];
}

static NSURL *chooseDirectory(NSString *message) {
    NSOpenPanel *panel = [NSOpenPanel openPanel];
    panel.canChooseDirectories = YES;
    panel.canChooseFiles = NO;
    panel.message = message;
    return [panel runModal] == NSModalResponseOK ? panel.URL : nil;
}

static NSURL *loaderFor(NSURL *root) {
    for (NSString *name in @[@"wine/bin/wine64", @"wine/bin/wine"]) {
        NSURL *url = child(root, name);
        if ([NSFileManager.defaultManager isExecutableFileAtPath:url.path]) return url;
    }
    return nil;
}

static NSURL *chooseLauncher(void) {
    NSFileManager *fs = NSFileManager.defaultManager;
    NSURL *support = [fs URLsForDirectory:NSApplicationSupportDirectory inDomains:NSUserDomainMask].firstObject;
    NSMutableArray<NSURL *> *found = [NSMutableArray array];
    for (NSString *name in @[@"Yaagl OS", @"Yaagl", @"Yaagl Uni"]) {
        NSURL *url = child(support, name);
        if (loaderFor(url) && [fs fileExistsAtPath:child(url, @"wineprefix/system.reg").path]) [found addObject:url];
    }
    if (found.count == 1) return found.firstObject;
    if (found.count > 1) {
        NSAlert *alert = [NSAlert new];
        alert.messageText = @"Which YAAGL installation is running the game?";
        for (NSURL *url in found) [alert addButtonWithTitle:url.lastPathComponent];
        [alert addButtonWithTitle:@"Choose Other Folder…"];
        [alert addButtonWithTitle:@"Cancel"];
        NSInteger choice = [alert runModal] - NSAlertFirstButtonReturn;
        if (choice >= 0 && choice < (NSInteger)found.count) return found[choice];
        if (choice != (NSInteger)found.count) return nil;
    }
    return chooseDirectory(@"Choose the YAAGL data folder containing wine and wineprefix.");
}

static NSTask *launch(NSURL *root, NSURL *payload, NSString *exe, NSArray *args, NSDictionary *bridge) {
    NSTask *task = [NSTask new];
    task.executableURL = loaderFor(root);
    task.currentDirectoryURL = payload;
    task.arguments = [@[child(payload, exe).path] arrayByAddingObjectsFromArray:args];
    NSMutableDictionary *env = [NSProcessInfo.processInfo.environment mutableCopy];
    env[@"WINEPREFIX"] = child(root, @"wineprefix").path;
    env[@"WINEESYNC"] = @"1"; // The Genshin launch path sets this for both YAAGL renderers.
    [env addEntriesFromDictionary:bridge];
    if (bridge.count) env[@"BETTERGI_MAC_RESTART_CODE"] = @(restartCode).stringValue;
    task.environment = env;
    if (!testing) {
        NSFileManager *fs = NSFileManager.defaultManager;
        NSURL *logs = child([fs URLsForDirectory:NSLibraryDirectory inDomains:NSUserDomainMask].firstObject, @"Logs/BetterGI for YAAGL");
        NSError *error = nil;
        if (![fs createDirectoryAtURL:logs withIntermediateDirectories:YES attributes:nil error:&error]) finish(1, error.localizedDescription);
        NSURL *log = child(logs, @"wine.log");
        if (![fs fileExistsAtPath:log.path]) [fs createFileAtPath:log.path contents:nil attributes:nil];
        NSFileHandle *handle = [NSFileHandle fileHandleForWritingToURL:log error:&error];
        if (!handle) finish(1, error.localizedDescription);
        [handle seekToEndOfFile];
        task.standardError = handle;
        task.standardOutput = handle;
    }
    NSError *error = nil;
    if (bridge.count) {
        task.terminationHandler = ^(NSTask *task) {
            dispatch_async(dispatch_get_main_queue(), ^{
                int code = task.terminationStatus;
                if (task.terminationReason == NSTaskTerminationReasonExit && code == restartCode) {
                    betterGI = launch(root, payload, exe, testing ? @[@"--verify"] : @[], bridge);
                    return;
                }
                finish(code, code ? [NSString stringWithFormat:@"Wine exited with status %d. See ~/Library/Logs/BetterGI for YAAGL/wine.log and the BetterGI log folder.", code] : nil);
            });
        };
    }
    if (![task launchAndReturnError:&error]) finish(1, error.localizedDescription);
    return task;
}

static void showWaitingWindow(NSString *message) {
    if (waitingWindow) {
        waitingMessage.stringValue = message;
        return;
    }

    waitingWindow = [[NSWindow alloc] initWithContentRect:NSMakeRect(0, 0, 440, 132)
        styleMask:NSWindowStyleMaskTitled | NSWindowStyleMaskClosable backing:NSBackingStoreBuffered defer:NO];
    waitingWindow.title = @"BetterGI for YAAGL";
    waitingWindow.releasedWhenClosed = NO;
    NSTextField *heading = [NSTextField labelWithString:@"Waiting for Genshin Impact"];
    heading.font = [NSFont boldSystemFontOfSize:NSFont.systemFontSize];
    waitingMessage = [NSTextField wrappingLabelWithString:message];
    NSStackView *body = [NSStackView stackViewWithViews:@[heading, waitingMessage]];
    body.orientation = NSUserInterfaceLayoutOrientationVertical;
    body.alignment = NSLayoutAttributeLeading;
    body.spacing = 8;
    body.translatesAutoresizingMaskIntoConstraints = NO;
    NSView *content = waitingWindow.contentView;
    [content addSubview:body];
    [NSLayoutConstraint activateConstraints:@[
        [body.leadingAnchor constraintEqualToAnchor:content.leadingAnchor constant:24],
        [body.trailingAnchor constraintEqualToAnchor:content.trailingAnchor constant:-24],
        [body.centerYAnchor constraintEqualToAnchor:content.centerYAnchor],
        [waitingMessage.widthAnchor constraintEqualToAnchor:body.widthAnchor]
    ]];
    waitingCloseObserver = [NSNotificationCenter.defaultCenter addObserverForName:NSWindowWillCloseNotification
        object:waitingWindow queue:nil usingBlock:^(NSNotification *notification __attribute__((unused))) {
            finish(0, nil);
        }];
    [waitingWindow center];
    [NSApp activateIgnoringOtherApps:YES];
    [waitingWindow makeKeyAndOrderFront:nil];
}

static void closeWaitingWindow(void) {
    if (!waitingWindow) return;
    [NSNotificationCenter.defaultCenter removeObserver:waitingCloseObserver];
    waitingCloseObserver = nil;
    [waitingWindow close];
    waitingWindow = nil;
    waitingMessage = nil;
}

static void attach(NSURL *root, NSURL *payload, int attempts);

static void retryAttach(NSURL *root, NSURL *payload, int attempts) {
    dispatch_after(dispatch_time(DISPATCH_TIME_NOW, NSEC_PER_SEC), dispatch_get_main_queue(), ^{
        attach(root, payload, attempts);
    });
}

static void attach(NSURL *root, NSURL *payload, int attempts) {
    if (!testing && !CGPreflightScreenCaptureAccess()) {
        showWaitingWindow(@"Allow BetterGI for YAAGL in System Settings → Privacy & Security → Screen & System Audio Recording. Reopen the app if macOS asks you to.");
        retryAttach(root, payload, attempts);
        return;
    }
    [SCShareableContent getShareableContentExcludingDesktopWindows:YES onScreenWindowsOnly:YES
        completionHandler:^(SCShareableContent *content, NSError *error) {
        dispatch_async(dispatch_get_main_queue(), ^{
            if (error && testing) finish(1, error.localizedDescription);
            NSMutableArray<SCWindow *> *matches = [NSMutableArray array];
            for (SCWindow *window in (error ? nil : content.windows)) {
                BOOL match = testing ? [window.title isEqualToString:fixtureTitle]
                    : [@[@"Genshin Impact", @"原神"] containsObject:window.title ?: @""];
                if (match && window.windowLayer == 0) [matches addObject:window];
            }
            // YAAGL waits for its Wine server to stop before launching the game.
            // Keep only the native window open until the game is visible.
            if (!testing && matches.count != 1) {
                showWaitingWindow(matches.count > 1
                    ? @"Leave one Genshin Impact window visible. BetterGI will open automatically."
                    : @"Launch Genshin Impact through YAAGL and leave its window visible. BetterGI will open automatically.");
                retryAttach(root, payload, attempts);
                return;
            }
            if (!matches.count && testing && attempts > 0 && fixture.running) {
                retryAttach(root, payload, attempts - 1);
                return;
            }
            if (matches.count != 1) finish(1, @"Expected exactly one visible fixture window.");
            if (testing) fprintf(stderr, "Selected ScreenCaptureKit window %u, frame %s.\n", matches.firstObject.windowID,
                                 NSStringFromRect(matches.firstObject.frame).UTF8String);
            NSError *serverError = nil;
            NSDictionary *env = StartCaptureServer(matches.firstObject, testing, &serverError);
            if (!env) finish(1, serverError.localizedDescription);
            closeWaitingWindow();
            betterGI = launch(root, payload, testing ? @"YaaglProbe.exe" : @"BetterGI.exe",
                              testing ? @[@"--restart-probe"] : @[], env);

        });
    }];
}

typedef enum { InvalidArguments, LaunchBetterGI, TestWindow, TestDirect3D, TestPixels } HostAction;

static HostAction parseArguments(int argc, const char *argv[]) {
    if (argc == 1) return LaunchBetterGI;
    if (argc < 2 || argc > 3 || (argc == 3 && (!argv[2][0] || argv[2][0] == '-'))) return InvalidArguments;
    if (strcmp(argv[1], "--yaagl-data") == 0 && argc == 3) return LaunchBetterGI;
    if (strcmp(argv[1], "--self-test") == 0) return TestWindow;
    if (strcmp(argv[1], "--self-test-d3d") == 0) return TestDirect3D;
    if (strcmp(argv[1], "--test-pixels") == 0 && argc == 2) return TestPixels;
    return InvalidArguments;
}

int main(int argc, const char *argv[]) {
    @autoreleasepool {
        HostAction action = parseArguments(argc, argv);
        if (action == InvalidArguments) {
            fprintf(stderr, "Usage: BetterGIHost [--yaagl-data YAAGL_DATA | --self-test [YAAGL_DATA] | --self-test-d3d [YAAGL_DATA] | --test-pixels]\n");
            return 2;
        }
        if (action == TestPixels) {
            BOOL ok = VerifyCaptureFramePacking();
            fprintf(stderr, "%s native BGRA crop, padded rows and socket framing.\n", ok ? "PASS" : "FAIL");
            return ok ? 0 : 1;
        }
        testing = action == TestWindow || action == TestDirect3D;
        [NSApplication sharedApplication];
        [NSApp setActivationPolicy:NSApplicationActivationPolicyAccessory];
        dispatch_async(dispatch_get_main_queue(), ^{
            NSURL *root = argc > 2 ? [NSURL fileURLWithPath:@(argv[2])] : chooseLauncher();
            if (!root) finish(2, nil);
            if (!loaderFor(root) || ![NSFileManager.defaultManager fileExistsAtPath:child(root, @"wineprefix/system.reg").path])
                finish(1, @"Initialize Wine by launching the game in YAAGL first. Select the folder containing wine and wineprefix.");
            NSURL *payload = child(NSBundle.mainBundle.bundleURL.URLByDeletingLastPathComponent, @"BetterGI");
            if (![NSFileManager.defaultManager fileExistsAtPath:child(payload, @"BetterGI.exe").path]) {
                if (testing) finish(1, @"Missing adjacent BetterGI payload.");
                payload = chooseDirectory(@"Choose the extracted BetterGI folder containing BetterGI.exe.");
                if (!payload) finish(2, nil);
            }
            if (![NSFileManager.defaultManager isWritableFileAtPath:payload.path] ||
                ![NSFileManager.defaultManager fileExistsAtPath:child(payload, @"BetterGI.exe").path])
                finish(1, @"Move the extracted package to a writable folder and select its BetterGI directory.");
            if (!CGPreflightScreenCaptureAccess()) {
                if (testing) finish(77, @"Allow BetterGI for YAAGL in System Settings → Privacy & Security → Screen & System Audio Recording, then reopen it.");
                (void)CGRequestScreenCaptureAccess();
            }
            if (testing) fixture = launch(root, payload, @"YaaglProbe.exe", @[action == TestDirect3D ? @"--window-d3d" : @"--window"], @{});
            attach(root, payload, testing ? 45 : 0);
        });
        [NSApp run];
    }
    return 0;
}
