#import <Cocoa/Cocoa.h>
#import <IOKit/pwr_mgt/IOPMLib.h>
#import <fcntl.h>
#import <sys/file.h>
#import <libproc.h>
#import <sys/sysctl.h>
#import "CaptureServer.h"

static NSString *const fixtureTitle = @"BetterGI YAAGL test window";
static const int restartCode = 75;
// BetterGI exits with this code when asked to step aside while YAAGL starts or stops the game.
static const int pauseCode = 76;
// BetterGI exits with this code after writing the download address of a newer package to yaagl-update.txt.
static const int updateCode = 77;
// The user's folders: settings, task groups, scripts, plugins and logs. An update does not replace them;
// of User it only refreshes the translations the package ships (User/I18n).
static NSArray<NSString *> *const userFolders = @[@"User", @"Data", @"Plugins", @"Repos", @"log"];
static BOOL updating;
// Held by the copy of the companion that runs BetterGI, from startup until it starts to quit.
static int instanceLock = -1;
static id forwardObserver;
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
// Arguments the companion does not use itself are passed to BetterGI,
// so schedulers can run tasks the same way as BetterGI.exe on Windows (for example --startGroups NAME).
// YAAGL makes BetterGI step aside before it starts the game, so they are kept until a BetterGI that received
// them has seen the game, and passed again when BetterGI reopens after a pause.
static NSString *dataPath;
static NSArray<NSString *> *forwardedArguments;
static NSTimeInterval forwardedSince;
// BetterGI waits up to 10 minutes for the game window (counted from after its own startup) before it gives up on a task;
// do not repeat the task after that. Measured with the wall clock, which keeps counting while the Mac sleeps, like BetterGI's wait.
static const NSTimeInterval forwardedArgumentsLifetime = 660;
static NSTimeInterval gameSeenSince;
// Turning off or unplugging the only monitor removes every display. BetterGI cannot create its windows then.
static BOOL waitingForDisplay;
static NSTimeInterval displayRemovedAt, nextDisplayCheck;
static IOPMAssertionID displayWakeRequest = kIOPMNullAssertionID;

// At least one active display with a usable mode that is not asleep.
static BOOL displayAvailable(void) {
    CGDirectDisplayID displays[16];
    uint32_t count = 0;
    if (CGGetActiveDisplayList(16, displays, &count) != kCGErrorSuccess) return NO;
    for (uint32_t i = 0; i < count; i++) {
        if (CGDisplayIsAsleep(displays[i])) continue;
        CGDisplayModeRef mode = CGDisplayCopyDisplayMode(displays[i]);
        BOOL usable = mode && CGDisplayModeGetWidth(mode) > 0 && CGDisplayModeGetHeight(mode) > 0;
        if (mode) CGDisplayModeRelease(mode);
        if (usable) return YES;
    }
    return NO;
}

static void displayChanged(CGDirectDisplayID display __attribute__((unused)), CGDisplayChangeSummaryFlags flags,
                           void *info __attribute__((unused))) {
    if (!(flags & (kCGDisplayRemoveFlag | kCGDisplayDisabledFlag))) return;
    dispatch_async(dispatch_get_main_queue(), ^{ displayRemovedAt = NSProcessInfo.processInfo.systemUptime; });
}

// Write the companion's own messages to host.log; BetterGI and Wine write to wine.log.
static void redirectHostLog(void) {
    NSFileManager *fs = NSFileManager.defaultManager;
    NSURL *logs = [[fs URLsForDirectory:NSLibraryDirectory inDomains:NSUserDomainMask].firstObject
        URLByAppendingPathComponent:@"Logs/BetterGI for YAAGL"];
    if (![fs createDirectoryAtURL:logs withIntermediateDirectories:YES attributes:nil error:nil]) return;
    int logFile = open([logs URLByAppendingPathComponent:@"host.log"].fileSystemRepresentation,
                   O_WRONLY | O_CREAT | O_APPEND | O_CLOEXEC, 0644);
    if (logFile < 0) return;
    fflush(stderr);
    dup2(logFile, STDERR_FILENO);
    close(logFile);
    setvbuf(stderr, NULL, _IOLBF, 0);
    NSString *build = [NSBundle.mainBundle objectForInfoDictionaryKey:@"CFBundleVersion"] ?: @"0";
    fprintf(stderr, "%s BetterGI for YAAGL build %s started.\n", NSDate.date.description.UTF8String, build.UTF8String);
}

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
    // Stop accepting task arguments from other copies and let one of them take over while this copy quits.
    if (forwardObserver) [NSDistributedNotificationCenter.defaultCenter removeObserver:forwardObserver];
    forwardObserver = nil;
    if (instanceLock >= 0) close(instanceLock);
    instanceLock = -1;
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
static void enterPause(void);
static void startUpdate(void);
static void waitForDisplay(void);
static void showWaitingWindow(NSString *heading, NSString *message);
// A BetterGI that crashes while starting (for example WPF failing on a monitor Wine still lists after a display
// change) is reopened a few times, with a growing delay, instead of quitting the companion.
static NSTimeInterval betterGIStartedAt, retryNotBefore;
static int startupFailures;
static const int startupRetryLimit = 10;
static const NSTimeInterval startupWindow = 45;
// Task arguments another copy of the companion passed (for example from a scheduler). They go to the running
// BetterGI over the control link once it is up, or to the next BetterGI's command line if none is running.
static NSArray<NSString *> *pendingForward;
static NSString *const forwardNotification = @"org.bettergi.yaagl.forward-arguments";
static NSString *const forwardAckNotification = @"org.bettergi.yaagl.forward-arguments-received";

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
        env[@"BETTERGI_MAC_UPDATE_CODE"] = @(updateCode).stringValue;
        env[@"BETTERGI_MAC_BUILD"] = [NSBundle.mainBundle objectForInfoDictionaryKey:@"CFBundleVersion"] ?: @"0";
        NSString *repository = [NSBundle.mainBundle objectForInfoDictionaryKey:@"BetterGIUpdateRepository"];
        if (repository.length) env[@"BETTERGI_MAC_UPDATE_REPO"] = repository;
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
        // Keep one previous copy once the log grows large; BetterGI's own logs rotate daily.
        NSNumber *size = [fs attributesOfItemAtPath:log.path error:nil][NSFileSize];
        if (size.unsignedLongLongValue > 20ull << 20) {
            NSURL *previous = child(logs, @"wine.1.log");
            [fs removeItemAtURL:previous error:nil];
            [fs moveItemAtURL:log toURL:previous error:nil];
        }
        if (![fs fileExistsAtPath:log.path]) [fs createFileAtPath:log.path contents:nil attributes:nil];
        NSFileHandle *handle = [NSFileHandle fileHandleForWritingToURL:log error:&error];
        if (!handle) finish(1, error.localizedDescription);
        [handle seekToEndOfFile];
        task.standardError = handle;
        task.standardOutput = handle;
    }
    NSError *error = nil;
    if (bridge.count) {
        NSTimeInterval startedAt = NSProcessInfo.processInfo.systemUptime;
        if (!testing) betterGIStartedAt = startedAt;
        task.terminationHandler = ^(NSTask *task) {
            dispatch_async(dispatch_get_main_queue(), ^{
                int code = task.terminationStatus;
                NSTimeInterval now = NSProcessInfo.processInfo.systemUptime;
                if (forwardedArguments && NSDate.timeIntervalSinceReferenceDate - forwardedSince > forwardedArgumentsLifetime)
                    forwardedArguments = nil;
                if (task.terminationReason == NSTaskTerminationReasonExit && code == restartCode) {
                    // Like a restart on Windows, the reopened BetterGI does not repeat the command-line task.
                    forwardedArguments = nil;
                    gameWasOpen = NO;
                    gameSeenSince = 0;
                    if (!testing && !displayAvailable()) {
                        waitForDisplay();
                        return;
                    }
                    betterGI = launch(root, payload, exe, testing ? @[@"--verify"] : @[], bridge);
                    return;
                }
                if (!testing && task.terminationReason == NSTaskTerminationReasonExit && code == updateCode) {
                    startUpdate();
                    return;
                }
                // A BetterGI asked to step aside may also have been stopped directly when it did not answer.
                if (!testing && ((task.terminationReason == NSTaskTerminationReasonExit && code == pauseCode) || stepAsideSince)) {
                    enterPause();
                    return;
                }
                // Losing the display can crash BetterGI. Reopen it once a display is back instead of quitting.
                if (!testing && (task.terminationReason != NSTaskTerminationReasonExit || code)
                    && (!displayAvailable() || (displayRemovedAt && now - displayRemovedAt < 10))) {
                    fprintf(stderr, "BetterGI exited with status %d after the display went away; it reopens when a display is available.\n", code);
                    waitForDisplay();
                    return;
                }
                // A crash soon after starting is usually Wine still settling after a display change: retry with a growing delay.
                if (!testing && (task.terminationReason != NSTaskTerminationReasonExit || code)
                    && now - startedAt < startupWindow && startupFailures < startupRetryLimit) {
                    startupFailures++;
                    if (args.count && !forwardedArguments.count) {
                        forwardedArguments = args;
                        forwardedSince = NSDate.timeIntervalSinceReferenceDate;
                    }
                    NSTimeInterval delay = MIN(10 * startupFailures, 60);
                    fprintf(stderr, "%s BetterGI exited with status %d %.0f s after starting; reopening it in %.0f s (attempt %d of %d).\n",
                            NSDate.date.description.UTF8String, code, now - startedAt, delay, startupFailures, startupRetryLimit);
                    retryNotBefore = now + delay;
                    paused = YES;
                    betterGI = nil;
                    idleSince = 0;
                    pausedSince = now;
                    showWaitingWindow(@"BetterGI will reopen automatically",
                                      @"BetterGI closed while starting. It reopens in a few seconds. Close this window to quit BetterGI.");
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

static void launchBetterGI(void) {
    if (!displayAvailable()) {
        waitForDisplay();
        return;
    }
    waitingForDisplay = NO;
    paused = NO;
    // Command-line tasks start capture themselves. Otherwise the watcher sends 'S' once BetterGI's control
    // link is up, instead of passing "start", which BetterGI treats as a task and then skips its startup checks.
    gameWasOpen = forwardedArguments.count > 0;
    gameSeenSince = 0;
    stepAsideSince = 0;
    closeWaitingWindow();
    if (pendingForward.count) {
        forwardedArguments = pendingForward;
        forwardedSince = NSDate.timeIntervalSinceReferenceDate;
        pendingForward = nil;
    }
    NSArray *args = forwardedArguments.count ? forwardedArguments : @[];
    // A BetterGI that opens with the game already running runs the task now. Otherwise keep the arguments:
    // YAAGL makes this BetterGI step aside before it starts the game, and the BetterGI reopened afterwards needs them.
    if (!forwardedArguments.count || gameOpen()) forwardedArguments = nil;
    else forwardedSince = NSDate.timeIntervalSinceReferenceDate;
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

// Wait in the paused state until a display is available, then reopen BetterGI as after a pause.
static void waitForDisplay(void) {
    if (!waitingForDisplay) fprintf(stderr, "%s No display is available; waiting before opening BetterGI.\n",
                                    NSDate.date.description.UTF8String);
    waitingForDisplay = YES;
    nextDisplayCheck = 0;
    paused = YES;
    betterGI = nil;
    idleSince = 0;
    pausedSince = NSProcessInfo.processInfo.systemUptime;
    showWaitingWindow(@"BetterGI will reopen automatically",
                      @"No display is available. Turn the monitor on or reconnect it; BetterGI reopens once a display is back. Close this window to quit BetterGI.");
}

// Coordinate BetterGI with YAAGL's game launch and shutdown.
static void watchLauncher(void) {
    if (updating) return;
    NSTimeInterval now = NSProcessInfo.processInfo.systemUptime;
    if (paused && waitingForDisplay) {
        if (now < nextDisplayCheck) return;
        nextDisplayCheck = now + 3;
        if (!displayAvailable()) {
            // Wakes a display that is only asleep; a powered-off or unplugged monitor stays unavailable.
            IOPMAssertionDeclareUserActivity(CFSTR("BetterGI for YAAGL waiting for a display"), kIOPMUserActiveLocal, &displayWakeRequest);
            return;
        }
        fprintf(stderr, "%s A display is available again.\n", NSDate.date.description.UTF8String);
        waitingForDisplay = NO;
        // Continue as after a pause, which gives WindowServer and the game window a few seconds to settle.
        idleSince = 0;
        pausedSince = now;
        showWaitingWindow(@"BetterGI will reopen automatically",
                          @"A display is available again. BetterGI reopens in a few seconds. Close this window to quit BetterGI.");
        return;
    }
    BOOL waiting = yaaglWaitingForWine();
    if (!paused && betterGI.running && now - betterGIStartedAt >= startupWindow) startupFailures = 0;
    if (pendingForward && !paused && !waiting && !stepAsideSince && betterGI.running && CaptureServerHasControlClient()) {
        // Hand the arguments to the running BetterGI over the control link. Starting another BetterGI.exe to
        // forward them would create a Wine process that takes focus from the game.
        NSData *json = [NSJSONSerialization dataWithJSONObject:pendingForward options:0 error:nil];
        if (json && [json writeToURL:child(payloadRoot, @"yaagl-task.json") atomically:YES] && CaptureServerSendCommand('T')) {
            // Without the game, YAAGL makes this BetterGI step aside when it launches it; pass them again to the
            // BetterGI reopened afterwards, as for arguments given on the command line.
            if (!gameWindowVisible()) {
                forwardedArguments = pendingForward;
                forwardedSince = NSDate.timeIntervalSinceReferenceDate;
            }
            pendingForward = nil;
        }
    }
    if (!paused) {
        if (!waiting || !betterGI.running) {
            stepAsideSince = 0;
            // Start capture when the game opens after BetterGI, as BetterGI does when launched with the game.
            BOOL open = gameWindowVisible();
            if (!open) gameWasOpen = NO, gameSeenSince = 0;
            // A BetterGI that kept its command-line task and then found the game itself runs it; do not repeat it later.
            else if (gameWasOpen) forwardedArguments = nil;
            else if (!gameWasOpen && !gameSeenSince) gameSeenSince = now;
            else if (!gameWasOpen && now - gameSeenSince >= 2 && CaptureServerSendCommand('S')) {
                gameWasOpen = YES;
                // This BetterGI has seen the game and runs the command-line task itself; do not repeat it after a pause.
                forwardedArguments = nil;
            }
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
    if (now < retryNotBefore) return;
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

// Another copy of the companion was opened with task arguments (for example by a scheduler running
// open -n -a "BetterGI for YAAGL" --args --startGroups NAME). Run them in this BetterGI.
static void receiveForwardedArguments(NSArray<NSString *> *args) {
    fprintf(stderr, "%s Received task arguments from another copy of the companion.\n", NSDate.date.description.UTF8String);
    // Sent to a running BetterGI once its control link is up (watchLauncher), or passed on the command line of the
    // BetterGI that opens next (launchBetterGI, or the reopen after an update).
    pendingForward = args;
    if (payloadRoot) watchLauncher();
}

// Package update: download, unpack, keep the signature identity, replace program files, reopen.

static NSString *runTool(NSString *path, NSArray<NSString *> *arguments, int *status) {
    NSTask *task = [NSTask new];
    task.executableURL = [NSURL fileURLWithPath:path];
    task.arguments = arguments;
    NSPipe *pipe = [NSPipe pipe];
    task.standardOutput = pipe;
    task.standardError = pipe;
    NSError *error = nil;
    if (![task launchAndReturnError:&error]) {
        *status = -1;
        return error.localizedDescription;
    }
    NSData *output = [pipe.fileHandleForReading readDataToEndOfFile];
    [task waitUntilExit];
    *status = task.terminationStatus;
    return [[NSString alloc] initWithData:output encoding:NSUTF8StringEncoding] ?: @"";
}

// Screen Recording permission follows the code signature. Sign the new app with the certificate that signed this one.
static NSString *signingAuthority(NSString *bundle) {
    int status = 0;
    NSString *output = runTool(@"/usr/bin/codesign", @[@"-dvv", bundle], &status);
    for (NSString *line in [output componentsSeparatedByString:@"\n"])
        if ([line hasPrefix:@"Authority="]) return [line substringFromIndex:10];
    return nil;
}

static void updateFailed(NSString *message) {
    updating = NO;
    NSAlert *alert = [NSAlert new];
    alert.messageText = @"BetterGI for YAAGL could not update";
    alert.informativeText = [message stringByAppendingString:@"\n\nBetterGI reopens with the version you have."];
    [NSApp activateIgnoringOtherApps:YES];
    [alert runModal];
    launchBetterGI();
}

// Runs off the main thread. Returns an error message, or nil after the new files are in place.
static NSString *installUpdate(NSURL *archive, NSURL *staging) {
    NSFileManager *fs = NSFileManager.defaultManager;
    NSURL *extracted = child(staging, @"extracted");
    int status = 0;
    NSString *output = runTool(@"/usr/bin/ditto", @[@"-x", @"-k", archive.path, extracted.path], &status);
    if (status) return [@"The downloaded package could not be unpacked. " stringByAppendingString:output];
    NSURL *package = child(extracted, @"BetterGI for YAAGL");
    NSURL *newApp = child(package, @"BetterGI for YAAGL.app");
    NSURL *newPayload = child(package, @"BetterGI");
    if (![fs isExecutableFileAtPath:child(newApp, @"Contents/MacOS/BetterGIHost").path] ||
        ![fs fileExistsAtPath:child(newPayload, @"BetterGI.exe").path])
        return @"The downloaded package does not contain BetterGI for YAAGL.app and BetterGI/BetterGI.exe.";
    runTool(@"/usr/bin/xattr", @[@"-dr", @"com.apple.quarantine", package.path], &status);

    NSString *authority = signingAuthority(NSBundle.mainBundle.bundlePath);
    if (authority) {
        output = runTool(@"/usr/bin/codesign", @[@"--force", @"--sign", authority, newApp.path], &status);
        if (status) return [NSString stringWithFormat:@"Signing the new app with \"%@\" failed. %@", authority, output];
    }
    output = runTool(@"/usr/bin/codesign", @[@"--verify", @"--strict", newApp.path], &status);
    if (status) return [@"The new app's signature is not valid. " stringByAppendingString:output];

    // Replace the program files and remove files the new build no longer ships, keeping the user's folders.
    NSMutableArray *arguments = [@[@"-a", @"--ignore-times", @"--delete"] mutableCopy];
    for (NSString *folder in userFolders) [arguments addObject:[NSString stringWithFormat:@"--exclude=/%@/", folder]];
    [arguments addObjectsFromArray:@[[newPayload.path stringByAppendingString:@"/"], [payloadRoot.path stringByAppendingString:@"/"]]];
    output = runTool(@"/usr/bin/rsync", arguments, &status);
    if (status) return [@"Copying the new BetterGI files failed. " stringByAppendingString:output];
    // Refresh the translations shipped in User/I18n without touching anything else in User.
    NSURL *newTranslations = child(newPayload, @"User/I18n");
    if ([fs fileExistsAtPath:newTranslations.path]) {
        [fs createDirectoryAtURL:child(payloadRoot, @"User/I18n") withIntermediateDirectories:YES attributes:nil error:nil];
        output = runTool(@"/usr/bin/rsync", @[@"-a", @"--ignore-times", [newTranslations.path stringByAppendingString:@"/"],
                                              [child(payloadRoot, @"User/I18n").path stringByAppendingString:@"/"]], &status);
        if (status) return [@"Copying the new translations failed. " stringByAppendingString:output];
    }

    NSURL *app = NSBundle.mainBundle.bundleURL;
    NSURL *oldApp = child(staging, @"previous.app");
    NSError *error = nil;
    if (![fs moveItemAtURL:app toURL:oldApp error:&error]) return error.localizedDescription;
    if (![fs moveItemAtURL:newApp toURL:app error:&error]) {
        [fs moveItemAtURL:oldApp toURL:app error:nil];
        return error.localizedDescription;
    }
    NSURL *readme = child(package, @"README.md");
    NSURL *installedReadme = child(app.URLByDeletingLastPathComponent, @"README.md");
    if ([fs fileExistsAtPath:readme.path] && [fs fileExistsAtPath:installedReadme.path]) {
        [fs removeItemAtURL:installedReadme error:nil];
        [fs copyItemAtURL:readme toURL:installedReadme error:nil];
    }
    return nil;
}

static void startUpdate(void) {
    betterGI = nil;
    NSURL *request = child(payloadRoot, @"yaagl-update.txt");
    NSString *address = [[NSString stringWithContentsOfURL:request encoding:NSUTF8StringEncoding error:nil]
        stringByTrimmingCharactersInSet:NSCharacterSet.whitespaceAndNewlineCharacterSet];
    [NSFileManager.defaultManager removeItemAtURL:request error:nil];
    NSURL *url = address.length ? [NSURL URLWithString:address] : nil;
    if (![url.scheme isEqualToString:@"https"] || ![url.host isEqualToString:@"github.com"]) {
        updateFailed(@"BetterGI did not provide a GitHub download address.");
        return;
    }

    updating = YES;
    NSURL *staging = child(NSBundle.mainBundle.bundleURL.URLByDeletingLastPathComponent, @".yaagl-update");
    [NSFileManager.defaultManager removeItemAtURL:staging error:nil];
    NSError *error = nil;
    if (![NSFileManager.defaultManager createDirectoryAtURL:staging withIntermediateDirectories:YES attributes:nil error:&error]) {
        updateFailed(error.localizedDescription);
        return;
    }
    showWaitingWindow(@"Updating BetterGI for YAAGL", @"Downloading the new package… Close this window to cancel and quit.");
    NSURLSessionDownloadTask *download = [NSURLSession.sharedSession downloadTaskWithURL:url
        completionHandler:^(NSURL *location, NSURLResponse *response, NSError *downloadError) {
            NSURL *archive = child(staging, @"package.zip");
            NSInteger code = [response isKindOfClass:NSHTTPURLResponse.class] ? ((NSHTTPURLResponse *)response).statusCode : 0;
            NSError *moveError = nil;
            NSString *failure = downloadError ? downloadError.localizedDescription
                : code != 200 ? [NSString stringWithFormat:@"The download failed with HTTP status %ld.", (long)code]
                : ![NSFileManager.defaultManager moveItemAtURL:location toURL:archive error:&moveError] ? moveError.localizedDescription
                : nil;
            if (!failure) {
                // Installing cannot be cancelled safely: keep the window open until it finishes.
                dispatch_sync(dispatch_get_main_queue(), ^{
                    showWaitingWindow(@"", @"Installing the new version… Please wait.");
                    if (waitingCloseObserver) [NSNotificationCenter.defaultCenter removeObserver:waitingCloseObserver];
                    waitingCloseObserver = nil;
                    waitingWindow.styleMask &= ~NSWindowStyleMaskClosable;
                });
                failure = installUpdate(archive, staging);
            }
            dispatch_async(dispatch_get_main_queue(), ^{
                if (failure) {
                    [NSFileManager.defaultManager removeItemAtURL:staging error:nil];
                    closeWaitingWindow();
                    updateFailed(failure);
                    return;
                }
                // Reopen from the new bundle once this process has exited, then remove the old copy.
                NSTask *reopen = [NSTask new];
                reopen.executableURL = [NSURL fileURLWithPath:@"/bin/sh"];
                // Pass the YAAGL folder in use, so the reopened companion does not pick or ask for another one.
                // Task arguments received during the update are passed to the reopened companion as well.
                NSArray *carried = pendingForward.count ? pendingForward : forwardedArguments.count ? forwardedArguments : @[];
                reopen.arguments = [@[@"-c", @"p=$1 s=$2 a=$3 d=$4; shift 4; while kill -0 \"$p\" 2>/dev/null; do sleep 0.2; done; rm -rf \"$s\"; open \"$a\" --args --yaagl-data \"$d\" \"$@\"", @"sh",
                                     @(NSProcessInfo.processInfo.processIdentifier).stringValue, staging.path,
                                     NSBundle.mainBundle.bundleURL.path, yaaglRoot.path] arrayByAddingObjectsFromArray:carried];
                [reopen launchAndReturnError:nil];
                exit(0);
            });
        }];
    [NSTimer scheduledTimerWithTimeInterval:0.5 repeats:YES block:^(NSTimer *timer) {
        if (download.state != NSURLSessionTaskStateRunning) {
            [timer invalidate];
            return;
        }
        int64_t total = download.countOfBytesExpectedToReceive, received = download.countOfBytesReceived;
        if (total > 0)
            showWaitingWindow(@"", [NSString stringWithFormat:@"Downloading the new package… %lld of %lld MB. Close this window to cancel and quit.",
                                    received >> 20, total >> 20]);
    }];
    [download resume];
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

// Listen for task arguments from other copies as soon as this copy holds the lock, and confirm each delivery.
static void listenForForwardedArguments(void) {
    forwardObserver = [NSDistributedNotificationCenter.defaultCenter addObserverForName:forwardNotification object:nil
        queue:NSOperationQueue.mainQueue usingBlock:^(NSNotification *notification) {
            NSArray *args = notification.userInfo[@"arguments"];
            NSString *token = notification.userInfo[@"token"];
            if (![args isKindOfClass:NSArray.class] || !args.count || args.count > 64 || ![token isKindOfClass:NSString.class]) return;
            for (id arg in args) if (![arg isKindOfClass:NSString.class]) return;
            [NSDistributedNotificationCenter.defaultCenter postNotificationName:forwardAckNotification object:nil
                userInfo:@{@"token": token} deliverImmediately:YES];
            receiveForwardedArguments(args);
        }];
}

static BOOL tryInstanceLock(int fd) {
    if (flock(fd, LOCK_EX | LOCK_NB) != 0) return NO;
    instanceLock = fd;
    listenForForwardedArguments();
    return YES;
}

// Returns YES when this copy should run. Otherwise the running copy has received the task arguments (or been
// brought forward), and this copy exits.
static BOOL acquireInstanceLock(void) {
    NSString *path = [NSTemporaryDirectory() stringByAppendingPathComponent:@"org.bettergi.yaagl.companion.lock"];
    int fd = open(path.fileSystemRepresentation, O_RDWR | O_CREAT | O_CLOEXEC, 0600);
    if (fd < 0) return YES;
    if (tryInstanceLock(fd)) return YES;
    if (!forwardedArguments.count) {
        for (NSRunningApplication *app in [NSRunningApplication runningApplicationsWithBundleIdentifier:NSBundle.mainBundle.bundleIdentifier ?: @""])
            if (app.processIdentifier != getpid() && !app.terminated) [app activateWithOptions:0];
        close(fd);
        return NO;
    }
    // Hand the arguments over and wait for the running copy to confirm. If it is quitting, it releases the lock
    // and this copy takes over with its own arguments.
    NSString *token = NSUUID.UUID.UUIDString;
    __block BOOL received = NO;
    id ack = [NSDistributedNotificationCenter.defaultCenter addObserverForName:forwardAckNotification object:nil
        queue:NSOperationQueue.mainQueue usingBlock:^(NSNotification *notification) {
            if ([notification.userInfo[@"token"] isEqual:token]) received = YES;
        }];
    BOOL acquired = NO;
    for (int i = 0; i < 60 && !received && !acquired; i++) {
        if (i % 10 == 0)
            [NSDistributedNotificationCenter.defaultCenter postNotificationName:forwardNotification object:nil
                userInfo:@{@"arguments": forwardedArguments, @"token": token} deliverImmediately:YES];
        [NSRunLoop.currentRunLoop runUntilDate:[NSDate dateWithTimeIntervalSinceNow:0.5]];
        if (!received) acquired = tryInstanceLock(fd);
    }
    [NSDistributedNotificationCenter.defaultCenter removeObserver:ack];
    // The other copy quit before taking the arguments; this one runs them.
    if (acquired) return YES;
    close(fd);
    if (!received) fprintf(stderr, "The running BetterGI for YAAGL did not respond; the task arguments were not delivered.\n");
    return NO;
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
        // Only one companion runs. A second copy (open -n) passes its task arguments to the first and exits.
        if (!testing && !acquireInstanceLock()) return 0;
        if (!testing) redirectHostLog();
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
            CGDisplayRegisterReconfigurationCallback(displayChanged, NULL);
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
