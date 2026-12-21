#include "Common.h"
#include <cwctype>
#include <cstdarg>
#include <cstdio>

namespace vanta
{
    DWORD WindowsBuild()
    {
        static DWORD build = 0;
        if (build) return build;
        using RtlGetVersionFn = LONG(WINAPI*)(OSVERSIONINFOW*);
        if (auto ntdll = GetModuleHandleW(L"ntdll.dll"))
        {
            if (auto fn = reinterpret_cast<RtlGetVersionFn>(GetProcAddress(ntdll, "RtlGetVersion")))
            {
                OSVERSIONINFOW vi{ sizeof(vi) };
                if (fn(&vi) == 0) build = vi.dwBuildNumber;
            }
        }
        return build;
    }

    std::wstring ExeDir()
    {
        wchar_t path[MAX_PATH]{};
        GetModuleFileNameW(nullptr, path, MAX_PATH);
        std::wstring s(path);
        auto slash = s.find_last_of(L'\\');
        return slash == std::wstring::npos ? L"" : s.substr(0, slash + 1);
    }

    std::wstring ProcessNameOfWindow(HWND hwnd)
    {
        DWORD pid = 0;
        GetWindowThreadProcessId(hwnd, &pid);
        if (!pid) return L"";
        std::wstring name;
        if (HANDLE proc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, FALSE, pid))
        {
            wchar_t buf[MAX_PATH]{};
            DWORD len = MAX_PATH;
            if (QueryFullProcessImageNameW(proc, 0, buf, &len))
            {
                std::wstring full(buf, len);
                auto slash = full.find_last_of(L'\\');
                name = slash == std::wstring::npos ? full : full.substr(slash + 1);
                for (auto& c : name) c = static_cast<wchar_t>(std::towlower(c));
            }
            CloseHandle(proc);
        }
        return name;
    }

    std::wstring ClassNameOf(HWND hwnd)
    {
        wchar_t buf[128]{};
        GetClassNameW(hwnd, buf, 128);
        return buf;
    }
}

namespace vanta
{
    namespace
    {
        std::wstring LogPath()
        {
            std::wstring path;
            PWSTR local = nullptr;
            if (SUCCEEDED(SHGetKnownFolderPath(FOLDERID_LocalAppData, 0, nullptr, &local)))
            {
                path = std::wstring(local) + L"\\Vanta";
                CreateDirectoryW(path.c_str(), nullptr);
                path += L"\\engine.log";
                CoTaskMemFree(local);
            }
            return path;
        }
    }

    void ResetLog()
    {
        DeleteFileW(LogPath().c_str());
    }

    void Log(const wchar_t* fmt, ...)
    {
        static int lines = 0;
        if (++lines > 400) return;   // never let the log grow
        wchar_t msg[512];
        va_list args;
        va_start(args, fmt);
        _vsnwprintf_s(msg, _TRUNCATE, fmt, args);
        va_end(args);

        SYSTEMTIME t;
        GetLocalTime(&t);
        wchar_t line[600];
        swprintf_s(line, L"%02d:%02d:%02d.%03d  %s\r\n", t.wHour, t.wMinute, t.wSecond, t.wMilliseconds, msg);

        HANDLE f = CreateFileW(LogPath().c_str(), FILE_APPEND_DATA, FILE_SHARE_READ | FILE_SHARE_WRITE, nullptr, OPEN_ALWAYS, 0, nullptr);
        if (f == INVALID_HANDLE_VALUE) return;
        char utf8[1200];
        int n = WideCharToMultiByte(CP_UTF8, 0, line, -1, utf8, sizeof(utf8), nullptr, nullptr);
        DWORD written = 0;
        if (n > 1) WriteFile(f, utf8, n - 1, &written, nullptr);
        CloseHandle(f);
    }
}
