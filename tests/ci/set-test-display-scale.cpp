// SPDX-License-Identifier: AGPL-3.0-or-later
// Runs only on a disposable Windows CI console.
#include <windows.h>
#include <cstdio>
#include <cstring>
#include <cstdlib>
#include <vector>

struct ScaleRange {
    DISPLAYCONFIG_DEVICE_INFO_HEADER header;
    INT32 minimum, current, maximum;
};
struct ScaleRequest {
    DISPLAYCONFIG_DEVICE_INFO_HEADER header;
    INT32 relative;
};

int main(int argc, char** argv) {
    if (argc != 2 || !std::getenv("GITHUB_ACTIONS")) return 2;
    if (std::strcmp(argv[1], "resolution") == 0) {
        DEVMODE mode{}, best{};
        mode.dmSize = sizeof(mode);
        for (DWORD index = 0; EnumDisplaySettings(nullptr, index, &mode); ++index) {
            if (mode.dmBitsPerPel != 32 || mode.dmDisplayOrientation != DMDO_DEFAULT) continue;
            if (mode.dmPelsHeight < best.dmPelsHeight ||
                (mode.dmPelsHeight == best.dmPelsHeight && mode.dmPelsWidth <= best.dmPelsWidth)) continue;
            if (ChangeDisplaySettings(&mode, CDS_TEST) == DISP_CHANGE_SUCCESSFUL) best = mode;
        }
        if (!best.dmSize) return 1;
        std::printf("Using supported desktop resolution %lux%lu\n", best.dmPelsWidth, best.dmPelsHeight);
        return ChangeDisplaySettings(&best, 0) != DISP_CHANGE_SUCCESSFUL;
    }
    UINT32 paths = 0, modes = 0;
    if (GetDisplayConfigBufferSizes(QDC_ONLY_ACTIVE_PATHS, &paths, &modes) != ERROR_SUCCESS) return 1;
    std::vector<DISPLAYCONFIG_PATH_INFO> active(paths);
    std::vector<DISPLAYCONFIG_MODE_INFO> config(modes);
    if (QueryDisplayConfig(QDC_ONLY_ACTIVE_PATHS, &paths, active.data(), &modes, config.data(), nullptr) != ERROR_SUCCESS
        || paths != 1) return 1;
    const auto& source = active[0].sourceInfo;
    ScaleRange range{{static_cast<DISPLAYCONFIG_DEVICE_INFO_TYPE>(-3), sizeof(ScaleRange), source.adapterId, source.id}};
    auto result = DisplayConfigGetDeviceInfo(&range.header);
    std::printf("Display DPI query: %ld, min/current/max offsets: %d/%d/%d\n",
                result, range.minimum, range.current, range.maximum);
    if (result != ERROR_SUCCESS) return 1;
    // The first five Windows presets are 100, 125, 150, 175 and 200 percent.
    int percent = std::atoi(argv[1]);
    int relative = range.minimum + (percent - 100) / 25;
    if (percent < 100 || percent > 200 || percent % 25 || relative > range.maximum) return 2;
    ScaleRequest request{{static_cast<DISPLAYCONFIG_DEVICE_INFO_TYPE>(-4), sizeof(ScaleRequest), source.adapterId, source.id}, relative};
    result = DisplayConfigSetDeviceInfo(&request.header);
    std::printf("Set %d%%: %ld\n", percent, result);
    return result != ERROR_SUCCESS;
}
