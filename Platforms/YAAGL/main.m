#import <Cocoa/Cocoa.h>
#import <libproc.h>
#import <sys/sysctl.h>
#import "CaptureServer.h"

static NSString *const fixtureTitle = @"BetterGI YAAGL test window";
static const int restartCode = 75;
// BetterGI exits with this code when asked to step aside while YAAGL starts or stops the game.
static const int pauseCode = 76;
static BOOL testing;
static NSTask *fixture, *betterGI;
static NSWindow *waitingWindow;
static NSTextField *waitingMessage;
static id waitingCloseObserver;
static NSURL *yaaglRoot, *payloadRoot;
static NSDictionary *bridgeEnvironment;
static BOOL paused;
static NSTimeInterval stepAsideSince, idleSince, pausedSince;
static BOOL gameWasOpen;
// Arguments the companion does not use itself are passed to BetterGI on its first launch,
// so schedulers can run tasks the same way as BetterGI.exe on Windows (for example --startGroups NAME).
static NSString *dataPath;
static NSArray<NSString *> *forwardedArguments;
static NSTimeInterval gameSeenSince;

// Quitting the companion also closes the BetterGI it started; ask it to save first.
static void stopBetterGI(void) {
    if (!betterGI.running) return;
    betterGI.terminationHandler = nil;
    if (CaptureServerSendCommand('Q')) {
        for (int i = 0; i < 50 && betterGI.running; i++) usleep(100000);
    }
    if (betterGI.running) [betterGI terminate];
}

static void finish(int code, NSString *message) {
    if (fixture.running) [fixture terminate];
    stopBetterGI();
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

static NSArray<NSString *> *const gameTitles = @[@"Genshin Impact", @"原神", @"YuanShen"];
static NSArray<NSString *> *startArguments(void);
static void enterPause(void);

static NSTask *launch(NSURL *root, NSURL *payload, NSString *exe, NSArray *args, NSDictionary *bridge) {
    NSTask *task = [NSTask new];
    task.executableURL = loaderFor(root);
    task.currentDirectoryURL = payload;
    task.arguments = [@[child(payload, exe).path] arrayByAddingObjectsFromArray:args];
    NSMutableDictionary *env = [NSProcessInfo.processInfo.environment mutableCopy];
    env[@"WINEPREFIX"] = child(root, @"wineprefix").path;
    env[@"WINEESYNC"] = @"1"; // The Genshin launch path sets this for both YAAGL renderers.
    [env addEntriesFromDictionary:bridge];
    if (bridge.count) {
        env[@"BETTERGI_MAC_RESTART_CODE"] = @(restartCode).stringValue;
        env[@"BETTERGI_MAC_PAUSE_CODE"] = @(pauseCode).stringValue;
        // With YAAGL's Retina mode Wine uses physical pixels; BetterGI scales its own interface by this factor.
        env[@"BETTERGI_MAC_BACKING_SCALE"] = [NSString stringWithFormat:@"%g", NSScreen.mainScreen.backingScaleFactor ?: 1];
    }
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
                    betterGI = launch(root, payload, exe, testing ? @[@"--verify"] : startArguments(), bridge);
                    return;
                }
                // A BetterGI asked to step aside may also have been stopped directly when it did not answer.
                if (!testing && ((task.terminationReason == NSTaskTerminationReasonExit && code == pauseCode) || stepAsideSince)) {
                    enterPause();
                    return;
                }
                finish(code, code ? [NSString stringWithFormat:@"Wine exited with status %d. See ~/Library/Logs/BetterGI for YAAGL/wine.log and the BetterGI log folder.", code] : nil);
            });
        };
    }
    if (![task launchAndReturnError:&error]) finish(1, error.localizedDescription);
    return task;
}


static void showWaitingWindow(NSString *heading, NSString *message) {
    if (waitingWindow) {
        waitingMessage.stringValue = message;
        return;
    }

    waitingWindow = [[NSWindow alloc] initWithContentRect:NSMakeRect(0, 0, 440, 132)
        styleMask:NSWindowStyleMaskTitled | NSWindowStyleMaskClosable backing:NSBackingStoreBuffered defer:NO];
    waitingWindow.title = @"BetterGI for YAAGL";
    waitingWindow.releasedWhenClosed = NO;
    NSTextField *title = [NSTextField labelWithString:heading];
    title.font = [NSFont boldSystemFontOfSize:NSFont.systemFontSize];
    waitingMessage = [NSTextField wrappingLabelWithString:message];
    NSStackView *body = [NSStackView stackViewWithViews:@[title, waitingMessage]];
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
    // Do not take focus from the game or launcher.
    [waitingWindow orderFrontRegardless];
}

static void closeWaitingWindow(void) {
    if (!waitingWindow) return;
    [NSNotificationCenter.defaultCenter removeObserver:waitingCloseObserver];
    waitingCloseObserver = nil;
    [waitingWindow close];
    waitingWindow = nil;
    waitingMessage = nil;
}

// Read a process's arguments. Wine rewrites argv[0] of Windows processes to their Windows command line.
static NSArray<NSString *> *processArguments(pid_t pid) {
    int mib[3] = {CTL_KERN, KERN_PROCARGS2, pid};
    size_t size = 0;
    if (sysctl(mib, 3, NULL, &size, NULL, 0) || size < sizeof(int)) return nil;
    NSMutableData *data = [NSMutableData dataWithLength:size];
    if (sysctl(mib, 3, data.mutableBytes, &size, NULL, 0)) return nil;
    const char *bytes = data.bytes, *end = bytes + size;
    int argc = *(const int *)bytes;
    const char *p = bytes + sizeof(int);
    while (p < end && *p) p++;   // executable path
    while (p < end && !*p) p++;  // padding
    NSMutableArray *args = [NSMutableArray array];
    for (int i = 0; i < argc && p < end; i++) {
        size_t length = strnlen(p, (size_t)(end - p));
        [args addObject:[[NSString alloc] initWithBytes:p length:length encoding:NSUTF8StringEncoding] ?: @""];
        p += length + 1;
    }
    return args;
}

static BOOL anyProcess(BOOL (^matches)(NSArray<NSString *> *args)) {
    int count = proc_listallpids(NULL, 0);
    if (count <= 0) return NO;
    NSMutableData *buffer = [NSMutableData dataWithLength:(NSUInteger)(count + 32) * sizeof(pid_t)];
    count = proc_listallpids(buffer.mutableBytes, (int)buffer.length);
    const pid_t *pids = buffer.bytes;
    for (int i = 0; i < count; i++) {
        if (pids[i] <= 0 || pids[i] == getpid()) continue;
        NSArray *args = processArguments(pids[i]);
        if (args.count && matches(args)) return YES;
    }
    return NO;
}

// YAAGL runs "wineserver -w" before it patches Wine and launches the game, and again after the game exits.
// That wait never ends while BetterGI keeps the prefix busy.
static BOOL yaaglWaitingForWine(void) {
    return anyProcess(^BOOL(NSArray<NSString *> *args) {
        return [args.firstObject.lastPathComponent isEqualToString:@"wineserver"] && [args containsObject:@"-w"];
    });
}

static BOOL gameProcessRunning(void) {
    return anyProcess(^BOOL(NSArray<NSString *> *args) {
        NSString *command = args.firstObject.lowercaseString;
        return ([command hasSuffix:@"\\genshinimpact.exe"] || [command hasSuffix:@"\\yuanshen.exe"]) && ![command hasPrefix:@"c:\\windows\\"];
    });
}

static BOOL gameWindowVisible(void) {
    NSArray *windows = CFBridgingRelease(CGWindowListCopyWindowInfo(kCGWindowListOptionOnScreenOnly | kCGWindowListExcludeDesktopElements, kCGNullWindowID));
    for (NSDictionary *window in windows) {
        if ([window[(__bridge NSString *)kCGWindowLayer] intValue] == 0
            && [gameTitles containsObject:window[(__bridge NSString *)kCGWindowName] ?: @""]) return YES;
    }
    return NO;
}

// Window titles of other apps are hidden until Screen Recording is allowed; fall back to the game process.
static BOOL gameOpen(void) {
    return gameWindowVisible() || (!CGPreflightScreenCaptureAccess() && gameProcessRunning());
}

// Start capture immediately when the game is already open.
static NSArray<NSString *> *startArguments(void) {
    return gameOpen() ? @[@"start"] : @[];
}

static void launchBetterGI(void) {
    paused = NO;
    gameWasOpen = gameWindowVisible();
    stepAsideSince = 0;
    closeWaitingWindow();
    NSArray *args = forwardedArguments.count ? forwardedArguments : startArguments();
    forwardedArguments = nil;
    betterGI = launch(yaaglRoot, payloadRoot, @"BetterGI.exe", args, bridgeEnvironment);
}

static void enterPause(void) {
    paused = YES;
    betterGI = nil;
    idleSince = 0;
    pausedSince = NSProcessInfo.processInfo.systemUptime;
    showWaitingWindow(@"BetterGI will reopen automatically",
                      @"YAAGL is starting or closing the game. BetterGI reopens once the game window appears. Close this window to quit BetterGI.");
}

// Coordinate BetterGI with YAAGL's game launch and shutdown.
static void watchLauncher(void) {
    NSTimeInterval now = NSProcessInfo.processInfo.systemUptime;
    BOOL waiting = yaaglWaitingForWine();
    if (!paused) {
        if (!waiting || !betterGI.running) {
            stepAsideSince = 0;
            // Start capture when the game opens after BetterGI, as BetterGI does when launched with the game.
            BOOL open = gameWindowVisible();
            if (!open) gameWasOpen = NO, gameSeenSince = 0;
            else if (!gameWasOpen && !gameSeenSince) gameSeenSince = now;
            else if (!gameWasOpen && now - gameSeenSince >= 2 && CaptureServerSendCommand('S')) gameWasOpen = YES;
            return;
        }
        if (!stepAsideSince) stepAsideSince = now;
        if (CaptureServerSendCommand('Q')) return;
        // BetterGI may still be starting; stop it directly if it never opens its control connection.
        if (now - stepAsideSince > 20) [betterGI terminate];
        return;
    }

    if (waiting) {
        idleSince = 0;
        return;
    }
    if (!idleSince) idleSince = now;
    if (gameOpen()) {
        // Give the client a moment to finish creating its window before capture starts.
        if (now - idleSince >= 2) launchBetterGI();
        return;
    }
    // After the game exits YAAGL restores its files and stops. While a game process is loading, keep waiting.
    if ((gameProcessRunning() && now - pausedSince < 180) || now - idleSince < 8) return;
    launchBetterGI();
}

static void attachFixture(NSURL *root, NSURL *payload, int attempts);

static void retryFixture(NSURL *root, NSURL *payload, int attempts) {
    dispatch_after(dispatch_time(DISPATCH_TIME_NOW, NSEC_PER_SEC), dispatch_get_main_queue(), ^{
        attachFixture(root, payload, attempts);
    });
}

// Self-tests wait for their fixture window, then run the probe against the production capture server.
static void attachFixture(NSURL *root, NSURL *payload, int attempts) {
    [SCShareableContent getShareableContentExcludingDesktopWindows:YES onScreenWindowsOnly:YES
        completionHandler:^(SCShareableContent *content, NSError *error) {
        dispatch_async(dispatch_get_main_queue(), ^{
            if (error) finish(1, error.localizedDescription);
            NSMutableArray<SCWindow *> *matches = [NSMutableArray array];
            for (SCWindow *window in content.windows)
                if ([window.title isEqualToString:fixtureTitle] && window.windowLayer == 0) [matches addObject:window];
            if (!matches.count && attempts > 0 && fixture.running) {
                retryFixture(root, payload, attempts - 1);
                return;
            }
            if (matches.count != 1) finish(1, @"Expected exactly one visible fixture window.");
            fprintf(stderr, "Selected ScreenCaptureKit window %u, frame %s.\n", matches.firstObject.windowID,
                    NSStringFromRect(matches.firstObject.frame).UTF8String);
            NSError *serverError = nil;
            NSMutableDictionary *env = [StartCaptureServer(@[fixtureTitle], YES, &serverError) mutableCopy];
            if (!env) finish(1, serverError.localizedDescription);
            env[@"BETTERGI_MAC_TITLE"] = fixtureTitle;
            betterGI = launch(root, payload, @"YaaglProbe.exe", @[@"--restart-probe"], env);
        });
    }];
}

typedef enum { InvalidArguments, LaunchBetterGI, TestWindow, TestDirect3D, TestPixels } HostAction;

static HostAction parseArguments(int argc, const char *argv[]) {
    if (argc >= 2 && (strcmp(argv[1], "--self-test") == 0 || strcmp(argv[1], "--self-test-d3d") == 0)) {
        if (argc > 3 || (argc == 3 && (!argv[2][0] || argv[2][0] == '-'))) return InvalidArguments;
        if (argc == 3) dataPath = @(argv[2]);
        return strcmp(argv[1], "--self-test") == 0 ? TestWindow : TestDirect3D;
    }
    if (argc >= 2 && strcmp(argv[1], "--test-pixels") == 0) return argc == 2 ? TestPixels : InvalidArguments;
    NSMutableArray<NSString *> *forwarded = [NSMutableArray array];
    for (int i = 1; i < argc; i++) {
        if (strcmp(argv[i], "--yaagl-data") == 0) {
            if (i + 1 >= argc || !argv[i + 1][0] || argv[i + 1][0] == '-') return InvalidArguments;
            dataPath = @(argv[++i]);
        } else if (strncmp(argv[i], "-psn_", 5) != 0) {
            [forwarded addObject:@(argv[i])];
        }
    }
    forwardedArguments = forwarded;
    return LaunchBetterGI;
}

int main(int argc, const char *argv[]) {
    @autoreleasepool {
        HostAction action = parseArguments(argc, argv);
        if (action == InvalidArguments) {
            fprintf(stderr, "Usage: BetterGIHost [--yaagl-data YAAGL_DATA] [BETTERGI_ARGUMENTS...] | --self-test [YAAGL_DATA] | --self-test-d3d [YAAGL_DATA] | --test-pixels\n");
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
        [NSNotificationCenter.defaultCenter addObserverForName:NSApplicationWillTerminateNotification object:nil queue:nil
            usingBlock:^(NSNotification *notification __attribute__((unused))) { stopBetterGI(); }];
        signal(SIGTERM, SIG_IGN);
        static dispatch_source_t terminate;
        terminate = dispatch_source_create(DISPATCH_SOURCE_TYPE_SIGNAL, SIGTERM, 0, dispatch_get_main_queue());
        dispatch_source_set_event_handler(terminate, ^{ finish(0, nil); });
        dispatch_resume(terminate);
        dispatch_async(dispatch_get_main_queue(), ^{
            NSURL *root = dataPath ? [NSURL fileURLWithPath:dataPath] : chooseLauncher();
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
            if (testing) {
                if (!CGPreflightScreenCaptureAccess())
                    finish(77, @"Allow BetterGI for YAAGL in System Settings → Privacy & Security → Screen & System Audio Recording, then reopen it.");
                fixture = launch(root, payload, @"YaaglProbe.exe", @[action == TestDirect3D ? @"--window-d3d" : @"--window"], @{});
                attachFixture(root, payload, 45);
                return;
            }

            yaaglRoot = root;
            payloadRoot = payload;
            NSError *serverError = nil;
            bridgeEnvironment = StartCaptureServer(gameTitles, NO, &serverError);
            if (!bridgeEnvironment) finish(1, serverError.localizedDescription);
            // BetterGI opens without the game. Capture starts once Screen Recording is allowed and the game is visible.
            if (!CGPreflightScreenCaptureAccess()) (void)CGRequestScreenCaptureAccess();
            if (yaaglWaitingForWine()) enterPause();
            else launchBetterGI();
            [NSTimer scheduledTimerWithTimeInterval:1 repeats:YES block:^(NSTimer *timer __attribute__((unused))) {
                watchLauncher();
            }];
        });
        [NSApp run];
    }
    return 0;
}
