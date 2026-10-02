// Nax-Copy copy-hook probe: logs every folder operation the shell reports to copy hooks (ICopyHookW).
// With HKCU\Software\NaxCopy\HookProbeAnswer = 7 (IDNO) or 2 (IDCANCEL) it answers that for deletes of folders
// whose name starts with "naxhookprobe", and HookProbeChildAnswer for the folders directly inside them, so a test can
// see what the shell does with the answer.
// Log: %LOCALAPPDATA%\NaxCopy\hookprobe.log

#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <shellapi.h>
#include <shlobj.h>
#include <shlwapi.h>
#include <cstdio>
#include <cstdarg>
#include <new>

static LONG g_objects;
static LONG g_locks;

// {7E1C5D2A-3B9F-4C61-9A7E-2F4D8B6C1E53}
static const CLSID CLSID_NaxCopyHookProbe = {0x7e1c5d2a, 0x3b9f, 0x4c61, {0x9a, 0x7e, 0x2f, 0x4d, 0x8b, 0x6c, 0x1e, 0x53}};

static void Log(const wchar_t* format, ...)
{
    wchar_t line[4096];
    SYSTEMTIME now;
    GetLocalTime(&now);
    wchar_t process[MAX_PATH] = L"";
    GetModuleFileNameW(nullptr, process, MAX_PATH);
    int used = swprintf_s(line, L"%02u:%02u:%02u.%03u [%s:%lu] ", now.wHour, now.wMinute, now.wSecond, now.wMilliseconds,
                          PathFindFileNameW(process), GetCurrentThreadId());
    va_list args;
    va_start(args, format);
    used += _vsnwprintf_s(line + used, _countof(line) - used - 3, _TRUNCATE, format, args);
    va_end(args);
    wcscat_s(line, L"\r\n");

    wchar_t path[MAX_PATH];
    if (!GetEnvironmentVariableW(L"LOCALAPPDATA", path, MAX_PATH))
        return;
    wcscat_s(path, L"\\NaxCopy");
    CreateDirectoryW(path, nullptr);
    wcscat_s(path, L"\\hookprobe.log");

    char utf8[8192];
    int bytes = WideCharToMultiByte(CP_UTF8, 0, line, -1, utf8, sizeof(utf8), nullptr, nullptr) - 1;
    HANDLE file = CreateFileW(path, FILE_APPEND_DATA, FILE_SHARE_READ | FILE_SHARE_WRITE, nullptr, OPEN_ALWAYS, 0, nullptr);
    if (file == INVALID_HANDLE_VALUE)
        return;
    DWORD written;
    WriteFile(file, utf8, bytes, &written, nullptr);
    CloseHandle(file);
}

static DWORD ConfiguredAnswer(const wchar_t* name)
{
    DWORD value = IDYES, size = sizeof(value);
    RegGetValueW(HKEY_CURRENT_USER, L"Software\\NaxCopy", name, RRF_RT_REG_DWORD, nullptr, &value, &size);
    return value;
}

// A Recycle Bin content folder (...\$RECYCLE.BIN\<SID>\$Rxxxxxx) whose $I record names a naxhookprobe* folder.
static bool BinItemOfProbe(const wchar_t* path)
{
    const wchar_t* name = PathFindFileNameW(path);
    if (!StrStrIW(path, L"\\$RECYCLE.BIN\\") || _wcsnicmp(name, L"$R", 2) != 0)
        return false;
    wchar_t info[MAX_PATH];
    if (wcscpy_s(info, path) != 0)
        return false;
    info[name - path + 1] = L'I'; // $Rxxxxxx -> $Ixxxxxx
    HANDLE file = CreateFileW(info, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr, OPEN_EXISTING, 0, nullptr);
    if (file == INVALID_HANDLE_VALUE)
        return false;
    BYTE data[2048] = {};
    DWORD read = 0;
    ReadFile(file, data, sizeof(data) - 2, &read, nullptr);
    CloseHandle(file);
    // Version 2 record: 8 header, 8 size, 8 deletion time, 4 path length, then the original path (UTF-16).
    return read > 28 && StrStrIW(reinterpret_cast<const wchar_t*>(data + 28), L"naxhookprobe") != nullptr;
}

// True when the folder directly above path is named naxhookprobe*.
static bool ParentIsProbe(const wchar_t* path)
{
    wchar_t parent[MAX_PATH];
    if (wcscpy_s(parent, path) != 0)
        return false;
    PathRemoveFileSpecW(parent);
    return _wcsnicmp(PathFindFileNameW(parent), L"naxhookprobe", 12) == 0;
}

class HookProbe final : public ICopyHookW
{
    LONG m_refs = 1;

public:
    HookProbe() { InterlockedIncrement(&g_objects); }
    ~HookProbe() { InterlockedDecrement(&g_objects); }

    IFACEMETHODIMP QueryInterface(REFIID riid, void** ppv) override
    {
        if (riid == IID_IUnknown || riid == IID_IShellCopyHookW)
        {
            *ppv = static_cast<ICopyHookW*>(this);
            AddRef();
            return S_OK;
        }
        *ppv = nullptr;
        return E_NOINTERFACE;
    }
    IFACEMETHODIMP_(ULONG) AddRef() override { return InterlockedIncrement(&m_refs); }
    IFACEMETHODIMP_(ULONG) Release() override
    {
        LONG refs = InterlockedDecrement(&m_refs);
        if (refs == 0)
            delete this;
        return refs;
    }

    STDMETHODIMP_(UINT) CopyCallback(HWND window, UINT func, UINT flags, PCWSTR source, DWORD sourceAttributes,
                                      PCWSTR destination, DWORD destinationAttributes) override
    {
        static const wchar_t* names[] = {L"?", L"MOVE", L"COPY", L"DELETE", L"RENAME"};
        UINT answer = IDYES;
        if (func == FO_DELETE && source && _wcsnicmp(PathFindFileNameW(source), L"naxhookprobe", 12) == 0)
            answer = ConfiguredAnswer(L"HookProbeAnswer");
        else if (func == FO_DELETE && source && ParentIsProbe(source))
            answer = ConfiguredAnswer(L"HookProbeChildAnswer");
        else if (func == FO_DELETE && source && BinItemOfProbe(source))
            answer = ConfiguredAnswer(L"HookProbeBinAnswer");
        Log(L"CopyCallback %s flags=0x%X hwnd=%p src=\"%s\" srcAttr=0x%X dst=\"%s\" dstAttr=0x%X -> %u",
            func <= 4 ? names[func] : L"?", flags, window, source ? source : L"", sourceAttributes,
            destination ? destination : L"", destinationAttributes, answer);
        return answer;
    }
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
        auto probe = new (std::nothrow) HookProbe();
        if (!probe)
            return E_OUTOFMEMORY;
        HRESULT hr = probe->QueryInterface(riid, ppv);
        probe->Release();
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
        DisableThreadLibraryCalls(module);
    return TRUE;
}

STDAPI DllGetClassObject(REFCLSID clsid, REFIID riid, void** ppv)
{
    *ppv = nullptr;
    return IsEqualCLSID(clsid, CLSID_NaxCopyHookProbe) ? g_factory.QueryInterface(riid, ppv) : CLASS_E_CLASSNOTAVAILABLE;
}

STDAPI DllCanUnloadNow()
{
    return g_objects == 0 && g_locks == 0 ? S_OK : S_FALSE;
}
