#import <Cocoa/Cocoa.h>
#import "CaptureServer.h"

static NSString *fixtureTitle;
static const int restartCode = 75;
static BOOL testing;
static NSTask *fixture, *betterGI;
static dispatch_source_t fixtureFocusTimer;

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
    if (testing) env[@"BETTERGI_QA_FIXTURE_TITLE"] = fixtureTitle;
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

// Return a reason when the click could not be safely posted. This is only used in the disposable CI fixture.
static NSString *postFixtureClick(SCWindow *window) {
    NSDictionary *env = NSProcessInfo.processInfo.environment;
    if (![env[@"GITHUB_ACTIONS"] isEqualToString:@"true"] ||
        ![env[@"RUNNER_ENVIRONMENT"] isEqualToString:@"github-hosted"]) return @"outside the hosted runner";
    if (!CGPreflightPostEventAccess()) return @"macOS event posting permission unavailable";
    pid_t pid = window.owningApplication.processID;
    if (!fixture.running || pid <= 0 || ![window.title isEqualToString:fixtureTitle]) return @"fixture identity unavailable";
    if (NSWorkspace.sharedWorkspace.frontmostApplication.processIdentifier != pid) return @"fixture owner is not frontmost";
    CGPoint point = CGPointMake(CGRectGetMidX(window.frame), CGRectGetMidY(window.frame));
    NSArray *windows = CFBridgingRelease(CGWindowListCopyWindowInfo(kCGWindowListOptionOnScreenOnly, kCGNullWindowID));
    for (NSDictionary *entry in windows) {
        if ([entry[(__bridge NSString *)kCGWindowAlpha] doubleValue] <= 0) continue;
        NSDictionary *bounds = entry[(__bridge NSString *)kCGWindowBounds];
        CGRect frame;
        if (!bounds || !CGRectMakeWithDictionaryRepresentation((__bridge CFDictionaryRef)bounds, &frame))
            return @"cannot resolve the front-to-back window bounds";
        if (!CGRectContainsPoint(frame, point)) continue;
        // The random title is propagated only to the processes started for this host's trial.
        if ([entry[(__bridge NSString *)kCGWindowNumber] unsignedIntValue] != window.windowID ||
            [entry[(__bridge NSString *)kCGWindowOwnerPID] intValue] != pid ||
            ![entry[(__bridge NSString *)kCGWindowName] isEqualToString:fixtureTitle] ||
            !CGRectContainsPoint(CGRectInset(frame, 40, 60), point)) return @"fixture does not own the visible interior point";
        NSPoint local = NSMakePoint(point.x - CGRectGetMinX(frame), CGRectGetMaxY(frame) - point.y);
        NSTimeInterval now = NSProcessInfo.processInfo.systemUptime;
        NSEvent *down = [NSEvent mouseEventWithType:NSEventTypeLeftMouseDown location:local modifierFlags:0 timestamp:now
            windowNumber:window.windowID context:nil eventNumber:1 clickCount:1 pressure:1.0f];
        NSEvent *up = [NSEvent mouseEventWithType:NSEventTypeLeftMouseUp location:local modifierFlags:0 timestamp:now
            windowNumber:window.windowID context:nil eventNumber:1 clickCount:1 pressure:0.0f];
        CGEventRef mouseDown = down.CGEvent, mouseUp = up.CGEvent;
        if (!mouseDown || !mouseUp) return @"could not construct the fixture click";
        if (!fixture.running || NSWorkspace.sharedWorkspace.frontmostApplication.processIdentifier != pid)
            return @"fixture left foreground before event posting";
        CGEventSetLocation(mouseDown, point);
        CGEventSetLocation(mouseUp, point);
        CGEventPostToPid(pid, mouseDown);
        CGEventPostToPid(pid, mouseUp);
        fprintf(stderr, "QA native click posted to PID %d, window %u, point %.1f,%.1f.\n", pid, window.windowID, point.x, point.y);
        return nil;
    }
    return @"fixture interior is not visible in the WindowServer list";
}

static void observeFixture(SCWindow *window) {
    pid_t pid = window.owningApplication.processID;
    NSISO8601DateFormatter *timestamp = [NSISO8601DateFormatter new];
    timestamp.formatOptions = NSISO8601DateFormatWithInternetDateTime | NSISO8601DateFormatWithFractionalSeconds;
    void (^sample)(void) = ^{
        fprintf(stderr, "QA native focus %s: window %u, owner PID %d, fixture task PID %d, frontmost PID %d.\n",
                [timestamp stringFromDate:NSDate.date].UTF8String, window.windowID, pid,
                fixture.processIdentifier, NSWorkspace.sharedWorkspace.frontmostApplication.processIdentifier);
    };
    sample();
    fixtureFocusTimer = dispatch_source_create(DISPATCH_SOURCE_TYPE_TIMER, 0, 0, dispatch_get_main_queue());
    dispatch_source_set_timer(fixtureFocusTimer, dispatch_time(DISPATCH_TIME_NOW, NSEC_PER_SEC / 2), NSEC_PER_SEC / 2, NSEC_PER_MSEC * 20);
    dispatch_source_set_event_handler(fixtureFocusTimer, sample);
    dispatch_resume(fixtureFocusTimer);
    if ([NSProcessInfo.processInfo.environment[@"BETTERGI_QA_POST_FIXTURE_CLICK"] isEqualToString:@"1"]) {
        NSString *reason = postFixtureClick(window);
        if (reason) fprintf(stderr, "QA native click skipped: %s.\n", reason.UTF8String);
    }
}

static void attach(NSURL *root, NSURL *payload, int attempts) {
    [SCShareableContent getShareableContentExcludingDesktopWindows:YES onScreenWindowsOnly:YES
        completionHandler:^(SCShareableContent *content, NSError *error) {
        dispatch_async(dispatch_get_main_queue(), ^{
            if (error) finish(1, error.localizedDescription);
            NSMutableArray<SCWindow *> *matches = [NSMutableArray array];
            for (SCWindow *window in content.windows) {
                BOOL match = testing ? [window.title isEqualToString:fixtureTitle]
                    : [@[@"Genshin Impact", @"原神"] containsObject:window.title ?: @""];
                if (match && window.windowLayer == 0) [matches addObject:window];
            }
            if (!matches.count && testing && attempts > 0 && fixture.running) {
                dispatch_after(dispatch_time(DISPATCH_TIME_NOW, NSEC_PER_SEC), dispatch_get_main_queue(), ^{
                    attach(root, payload, attempts - 1);
                });
                return;
            }
            if (matches.count != 1) finish(1, testing ? @"Expected exactly one visible fixture window."
                : @"Start Genshin Impact through YAAGL and leave exactly one game window visible, then reopen BetterGI.");
            if (testing) fprintf(stderr, "Selected ScreenCaptureKit window %u, frame %s.\n", matches.firstObject.windowID,
                                 NSStringFromRect(matches.firstObject.frame).UTF8String);
            if (testing) observeFixture(matches.firstObject);
            NSError *serverError = nil;
            NSDictionary *env = StartCaptureServer(matches.firstObject, testing, &serverError);
            if (!env) finish(1, serverError.localizedDescription);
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
        if (testing) fixtureTitle = [@"BetterGI YAAGL test window " stringByAppendingString:NSUUID.UUID.UUIDString];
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
            if (!CGPreflightScreenCaptureAccess() && (testing || !CGRequestScreenCaptureAccess()))
                finish(testing ? 77 : 1, @"Allow BetterGI for YAAGL in System Settings → Privacy & Security → Screen & System Audio Recording, then reopen it.");
            if (testing) fixture = launch(root, payload, @"YaaglProbe.exe", @[action == TestDirect3D ? @"--window-d3d" : @"--window"], @{});
            attach(root, payload, 45);
        });
        [NSApp run];
    }
    return 0;
}
