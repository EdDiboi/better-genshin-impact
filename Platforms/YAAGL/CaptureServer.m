#import "CaptureServer.h"
#import "WebWindow.h"
#import <CoreGraphics/CoreGraphics.h>
#import <CoreVideo/CoreVideo.h>
#import <IOKit/pwr_mgt/IOPMLib.h>
#import <arpa/inet.h>
#import <netinet/tcp.h>
#import <os/lock.h>
#import <stdatomic.h>
#import <sys/socket.h>
#import <unistd.h>

// Both APIs must deliver the same unshadowed, cursor-free BGRA surface.
static SCStreamConfiguration *windowConfiguration(uint32_t width, uint32_t height) {
    SCStreamConfiguration *config = [SCStreamConfiguration new];
    config.width = width;
    config.height = height;
    config.showsCursor = NO;
    config.ignoreShadowsSingleWindow = YES;
    config.ignoreGlobalClipSingleWindow = YES;
    config.preservesAspectRatio = NO;
    config.scalesToFit = YES;
    config.colorSpaceName = kCGColorSpaceSRGB;
    config.pixelFormat = kCVPixelFormatType_32BGRA;
    return config;
}

@interface WindowStream : NSObject <SCStreamOutput, SCStreamDelegate>
- (instancetype)initWithWindow:(SCWindow *)window width:(uint32_t)width height:(uint32_t)height diagnostics:(BOOL)diagnostics;
- (CVPixelBufferRef)copyFrame CF_RETURNS_RETAINED;
- (void)close;
@end

@implementation WindowStream {
    SCStream *_stream;
    CVPixelBufferRef _latest;
    BOOL _failed;
    BOOL _reportFirstFrame;
    dispatch_semaphore_t _ready;
}

- (instancetype)initWithWindow:(SCWindow *)window width:(uint32_t)width height:(uint32_t)height diagnostics:(BOOL)diagnostics {
    self = [super init];
    if (!self) return nil;
    _ready = dispatch_semaphore_create(0);
    _reportFirstFrame = diagnostics;
    SCContentFilter *filter = [[SCContentFilter alloc] initWithDesktopIndependentWindow:window];
    SCStreamConfiguration *config = windowConfiguration(width, height);
    config.minimumFrameInterval = CMTimeMake(1, 60);
    config.queueDepth = 3;
    _stream = [[SCStream alloc] initWithFilter:filter configuration:config delegate:self];
    NSError *error = nil;
    if (![_stream addStreamOutput:self type:SCStreamOutputTypeScreen
              sampleHandlerQueue:dispatch_queue_create("org.bettergi.frames", DISPATCH_QUEUE_SERIAL) error:&error]) {
        NSLog(@"Cannot register capture output: %@", error);
        return nil;
    }
    [_stream startCaptureWithCompletionHandler:^(NSError *failure) {
        if (failure) [self stream:self->_stream didStopWithError:failure];
    }];
    // The first request may precede ScreenCaptureKit's first complete frame.
    dispatch_semaphore_wait(_ready, dispatch_time(DISPATCH_TIME_NOW, 1500 * NSEC_PER_MSEC));
    return self;
}

- (void)stream:(SCStream *)stream didOutputSampleBuffer:(CMSampleBufferRef)sample ofType:(SCStreamOutputType)type {
    NSArray *attachments = (__bridge NSArray *)CMSampleBufferGetSampleAttachmentsArray(sample, false);
    NSNumber *status = attachments.firstObject[SCStreamFrameInfoStatus];
    if (!status || status.integerValue == SCFrameStatusIdle) return;
    CVPixelBufferRef image = status.integerValue == SCFrameStatusComplete ? CMSampleBufferGetImageBuffer(sample) : NULL;
    if (_reportFirstFrame && image) {
        _reportFirstFrame = NO;
        fprintf(stderr, "First ScreenCaptureKit buffer %zux%zu, stride %zu, content %s.\n",
                CVPixelBufferGetWidth(image), CVPixelBufferGetHeight(image), CVPixelBufferGetBytesPerRow(image),
                [attachments.firstObject[SCStreamFrameInfoContentRect] description].UTF8String ?: "(unavailable)");
    }
    @synchronized (self) {
        if (_failed) return;
        CVPixelBufferRelease(_latest);
        _latest = CVPixelBufferRetain(image);
    }
    if (image) dispatch_semaphore_signal(_ready);
}

- (void)stream:(SCStream *)stream didStopWithError:(NSError *)error {
    NSLog(@"Game window capture stopped: %@", error);
    @synchronized (self) {
        _failed = YES;
        CVPixelBufferRelease(_latest);
        _latest = NULL;
    }
    dispatch_semaphore_signal(_ready);
}

- (CVPixelBufferRef)copyFrame {
    @synchronized (self) { return CVPixelBufferRetain(_latest); }
}

- (BOOL)failed {
    @synchronized (self) { return _failed; }
}

- (void)close {
    [_stream stopCaptureWithCompletionHandler:nil];
    [_stream removeStreamOutput:self type:SCStreamOutputTypeScreen error:nil];
    _stream = nil;
}

- (void)dealloc { CVPixelBufferRelease(_latest); }
@end

// Handle short socket I/O and interruption. Each connection carries whole frames in order.
static BOOL transfer(int fd, void *data, size_t length, BOOL sending) {
    uint8_t *bytes = data;
    while (length) {
        ssize_t n = sending ? send(fd, bytes, length, 0) : recv(fd, bytes, length, 0);
        if (n < 0 && errno == EINTR) continue;
        if (n <= 0) return NO;
        bytes += n;
        length -= (size_t)n;
    }
    return YES;
}

// Control connections stay open for the BetterGI lifetime and receive one-byte commands.
static const uint32_t controlMagic = 0x4C525443; // "CTRL"
static const uint32_t webMagic = 0x56424557;     // "WEBV": show the script repository page served on request[1]
static NSMutableSet<NSNumber *> *controlClients;

BOOL CaptureServerHasControlClient(void) {
    @synchronized (controlClients) { return controlClients.count > 0; }
}

BOOL CaptureServerSendCommand(uint8_t command) {
    BOOL sent = NO;
    @synchronized (controlClients) {
        for (NSNumber *fd in controlClients) sent |= send(fd.intValue, &command, 1, 0) == 1;
    }
    return sent;
}

static void holdControlConnection(int fd) {
    @synchronized (controlClients) { [controlClients addObject:@(fd)]; }
    uint8_t ignored;
    while (recv(fd, &ignored, 1, 0) > 0 || errno == EINTR) {}
    @synchronized (controlClients) { [controlClients removeObject:@(fd)]; }
}

// A sleeping display stops ScreenCaptureKit. Keep it awake while any capture connection is open.
static os_unfair_lock captureClientLock = OS_UNFAIR_LOCK_INIT;
static int captureClients;
static IOPMAssertionID displayAssertion = kIOPMNullAssertionID;

static void captureClientsChanged(int delta) {
    os_unfair_lock_lock(&captureClientLock);
    captureClients += delta;
    if (captureClients > 0 && displayAssertion == kIOPMNullAssertionID) {
        if (IOPMAssertionCreateWithName(kIOPMAssertionTypePreventUserIdleDisplaySleep, kIOPMAssertionLevelOn,
                                        CFSTR("BetterGI for YAAGL capture"), &displayAssertion) != kIOReturnSuccess)
            displayAssertion = kIOPMNullAssertionID;
    } else if (captureClients <= 0 && displayAssertion != kIOPMNullAssertionID) {
        IOPMAssertionRelease(displayAssertion);
        displayAssertion = kIOPMNullAssertionID;
    }
    os_unfair_lock_unlock(&captureClientLock);
}

// Adding, removing, waking or rearranging displays invalidates streams and window geometry.
static atomic_uint displayGeneration;

// Wine can leave parts of BetterGI's windows white after displays come and go, so ask it to
// repaint once the configuration has settled, and again in case Wine updates its monitor list late.
static atomic_uint displayChangeTicket;

static void notifyDisplayChange(unsigned ticket, double delay) {
    dispatch_after(dispatch_time(DISPATCH_TIME_NOW, (int64_t)(delay * NSEC_PER_SEC)),
                   dispatch_get_global_queue(QOS_CLASS_UTILITY, 0), ^{
        if (atomic_load(&displayChangeTicket) == ticket) CaptureServerSendCommand('D');
    });
}

static void displayReconfigured(CGDirectDisplayID display __attribute__((unused)), CGDisplayChangeSummaryFlags flags,
                                void *info __attribute__((unused))) {
    if (flags & kCGDisplayBeginConfigurationFlag) return;
    atomic_fetch_add(&displayGeneration, 1);
    unsigned ticket = atomic_fetch_add(&displayChangeTicket, 1) + 1;
    notifyDisplayChange(ticket, 2);
    notifyDisplayChange(ticket, 8);
}

static BOOL validRegion(const uint32_t r[6]) {
    return r[0] && r[1] && r[0] <= 8192 && r[1] <= 8192 && (uint64_t)r[0] * r[1] <= 33554432
        && r[4] && r[5] && r[4] <= r[0] && r[5] <= r[1] && r[2] <= r[0]-r[4] && r[3] <= r[1]-r[5];
}

// WindowServer and Wine update independently. A smaller client can fit inside stale native
// bounds, so even a successful mapping must be revalidated after a bounded interval.
typedef struct {
    uint32_t request[10], region[6];
    NSTimeInterval nextCheck;
    BOOL valid;
} GeometryCache;

typedef BOOL (^RegionReader)(const uint32_t *request, uint32_t *region, BOOL changed);

static BOOL refreshGeometry(GeometryCache *cache, const uint32_t request[10], NSTimeInterval now, RegionReader readRegion) {
    BOOL changed = memcmp(cache->request, request, sizeof(cache->request)) != 0;
    if (changed || now >= cache->nextCheck) {
        memcpy(cache->request, request, sizeof(cache->request));
        cache->valid = readRegion(request, cache->region, changed);
        cache->nextCheck = now + (cache->valid ? 0.25 : 1.0 / 60);
    }
    return cache->valid;
}

// Simulate a same-origin shrink where one native query still returns the old surface.
static BOOL verifyGeometryRefresh(void) {
    GeometryCache cache = {0};
    uint32_t request[10] = {968, 574, 4, 30, 960, 540, 144, 130, 1920, 1080};
    __block uint32_t width = 960, height = 572, calls = 0;
    RegionReader readRegion = ^BOOL(const uint32_t *client, uint32_t *region, BOOL changed __attribute__((unused))) {
        calls++;
        uint32_t reported[6] = {width, height, 0, 32, client[4], client[5]};
        memcpy(region, reported, sizeof(reported));
        return validRegion(region);
    };
    if (!refreshGeometry(&cache, request, 1.0, readRegion)) return NO;
    request[0] = 808; request[1] = 484; request[4] = 800; request[5] = 450;
    if (!refreshGeometry(&cache, request, 1.01, readRegion) || cache.region[0] != 960) return NO;
    width = 800; height = 482;
    if (!refreshGeometry(&cache, request, 1.02, readRegion) || calls != 2) return NO;
    if (!refreshGeometry(&cache, request, 1.27, readRegion) || cache.region[0] != width || cache.region[1] != height) return NO;
    width = 700;
    return !refreshGeometry(&cache, request, 1.53, readRegion) && !refreshGeometry(&cache, request, 1.54, readRegion) && calls == 4;
}

static BOOL sendFrame(int fd, CVPixelBufferRef frame, const uint32_t r[6], NSMutableData *scratch) {
    uint32_t count = 0;
    if (!frame || CVPixelBufferGetWidth(frame) != r[0] || CVPixelBufferGetHeight(frame) != r[1]
        || CVPixelBufferGetPixelFormatType(frame) != kCVPixelFormatType_32BGRA
        || CVPixelBufferLockBaseAddress(frame, kCVPixelBufferLock_ReadOnly) != kCVReturnSuccess)
        return transfer(fd, &count, 4, YES);
    count = r[4] * r[5] * 4;
    size_t stride = CVPixelBufferGetBytesPerRow(frame), row = r[4] * 4;
    uint8_t *src = (uint8_t *)CVPixelBufferGetBaseAddress(frame) + r[3] * stride + r[2] * 4;
    // Release the WindowServer surface before a potentially slow Wine consumer blocks.
    scratch.length = count;
    uint8_t *dst = scratch.mutableBytes;
    if (stride == row) memcpy(dst, src, count);
    else for (uint32_t y = 0; y < r[5]; y++) memcpy(dst + y * row, src + y * stride, row);
    CVPixelBufferUnlockBaseAddress(frame, kCVPixelBufferLock_ReadOnly);
    uint32_t header = CFSwapInt32HostToLittle(count);
    return transfer(fd, &header, 4, YES) && transfer(fd, dst, count, YES);
}

BOOL VerifyCaptureFramePacking(void) {
    // A five-pixel surface with an eight-pixel row stride makes padding and crop mistakes observable.
    uint32_t pixels[32];
    for (size_t i = 0; i < 32; i++) pixels[i] = 0xff000000 | (uint32_t)i;
    CVPixelBufferRef frame = NULL;
    if (CVPixelBufferCreateWithBytes(NULL, 5, 4, kCVPixelFormatType_32BGRA, pixels, 32,
                                     NULL, NULL, NULL, &frame) != kCVReturnSuccess) return NO;
    int sockets[2];
    if (socketpair(AF_UNIX, SOCK_STREAM, 0, sockets)) { CVPixelBufferRelease(frame); return NO; }
    uint32_t region[6] = {5, 4, 1, 1, 3, 2}, invalid[6] = {5, 4, 4, 1, 3, 2};
    uint32_t size = 0, received[6] = {0};
    NSMutableData *scratch = [NSMutableData data];
    BOOL ok = verifyGeometryRefresh() && validRegion(region) && !validRegion(invalid)
        && sendFrame(sockets[0], frame, region, scratch)
        && transfer(sockets[1], &size, sizeof(size), NO) && CFSwapInt32LittleToHost(size) == sizeof(received)
        && transfer(sockets[1], received, sizeof(received), NO)
        && memcmp(received, pixels + 9, 12) == 0 && memcmp(received + 3, pixels + 17, 12) == 0
        && sendFrame(sockets[0], NULL, region, scratch) && transfer(sockets[1], &size, sizeof(size), NO) && size == 0;
    close(sockets[0]);
    close(sockets[1]);
    CVPixelBufferRelease(frame);
    return ok;
}

// Wine's Win32 outer bounds include virtual borders. WindowServer reports the actual
// decorated window in display points. Map the Win32 client into that native surface.
static BOOL nativeRegion(CGWindowID window, const uint32_t request[10], uint32_t region[6], BOOL describe) {
    NSArray *info = CFBridgingRelease(CGWindowListCopyWindowInfo(kCGWindowListOptionIncludingWindow, window));
    NSDictionary *bounds = info.firstObject[(__bridge NSString *)kCGWindowBounds];
    CGRect frame, display = CGDisplayBounds(CGMainDisplayID());
    if (!bounds || !CGRectMakeWithDictionaryRepresentation((__bridge CFDictionaryRef)bounds, &frame)
        || CGRectIsEmpty(frame) || CGRectIsEmpty(display) || !request[8] || !request[9]) return NO;
    double sx = request[8] / display.size.width, sy = request[9] / display.size.height;
    long width = lround(frame.size.width * sx), height = lround(frame.size.height * sy);
    long left = (int32_t)request[6] - lround((frame.origin.x - display.origin.x) * sx);
    long top = (int32_t)request[7] - lround((frame.origin.y - display.origin.y) * sy);
    if (describe) fprintf(stderr, "WindowServer %.1f,%.1f %.1fx%.1f points; Win32 client %d,%d %ux%u; mapped crop %ld,%ld on %ldx%ld.\n",
        frame.origin.x, frame.origin.y, frame.size.width, frame.size.height, (int32_t)request[6], (int32_t)request[7],
        request[4], request[5], left, top, width, height);
    if (width < request[4] || height < request[5] || width > 8192 || height > 8192
        || left < -1 || top < -1 || left + request[4] > width + 1 || top + request[5] > height + 1) return NO;
    region[0] = (uint32_t)width; region[1] = (uint32_t)height;
    region[2] = (uint32_t)MAX(0L, MIN(left, width - request[4]));
    region[3] = (uint32_t)MAX(0L, MIN(top, height - request[5]));
    region[4] = request[4]; region[5] = request[5];
    return validRegion(region);
}

// The game can start after BetterGI, and can be restarted. Resolve its native window when a client asks for frames.
static SCWindow *findWindow(NSArray<NSString *> *titles, const uint32_t request[10]) {
    dispatch_semaphore_t done = dispatch_semaphore_create(0);
    __block NSArray<SCWindow *> *windows = nil;
    [SCShareableContent getShareableContentExcludingDesktopWindows:YES onScreenWindowsOnly:YES
        completionHandler:^(SCShareableContent *content, NSError *error) {
            windows = error ? nil : content.windows;
            dispatch_semaphore_signal(done);
        }];
    if (dispatch_semaphore_wait(done, dispatch_time(DISPATCH_TIME_NOW, NSEC_PER_SEC))) return nil;
    SCWindow *fallback = nil;
    for (SCWindow *window in windows) {
        if (window.windowLayer != 0 || ![titles containsObject:window.title ?: @""]) continue;
        uint32_t region[6];
        if (nativeRegion(window.windowID, request, region, NO)) return window;
        if (!fallback) fallback = window;
    }
    return fallback;
}

// SCWindow carries geometry from its enumeration. Rebind only to the selected process/window and
// wait until its current dimensions agree with the WindowServer surface used for the client crop.
static SCContentFilter *currentWindowFilter(SCWindow *selected, const uint32_t r[6], const uint32_t request[10]) {
    CGRect display = CGDisplayBounds(CGMainDisplayID());
    if (CGRectIsEmpty(display)) return nil;
    double sx = request[8] / display.size.width, sy = request[9] / display.size.height;
    uint32_t width = r[0], height = r[1];
    dispatch_semaphore_t done = dispatch_semaphore_create(0);
    __block SCWindow *current = nil;
    [SCShareableContent getShareableContentExcludingDesktopWindows:YES onScreenWindowsOnly:YES
        completionHandler:^(SCShareableContent *content, NSError *error) {
            for (SCWindow *candidate in (error ? nil : content.windows)) {
                if (candidate.windowID == selected.windowID && candidate.owningApplication.processID == selected.owningApplication.processID
                    && lround(candidate.frame.size.width * sx) == width && lround(candidate.frame.size.height * sy) == height) {
                    current = candidate;
                    break;
                }
            }
            dispatch_semaphore_signal(done);
        }];
    if (dispatch_semaphore_wait(done, dispatch_time(DISPATCH_TIME_NOW, NSEC_PER_SEC)) || !current) return nil;
    return [[SCContentFilter alloc] initWithDesktopIndependentWindow:current];
}

// Request one presentation at a time. ARC owns the callback result even when a timed-out client leaves.
static CVPixelBufferRef copySnapshot(SCContentFilter *filter, SCStreamConfiguration *config) CF_RETURNS_RETAINED;
static CVPixelBufferRef copySnapshot(SCContentFilter *filter, SCStreamConfiguration *config) {
    dispatch_semaphore_t done = dispatch_semaphore_create(0);
    __block id image = nil;
    [SCScreenshotManager captureSampleBufferWithFilter:filter configuration:config
        completionHandler:^(CMSampleBufferRef sample, NSError *error) {
            if (!error && sample && CMSampleBufferIsValid(sample) && CMSampleBufferDataIsReady(sample)) {
                NSArray *attachments = (__bridge NSArray *)CMSampleBufferGetSampleAttachmentsArray(sample, false);
                NSNumber *status = attachments.firstObject[SCStreamFrameInfoStatus];
                if (!status || status.integerValue == SCFrameStatusComplete)
                    image = (__bridge id)CMSampleBufferGetImageBuffer(sample);
            }
            dispatch_semaphore_signal(done);
        }];
    if (dispatch_semaphore_wait(done, dispatch_time(DISPATCH_TIME_NOW, NSEC_PER_SEC))) return NULL;
    return CVPixelBufferRetain((__bridge CVPixelBufferRef)image);
}

static void serve(int fd, NSString *token, NSArray<NSString *> *titles, BOOL diagnostics) {
    struct timeval timeout = {5, 0};
    int one = 1;
    setsockopt(fd, SOL_SOCKET, SO_NOSIGPIPE, &one, sizeof(one));
    setsockopt(fd, SOL_SOCKET, SO_RCVTIMEO, &timeout, sizeof(timeout));
    setsockopt(fd, SOL_SOCKET, SO_SNDTIMEO, &timeout, sizeof(timeout));
    setsockopt(fd, IPPROTO_TCP, TCP_NODELAY, &one, sizeof(one));
    char supplied[32];
    if (!transfer(fd, supplied, sizeof(supplied), NO) || timingsafe_bcmp(supplied, token.UTF8String, 32)) return;
    uint8_t ok = 2;
    if (!transfer(fd, &ok, 1, YES)) return;
    // An attached dispatcher can be idle while the game is in the background.
    timeout.tv_sec = 0;
    setsockopt(fd, SOL_SOCKET, SO_RCVTIMEO, &timeout, sizeof(timeout));
    __block SCWindow *window = nil;
    NSTimeInterval nextLookup = 0;
    WindowStream *stream = nil;
    SCContentFilter *snapshotFilter = nil;
    SCStreamConfiguration *snapshotConfig = nil;
    BOOL snapshots = NO;
    NSMutableData *scratch = [NSMutableData data];
    uint32_t w = 0, h = 0, request[10];
    GeometryCache geometry = {0};
    uint32_t *r = geometry.region;
    RegionReader readRegion = ^BOOL(const uint32_t *client, uint32_t *region, BOOL changed) {
        return nativeRegion(window.windowID, client, region, diagnostics && changed);
    };
    BOOL first = YES;
    unsigned generation = atomic_load(&displayGeneration);
    NSTimeInterval lastRequest = 0, noFrameSince = 0;
    while (transfer(fd, request, sizeof(request), NO)) {
        @autoreleasepool {
            for (int i = 0; i < 10; i++) request[i] = CFSwapInt32LittleToHost(request[i]);
            if (first && request[0] == controlMagic) {
                holdControlConnection(fd);
                return;
            }
            if (first && request[0] == webMagic) {
                uint16_t port = (uint16_t)request[1];
                uint32_t accepted = CFSwapInt32HostToLittle(port && port == request[1] ? 1 : 0);
                if (accepted) dispatch_async(dispatch_get_main_queue(), ^{ ShowScriptRepositoryWindow(port); });
                transfer(fd, &accepted, sizeof(accepted), YES);
                return;
            }
            if (first) captureClientsChanged(1);
            first = NO;
            if (!validRegion(request)) break;
            NSTimeInterval now = NSProcessInfo.processInfo.systemUptime;
            // A client that stopped asking for frames is idle, not stalled. Slow lookups can take a few seconds.
            if (now - lastRequest > 5) noFrameSince = 0;
            lastRequest = now;
            const char *restart = NULL;
            if (atomic_load(&displayGeneration) != generation) {
                // Let WindowServer settle, then select the game window again with a new stream.
                usleep(500000);
                generation = atomic_load(&displayGeneration);
                now = NSProcessInfo.processInfo.systemUptime;
                restart = "the display configuration changed";
            } else if (noFrameSince && now - noFrameSince > 3) {
                restart = "no game frame arrived for 3 seconds";
            }
            if (restart) {
                if (window) fprintf(stderr, "Restarting game window capture: %s.\n", restart);
                [stream close];
                stream = nil;
                // Keep a resized window on snapshots: a fresh stream can stay on Wine's old presentation.
                snapshotFilter = nil;
                w = h = 0;
                window = nil;
                nextLookup = 0;
                noFrameSince = 0;
            }
            // Select the game window on first use, and again after it closes or the game restarts.
            if (!window && now >= nextLookup) {
                window = findWindow(titles, request);
                nextLookup = now + 1;
                memset(&geometry, 0, sizeof(geometry));
                if (window && diagnostics) fprintf(stderr, "Selected ScreenCaptureKit window %u, frame %s.\n", window.windowID,
                                                   NSStringFromRect(window.frame).UTF8String);
            }
            if (!window || !refreshGeometry(&geometry, request, now, readRegion)) {
                noFrameSince = 0;
                if (window && !geometry.valid && now >= nextLookup) {
                    // The window may have closed; look again rather than holding a stale one.
                    [stream close];
                    stream = nil;
                    snapshots = NO;
                    w = h = 0;
                    window = nil;
                }
                uint32_t empty = 0;
                if (!transfer(fd, &empty, sizeof(empty), YES)) break;
                continue;
            }
            if (r[0] != w || r[1] != h) {
                if (diagnostics) fprintf(stderr, "Native surface %ux%u, crop %u,%u %ux%u, Wine client %d,%d, desktop %ux%u.\n",
                    r[0], r[1], r[2], r[3], r[4], r[5], (int32_t)request[6], (int32_t)request[7], request[8], request[9]);
                if (stream) {
                    // Wine's resized Metal window can leave even a replacement SCStream on the old presentation.
                    [stream close];
                    stream = nil;
                    snapshots = YES;
                }
                w = r[0]; h = r[1];
                if (snapshots) {
                    snapshotFilter = nil;
                    snapshotConfig = windowConfiguration(w, h);
                } else {
                    stream = [[WindowStream alloc] initWithWindow:window width:w height:h diagnostics:diagnostics];
                    if (!stream) break;
                }
            }
            if (stream.failed) {
                // The window closed. Report no frame and select it again on the next request.
                [stream close];
                stream = nil;
                snapshots = NO;
                w = h = 0;
                window = nil;
                nextLookup = 0;
                noFrameSince = 0;
                uint32_t empty = 0;
                if (!transfer(fd, &empty, sizeof(empty), YES)) break;
                continue;
            }
            CVPixelBufferRef frame = NULL;
            if (snapshots) {
                if (!snapshotFilter) snapshotFilter = currentWindowFilter(window, r, request);
                if (snapshotFilter) frame = copySnapshot(snapshotFilter, snapshotConfig);
                if (!frame) snapshotFilter = nil;
            } else {
                frame = [stream copyFrame];
            }
            if (frame && CVPixelBufferGetWidth(frame) == r[0] && CVPixelBufferGetHeight(frame) == r[1]) noFrameSince = 0;
            else if (!noFrameSince) noFrameSince = now;
            BOOL sent = sendFrame(fd, frame, r, scratch);
            CVPixelBufferRelease(frame);
            if (!sent) break;
        }
    }
    [stream close];
    if (!first) captureClientsChanged(-1);
}

NSDictionary<NSString *, NSString *> *StartCaptureServer(NSArray<NSString *> *titles, BOOL diagnostics, NSError **error) {
    controlClients = [NSMutableSet set];
    CGDisplayRegisterReconfigurationCallback(displayReconfigured, NULL);
    int fd = socket(AF_INET, SOCK_STREAM, 0);
    struct sockaddr_in addr = {.sin_len=sizeof(addr), .sin_family=AF_INET, .sin_addr.s_addr=htonl(INADDR_LOOPBACK)};
    socklen_t length = sizeof(addr);
    if (fd < 0 || bind(fd, (struct sockaddr *)&addr, length) || listen(fd, 8) || getsockname(fd, (struct sockaddr *)&addr, &length)) {
        if (error) *error = [NSError errorWithDomain:NSPOSIXErrorDomain code:errno userInfo:nil];
        if (fd >= 0) close(fd);
        return nil;
    }
    fcntl(fd, F_SETFD, FD_CLOEXEC);
    NSString *token = [NSUUID.UUID.UUIDString stringByReplacingOccurrencesOfString:@"-" withString:@""];
    dispatch_queue_t queue = dispatch_get_global_queue(QOS_CLASS_USER_INITIATED, 0);
    dispatch_semaphore_t slots = dispatch_semaphore_create(6);
    dispatch_async(queue, ^{
        for (;;) {
            int peer = accept(fd, NULL, NULL);
            if (peer < 0) { if (errno == EINTR) continue; break; }
            if (dispatch_semaphore_wait(slots, DISPATCH_TIME_NOW)) { close(peer); continue; }
            fcntl(peer, F_SETFD, FD_CLOEXEC);
            dispatch_async(queue, ^{
                @autoreleasepool { serve(peer, token, titles, diagnostics); }
                close(peer);
                dispatch_semaphore_signal(slots);
            });
        }
        close(fd);
    });
    return @{@"BETTERGI_MAC_TOKEN":token, @"BETTERGI_MAC_PORT":@(ntohs(addr.sin_port)).stringValue};
}
