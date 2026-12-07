#include <windows.h>
#include <stdio.h>
#include <string.h>

#define API __declspec(dllexport)
#define FRAME_BYTES (1280 * 720 * 4)

static LONG next_handle = 400;
static LONG active;
static LONG released;
static LONG display_checks;
static unsigned char frame[FRAME_BYTES];
static SRWLOCK log_lock = SRWLOCK_INIT;

API void ninja_test_recording_sdk(void) { }

static void record(const char *operation, int handle) {
    wchar_t path[MAX_PATH];
    FILE *log;
    AcquireSRWLockExclusive(&log_lock);
    if (GetEnvironmentVariableW(L"NINJA_TEST_SDK_LOG", path, MAX_PATH) &&
        !_wfopen_s(&log, path, L"a")) {
        fprintf(log, "%lu %s %d\n", GetCurrentProcessId(), operation, handle);
        fclose(log);
    }
    ReleaseSRWLockExclusive(&log_lock);
}

API int nemu_connect(const wchar_t *root, int index) {
    wchar_t path[MAX_PATH];
    FILE *input;
    int handle = InterlockedIncrement(&next_handle);
    (void)root;
    if (index != 1) return 0;
    if (GetEnvironmentVariableW(L"NINJA_TEST_SDK_FRAME", path, MAX_PATH)) {
        if (_wfopen_s(&input, path, L"rb")) return 0;
        size_t bytes = fread(frame, 1, sizeof(frame), input);
        fclose(input);
        if (bytes != sizeof(frame)) return 0;
    }
    InterlockedExchange(&active, handle);
    record("connect", handle);
    return handle;
}

API void nemu_disconnect(int handle) {
    LONG previous = InterlockedCompareExchange(&active, 0, handle);
    record(previous == handle && handle > 0 ? "disconnect" : "invalid-disconnect", handle);
}

API int nemu_get_display_id(int handle, const char *package, int display) {
    char channel[256];
    DWORD length = GetEnvironmentVariableA("NINJA_TEST_SDK_PACKAGE", channel, ARRAYSIZE(channel));
    const char *expected = length > 0 && length < ARRAYSIZE(channel)
        ? channel : "com.pandadastudio.ninjamustdie3.mi";
    if (handle != active || strcmp(package, expected)) {
        record("display-other-package", handle);
        return -1;
    }
    if (GetEnvironmentVariableW(L"NINJA_TEST_SDK_STARTING", NULL, 0) && InterlockedIncrement(&display_checks) <= 2) {
        record("display-pending", handle);
        return -1;
    }
    record("display", handle);
    return display;
}

API int nemu_capture_display(int handle, unsigned display, int size, int *w, int *h, unsigned char *buffer) {
    *w = 1280;
    *h = 720;
    record(buffer ? "capture" : "dimensions", handle);
    if (display || handle != active ||
        GetEnvironmentVariableW(L"NINJA_TEST_SDK_FAIL_CAPTURE", NULL, 0)) return -1;
    if (buffer) {
        if (size != FRAME_BYTES) return -1;
        if (InterlockedCompareExchange(&released, 0, 0)) memset(buffer, 0, size);
        else memcpy(buffer, frame, size);
    }
    return 0;
}

API int nemu_input_event_finger_touch_down(int handle, int display, int finger, int x, int y) {
    record("down", handle);
    if (finger < 1 || finger > 10) return 3;
    if (GetEnvironmentVariableW(L"NINJA_TEST_SDK_FAIL_DOWN", NULL, 0)) return -2;
    return handle == active && !display && x >= 0 && x < 1280 && y >= 0 && y < 720 ? 0 : -1;
}

API int nemu_input_event_finger_touch_up(int handle, int display, int finger) {
    record("up", handle);
    if (finger < 1 || finger > 10) return 3;
    if (GetEnvironmentVariableW(L"NINJA_TEST_SDK_FAIL_UP", NULL, 0)) return -3;
    InterlockedExchange(&released, 1);
    return handle == active && !display ? 0 : -1;
}
