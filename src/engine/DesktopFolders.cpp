#include "DesktopFolders.h"
#include "Config.h"
#include <ole2.h>
#include <oleacc.h>
#include <atomic>
#include <memory>
#include <cwctype>
#pragma comment(lib, "oleacc")

namespace vanta::folders
{
    namespace
    {
        constexpr ULONGLONG kStaleMs = 2000;
        constexpr ULONG_PTR kCopyDataTag = 0x564E5446;   // 'VNTF'
        constexpr wchar_t kPopupClass[] = L"WinUIDesktopWin32WindowClass";
        constexpr wchar_t kPopupTitle[] = L"Vanta folder";

        struct Cell
        {
            RECT rect{};             // icon + label, screen pixels
            std::wstring path;
        };

        SRWLOCK g_lock = SRWLOCK_INIT;
        std::vector<Cell> g_cells;   // guarded by g_lock
        Cell g_pending;              // guarded by g_lock
        std::atomic<bool> g_enabled{ false };
        std::atomic<bool> g_refreshing{ false };
        std::atomic<ULONGLONG> g_builtAt{ 0 };

        std::wstring Lower(std::wstring s)
        {
            for (auto& c : s) c = static_cast<wchar_t>(std::towlower(c));
            return s;
        }

        BOOL CALLBACK FindListInWorkerW(HWND hwnd, LPARAM lp)
        {
            if (ClassNameOf(hwnd) != L"WorkerW") return TRUE;
            if (HWND view = FindWindowExW(hwnd, nullptr, L"SHELLDLL_DefView", nullptr))
            {
                *reinterpret_cast<HWND*>(lp) = FindWindowExW(view, nullptr, L"SysListView32", nullptr);
                return FALSE;
            }
            return TRUE;
        }

        HWND DesktopList()
        {
            HWND list = nullptr;
            if (HWND progman = FindWindowW(L"Progman", nullptr))
                if (HWND view = FindWindowExW(progman, nullptr, L"SHELLDLL_DefView", nullptr))
                    list = FindWindowExW(view, nullptr, L"SysListView32", nullptr);
            if (!list) EnumWindows(FindListInWorkerW, reinterpret_cast<LPARAM>(&list));
            return list;
        }

        // Display name -> folder path for the real folders on the desktop (yours and Public).
        // A name shared with a file (e.g. a "Games" shortcut next to a "Games" folder, with
        // extensions hidden) is dropped: we can't tell which icon is which by name.
        struct Named { std::wstring key; std::wstring path; };

        void ScanDesktop(const KNOWNFOLDERID& id, std::vector<Named>& folders, std::vector<std::wstring>& files)
        {
            PWSTR dir = nullptr;
            if (FAILED(SHGetKnownFolderPath(id, 0, nullptr, &dir))) return;
            const std::wstring base = dir;
            CoTaskMemFree(dir);

            WIN32_FIND_DATAW fd;
            HANDLE h = FindFirstFileExW((base + L"\\*").c_str(), FindExInfoBasic, &fd, FindExSearchNameMatch, nullptr, 0);
            if (h == INVALID_HANDLE_VALUE) return;
            do
            {
                if (fd.cFileName[0] == L'.' && (!fd.cFileName[1] || (fd.cFileName[1] == L'.' && !fd.cFileName[2]))) continue;
                if (fd.dwFileAttributes & (FILE_ATTRIBUTE_HIDDEN | FILE_ATTRIBUTE_SYSTEM)) continue;
                const std::wstring path = base + L"\\" + fd.cFileName;
                SHFILEINFOW sfi{};
                std::wstring name = SHGetFileInfoW(path.c_str(), 0, &sfi, sizeof(sfi), SHGFI_DISPLAYNAME) ? sfi.szDisplayName : fd.cFileName;
                if (fd.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) folders.push_back({ Lower(name), path });
                else files.push_back(Lower(name));
            } while (FindNextFileW(h, &fd));
            FindClose(h);
        }

        // Reads every desktop icon's name and exact bounds through Active Accessibility (one
        // pass, a couple of quick calls per icon) and keeps the ones that are folders.
        void CALLBACK Refresh(PTP_CALLBACK_INSTANCE, void*)
        {
            const HRESULT init = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
            std::vector<Cell> cells;

            std::vector<Named> folders;
            std::vector<std::wstring> files;
            ScanDesktop(FOLDERID_Desktop, folders, files);
            ScanDesktop(FOLDERID_PublicDesktop, folders, files);

            HWND list = DesktopList();
            IAccessible* acc = nullptr;
            if (!folders.empty() && list && IsWindowVisible(list) &&
                SUCCEEDED(AccessibleObjectFromWindow(list, static_cast<DWORD>(OBJID_CLIENT), IID_IAccessible, reinterpret_cast<void**>(&acc))) && acc)
            {
                long count = 0;
                acc->get_accChildCount(&count);
                for (long i = 1; i <= count && i <= 2000; i++)
                {
                    VARIANT child;
                    VariantInit(&child);
                    child.vt = VT_I4;
                    child.lVal = i;
                    BSTR name = nullptr;
                    if (FAILED(acc->get_accName(child, &name)) || !name) continue;
                    const std::wstring key = Lower(name);
                    SysFreeString(name);

                    const Named* match = nullptr;
                    int matches = 0;
                    for (const auto& f : folders) if (f.key == key) { match = &f; matches++; }
                    bool clash = false;
                    for (const auto& f : files) if (f == key) { clash = true; break; }
                    if (matches != 1 || clash) continue;

                    long x = 0, y = 0, w = 0, hgt = 0;
                    if (SUCCEEDED(acc->accLocation(&x, &y, &w, &hgt, child)) && w > 0 && hgt > 0)
                        cells.push_back({ RECT{ x, y, x + w, y + hgt }, match->path });
                }
                acc->Release();
            }
            if (SUCCEEDED(init)) CoUninitialize();

            const bool listShown = list && IsWindowVisible(list);
            const size_t count = cells.size();
            AcquireSRWLockExclusive(&g_lock);
            g_cells.swap(cells);
            ReleaseSRWLockExclusive(&g_lock);
            // Icons hidden (Quick hide / Peek) or Explorer not ready: there is nothing to cache yet;
            // leave it marked "not built" so the next click on the icons reads them at once.
            g_builtAt = listShown ? GetTickCount64() : 0;
            g_refreshing = false;
            Log(L"Folder cache: %zu folder icon(s)%s", count, listShown ? L"" : L" (desktop icons not shown)");
        }

        void QueueRefresh()
        {
            bool expected = false;
            if (!g_refreshing.compare_exchange_strong(expected, true)) return;
            if (!TrySubmitThreadpoolCallback(Refresh, nullptr, nullptr)) g_refreshing = false;
        }

        bool IsDesktopListAt(POINT pt)
        {
            HWND hit = WindowFromPoint(pt);
            if (!hit || ClassNameOf(hit) != L"SysListView32" || !IsWindowVisible(hit)) return false;
            const auto root = ClassNameOf(GetAncestor(hit, GA_ROOT));
            return root == L"Progman" || root == L"WorkerW";
        }
    }

    void SetEnabled(bool on)
    {
        if (g_enabled.exchange(on) == on) return;
        if (on)
        {
            g_builtAt = 0;
            QueueRefresh();
            // Ready the popup process too, so even the first folder opens without a cold start.
            Prewarm();
        }
        else
        {
            AcquireSRWLockExclusive(&g_lock);
            g_cells.clear();
            ReleaseSRWLockExclusive(&g_lock);
        }
        Log(on ? L"Folder grids on" : L"Folder grids off");
    }

    bool Enabled() { return g_enabled; }

    void Invalidate(DWORD delayMs)
    {
        if (!g_enabled) return;
        g_builtAt = 0;
        if (delayMs == 0) { QueueRefresh(); return; }
        // Give Explorer a moment to actually show the icons before reading them.
        PTP_TIMER timer = CreateThreadpoolTimer([](PTP_CALLBACK_INSTANCE, void*, PTP_TIMER t)
        {
            QueueRefresh();
            CloseThreadpoolTimer(t);
        }, nullptr, nullptr);
        if (!timer) { QueueRefresh(); return; }
        ULARGE_INTEGER due;
        due.QuadPart = static_cast<ULONGLONG>(-static_cast<LONGLONG>(delayMs) * 10000);
        FILETIME ft{ due.LowPart, due.HighPart };
        SetThreadpoolTimer(timer, &ft, 0, 0);
    }

    const wchar_t* DecisionName(Decision d)
    {
        switch (d)
        {
        case Decision::Hit: return L"folder hit: swallowed, opening the popup";
        case Decision::Miss: return L"no folder under the cursor: passed on";
        case Decision::NoCache: return L"folder cache not built yet: passed to Explorer";
        case Decision::NotOnIcons: return L"not on the desktop icons: passed on";
        default: return L"folder grids off";
        }
    }

    bool NoteClick(POINT pt)
    {
        if (!g_enabled || !IsDesktopListAt(pt)) return false;
        if (g_builtAt == 0 || GetTickCount64() - g_builtAt >= kStaleMs) QueueRefresh();
        bool onFolder = false;
        AcquireSRWLockShared(&g_lock);
        for (const auto& c : g_cells)
            if (PtInRect(&c.rect, pt)) { onFolder = true; break; }
        ReleaseSRWLockShared(&g_lock);
        return onFolder;
    }

    void Prewarm()
    {
        // A folder was just selected: if no popup process is waiting, start one hidden now, so
        // the double-click that likely follows (or the next one) opens it instantly.
        static ULONGLONG lastStart = 0;
        if (!g_enabled || FindWindowW(kPopupClass, kPopupTitle)) return;
        const ULONGLONG now = GetTickCount64();
        if (lastStart && now - lastStart < 15000) return;
        lastStart = now;
        const std::wstring exe = ExeDir() + L"Vanta.exe";
        std::wstring cmd = L"\"" + exe + L"\" --folder-warm";
        STARTUPINFOW si{ sizeof(si) };
        PROCESS_INFORMATION pi{};
        const std::wstring dir = ExeDir();
        if (CreateProcessW(exe.c_str(), cmd.data(), nullptr, nullptr, FALSE, 0, nullptr, dir.c_str(), &si, &pi))
        {
            CloseHandle(pi.hThread);
            CloseHandle(pi.hProcess);
        }
    }

    size_t CacheSize()
    {
        AcquireSRWLockShared(&g_lock);
        const size_t n = g_cells.size();
        ReleaseSRWLockShared(&g_lock);
        return n;
    }

    bool FolderAt(POINT pt, Decision* why)
    {
        Decision dummy;
        if (!why) why = &dummy;
        *why = Decision::Off;
        if (!g_enabled) return false;
        *why = Decision::NotOnIcons;
        if (!IsDesktopListAt(pt)) return false;
        // No cache yet (Explorer still starting, icons just shown): leave the double-click to
        // Explorer rather than risk eating it, and read the icons now for next time.
        *why = Decision::NoCache;
        if (g_builtAt == 0) { QueueRefresh(); return false; }
        *why = Decision::Miss;
        bool hit = false;
        AcquireSRWLockExclusive(&g_lock);
        for (const auto& c : g_cells)
        {
            if (PtInRect(&c.rect, pt)) { g_pending = c; hit = true; break; }
        }
        ReleaseSRWLockExclusive(&g_lock);
        if (hit) *why = Decision::Hit;
        return hit;
    }

    namespace
    {
        constexpr wchar_t kShownEvent[] = L"Local\\Vanta.Folder.Shown";   // set by the popup once it's on screen
        HANDLE g_shown = nullptr;

        std::atomic<DWORD> g_openSeq{ 0 };

        struct Watch { std::wstring path; DWORD seq; ULONGLONG started; };

        bool PopupVisible()
        {
            HWND w = FindWindowW(kPopupClass, kPopupTitle);
            return w && IsWindowVisible(w);
        }

        // Waits for the popup's "I'm on screen" signal. Only if it never comes (and the popup
        // isn't visible either) is the folder opened in File Explorer instead, so a double-click
        // is never lost and never opens both.
        void CALLBACK OnShownOrTimeout(PTP_CALLBACK_INSTANCE, void* ctx, PTP_WAIT wait, TP_WAIT_RESULT result)
        {
            std::unique_ptr<Watch> w(static_cast<Watch*>(ctx));
            const ULONGLONG ms = GetTickCount64() - w->started;
            if (result == WAIT_OBJECT_0)
                Log(L"Folder popup confirmed on screen after %llu ms", ms);
            else if (w->seq != g_openSeq)
                Log(L"Folder popup: no confirmation, but a newer folder request replaced this one");
            else if (PopupVisible())
                Log(L"Folder popup: no signal after %llu ms, but its window is visible; not opening Explorer", ms);
            else
            {
                Log(L"Folder popup didn't appear within %llu ms; opening the folder in File Explorer instead", ms);
                std::wstring cmd = L"explorer.exe \"" + w->path + L"\"";
                STARTUPINFOW si{ sizeof(si) };
                PROCESS_INFORMATION pi{};
                if (CreateProcessW(nullptr, cmd.data(), nullptr, nullptr, FALSE, 0, nullptr, nullptr, &si, &pi))
                {
                    CloseHandle(pi.hThread);
                    CloseHandle(pi.hProcess);
                }
            }
            CloseThreadpoolWait(wait);
        }

        void WatchFor(const std::wstring& path, DWORD ms)
        {
            auto* w = new Watch{ path, g_openSeq.load(), GetTickCount64() };
            PTP_WAIT wait = CreateThreadpoolWait(OnShownOrTimeout, w, nullptr);
            if (!wait) { delete w; return; }
            ULARGE_INTEGER due;
            due.QuadPart = static_cast<ULONGLONG>(-static_cast<LONGLONG>(ms) * 10000);
            FILETIME ft{ due.LowPart, due.HighPart };
            SetThreadpoolWait(wait, g_shown, &ft);
        }
    }

    void OpenPending()
    {
        AcquireSRWLockShared(&g_lock);
        const Cell c = g_pending;
        ReleaseSRWLockShared(&g_lock);
        if (c.path.empty()) return;
        if (!g_shown) g_shown = CreateEventW(nullptr, TRUE, FALSE, kShownEvent);
        if (g_shown) ResetEvent(g_shown);
        g_openSeq++;
        Log(L"Folder popup requested: %s", c.path.c_str());

        const RECT& r = c.rect;
        const std::wstring at = std::to_wstring(r.left) + L"," + std::to_wstring(r.top) + L"," +
                                std::to_wstring(r.right) + L"," + std::to_wstring(r.bottom);

        // A popup process that is still around (hidden, waiting) takes the request directly:
        // no new process, so it shows up almost at once.
        if (HWND popup = FindWindowW(kPopupClass, kPopupTitle))
        {
            DWORD pid = 0;
            GetWindowThreadProcessId(popup, &pid);
            AllowSetForegroundWindow(pid);
            const std::wstring payload = c.path + L"|" + at;
            COPYDATASTRUCT cds{ kCopyDataTag, static_cast<DWORD>((payload.size() + 1) * sizeof(wchar_t)),
                                const_cast<wchar_t*>(payload.c_str()) };
            DWORD_PTR accepted = 0;
            if (SendMessageTimeoutW(popup, WM_COPYDATA, 0, reinterpret_cast<LPARAM>(&cds),
                                    SMTO_ABORTIFHUNG, 1000, &accepted) && accepted)
            {
                if (g_shown) WatchFor(c.path, 4000);
                return;
            }
            Log(L"Folder popup: waiting popup didn't take the request; starting a new one");
        }

        const std::wstring exe = ExeDir() + L"Vanta.exe";
        std::wstring cmd = L"\"" + exe + L"\" --folder \"" + c.path + L"\" --at " + at;
        STARTUPINFOW si{ sizeof(si) };
        PROCESS_INFORMATION pi{};
        const std::wstring dir = ExeDir();
        if (CreateProcessW(exe.c_str(), cmd.data(), nullptr, nullptr, FALSE, 0, nullptr, dir.c_str(), &si, &pi))
        {
            AllowSetForegroundWindow(pi.dwProcessId);
            CloseHandle(pi.hThread);
            CloseHandle(pi.hProcess);
            if (g_shown) WatchFor(c.path, 12000);   // a cold start takes longer
        }
        else
        {
            Log(L"Folder popup: couldn't start Vanta.exe (%lu)", GetLastError());
            if (g_shown) WatchFor(c.path, 0);
        }
    }
}

// ---- folder icon style (B glass tile / A Mac / C Windows) ----

namespace vanta::folders
{
    namespace
    {
        bool g_iconsKnown = false;     // main thread
        bool g_iconsEnabled = false;
        wchar_t g_iconsStyle = L'b';

        HANDLE g_change = INVALID_HANDLE_VALUE;   // desktop change notification
        PTP_WAIT g_changeWait = nullptr;
        PTP_TIMER g_debounce = nullptr;

        void RunFolderIcons()
        {
            const std::wstring exe = ExeDir() + L"Vanta.exe";
            std::wstring cmd = L"\"" + exe + L"\" --folder-icons";
            STARTUPINFOW si{ sizeof(si) };
            PROCESS_INFORMATION pi{};
            const std::wstring dir = ExeDir();
            if (CreateProcessW(exe.c_str(), cmd.data(), nullptr, nullptr, FALSE, CREATE_NO_WINDOW | BELOW_NORMAL_PRIORITY_CLASS,
                               nullptr, dir.c_str(), &si, &pi))
            {
                CloseHandle(pi.hThread);
                CloseHandle(pi.hProcess);
            }
            else Log(L"Folder icons: couldn't start Vanta.exe (%lu)", GetLastError());
        }

        void CALLBACK OnDebounce(PTP_CALLBACK_INSTANCE, void*, PTP_TIMER)
        {
            RunFolderIcons();
        }

        void ArmDebounce(DWORD ms)
        {
            if (!g_debounce) return;
            ULARGE_INTEGER due;
            due.QuadPart = static_cast<ULONGLONG>(-static_cast<LONGLONG>(ms) * 10000);
            FILETIME ft{ due.LowPart, due.HighPart };
            SetThreadpoolTimer(g_debounce, &ft, 0, 0);   // re-arming pushes it back: one run per burst
        }

        void CALLBACK OnDesktopChange(PTP_CALLBACK_INSTANCE, void*, PTP_WAIT wait, TP_WAIT_RESULT)
        {
            ArmDebounce(4000);
            if (FindNextChangeNotification(g_change)) SetThreadpoolWait(wait, g_change, nullptr);
        }

        void StartWatch()
        {
            if (g_change != INVALID_HANDLE_VALUE) return;
            PWSTR desk = nullptr;
            if (FAILED(SHGetKnownFolderPath(FOLDERID_Desktop, 0, nullptr, &desk))) return;
            // Files and folders added, removed or renamed anywhere under the desktop (one level of
            // folders is what matters). Vanta's own writes settle: a run that changes nothing writes nothing.
            g_change = FindFirstChangeNotificationW(desk, TRUE, FILE_NOTIFY_CHANGE_FILE_NAME | FILE_NOTIFY_CHANGE_DIR_NAME);
            CoTaskMemFree(desk);
            if (g_change == INVALID_HANDLE_VALUE) return;
            g_debounce = CreateThreadpoolTimer(OnDebounce, nullptr, nullptr);
            g_changeWait = CreateThreadpoolWait(OnDesktopChange, nullptr, nullptr);
            if (g_changeWait) SetThreadpoolWait(g_changeWait, g_change, nullptr);
        }
    }

    void StopIconWatch()
    {
        if (g_changeWait)
        {
            SetThreadpoolWait(g_changeWait, nullptr, nullptr);
            WaitForThreadpoolWaitCallbacks(g_changeWait, TRUE);
            CloseThreadpoolWait(g_changeWait);
            g_changeWait = nullptr;
        }
        if (g_debounce)
        {
            SetThreadpoolTimer(g_debounce, nullptr, 0, 0);
            WaitForThreadpoolTimerCallbacks(g_debounce, TRUE);
            CloseThreadpoolTimer(g_debounce);
            g_debounce = nullptr;
        }
        if (g_change != INVALID_HANDLE_VALUE)
        {
            FindCloseChangeNotification(g_change);
            g_change = INVALID_HANDLE_VALUE;
        }
    }

    void SetIconStyle(bool enabled, wchar_t style)
    {
        const bool changed = !g_iconsKnown || enabled != g_iconsEnabled || style != g_iconsStyle;
        g_iconsKnown = true;
        g_iconsEnabled = enabled;
        g_iconsStyle = style;

        const bool live = enabled && style != L'c';   // only the custom icons need keeping up to date
        if (live) StartWatch(); else StopIconWatch();
        if (!changed) return;

        // At start-up with Vanta folders off there's nothing to undo unless Vanta styled them before.
        if (!enabled || style == L'c')
        {
            const std::wstring manifest = Config::Dir() + L"\\folder-icons\\folders.ini";
            if (GetFileAttributesW(manifest.c_str()) == INVALID_FILE_ATTRIBUTES) return;
        }
        Log(L"Folder icons: %s, style %c", enabled ? L"on" : L"off", style);
        RunFolderIcons();
    }
}
