#include "Config.h"
#include <cwchar>
#include <cwctype>

namespace vanta
{
    namespace
    {
        std::wstring Read(const std::wstring& file, const wchar_t* section, const wchar_t* key, const wchar_t* def)
        {
            wchar_t buf[256]{};
            GetPrivateProfileStringW(section, key, def, buf, 256, file.c_str());
            return buf;
        }

        bool ReadBool(const std::wstring& file, const wchar_t* section, const wchar_t* key, bool def)
        {
            auto v = Read(file, section, key, def ? L"1" : L"0");
            return !(v == L"0" || _wcsicmp(v.c_str(), L"false") == 0 || _wcsicmp(v.c_str(), L"off") == 0);
        }

        int ReadInt(const std::wstring& file, const wchar_t* section, const wchar_t* key, int def)
        {
            return static_cast<int>(GetPrivateProfileIntW(section, key, def, file.c_str()));
        }

        LookMode ParseMode(const std::wstring& v, LookMode def)
        {
            if (_wcsicmp(v.c_str(), L"clear") == 0) return LookMode::Clear;
            if (_wcsicmp(v.c_str(), L"blur") == 0) return LookMode::Blur;
            if (_wcsicmp(v.c_str(), L"tint") == 0) return LookMode::Tint;
            if (_wcsicmp(v.c_str(), L"normal") == 0) return LookMode::Normal;
            if (_wcsicmp(v.c_str(), L"glass") == 0) return LookMode::Glass;
            return def;
        }

        const wchar_t* ModeName(LookMode m)
        {
            switch (m)
            {
            case LookMode::Blur: return L"blur";
            case LookMode::Tint: return L"tint";
            case LookMode::Normal: return L"normal";
            case LookMode::Glass: return L"glass";
            default: return L"clear";
            }
        }

        // "#AARRGGBB" or "#RRGGBB"
        DWORD ParseColor(const std::wstring& v, DWORD def)
        {
            std::wstring s = v;
            if (!s.empty() && s[0] == L'#') s.erase(0, 1);
            if (s.size() != 6 && s.size() != 8) return def;
            for (auto c : s) if (!std::iswxdigit(c)) return def;
            DWORD value = static_cast<DWORD>(wcstoul(s.c_str(), nullptr, 16));
            if (s.size() == 6) value |= 0xFF000000;
            return value;
        }

        std::wstring ColorText(DWORD argb)
        {
            wchar_t buf[16];
            swprintf_s(buf, L"#%08X", argb);
            return buf;
        }

        Look ReadLook(const std::wstring& file, const wchar_t* prefix, Look def)
        {
            std::wstring modeKey = std::wstring(prefix) + L"Mode";
            std::wstring colorKey = std::wstring(prefix) + L"Color";
            Look look;
            look.mode = ParseMode(Read(file, L"Taskbar", modeKey.c_str(), L""), def.mode);
            look.argb = ParseColor(Read(file, L"Taskbar", colorKey.c_str(), L""), def.argb);
            return look;
        }

        void WriteLook(const std::wstring& file, const wchar_t* prefix, const Look& look)
        {
            std::wstring modeKey = std::wstring(prefix) + L"Mode";
            std::wstring colorKey = std::wstring(prefix) + L"Color";
            WritePrivateProfileStringW(L"Taskbar", modeKey.c_str(), ModeName(look.mode), file.c_str());
            WritePrivateProfileStringW(L"Taskbar", colorKey.c_str(), ColorText(look.argb).c_str(), file.c_str());
        }
    }

    std::wstring Config::Dir()
    {
        std::wstring dir;
        PWSTR local = nullptr;
        if (SUCCEEDED(SHGetKnownFolderPath(FOLDERID_LocalAppData, 0, nullptr, &local)))
        {
            dir = std::wstring(local) + L"\\Vanta";
            CoTaskMemFree(local);
        }
        return dir;
    }

    std::wstring Config::Path()
    {
        return Dir() + L"\\config.ini";
    }

    void Config::WriteDefaults() const
    {
        const auto dir = Dir();
        CreateDirectoryW(dir.c_str(), nullptr);
        const auto file = Path();
        auto b = [](bool v) { return v ? L"1" : L"0"; };
        auto n = [](int v) { return std::to_wstring(v); };

        WritePrivateProfileStringW(L"General", L"Paused", b(paused), file.c_str());
        WritePrivateProfileStringW(L"General", L"StartWithWindows", b(startWithWindows), file.c_str());
        WritePrivateProfileStringW(L"General", L"TrayIcon", b(trayIcon), file.c_str());

        WritePrivateProfileStringW(L"Taskbar", L"Enabled", b(taskbarEnabled), file.c_str());
        WriteLook(file, L"Desktop", desktop);
        WriteLook(file, L"Maximized", maximized);
        WritePrivateProfileStringW(L"Taskbar", L"StartState", b(startState), file.c_str());
        WritePrivateProfileStringW(L"Taskbar", L"Border", b(border), file.c_str());
        WriteLook(file, L"Start", start);
        WritePrivateProfileStringW(L"Taskbar", L"DockHover", b(dock), file.c_str());
        WritePrivateProfileStringW(L"Taskbar", L"DockScale", n(dockScale).c_str(), file.c_str());

        WritePrivateProfileStringW(L"Desktop", L"Icons", n(static_cast<int>(icons)).c_str(), file.c_str());
        WritePrivateProfileStringW(L"Desktop", L"PeekModifiers", n(static_cast<int>(peekModifiers)).c_str(), file.c_str());
        WritePrivateProfileStringW(L"Desktop", L"PeekKey", n(static_cast<int>(peekKey)).c_str(), file.c_str());
        WritePrivateProfileStringW(L"Desktop", L"PeekDoubleClick", b(peekDoubleClick), file.c_str());
        WritePrivateProfileStringW(L"Desktop", L"PeekSeconds", n(peekSeconds).c_str(), file.c_str());
        WritePrivateProfileStringW(L"Desktop", L"FolderGrids", b(folderGrids), file.c_str());

        WritePrivateProfileStringW(L"Effects", L"TaskbarSlide", b(taskbarSlide), file.c_str());
        WritePrivateProfileStringW(L"Effects", L"TaskbarSlideMs", n(taskbarSlideMs).c_str(), file.c_str());
        WritePrivateProfileStringW(L"Effects", L"PeekCascade", b(peekCascade), file.c_str());
        WritePrivateProfileStringW(L"Effects", L"FollowWindows", b(followWindows), file.c_str());
    }

    void Config::Load()
    {
        const auto file = Path();
        if (GetFileAttributesW(file.c_str()) == INVALID_FILE_ATTRIBUTES)
        {
            *this = Config{};
            WriteDefaults();
        }

        Config def;
        paused = ReadBool(file, L"General", L"Paused", def.paused);
        startWithWindows = ReadBool(file, L"General", L"StartWithWindows", def.startWithWindows);
        trayIcon = ReadBool(file, L"General", L"TrayIcon", def.trayIcon);

        taskbarEnabled = ReadBool(file, L"Taskbar", L"Enabled", def.taskbarEnabled);
        desktop = ReadLook(file, L"Desktop", def.desktop);
        maximized = ReadLook(file, L"Maximized", def.maximized);
        startState = ReadBool(file, L"Taskbar", L"StartState", def.startState);
        border = ReadBool(file, L"Taskbar", L"Border", def.border);
        start = ReadLook(file, L"Start", def.start);
        dock = ReadBool(file, L"Taskbar", L"DockHover", def.dock);
        dockScale = ReadInt(file, L"Taskbar", L"DockScale", def.dockScale);
        if (dockScale < 110) dockScale = 110;
        if (dockScale > 140) dockScale = 140;

        int iconMode = ReadInt(file, L"Desktop", L"Icons", static_cast<int>(def.icons));
        icons = (iconMode >= 0 && iconMode <= 2) ? static_cast<IconMode>(iconMode) : def.icons;
        peekModifiers = static_cast<UINT>(ReadInt(file, L"Desktop", L"PeekModifiers", static_cast<int>(def.peekModifiers)));
        peekKey = static_cast<UINT>(ReadInt(file, L"Desktop", L"PeekKey", static_cast<int>(def.peekKey)));
        peekDoubleClick = ReadBool(file, L"Desktop", L"PeekDoubleClick", def.peekDoubleClick);
        peekSeconds = ReadInt(file, L"Desktop", L"PeekSeconds", def.peekSeconds);
        if (peekSeconds < 0) peekSeconds = 0;
        if (peekSeconds > 0 && peekSeconds < 2) peekSeconds = 2;
        if (peekSeconds > 600) peekSeconds = 600;
        folderGrids = ReadBool(file, L"Desktop", L"FolderGrids", def.folderGrids);
        {
            const auto st = Read(file, L"Folders", L"Style", L"b");
            const wchar_t ch = st.empty() ? L'b' : static_cast<wchar_t>(std::towlower(st[0]));
            folderStyle = (ch == L'a' || ch == L'c') ? ch : L'b';
        }

        taskbarSlide = ReadBool(file, L"Effects", L"TaskbarSlide", def.taskbarSlide);
        taskbarSlideMs = ReadInt(file, L"Effects", L"TaskbarSlideMs", def.taskbarSlideMs);
        if (taskbarSlideMs < 80) taskbarSlideMs = 80;
        if (taskbarSlideMs > 600) taskbarSlideMs = 600;
        peekCascade = ReadBool(file, L"Effects", L"PeekCascade", def.peekCascade);
        followWindows = ReadBool(file, L"Effects", L"FollowWindows", def.followWindows);
    }
}
