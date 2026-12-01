#import <Foundation/Foundation.h>
#import <IOBluetooth/IOBluetooth.h>
#include <errno.h>
#include <fcntl.h>
#include <signal.h>
#include <unistd.h>

// One process owns one transient SDP record and one channel. The first stdout
// byte signals a connection (+) or a setup error (! followed by a line).
// After +, stdin/stdout carry only the application's authenticated TLS stream.
@interface RadioHost : NSObject <IOBluetoothRFCOMMChannelDelegate>
@property(readonly) BOOL stopped;
- (NSString *)start;
- (void)stop;
@end

@implementation RadioHost {
    IOBluetoothSDPServiceRecord *_record;
    IOBluetoothUserNotification *_notification;
    IOBluetoothRFCOMMChannel *_channel;
    dispatch_source_t _input;
    dispatch_source_t _output;
    NSMutableData *_toRadio;
    NSMutableData *_toParent;
    BOOL _inputSuspended;
    BOOL _disconnected;
    BOOL _stopped;
}

- (NSString *)start {
    IOBluetoothHostController *controller = [IOBluetoothHostController defaultController];
    if (!controller || controller.powerState != kBluetoothHCIPowerStateON)
        return @"Turn on Bluetooth and allow Bluetooth access for AirDropPro in System Settings.";

    NSUUID *service = [[NSUUID alloc] initWithUUIDString:@"28eb2fa5-32a4-4c62-947b-ef8c4ad52291"];
    uuid_t bytes;
    [service getUUIDBytes:bytes];
    NSData *uuid = [NSData dataWithBytes:bytes length:sizeof(bytes)];
    NSDictionary *channelNumber = @{@"DataElementType": @1, @"DataElementSize": @1, @"DataElementValue": @1};
    NSDictionary *attributes = @{
        @"0001 - ServiceClassIDList": @[uuid],
        @"0004 - ProtocolDescriptorList": @[
            @[[IOBluetoothSDPUUID uuid16:0x0100]],                 // L2CAP
            @[[IOBluetoothSDPUUID uuid16:0x0003], channelNumber]  // RFCOMM, actual channel selected by macOS
        ],
        @"0005 - BrowseGroupList": @[[IOBluetoothSDPUUID uuid16:0x1002]],
        @"0100 - ServiceName": @"AirDropPro"
    };
    _record = [IOBluetoothSDPServiceRecord publishedServiceRecordWithDictionary:attributes];
    BluetoothRFCOMMChannelID channelID = 0;
    if (!_record || [_record getRFCOMMChannelID:&channelID] != kIOReturnSuccess || !channelID)
        return @"macOS could not advertise AirDropPro. Check Bluetooth access in Privacy & Security.";

    _toParent = [NSMutableData data];
    _notification = [IOBluetoothRFCOMMChannel registerForChannelOpenNotifications:self
        selector:@selector(opened:channel:) withChannelID:channelID
        direction:kIOBluetoothUserNotificationChannelDirectionIncoming];
    if (!_notification)
        return @"macOS could not listen for the paired laptop.";

    int flags = fcntl(STDOUT_FILENO, F_GETFL);
    if (flags == -1 || fcntl(STDOUT_FILENO, F_SETFL, flags | O_NONBLOCK) == -1)
        return @"Could not open the Bluetooth listener's output pipe.";
    _input = dispatch_source_create(DISPATCH_SOURCE_TYPE_READ, STDIN_FILENO, 0, dispatch_get_main_queue());
    dispatch_source_set_event_handler(_input, ^{ [self readFromParent]; });
    dispatch_resume(_input);
    return nil;
}

- (void)opened:(IOBluetoothUserNotification *)notification channel:(IOBluetoothRFCOMMChannel *)channel {
    if (_stopped || _channel || ![[channel getDevice] isPaired]) {
        [channel closeChannel];
        return;
    }
    _channel = channel;
    _toRadio = [NSMutableData dataWithLength:[channel getMTU]];
    [_toParent appendBytes:"+" length:1];
    if (_toRadio.length == 0 || [channel setDelegate:self] != kIOReturnSuccess) {
        [self stop];
        return;
    }
    [self flushToParent];
}

- (void)readFromParent {
    // A read source fires on EOF even before a laptop connects. Losing the
    // parent always tears down the advertisement rather than orphaning a helper.
    char unused;
    void *buffer = _channel ? _toRadio.mutableBytes : &unused;
    ssize_t count = read(STDIN_FILENO, buffer, _channel ? _toRadio.length : 1);
    if (count < 0 && (errno == EINTR || errno == EAGAIN)) return;
    if (count <= 0 || !_channel || _disconnected) {
        [self stop];
        return;
    }
    // Keep the MTU-sized buffer alive and unchanged until IOBluetooth's callback.
    dispatch_suspend(_input);
    _inputSuspended = YES;
    if ([_channel writeAsync:buffer length:(UInt16)count refcon:NULL] != kIOReturnSuccess)
        [self stop];
}

- (void)rfcommChannelWriteComplete:(IOBluetoothRFCOMMChannel *)channel refcon:(void *)context status:(IOReturn)status {
    if (_stopped || channel != _channel) return;
    if (status != kIOReturnSuccess) {
        [self stop];
        return;
    }
    if (_inputSuspended) {
        _inputSuspended = NO;
        dispatch_resume(_input);
    }
}

- (void)rfcommChannelData:(IOBluetoothRFCOMMChannel *)channel data:(void *)bytes length:(size_t)length {
    if (!_stopped && channel == _channel)
        [self queueForParent:bytes length:length];
}

- (void)queueForParent:(const void *)bytes length:(size_t)length {
    // Avoid blocking the Bluetooth run loop when the app is reading slowly.
    // The TLS receiver treats a dropped, incomplete stream as a failed transfer.
    if (length > 2 * 1024 * 1024 - _toParent.length) {
        [self stop];
        return;
    }
    [_toParent appendBytes:bytes length:length];
    if (!_output) [self flushToParent];
}

- (void)flushToParent {
    if (_stopped) return;
    while (_toParent.length) {
        ssize_t count = write(STDOUT_FILENO, _toParent.bytes, _toParent.length);
        if (count < 0 && errno == EINTR) continue;
        if (count < 0 && errno == EAGAIN) {
            if (!_output) {
                _output = dispatch_source_create(DISPATCH_SOURCE_TYPE_WRITE, STDOUT_FILENO, 0, dispatch_get_main_queue());
                dispatch_source_set_event_handler(_output, ^{ [self flushToParent]; });
                dispatch_resume(_output);
            }
            return;
        }
        if (count <= 0) {
            [self stop];
            return;
        }
        [_toParent replaceBytesInRange:NSMakeRange(0, (NSUInteger)count) withBytes:NULL length:0];
    }
    if (_output) {
        dispatch_source_cancel(_output);
        _output = nil;
    }
    if (_disconnected) [self stop];
}

- (void)rfcommChannelClosed:(IOBluetoothRFCOMMChannel *)channel {
    if (channel == _channel) {
        _disconnected = YES;
        [self flushToParent];
    }
}

- (void)stop {
    if (_stopped) return;
    _stopped = YES;
    [_notification unregister];
    [_record removeServiceRecord];
    [_channel setDelegate:nil];
    [_channel closeChannel];
    if (_input) {
        dispatch_source_cancel(_input);
        if (_inputSuspended) dispatch_resume(_input);
    }
    if (_output) dispatch_source_cancel(_output);
    CFRunLoopStop(CFRunLoopGetMain());
}

- (BOOL)stopped { return _stopped; }
@end

int main(void) {
    @autoreleasepool {
        signal(SIGPIPE, SIG_IGN);
        RadioHost *host = [RadioHost new];
        NSString *problem = [host start];
        if (problem) {
            fprintf(stdout, "!%s\n", problem.UTF8String);
            [host stop];
            return 1;
        }
        while (!host.stopped) {
            @autoreleasepool {
                CFRunLoopRunInMode(kCFRunLoopDefaultMode, 1, true);
            }
        }
        [host stop];
        return 0;
    }
}
