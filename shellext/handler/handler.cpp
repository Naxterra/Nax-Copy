// Nax-Copy Explorer integration.
//
// A drag-and-drop handler (IContextMenu under Drive/Directory/Folder\shellex\DragDropHandlers). Explorer builds a
// drop menu for every paste (Ctrl+V) and every drag; on a plain paste or left-button drop it runs the menu's default
// item. When the operation is a copy or cross-volume move of real files between local drives, this handler adds
// "Copy/Move with Nax-Copy" and makes it the default, then hands the file list to NaxCopy.exe over a named pipe.
//
// Rules for code running inside explorer.exe: no copying here, no waiting without a timeout, and never lose an
// operation. If Nax-Copy cannot be reached, the operation runs through Explorer's own engine (IFileOperation).

#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <shellapi.h>
#include <shlobj.h>
#include <shlwapi.h>
#include <shobjidl.h>
#include <cstdarg>
#include <cstdio>
#include <new>
#include <string>
#include <vector>

static HINSTANCE g_module;
static LONG g_objects;
static LONG g_locks;

// {71612210-29A3-46FA-A753-437108CA15B9}
static const CLSID CLSID_NaxCopyHandler = {0x71612210, 0x29a3, 0x46fa, {0xa7, 0x53, 0x43, 0x71, 0x08, 0xca, 0x15, 0xb9}};

static const UINT CommandCopy = 1;   // Explorer's own drop-menu command ids
static const UINT CommandMove = 2;
static const DWORD HandoffMagic = 0x3143584E; // "NXC1"
static const DWORD ConnectTimeoutMs = 8000;   // includes starting NaxCopy.exe
static const DWORD AckTimeoutMs = 5000;

namespace
{
std::wstring ReadRegistryString(HKEY root, const wchar_t* name)
{
    wchar_t value[MAX_PATH * 2];
    DWORD size = sizeof(value);
    if (RegGetValueW(root, L"Software\\NaxCopy", name, RRF_RT_REG_SZ, nullptr, value, &size) == ERROR_SUCCESS)
        return value;
    return L"";
}

// Diagnostics, off unless HKCU\Software\NaxCopy\ShellLog = 1. Writes %LOCALAPPDATA%\NaxCopy\shell.log.
void Log(const wchar_t* format, ...)
{
    DWORD enabled = 0, size = sizeof(enabled);
    if (RegGetValueW(HKEY_CURRENT_USER, L"Software\\NaxCopy", L"ShellLog", RRF_RT_REG_DWORD, nullptr, &enabled, &size) != ERROR_SUCCESS || !enabled)
        return;
    wchar_t line[4096];
    SYSTEMTIME now;
    GetLocalTime(&now);
    wchar_t process[MAX_PATH] = L"";
    GetModuleFileNameW(nullptr, process, MAX_PATH);
    int used = swprintf_s(line, L"%02u:%02u:%02u.%03u [%s:%lu] ", now.wHour, now.wMinute, now.wSecond, now.wMilliseconds,
                          PathFindFileNameW(process), GetCurrentThreadId());
    va_list args;
    va_start(args, format);
    _vsnwprintf_s(line + used, _countof(line) - used - 3, _TRUNCATE, format, args);
    va_end(args);
    wcscat_s(line, L"\r\n");

    wchar_t path[MAX_PATH];
    if (!GetEnvironmentVariableW(L"LOCALAPPDATA", path, MAX_PATH))
        return;
    wcscat_s(path, L"\\NaxCopy");
    CreateDirectoryW(path, nullptr);
    wcscat_s(path, L"\\shell.log");
    char utf8[8192];
    int bytes = WideCharToMultiByte(CP_UTF8, 0, line, -1, utf8, sizeof(utf8), nullptr, nullptr) - 1;
    HANDLE file = CreateFileW(path, FILE_APPEND_DATA, FILE_SHARE_READ | FILE_SHARE_WRITE, nullptr, OPEN_ALWAYS, 0, nullptr);
    if (file == INVALID_HANDLE_VALUE)
        return;
    DWORD written;
    WriteFile(file, utf8, bytes > 0 ? static_cast<DWORD>(bytes) : 0, &written, nullptr);
    CloseHandle(file);
}

bool IntegrationEnabled()
{
    DWORD value = 1, size = sizeof(value);
    RegGetValueW(HKEY_CURRENT_USER, L"Software\\NaxCopy", L"ExplorerIntegration", RRF_RT_REG_DWORD, nullptr, &value, &size);
    return value != 0;
}

std::wstring AppPath()
{
    std::wstring path = ReadRegistryString(HKEY_CURRENT_USER, L"AppPath");
    if (path.empty())
        path = ReadRegistryString(HKEY_LOCAL_MACHINE, L"AppPath");
    return path;
}

std::wstring PipeName()
{
    DWORD session = 0;
    ProcessIdToSessionId(GetCurrentProcessId(), &session);
    return L"\\\\.\\pipe\\NaxCopy-" + std::to_wstring(session);
}

std::wstring VolumeOf(const std::wstring& path)
{
    wchar_t volume[MAX_PATH];
    return GetVolumePathNameW(path.c_str(), volume, MAX_PATH) ? std::wstring(volume) : std::wstring();
}

// Local fixed or removable drive, and the item really exists (zip contents, phones and other virtual items don't).
bool IsLocalExistingPath(const std::wstring& path)
{
    if (path.size() < 3 || path[1] != L':' || GetFileAttributesW(path.c_str()) == INVALID_FILE_ATTRIBUTES)
        return false;
    wchar_t root[4] = {path[0], L':', L'\\', 0};
    UINT type = GetDriveTypeW(root);
    return type == DRIVE_FIXED || type == DRIVE_REMOVABLE;
}

// Nax-Copy runs as the user, not elevated. Where Explorer would ask for administrator permission (C:\Program Files,
// C:\Windows), the operation stays with Explorer and its UAC prompt. Windows answers these by the actual rights.
bool HasAccess(const std::wstring& path, DWORD rights)
{
    HANDLE handle = CreateFileW(path.c_str(), rights, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr,
                                OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT, nullptr);
    if (handle == INVALID_HANDLE_VALUE)
        return false;
    CloseHandle(handle);
    return true;
}

bool CanCreateIn(const std::wstring& folder)
{
    return HasAccess(folder, FILE_ADD_FILE | FILE_ADD_SUBDIRECTORY);
}

bool CanDelete(const std::wstring& path)
{
    return HasAccess(path, DELETE);
}

bool GermanUi()
{
    return PRIMARYLANGID(GetUserDefaultUILanguage()) == LANG_GERMAN;
}

void AppendUInt32(std::vector<BYTE>& buffer, DWORD value)
{
    buffer.insert(buffer.end(), reinterpret_cast<BYTE*>(&value), reinterpret_cast<BYTE*>(&value) + sizeof(value));
}

void AppendString(std::vector<BYTE>& buffer, const std::wstring& text)
{
    AppendUInt32(buffer, static_cast<DWORD>(text.size()));
    auto bytes = reinterpret_cast<const BYTE*>(text.data());
    buffer.insert(buffer.end(), bytes, bytes + text.size() * sizeof(wchar_t));
}

HANDLE ConnectPipe(const std::wstring& name, bool allowLaunch)
{
    ULONGLONG deadline = GetTickCount64() + ConnectTimeoutMs;
    bool launched = false;
    HANDLE started = nullptr; // the NaxCopy.exe we launched; if it exits without listening, stop waiting
    auto finish = [&](HANDLE result) {
        if (started)
            CloseHandle(started);
        return result;
    };
    for (;;)
    {
        HANDLE pipe = CreateFileW(name.c_str(), GENERIC_READ | GENERIC_WRITE, 0, nullptr, OPEN_EXISTING, FILE_FLAG_OVERLAPPED, nullptr);
        if (pipe != INVALID_HANDLE_VALUE)
            return finish(pipe);

        DWORD error = GetLastError();
        if (error == ERROR_FILE_NOT_FOUND && allowLaunch && !launched)
        {
            std::wstring app = AppPath();
            if (app.empty())
                return finish(INVALID_HANDLE_VALUE);
            std::wstring commandLine = L"\"" + app + L"\" --background";
            STARTUPINFOW startup = {sizeof(startup)};
            PROCESS_INFORMATION process = {};
            if (!CreateProcessW(app.c_str(), commandLine.data(), nullptr, nullptr, FALSE, 0, nullptr, nullptr, &startup, &process))
            {
                Log(L"CreateProcess \"%s\" failed: %lu", app.c_str(), GetLastError());
                return finish(INVALID_HANDLE_VALUE);
            }
            Log(L"started \"%s\" (pid %lu)", app.c_str(), process.dwProcessId);
            AllowSetForegroundWindow(process.dwProcessId);
            CloseHandle(process.hThread);
            started = process.hProcess;
            launched = true;
        }
        else if (error == ERROR_PIPE_BUSY)
        {
            WaitNamedPipeW(name.c_str(), 250);
        }
        else if (error != ERROR_FILE_NOT_FOUND)
        {
            Log(L"pipe open failed: %lu", error);
            return finish(INVALID_HANDLE_VALUE);
        }

        if (GetTickCount64() >= deadline || (started && WaitForSingleObject(started, 0) == WAIT_OBJECT_0))
        {
            Log(L"no pipe: %s", GetTickCount64() >= deadline ? L"timeout" : L"started app exited");
            return finish(INVALID_HANDLE_VALUE);
        }
        Sleep(50);
    }
}

bool OverlappedIo(HANDLE pipe, bool write, void* data, DWORD size, DWORD timeoutMs)
{
    OVERLAPPED overlapped = {};
    overlapped.hEvent = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    if (!overlapped.hEvent)
        return false;
    BOOL started = write ? WriteFile(pipe, data, size, nullptr, &overlapped) : ReadFile(pipe, data, size, nullptr, &overlapped);
    bool ok = false;
    if (started || GetLastError() == ERROR_IO_PENDING)
    {
        if (WaitForSingleObject(overlapped.hEvent, timeoutMs) == WAIT_OBJECT_0)
        {
            DWORD transferred = 0;
            ok = GetOverlappedResult(pipe, &overlapped, &transferred, FALSE) && transferred == size;
        }
        else
        {
            CancelIoEx(pipe, &overlapped);
            DWORD ignored;
            GetOverlappedResult(pipe, &overlapped, &ignored, TRUE);
        }
    }
    CloseHandle(overlapped.hEvent);
    return ok;
}

// Message: magic, operation (0 copy, 1 move), destination, count, sources; strings are length-prefixed UTF-16.
// Nax-Copy answers one byte (1 = accepted) as soon as it has parsed the request.
bool HandOff(bool move, const std::wstring& destination, const std::vector<std::wstring>& sources)
{
    HANDLE pipe = ConnectPipe(PipeName(), true);
    if (pipe == INVALID_HANDLE_VALUE)
        return false;

    // Explorer owns the foreground right now; pass that on so Nax-Copy's window can come to the front.
    ULONG server = 0;
    if (GetNamedPipeServerProcessId(pipe, &server))
        AllowSetForegroundWindow(server);

    std::vector<BYTE> message;
    AppendUInt32(message, HandoffMagic);
    AppendUInt32(message, move ? 1 : 0);
    AppendString(message, destination);
    AppendUInt32(message, static_cast<DWORD>(sources.size()));
    for (const auto& source : sources)
        AppendString(message, source);

    DWORD length = static_cast<DWORD>(message.size());
    BYTE ack = 0;
    bool accepted = OverlappedIo(pipe, true, &length, sizeof(length), AckTimeoutMs)
        && OverlappedIo(pipe, true, message.data(), length, AckTimeoutMs)
        && OverlappedIo(pipe, false, &ack, 1, AckTimeoutMs)
        && ack == 1;
    CloseHandle(pipe);
    Log(L"hand-off %s: %s, %zu source(s) -> \"%s\"", accepted ? L"accepted" : L"FAILED", move ? L"move" : L"copy", sources.size(), destination.c_str());
    return accepted;
}

struct Work
{
    bool move;
    HWND owner;
    std::wstring destination;
    std::vector<std::wstring> sources;
};

// Runs on its own thread so the Explorer window never waits, not even while NaxCopy.exe starts.
// Hand-off first; if Nax-Copy can't be reached, Explorer's own engine does the job.
DWORD WINAPI RunOperation(void* parameter)
{
    auto work = static_cast<Work*>(parameter);
    if (!HandOff(work->move, work->destination, work->sources)
        && SUCCEEDED(CoInitializeEx(nullptr, COINIT_APARTMENTTHREADED | COINIT_DISABLE_OLE1DDE)))
    {
        Log(L"fallback: Explorer engine");
        IFileOperation* operation = nullptr;
        IShellItem* destination = nullptr;
        if (SUCCEEDED(CoCreateInstance(CLSID_FileOperation, nullptr, CLSCTX_ALL, IID_PPV_ARGS(&operation)))
            && SUCCEEDED(SHCreateItemFromParsingName(work->destination.c_str(), nullptr, IID_PPV_ARGS(&destination))))
        {
            operation->SetOwnerWindow(work->owner);
            operation->SetOperationFlags(FOF_ALLOWUNDO | FOF_NOCONFIRMMKDIR);
            for (const auto& source : work->sources)
            {
                IShellItem* item = nullptr;
                if (SUCCEEDED(SHCreateItemFromParsingName(source.c_str(), nullptr, IID_PPV_ARGS(&item))))
                {
                    work->move ? operation->MoveItem(item, destination, nullptr, nullptr) : operation->CopyItem(item, destination, nullptr, nullptr);
                    item->Release();
                }
            }
            operation->PerformOperations();
        }
        if (destination)
            destination->Release();
        if (operation)
            operation->Release();
        CoUninitialize();
    }
    delete work;
    InterlockedDecrement(&g_objects);
    FreeLibraryAndExitThread(g_module, 0);
}

void StartOperation(bool move, HWND owner, const std::wstring& destination, const std::vector<std::wstring>& sources)
{
    auto work = new (std::nothrow) Work{move, owner, destination, sources};
    if (!work)
        return;
    // Keep the DLL loaded while the thread runs.
    HMODULE self = nullptr;
    GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS, reinterpret_cast<LPCWSTR>(&RunOperation), &self);
    InterlockedIncrement(&g_objects);
    HANDLE thread = CreateThread(nullptr, 0, RunOperation, work, 0, nullptr);
    if (thread)
    {
        CloseHandle(thread);
        return;
    }
    InterlockedDecrement(&g_objects);
    FreeLibrary(self);
    delete work;
}
} // namespace

class Handler final : public IShellExtInit, public IContextMenu
{
    LONG m_refs = 1;
    std::wstring m_destination;
    std::vector<std::wstring> m_sources;
    bool m_eligible = false;
    bool m_move = false;

public:
    Handler() { InterlockedIncrement(&g_objects); }
    ~Handler() { InterlockedDecrement(&g_objects); }

    IFACEMETHODIMP QueryInterface(REFIID riid, void** ppv) override
    {
        static const QITAB table[] = {
            QITABENT(Handler, IShellExtInit),
            QITABENT(Handler, IContextMenu),
            {nullptr, 0},
        };
        return QISearch(this, table, riid, ppv);
    }
    IFACEMETHODIMP_(ULONG) AddRef() override { return InterlockedIncrement(&m_refs); }
    IFACEMETHODIMP_(ULONG) Release() override
    {
        LONG refs = InterlockedDecrement(&m_refs);
        if (refs == 0)
            delete this;
        return refs;
    }

    IFACEMETHODIMP Initialize(PCIDLIST_ABSOLUTE folder, IDataObject* data, HKEY) override
    {
        m_eligible = false;
        m_sources.clear();
        if (!folder || !data || !IntegrationEnabled() || AppPath().empty())
        {
            Log(L"Initialize: not eligible (folder=%d data=%d enabled=%d app=%d)", folder != nullptr, data != nullptr, IntegrationEnabled(), !AppPath().empty());
            return S_OK;
        }

        wchar_t destination[MAX_PATH];
        if (!SHGetPathFromIDListW(folder, destination) || !IsLocalExistingPath(destination))
        {
            Log(L"Initialize: destination is not a local folder");
            return S_OK;
        }
        if (!CanCreateIn(destination))
        {
            Log(L"Initialize: no write access to \"%s\" without elevation - left to Explorer", destination);
            return S_OK;
        }
        m_destination = destination;

        FORMATETC format = {CF_HDROP, nullptr, DVASPECT_CONTENT, -1, TYMED_HGLOBAL};
        STGMEDIUM medium = {};
        if (FAILED(data->GetData(&format, &medium)))
        {
            Log(L"Initialize: no CF_HDROP");
            return S_OK;
        }
        if (auto drop = static_cast<HDROP>(GlobalLock(medium.hGlobal)))
        {
            UINT count = DragQueryFileW(drop, 0xFFFFFFFF, nullptr, 0);
            for (UINT i = 0; i < count; i++)
            {
                UINT length = DragQueryFileW(drop, i, nullptr, 0);
                std::wstring path(length, L'\0');
                DragQueryFileW(drop, i, path.data(), length + 1);
                m_sources.push_back(std::move(path));
            }
            GlobalUnlock(medium.hGlobal);
        }
        ReleaseStgMedium(&medium);

        m_eligible = !m_sources.empty();
        for (const auto& source : m_sources)
        {
            if (!IsLocalExistingPath(source))
            {
                m_eligible = false;
                Log(L"Initialize: not a local existing path: \"%s\"", source.c_str());
                break;
            }
        }
        Log(L"Initialize: %zu source(s) -> \"%s\" eligible=%d", m_sources.size(), m_destination.c_str(), m_eligible);
        return S_OK;
    }

    IFACEMETHODIMP QueryContextMenu(HMENU menu, UINT index, UINT firstCommand, UINT, UINT) override
    {
        if (!m_eligible)
            return MAKE_HRESULT(SEVERITY_SUCCESS, FACILITY_NULL, 0);

        UINT defaultCommand = GetMenuDefaultItem(menu, FALSE, 0);
        if (defaultCommand != CommandCopy && defaultCommand != CommandMove)
        {
            Log(L"QueryContextMenu: default %u is neither copy nor move", defaultCommand);
            return MAKE_HRESULT(SEVERITY_SUCCESS, FACILITY_NULL, 0); // e.g. Alt+drag = create shortcut
        }

        // A move within one volume is an instant rename; Explorer does that best (and keeps Ctrl+Z).
        bool takeDefault = true;
        if (defaultCommand == CommandMove)
        {
            std::wstring destinationVolume = VolumeOf(m_destination);
            bool allSameVolume = true;
            for (const auto& source : m_sources)
                allSameVolume = allSameVolume && _wcsicmp(VolumeOf(source).c_str(), destinationVolume.c_str()) == 0;
            takeDefault = !allSameVolume;

            // A move deletes the originals; if that needs elevation, Explorer (with its UAC prompt) does the move.
            for (const auto& source : m_sources)
            {
                if (!CanDelete(source))
                {
                    Log(L"QueryContextMenu: \"%s\" can't be deleted without elevation - move left to Explorer", source.c_str());
                    return MAKE_HRESULT(SEVERITY_SUCCESS, FACILITY_NULL, 0);
                }
            }
        }

        bool german = GermanUi();
        InsertMenuW(menu, index, MF_BYPOSITION | MF_STRING, firstCommand, german ? L"Mit Nax-Copy hierher kopieren" : L"Copy here with Nax-Copy");
        InsertMenuW(menu, index + 1, MF_BYPOSITION | MF_STRING, firstCommand + 1, german ? L"Mit Nax-Copy hierher verschieben" : L"Move here with Nax-Copy");
        Log(L"QueryContextMenu: default %u, taking over=%d", defaultCommand, takeDefault);
        if (takeDefault)
            SetMenuDefaultItem(menu, defaultCommand == CommandCopy ? firstCommand : firstCommand + 1, FALSE);
        return MAKE_HRESULT(SEVERITY_SUCCESS, FACILITY_NULL, 2);
    }

    IFACEMETHODIMP InvokeCommand(CMINVOKECOMMANDINFO* info) override
    {
        if (!IS_INTRESOURCE(info->lpVerb) || LOWORD(info->lpVerb) > 1)
            return E_INVALIDARG;
        Log(L"InvokeCommand: %s", LOWORD(info->lpVerb) == 1 ? L"move" : L"copy");
        StartOperation(LOWORD(info->lpVerb) == 1, info->hwnd, m_destination, m_sources);
        return S_OK;
    }

    IFACEMETHODIMP GetCommandString(UINT_PTR, UINT, UINT*, CHAR*, UINT) override { return E_NOTIMPL; }
};

class Factory final : public IClassFactory
{
public:
    IFACEMETHODIMP QueryInterface(REFIID riid, void** ppv) override
    {
        static const QITAB table[] = {QITABENT(Factory, IClassFactory), {nullptr, 0}};
        return QISearch(this, table, riid, ppv);
    }
    IFACEMETHODIMP_(ULONG) AddRef() override { return 2; }
    IFACEMETHODIMP_(ULONG) Release() override { return 1; }

    IFACEMETHODIMP CreateInstance(IUnknown* outer, REFIID riid, void** ppv) override
    {
        *ppv = nullptr;
        if (outer)
            return CLASS_E_NOAGGREGATION;
        auto handler = new (std::nothrow) Handler();
        if (!handler)
            return E_OUTOFMEMORY;
        HRESULT hr = handler->QueryInterface(riid, ppv);
        handler->Release();
        return hr;
    }
    IFACEMETHODIMP LockServer(BOOL lock) override
    {
        lock ? InterlockedIncrement(&g_locks) : InterlockedDecrement(&g_locks);
        return S_OK;
    }
};

static Factory g_factory;

BOOL APIENTRY DllMain(HINSTANCE module, DWORD reason, LPVOID)
{
    if (reason == DLL_PROCESS_ATTACH)
    {
        g_module = module;
        DisableThreadLibraryCalls(module);
    }
    return TRUE;
}

STDAPI DllGetClassObject(REFCLSID clsid, REFIID riid, void** ppv)
{
    *ppv = nullptr;
    return IsEqualCLSID(clsid, CLSID_NaxCopyHandler) ? g_factory.QueryInterface(riid, ppv) : CLASS_E_CLASSNOTAVAILABLE;
}

STDAPI DllCanUnloadNow()
{
    return g_objects == 0 && g_locks == 0 ? S_OK : S_FALSE;
}
