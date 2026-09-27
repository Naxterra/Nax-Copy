// Nax-Copy Explorer probe: a drag-and-drop handler that logs what Explorer hands it.
// Default mode changes nothing. With HKCU\Software\NaxCopy\ProbeTakeover=1 it adds its own
// Copy/Move items, makes them the menu default and does nothing when invoked, so a test can
// show whether Explorer ran our item instead of its own copy.
// Log: %LOCALAPPDATA%\NaxCopy\probe.log

#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <shellapi.h>
#include <shlobj.h>
#include <shlwapi.h>
#include <cstdio>
#include <cstdarg>
#include <new>

static HINSTANCE g_module;
static LONG g_objects;
static LONG g_locks;

// {4BC56FA8-DB39-49AD-B4C6-5139135D4CEB}
static const CLSID CLSID_NaxCopyProbe = {0x4bc56fa8, 0xdb39, 0x49ad, {0xb4, 0xc6, 0x51, 0x39, 0x13, 0x5d, 0x4c, 0xeb}};

static void Log(const wchar_t* format, ...)
{
    wchar_t line[8192];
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
    if (used < 0)
        used = (int)wcslen(line);
    wcscat_s(line, L"\r\n");

    wchar_t path[MAX_PATH];
    if (!GetEnvironmentVariableW(L"LOCALAPPDATA", path, MAX_PATH))
        return;
    wcscat_s(path, L"\\NaxCopy");
    CreateDirectoryW(path, nullptr);
    wcscat_s(path, L"\\probe.log");

    char utf8[16384];
    int bytes = WideCharToMultiByte(CP_UTF8, 0, line, -1, utf8, sizeof(utf8), nullptr, nullptr) - 1;
    HANDLE file = CreateFileW(path, FILE_APPEND_DATA, FILE_SHARE_READ | FILE_SHARE_WRITE, nullptr, OPEN_ALWAYS, 0, nullptr);
    if (file == INVALID_HANDLE_VALUE)
        return;
    DWORD written;
    WriteFile(file, utf8, bytes, &written, nullptr);
    CloseHandle(file);
}

static bool TakeoverEnabled()
{
    DWORD value = 0, size = sizeof(value);
    return RegGetValueW(HKEY_CURRENT_USER, L"Software\\NaxCopy", L"ProbeTakeover", RRF_RT_REG_DWORD, nullptr, &value, &size) == ERROR_SUCCESS
        && value != 0;
}

class Probe final : public IShellExtInit, public IContextMenu
{
    LONG m_refs = 1;
    bool m_takeover = false;

public:
    Probe() { InterlockedIncrement(&g_objects); }
    ~Probe() { InterlockedDecrement(&g_objects); }

    IFACEMETHODIMP QueryInterface(REFIID riid, void** ppv) override
    {
        static const QITAB table[] = {
            QITABENT(Probe, IShellExtInit),
            QITABENT(Probe, IContextMenu),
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
        m_takeover = TakeoverEnabled();
        wchar_t destination[MAX_PATH] = L"<none>";
        if (folder)
            SHGetPathFromIDListW(folder, destination);

        wchar_t formats[2048] = L"";
        IEnumFORMATETC* formatList = nullptr;
        if (data && SUCCEEDED(data->EnumFormatEtc(DATADIR_GET, &formatList)))
        {
            FORMATETC format;
            while (formatList->Next(1, &format, nullptr) == S_OK)
            {
                wchar_t name[128];
                if (!GetClipboardFormatNameW(format.cfFormat, name, _countof(name)))
                    swprintf_s(name, L"#%u", format.cfFormat);
                if (wcslen(formats) + wcslen(name) + 3 < _countof(formats))
                {
                    wcscat_s(formats, name);
                    wcscat_s(formats, L", ");
                }
                if (format.ptd)
                    CoTaskMemFree(format.ptd);
            }
            formatList->Release();
        }

        DWORD preferredEffect = 0xFFFFFFFF;
        FORMATETC effectFormat = {(CLIPFORMAT)RegisterClipboardFormatW(CFSTR_PREFERREDDROPEFFECT), nullptr, DVASPECT_CONTENT, -1, TYMED_HGLOBAL};
        STGMEDIUM medium = {};
        if (data && SUCCEEDED(data->GetData(&effectFormat, &medium)))
        {
            if (auto value = static_cast<DWORD*>(GlobalLock(medium.hGlobal)))
            {
                preferredEffect = *value;
                GlobalUnlock(medium.hGlobal);
            }
            ReleaseStgMedium(&medium);
        }

        UINT count = 0;
        wchar_t first[MAX_PATH] = L"";
        FORMATETC dropFormat = {CF_HDROP, nullptr, DVASPECT_CONTENT, -1, TYMED_HGLOBAL};
        if (data && SUCCEEDED(data->GetData(&dropFormat, &medium)))
        {
            if (auto drop = static_cast<HDROP>(GlobalLock(medium.hGlobal)))
            {
                count = DragQueryFileW(drop, 0xFFFFFFFF, nullptr, 0);
                if (count)
                    DragQueryFileW(drop, 0, first, MAX_PATH);
                GlobalUnlock(medium.hGlobal);
            }
            ReleaseStgMedium(&medium);
        }

        Log(L"Initialize dest=\"%s\" files=%u first=\"%s\" preferredEffect=0x%X takeover=%d formats=[%s]",
            destination, count, first, preferredEffect, m_takeover, formats);
        return S_OK;
    }

    IFACEMETHODIMP QueryContextMenu(HMENU menu, UINT index, UINT firstCommand, UINT lastCommand, UINT flags) override
    {
        int itemCount = GetMenuItemCount(menu);
        UINT defaultCommand = GetMenuDefaultItem(menu, FALSE, 0);
        wchar_t items[2048] = L"";
        for (int i = 0; i < itemCount; i++)
        {
            wchar_t text[128] = L"";
            GetMenuStringW(menu, i, text, _countof(text), MF_BYPOSITION);
            wchar_t entry[192];
            swprintf_s(entry, L"%d:'%s' ", (int)GetMenuItemID(menu, i), text);
            if (wcslen(items) + wcslen(entry) < _countof(items))
                wcscat_s(items, entry);
        }
        Log(L"QueryContextMenu flags=0x%X index=%u first=%u last=%u default=%d items=[%s]",
            flags, index, firstCommand, lastCommand, (int)defaultCommand, items);

        if (!m_takeover)
            return MAKE_HRESULT(SEVERITY_SUCCESS, FACILITY_NULL, 0);

        InsertMenuW(menu, index, MF_BYPOSITION | MF_STRING, firstCommand, L"Nax-Copy probe: copy");
        InsertMenuW(menu, index + 1, MF_BYPOSITION | MF_STRING, firstCommand + 1, L"Nax-Copy probe: move");
        if (defaultCommand == 1)
            SetMenuDefaultItem(menu, firstCommand, FALSE);
        else if (defaultCommand == 2)
            SetMenuDefaultItem(menu, firstCommand + 1, FALSE);
        Log(L"  takeover: default now %d", (int)GetMenuDefaultItem(menu, FALSE, 0));
        return MAKE_HRESULT(SEVERITY_SUCCESS, FACILITY_NULL, 2);
    }

    IFACEMETHODIMP InvokeCommand(CMINVOKECOMMANDINFO* info) override
    {
        if (IS_INTRESOURCE(info->lpVerb))
            Log(L"InvokeCommand offset=%u (%s) - probe does nothing", LOWORD(info->lpVerb), LOWORD(info->lpVerb) == 0 ? L"copy" : L"move");
        else
            Log(L"InvokeCommand verb=\"%S\"", info->lpVerb);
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
        auto probe = new (std::nothrow) Probe();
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
    {
        g_module = module;
        DisableThreadLibraryCalls(module);
    }
    return TRUE;
}

STDAPI DllGetClassObject(REFCLSID clsid, REFIID riid, void** ppv)
{
    *ppv = nullptr;
    return IsEqualCLSID(clsid, CLSID_NaxCopyProbe) ? g_factory.QueryInterface(riid, ppv) : CLASS_E_CLASSNOTAVAILABLE;
}

STDAPI DllCanUnloadNow()
{
    return g_objects == 0 && g_locks == 0 ? S_OK : S_FALSE;
}
