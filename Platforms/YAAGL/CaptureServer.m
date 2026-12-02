#import "CaptureServer.h"
#import <CoreVideo/CoreVideo.h>
#import <arpa/inet.h>
#import <netinet/tcp.h>
#import <sys/socket.h>
#import <unistd.h>

@interface WindowStream : NSObject <SCStreamOutput, SCStreamDelegate>
- (instancetype)initWithWindow:(SCWindow *)window width:(uint32_t)width height:(uint32_t)height;
- (CVPixelBufferRef)copyFrame CF_RETURNS_RETAINED;
- (void)close;
@end

@implementation WindowStream {
    SCStream *_stream;
    CVPixelBufferRef _latest;
    BOOL _failed;
    dispatch_semaphore_t _ready;
}

- (instancetype)initWithWindow:(SCWindow *)window width:(uint32_t)width height:(uint32_t)height {
    self = [super init];
    if (!self) return nil;
    _ready = dispatch_semaphore_create(0);
    SCContentFilter *filter = [[SCContentFilter alloc] initWithDesktopIndependentWindow:window];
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

static BOOL validRegion(const uint32_t r[6]) {
    return r[0] && r[1] && r[0] <= 8192 && r[1] <= 8192 && (uint64_t)r[0] * r[1] <= 33554432
        && r[4] && r[5] && r[4] <= r[0] && r[5] <= r[1] && r[2] <= r[0]-r[4] && r[3] <= r[1]-r[5];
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
    BOOL ok = validRegion(region) && !validRegion(invalid)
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

static void serve(int fd, NSString *token, SCWindow *window) {
    struct timeval timeout = {5, 0};
    int one = 1;
    setsockopt(fd, SOL_SOCKET, SO_NOSIGPIPE, &one, sizeof(one));
    setsockopt(fd, SOL_SOCKET, SO_RCVTIMEO, &timeout, sizeof(timeout));
    setsockopt(fd, SOL_SOCKET, SO_SNDTIMEO, &timeout, sizeof(timeout));
    setsockopt(fd, IPPROTO_TCP, TCP_NODELAY, &one, sizeof(one));
    char supplied[32];
    if (!transfer(fd, supplied, sizeof(supplied), NO) || timingsafe_bcmp(supplied, token.UTF8String, 32)) return;
    uint8_t ok = 1;
    if (!transfer(fd, &ok, 1, YES)) return;
    // An attached dispatcher can be idle while the game is in the background.
    timeout.tv_sec = 0;
    setsockopt(fd, SOL_SOCKET, SO_RCVTIMEO, &timeout, sizeof(timeout));
    WindowStream *stream = nil;
    NSMutableData *scratch = [NSMutableData data];
    uint32_t w = 0, h = 0, r[6];
    while (transfer(fd, r, sizeof(r), NO)) {
        @autoreleasepool {
            for (int i = 0; i < 6; i++) r[i] = CFSwapInt32LittleToHost(r[i]);
            if (!validRegion(r)) break;
            if (r[0] != w || r[1] != h) {
                [stream close];
                w = r[0]; h = r[1];
                stream = [[WindowStream alloc] initWithWindow:window width:w height:h];
            }
            if (!stream || stream.failed) break;
            CVPixelBufferRef frame = [stream copyFrame];
            BOOL sent = sendFrame(fd, frame, r, scratch);
            CVPixelBufferRelease(frame);
            if (!sent) break;
        }
    }
    [stream close];
}

NSDictionary<NSString *, NSString *> *StartCaptureServer(SCWindow *window, NSError **error) {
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
    dispatch_semaphore_t slots = dispatch_semaphore_create(4);
    dispatch_async(queue, ^{
        for (;;) {
            int peer = accept(fd, NULL, NULL);
            if (peer < 0) { if (errno == EINTR) continue; break; }
            if (dispatch_semaphore_wait(slots, DISPATCH_TIME_NOW)) { close(peer); continue; }
            fcntl(peer, F_SETFD, FD_CLOEXEC);
            dispatch_async(queue, ^{
                @autoreleasepool { serve(peer, token, window); }
                close(peer);
                dispatch_semaphore_signal(slots);
            });
        }
        close(fd);
    });
    return @{@"BETTERGI_MAC_TOKEN":token, @"BETTERGI_MAC_PORT":@(ntohs(addr.sin_port)).stringValue,
             @"BETTERGI_MAC_TITLE":window.title};
}
