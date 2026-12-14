// SPDX-License-Identifier: AGPL-3.0-or-later
// Test-only WindowServer display. The display is removed when the process exits.
#import <Foundation/Foundation.h>
#import <CoreGraphics/CoreGraphics.h>

@interface TestDisplay : NSObject
- (instancetype)initWithDescriptor:(id)descriptor;
- (BOOL)applySettings:(id)settings;
@property(readonly) CGDirectDisplayID displayID;
@end
@interface TestMode : NSObject
- (instancetype)initWithWidth:(unsigned)width height:(unsigned)height refreshRate:(double)rate;
@end

int main(int argc, char **argv) {
    @autoreleasepool {
        if (argc != 3 || !getenv("GITHUB_ACTIONS")) return 2;
        unsigned width = (unsigned)atoi(argv[1]), height = (unsigned)atoi(argv[2]);
        id descriptor = [NSClassFromString(@"CGVirtualDisplayDescriptor") new];
        [descriptor setValuesForKeysWithDictionary:@{
            @"name": @"OpenCam Retina Test", @"vendorID": @731, @"productID": @1,
            @"serialNum": @(width), @"serialNumber": @(width),
            @"maxPixelsWide": @(width * 2), @"maxPixelsHigh": @(height * 2),
            @"sizeInMillimeters": [NSValue valueWithSize:NSMakeSize(width * 2 * 25.4 / 220, height * 2 * 25.4 / 220)],
            @"queue": dispatch_get_main_queue()
        }];
        __attribute__((objc_precise_lifetime)) TestDisplay *display =
            [(TestDisplay *)[NSClassFromString(@"CGVirtualDisplay") alloc] initWithDescriptor:descriptor];
        id mode = [(TestMode *)[NSClassFromString(@"CGVirtualDisplayMode") alloc]
                    initWithWidth:width height:height refreshRate:60];
        id settings = [NSClassFromString(@"CGVirtualDisplaySettings") new];
        if (!display || !mode || !settings) return 1;
        [settings setValue:@1 forKey:@"hiDPI"];
        [settings setValue:@[mode] forKey:@"modes"];
        if (![display applySettings:settings]) return 1;
        for (int i = 0; i < 50; ++i) {
            [[NSRunLoop currentRunLoop] runUntilDate:[NSDate dateWithTimeIntervalSinceNow:.1]];
            CGDisplayModeRef current = CGDisplayCopyDisplayMode(display.displayID);
            BOOL ready = current && CGDisplayModeGetWidth(current) == width &&
                CGDisplayModeGetHeight(current) == height && CGDisplayModeGetPixelWidth(current) == 2 * width &&
                CGDisplayModeGetPixelHeight(current) == 2 * height;
            if (!ready && i == 10) {
                // WindowServer can initially choose the 1x variant of a mode.
                NSDictionary *options = @{(__bridge NSString *)kCGDisplayShowDuplicateLowResolutionModes: @YES};
                NSArray *modes = CFBridgingRelease(CGDisplayCopyAllDisplayModes(display.displayID, (__bridge CFDictionaryRef)options));
                for (id candidate in modes) {
                    CGDisplayModeRef mode = (__bridge CGDisplayModeRef)candidate;
                    NSLog(@"Offered %zux%zu points, %zux%zu pixels", CGDisplayModeGetWidth(mode), CGDisplayModeGetHeight(mode),
                          CGDisplayModeGetPixelWidth(mode), CGDisplayModeGetPixelHeight(mode));
                    if (CGDisplayModeGetWidth(mode) == width && CGDisplayModeGetHeight(mode) == height &&
                        CGDisplayModeGetPixelWidth(mode) == 2 * width && CGDisplayModeGetPixelHeight(mode) == 2 * height)
                        CGDisplaySetDisplayMode(display.displayID, mode, NULL);
                }
            }
            if (current) CGDisplayModeRelease(current);
            if (ready) {
                CGRect bounds = CGDisplayBounds(display.displayID);
                CGWarpMouseCursorPosition(CGPointMake(CGRectGetMidX(bounds), CGRectGetMidY(bounds)));
                puts("READY"); fflush(stdout);
                [[NSRunLoop currentRunLoop] run];
                return 0;
            }
        }
        NSLog(@"WindowServer did not activate the requested Retina mode");
        return 1;
    }
}
