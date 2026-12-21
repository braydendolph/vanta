#include "DesktopFolders.h"
#include <exdisp.h>
#include <shlguid.h>
#include <cstdlib>
#include <memory>

namespace vanta::folders
{
    namespace
    {
        constexpr UINT kMsgOpen = WM_APP + 1;

        // What lies under the first click of a possible double-click. Written by a
        // thread-pool worker (the shell lookup crosses into Explorer and may take a few
        // ms), read by the hook, which must never wait.
        struct Probe
        {
            DWORD seq = 0;
            bool hit = false;
            RECT rect{};             // folder icon cell, screen pixels
            std::wstring path;
        };

        SRWLOCK g_lock = SRWLOCK_INIT;
        Probe g_probe;               // guarded by g_lock
        Probe g_open;                // hook thread only
        DWORD g_seq = 0;             // hook thread only
        bool g_swallowUp = false;    // hook thread only

        HANDLE g_thread = nullptr;
        DWORD g_threadId = 0;
        HHOOK g_hook = nullptr;

        // The desktop's icon list (a visible SysListView32 under Progman / WorkerW) at a point.
        HWND DesktopListAt(POINT pt)
        {
            HWND hit = WindowFromPoint(pt);
            if (!hit || !IsWindowVisible(hit) || ClassNameOf(hit) != L"SysListView32") return nullptr;
            const auto root = ClassNameOf(GetAncestor(hit, GA_ROOT));
            return (root == L"Progman" || root == L"WorkerW") ? hit : nullptr;
        }

        // The desktop's IFolderView, reached the documented way through IShellWindows.
        HRESULT DesktopFolderView(IFolderView** out)
        {
            *out = nullptr;
            IShellWindows* windows = nullptr;
            HRESULT hr = CoCreateInstance(CLSID_ShellWindows, nullptr, CLSCTX_LOCAL_SERVER, IID_PPV_ARGS(&windows));
            if (FAILED(hr)) return hr;

            VARIANT loc{}, root{};
            loc.vt = VT_I4;
            loc.lVal = CSIDL_DESKTOP;
            long hwnd = 0;
            IDispatch* disp = nullptr;
            hr = windows->FindWindowSW(&loc, &root, SWC_DESKTOP, &hwnd, SWFO_NEEDDISPATCH, &disp);
            windows->Release();
            if (hr != S_OK || !disp) return FAILED(hr) ? hr : E_FAIL;

            IServiceProvider* sp = nullptr;
            hr = disp->QueryInterface(IID_PPV_ARGS(&sp));
            disp->Release();
            if (FAILED(hr)) return hr;

            IShellBrowser* browser = nullptr;
            hr = sp->QueryService(SID_STopLevelBrowser, IID_PPV_ARGS(&browser));
            sp->Release();
            if (FAILED(hr)) return hr;

            IShellView* view = nullptr;
            hr = browser->QueryActiveShellView(&view);
            browser->Release();
            if (FAILED(hr)) return hr;

            hr = view->QueryInterface(IID_PPV_ARGS(out));
            view->Release();
            return hr;
        }

        // Finds the real folder (not a zip, not This PC / Recycle Bin) whose icon cell holds pt.
        void HitTest(HWND list, POINT pt, Probe& result)
        {
            IFolderView* view = nullptr;
            if (FAILED(DesktopFolderView(&view))) return;

            IShellFolder* desktop = nullptr;
            IEnumIDList* items = nullptr;
            POINT spacing{};
            if (SUCCEEDED(SHGetDesktopFolder(&desktop)) &&
                SUCCEEDED(view->GetSpacing(&spacing)) &&
                SUCCEEDED(view->Items(SVGIO_ALLVIEW, IID_PPV_ARGS(&items))))
            {
                POINT client = pt;
                ScreenToClient(list, &client);
                PITEMID_CHILD pidl = nullptr;
                while (!result.hit && items->Next(1, &pidl, nullptr) == S_OK)
                {
                    SFGAOF attrs = SFGAO_FOLDER | SFGAO_FILESYSTEM | SFGAO_STREAM;
                    PCUITEMID_CHILD one[] = { pidl };
                    POINT pos{};
                    if (SUCCEEDED(desktop->GetAttributesOf(1, one, &attrs)) &&
                        (attrs & SFGAO_FOLDER) && (attrs & SFGAO_FILESYSTEM) && !(attrs & SFGAO_STREAM) &&
                        SUCCEEDED(view->GetItemPosition(pidl, &pos)))
                    {
                        RECT cell{ pos.x, pos.y, pos.x + spacing.x, pos.y + spacing.y };
                        PWSTR path = nullptr;
                        if (PtInRect(&cell, client) &&
                            SUCCEEDED(SHGetNameFromIDList(reinterpret_cast<PCIDLIST_ABSOLUTE>(pidl), SIGDN_FILESYSPATH, &path)))
                        {
                            const DWORD fa = GetFileAttributesW(path);
                            if (fa != INVALID_FILE_ATTRIBUTES && (fa & FILE_ATTRIBUTE_DIRECTORY))
                            {
                                MapWindowPoints(list, nullptr, reinterpret_cast<POINT*>(&cell), 2);
                                result.hit = true;
                                result.rect = cell;
                                result.path = path;
                            }
                            CoTaskMemFree(path);
                        }
                    }
                    CoTaskMemFree(pidl);
                }
            }
            if (items) items->Release();
            if (desktop) desktop->Release();
            view->Release();
        }

        struct ProbeRequest { DWORD seq; POINT pt; HWND list; };

        void CALLBACK RunProbe(PTP_CALLBACK_INSTANCE, void* ctx)
        {
            std::unique_ptr<ProbeRequest> req(static_cast<ProbeRequest*>(ctx));
            const HRESULT init = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
            Probe result;
            result.seq = req->seq;
            HitTest(req->list, req->pt, result);
            if (SUCCEEDED(init)) CoUninitialize();

            AcquireSRWLockExclusive(&g_lock);
            if (result.seq >= g_probe.seq) g_probe = std::move(result);
            ReleaseSRWLockExclusive(&g_lock);
        }

        LRESULT CALLBACK OnMouse(int code, WPARAM wp, LPARAM lp)
        {
            static DWORD lastTime = 0;
            static POINT lastPt{};
            static DWORD lastSeq = 0;

            if (code == HC_ACTION)
            {
                const auto* info = reinterpret_cast<const MSLLHOOKSTRUCT*>(lp);
                if (wp == WM_LBUTTONUP && g_swallowUp)
                {
                    g_swallowUp = false;
                    return 1;
                }
                if (wp == WM_LBUTTONDOWN)
                {
                    const bool quick = info->time - lastTime <= GetDoubleClickTime();
                    const bool close = std::abs(info->pt.x - lastPt.x) <= GetSystemMetrics(SM_CXDOUBLECLK) &&
                                      std::abs(info->pt.y - lastPt.y) <= GetSystemMetrics(SM_CYDOUBLECLK);
                    if (quick && close && lastSeq)
                    {
                        const DWORD seq = lastSeq;
                        lastSeq = 0;
                        lastTime = 0;
                        bool hit = false;
                        AcquireSRWLockShared(&g_lock);
                        if (g_probe.seq == seq && g_probe.hit) { g_open = g_probe; hit = true; }
                        ReleaseSRWLockShared(&g_lock);
                        if (hit)
                        {
                            // Explorer sees one click (it selects the folder), never the second.
                            g_swallowUp = true;
                            PostThreadMessageW(GetCurrentThreadId(), kMsgOpen, 0, 0);
                            return 1;
                        }
                    }
                    else
                    {
                        lastTime = info->time;
                        lastPt = info->pt;
                        lastSeq = 0;
                        if (HWND list = DesktopListAt(info->pt))
                        {
                            auto* req = new ProbeRequest{ ++g_seq, info->pt, list };
                            if (TrySubmitThreadpoolCallback(RunProbe, req, nullptr)) lastSeq = req->seq;
                            else delete req;
                        }
                    }
                }
            }
            return CallNextHookEx(nullptr, code, wp, lp);
        }

        void OpenPopup()
        {
            const std::wstring exe = ExeDir() + L"Vanta.exe";
            const RECT& r = g_open.rect;
            std::wstring cmd = L"\"" + exe + L"\" --folder \"" + g_open.path + L"\" --at " +
                               std::to_wstring(r.left) + L"," + std::to_wstring(r.top) + L"," +
                               std::to_wstring(r.right) + L"," + std::to_wstring(r.bottom);
            STARTUPINFOW si{ sizeof(si) };
            PROCESS_INFORMATION pi{};
            const std::wstring dir = ExeDir();
            if (CreateProcessW(exe.c_str(), cmd.data(), nullptr, nullptr, FALSE, 0, nullptr, dir.c_str(), &si, &pi))
            {
                AllowSetForegroundWindow(pi.dwProcessId);
                CloseHandle(pi.hThread);
                CloseHandle(pi.hProcess);
            }
            else
            {
                Log(L"Folder popup: couldn't start Vanta.exe (%lu)", GetLastError());
            }
        }

        DWORD WINAPI HookThread(void* ready)
        {
            MSG msg;
            PeekMessageW(&msg, nullptr, WM_USER, WM_USER, PM_NOREMOVE);   // create the queue
            g_hook = SetWindowsHookExW(WH_MOUSE_LL, OnMouse, GetModuleHandleW(nullptr), 0);
            SetEvent(static_cast<HANDLE>(ready));
            if (!g_hook) return 1;
            while (GetMessageW(&msg, nullptr, 0, 0) > 0)
            {
                if (msg.message == kMsgOpen) OpenPopup();
            }
            UnhookWindowsHookEx(g_hook);
            g_hook = nullptr;
            g_swallowUp = false;
            return 0;
        }
    }

    void Apply(bool enabled)
    {
        if (enabled == (g_thread != nullptr)) return;
        if (enabled)
        {
            HANDLE ready = CreateEventW(nullptr, TRUE, FALSE, nullptr);
            g_thread = CreateThread(nullptr, 64 * 1024, HookThread, ready, STACK_SIZE_PARAM_IS_A_RESERVATION, &g_threadId);
            if (g_thread) WaitForSingleObject(ready, 2000);
            CloseHandle(ready);
            if (g_thread) Log(L"Folder grids on");
        }
        else
        {
            PostThreadMessageW(g_threadId, WM_QUIT, 0, 0);
            WaitForSingleObject(g_thread, 2000);
            CloseHandle(g_thread);
            g_thread = nullptr;
            g_threadId = 0;
            Log(L"Folder grids off");
        }
    }
}
