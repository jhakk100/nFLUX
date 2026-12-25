// The test launches only this native probe, never the desktop or a model.
#include <CoreFoundation/CoreFoundation.h>
#include <stdio.h>

extern int fixture_library(void);

int main(void) {
    CFBundleRef app = CFBundleGetMainBundle();
    if (!app || fixture_library() != 42) return 1;
    CFStringRef id = CFBundleGetIdentifier(app);
    if (!id || !CFEqual(id, CFSTR("local.nflux.desktop"))) return 2;
    CFURLRef icon = CFBundleCopyResourceURL(app, CFSTR("nflux"), CFSTR("icns"), NULL);
    if (!icon) return 3;
    CFRelease(icon);
    puts("macOS fixture launched");
    return 0;
}
