#pragma once
#ifndef NOMINMAX
#define NOMINMAX
#endif
#include <windows.h>

#include <algorithm>
#include <chrono>
#include <filesystem>
#include <stdexcept>
#include <string>
#include <thread>

class MuMu {
public:
    explicit MuMu(const std::wstring& root, int index, bool mock) : mock_(mock) {
        if (mock_) {
            wchar_t value[16]{};
            if (GetEnvironmentVariableW(L"NINJA_TOUCH_MOCK_DELAY_MS", value, 16)) {
                try { mock_delay_ms_ = std::clamp(std::stoi(value), 0, 500); } catch (...) {}
            }
            return;
        }
        namespace fs = std::filesystem;
        fs::path base(root);
        fs::path sdk = base / L"nx_device/12.0/shell/sdk";
        if (!fs::exists(sdk / L"external_renderer_ipc.dll")) sdk = base / L"nx_main/sdk";
        if (!fs::exists(sdk / L"external_renderer_ipc.dll")) throw std::runtime_error("MuMu SDK DLL not found");
        library_ = LoadLibraryExW((sdk / L"external_renderer_ipc.dll").c_str(), nullptr,
                                  LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR | LOAD_LIBRARY_SEARCH_DEFAULT_DIRS);
        if (!library_) throw std::runtime_error("MuMu SDK DLL load failed");
        try {
            auto connect = symbol<Connect>(library_, "nemu_connect");
            disconnect_ = symbol<Disconnect>(library_, "nemu_disconnect");
            auto display = symbol<Display>(library_, "nemu_get_display_id");
            auto capture = symbol<Capture>(library_, "nemu_capture_display");
            bind_input(library_);
            handle_ = connect(root.c_str(), index);
            if (handle_ <= 0) throw std::runtime_error("MuMu connection failed");
            screen_ = display(handle_, "com.pandadastudio.ninjamustdie3.mi", 0);
            if (screen_ != 0) throw std::runtime_error("game display is unavailable");
            int width = 0, height = 0;
            if (capture(handle_, 0, 0, &width, &height, nullptr) || width != 1280 || height != 720)
                throw std::runtime_error("game display must be 1280x720");
        } catch (...) {
            close();
            throw;
        }
    }
    ~MuMu() { close(); }
    int down(int id, int x, int y) {
        if (mock_) {
            if (mock_delay_ms_) std::this_thread::sleep_for(std::chrono::milliseconds(mock_delay_ms_));
            return 0;
        }
        return down_(handle_, screen_, id, x, y);
    }
    int up(int id) { return mock_ ? 0 : up_(handle_, screen_, id); }
private:
    using Connect = int (__cdecl *)(const wchar_t*, int);
    using Disconnect = void (__cdecl *)(int);
    using Display = int (__cdecl *)(int, const char*, int);
    using Capture = int (__cdecl *)(int, unsigned int, int, int*, int*, unsigned char*);
    using Down = int (__cdecl *)(int, int, int, int, int);
    using Up = int (__cdecl *)(int, int, int);
    template<class T> static T symbol(HMODULE sdk, const char* name) {
        auto value = GetProcAddress(sdk, name);
        if (!value) throw std::runtime_error(std::string("missing SDK function ") + name);
        return reinterpret_cast<T>(value);
    }
    void bind_input(HMODULE sdk) {
        down_ = symbol<Down>(sdk, "nemu_input_event_finger_touch_down");
        up_ = symbol<Up>(sdk, "nemu_input_event_finger_touch_up");
    }
    void close() {
        if (handle_ > 0 && disconnect_) disconnect_(handle_);
        handle_ = 0;
        if (library_) FreeLibrary(library_);
        library_ = nullptr;
    }
    bool mock_ = false;
    int mock_delay_ms_ = 0;
    HMODULE library_ = nullptr;
    int handle_ = 0, screen_ = 0;
    Disconnect disconnect_ = nullptr;
    Down down_ = nullptr;
    Up up_ = nullptr;
};
