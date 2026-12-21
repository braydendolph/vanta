#include "Common.h"
#include <cwctype>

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
