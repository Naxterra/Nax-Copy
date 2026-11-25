// Nax-Copy Explorer integration.
//
// A drag-and-drop handler (IContextMenu under Drive/Directory/Folder\shellex\DragDropHandlers). Explorer builds a
// drop menu for every paste (Ctrl+V) and every drag; on a plain paste or left-button drop it runs the menu's default
// item. When the operation is a copy or cross-volume move of real files between local drives, this handler adds
// "Copy/Move with Nax-Copy" and makes it the default, then hands the file list to Nax-Copy.exe over a named pipe.
//
// Rules for code running inside explorer.exe: no copying here, no waiting without a timeout, and never lose an
// operation. If Nax-Copy cannot be reached, the operation runs through Explorer's own engine (IFileOperation).
//
// Permanent deletes: a copy hook (ICopyHookW under Directory\shellex\CopyHookHandlers). The shell calls it for every
// folder it is about to delete, after the user confirmed. Answering IDNO skips just that folder (no error, the rest of
// the operation goes on), so the hook hands the folder to Nax-Copy and answers IDNO. Verified 2026-10-02:
//   - Shift+Del: the top folders arrive without FOF_ALLOWUNDO -> taken over.
//   - Recycle Bin: the top folders arrive with FOF_ALLOWUNDO and nothing below them -> left to Explorer (undo stays).
//   - Too big for the Recycle Bin: the top folder arrives with FOF_ALLOWUNDO *before* Explorer asks; after "Yes" its
//     subfolders arrive (Explorer recursing = deleting permanently), still with FOF_ALLOWUNDO, after "No" nothing.
//     Up to 0.1.13 those subfolders were taken over. Since 0.1.14 they stay with Explorer: a folder and its own
//     subfolder selected together and recycled look the same, and taking that over would delete it permanently.
//   - Recycle Bin (delete an item there, or "Empty Recycle Bin"): left to Explorer, because the shell never calls copy
//     hooks for files and taking only folders over would split the job between Explorer and Nax-Copy. "Empty Recycle
//     Bin with Nax-Copy" handles the entire Recycle Bin (files and folders) in one Nax-Copy job instead.
// The shell never calls copy hooks for files, so files always stay with Explorer there.
//
// "Delete with Nax-Copy": a context-menu verb (AllFilesystemObjects\shell\NaxCopy.Delete, DelegateExecute =
// IExecuteCommand) for any selection of files and folders. It hands the whole selection over; Nax-Copy asks before
// deleting, since nobody else has.
//
// "Empty Recycle Bin with Nax-Copy": a context-menu verb on the Recycle Bin (CLSID_RecycleBin\shell\NaxCopy.Empty,
// DelegateExecute = IExecuteCommand). It asks Nax-Copy to empty all local Recycle Bins (both files and folders) in
// one job after confirming.

#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <shellapi.h>
#include <shlobj.h>
#include <shlwapi.h>
#include <shobjidl.h>
#include <cstdarg>
#include <cstdio>
#include <memory>
#include <new>
#include <string>
#include <vector>

static HINSTANCE g_module;
static LONG g_objects;
static LONG g_locks;

// {71612210-29A3-46FA-A753-437108CA15B9}
static const CLSID CLSID_NaxCopyHandler = {0x71612210, 0x29a3, 0x46fa, {0xa7, 0x53, 0x43, 0x71, 0x08, 0xca, 0x15, 0xb9}};
// {5D2C8A3E-9B47-4E1F-A6D0-7C3B91E4F258}
static const CLSID CLSID_NaxCopyDeleteHook = {0x5d2c8a3e, 0x9b47, 0x4e1f, {0xa6, 0xd0, 0x7c, 0x3b, 0x91, 0xe4, 0xf2, 0x58}};
// {B6F0D3A1-7C2E-4F59-9A84-2E1D6C5B7F30}
static const CLSID CLSID_NaxCopyDeleteCommand = {0xb6f0d3a1, 0x7c2e, 0x4f59, {0x9a, 0x84, 0x2e, 0x1d, 0x6c, 0x5b, 0x7f, 0x30}};
// {8A4E91C2-5D1B-47E8-9C63-1F28B74D90E5}
static const CLSID CLSID_NaxCopyEmptyRecycleBin = {0x8a4e91c2, 0x5d1b, 0x47e8, {0x9c, 0x63, 0x1f, 0x28, 0xb7, 0x4d, 0x90, 0xe5}};

static const UINT CommandCopy = 1;   // Explorer's own drop-menu command ids
static const UINT CommandMove = 2;
static const DWORD HandoffMagic = 0x3143584E;       // "NXC1": copy and move
static const DWORD HandoffMagicDelete = 0x3243584E; // "NXC2": delete. Nax-Copy 0.1.5 and older reject it (they read any
                                                    // mode but 1 as a copy), so Explorer deletes itself instead
// The drop handler and the delete verb hand off on their own thread, so they can wait for a cold start of Nax-Copy.
// The copy hook runs inside Explorer's delete and holds it up while it waits (up to 23 s before 0.1.14, review
// 2026-10-27). A cold start took 0.3 to 1.2 s, and 2.2 s right after an install, so the hook allows 5 s for it; when
// it gives up, Explorer simply deletes the folder itself. The answer gets its own, longer budget than the message:
// Nax-Copy may have accepted the folder already, and an answer that came too late made Explorer delete it as well
// (review 2026-10-28).
struct Timeouts
{
    DWORD connectMs; // includes starting Nax-Copy.exe
    DWORD writeMs;   // for the whole message
    DWORD ackMs;     // for the one-byte answer
};
static const Timeouts HandlerTimeouts = {8000, 5000, 5000};
static const Timeouts HookTimeouts = {5000, 1000, 3000};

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
    wchar_t line[4096] = {};
    SYSTEMTIME now;
    GetLocalTime(&now);
    wchar_t process[MAX_PATH] = L"";
    if (GetModuleFileNameW(nullptr, process, MAX_PATH) >= MAX_PATH)
        process[0] = L'\0';
    int used = swprintf_s(line, L"%02u:%02u:%02u.%03u [%s:%lu] ", now.wHour, now.wMinute, now.wSecond, now.wMilliseconds,
                          PathFindFileNameW(process), GetCurrentThreadId());
    if (used < 0 || static_cast<size_t>(used) >= _countof(line) - 3)
        return;
    va_list args;
    va_start(args, format);
    _vsnwprintf_s(line + used, _countof(line) - used - 3, _TRUNCATE, format, args);
    va_end(args);
    wcscat_s(line, L"\r\n");

    wchar_t local[MAX_PATH] = {};
    const DWORD length = GetEnvironmentVariableW(L"LOCALAPPDATA", local, _countof(local));
    if (length == 0 || length >= _countof(local))
        return;
    std::wstring path = std::wstring(local) + L"\\NaxCopy";
    CreateDirectoryW(path.c_str(), nullptr);
    path += L"\\shell.log";
    char utf8[8192];
    int bytes = WideCharToMultiByte(CP_UTF8, 0, line, -1, utf8, sizeof(utf8), nullptr, nullptr) - 1;
    HANDLE file = CreateFileW(path.c_str(), FILE_APPEND_DATA, FILE_SHARE_READ | FILE_SHARE_WRITE, nullptr, OPEN_ALWAYS, 0, nullptr);
    if (file == INVALID_HANDLE_VALUE)
        return;
    DWORD written;
    WriteFile(file, utf8, bytes > 0 ? static_cast<DWORD>(bytes) : 0, &written, nullptr);
    CloseHandle(file);
}

bool RegistrySwitch(const wchar_t* name)
{
    DWORD value = 1, size = sizeof(value);
    RegGetValueW(HKEY_CURRENT_USER, L"Software\\NaxCopy", name, RRF_RT_REG_DWORD, nullptr, &value, &size);
    return value != 0;
}

bool IntegrationEnabled()
{
    return RegistrySwitch(L"ExplorerIntegration");
}

// The installed DLL starts only the Nax-Copy.exe the installer wrote to HKLM. A development build (NAXCOPY_DEV, from
// Build-ShellExt.ps1 -Dev, registered by Register-Shell.ps1) also honours HKCU, which any program of the user can
// change, so the installed DLL must not (review 2026-10-27).
std::wstring AppPath()
{
#ifdef NAXCOPY_DEV
    std::wstring path = ReadRegistryString(HKEY_CURRENT_USER, L"AppPath");
    if (!path.empty())
        return path;
#endif
    return ReadRegistryString(HKEY_LOCAL_MACHINE, L"AppPath");
}

std::wstring PipeName()
{
    DWORD session = 0;
    ProcessIdToSessionId(GetCurrentProcessId(), &session);
    return L"\\\\.\\pipe\\NaxCopy-" + std::to_wstring(session);
}

// \\?\ form for paths at or beyond MAX_PATH, which explorer.exe (not long-path aware) can't open otherwise.
std::wstring Extended(const std::wstring& path)
{
    return path.size() >= MAX_PATH - 12 && path.rfind(L"\\\\", 0) != 0 ? L"\\\\?\\" + path : path;
}

std::wstring VolumeOf(const std::wstring& path)
{
    auto extended = Extended(path);
    std::wstring volume((std::max)(size_t{MAX_PATH}, extended.size() + 2), L'\0');
    if (!GetVolumePathNameW(extended.c_str(), volume.data(), static_cast<DWORD>(volume.size()))) return {};
    volume.resize(wcslen(volume.c_str()));
    if (volume.size() >= 7 && volume.starts_with(L"\\\\?\\") && volume[5] == L':') volume.erase(0, 4);
    return volume;
}

// Local fixed or removable drive, and the item really exists (zip contents, phones and other virtual items don't).
bool IsLocalExistingPath(const std::wstring& path)
{
    if (path.size() < 3 || path[1] != L':' || GetFileAttributesW(Extended(path).c_str()) == INVALID_FILE_ATTRIBUTES)
        return false;
    wchar_t root[4] = {path[0], L':', L'\\', 0};
    UINT type = GetDriveTypeW(root);
    return type == DRIVE_FIXED || type == DRIVE_REMOVABLE;
}

bool GermanUi()
{
    wchar_t local[MAX_PATH] = {};
    const DWORD length = GetEnvironmentVariableW(L"LOCALAPPDATA", local, _countof(local));
    if (length > 0 && length < _countof(local))
    {
        std::wstring path = std::wstring(local) + L"\\NaxCopy\\language.txt";
        HANDLE file = CreateFileW(path.c_str(), GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr, OPEN_EXISTING, 0, nullptr);
        if (file != INVALID_HANDLE_VALUE)
        {
            char buffer[16] = {};
            DWORD read = 0;
            BOOL ok = ReadFile(file, buffer, sizeof(buffer) - 1, &read, nullptr);
            CloseHandle(file);
            if (ok && read >= 2)
            {
                const char* start = buffer;
                if (read >= 3 && static_cast<unsigned char>(buffer[0]) == 0xEF && static_cast<unsigned char>(buffer[1]) == 0xBB && static_cast<unsigned char>(buffer[2]) == 0xBF)
                    start += 3;
                while (*start == ' ' || *start == '\t' || *start == '\r' || *start == '\n')
                    ++start;
                if (_strnicmp(start, "de", 2) == 0)
                    return true;
                if (_strnicmp(start, "en", 2) == 0)
                    return false;
            }
        }
    }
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

std::vector<BYTE> UserOfProcess(HANDLE process)
{
    std::vector<BYTE> user;
    HANDLE token = nullptr;
    if (!OpenProcessToken(process, TOKEN_QUERY, &token))
        return user;
    DWORD size = 0;
    GetTokenInformation(token, TokenUser, nullptr, 0, &size);
    if (size > 0)
    {
        user.resize(size);
        if (!GetTokenInformation(token, TokenUser, user.data(), size, &size))
            user.clear();
    }
    CloseHandle(token);
    return user;
}

// The process's integrity level (SECURITY_MANDATORY_MEDIUM_RID and so on), or MAXDWORD when it can't be read.
DWORD IntegrityOf(HANDLE process)
{
    DWORD level = MAXDWORD;
    HANDLE token = nullptr;
    if (!OpenProcessToken(process, TOKEN_QUERY, &token))
        return level;
    DWORD size = 0;
    GetTokenInformation(token, TokenIntegrityLevel, nullptr, 0, &size);
    std::vector<BYTE> buffer(size);
    if (size > 0 && GetTokenInformation(token, TokenIntegrityLevel, buffer.data(), size, &size))
    {
        PSID sid = reinterpret_cast<TOKEN_MANDATORY_LABEL*>(buffer.data())->Label.Sid;
        level = *GetSidSubAuthority(sid, *GetSidSubAuthorityCount(sid) - 1);
    }
    CloseHandle(token);
    return level;
}

// The path Windows really uses for a file (short names, SUBST letters and junctions resolved, volume as GUID), or "".
std::wstring FinalPathOf(const wchar_t* path)
{
    HANDLE file = CreateFileW(path, FILE_READ_ATTRIBUTES, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr, OPEN_EXISTING, 0, nullptr);
    if (file == INVALID_HANDLE_VALUE)
        return L"";
    wchar_t final[MAX_PATH * 2];
    DWORD length = GetFinalPathNameByHandleW(file, final, _countof(final), VOLUME_NAME_GUID);
    CloseHandle(file);
    return length > 0 && length < _countof(final) ? std::wstring(final, length) : std::wstring();
}

// The pipe name is known, so any program could create it first and collect the paths (or answer "accepted" and drop
// them). The server must run as the same user as Explorer and be the Nax-Copy.exe that AppPath names (review 2026-10-27).
// The paths are compared as written first and then as the files they lead to, because AppPath may name the exe through
// a short name, a SUBST letter or a junction while the process reports the long, resolved path (review 2026-10-28).
bool ServerIsNaxCopy(HANDLE pipe, const std::wstring& app)
{
    ULONG serverId = 0;
    if (!GetNamedPipeServerProcessId(pipe, &serverId))
        return false;
    HANDLE server = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, FALSE, serverId);
    if (!server)
        return false;
    wchar_t image[MAX_PATH * 2];
    DWORD length = _countof(image);
    bool sameImage = false;
    if (QueryFullProcessImageNameW(server, 0, image, &length))
    {
        sameImage = _wcsicmp(image, app.c_str()) == 0;
        if (!sameImage && !app.empty())
        {
            std::wstring imageFinal = FinalPathOf(image);
            std::wstring appFinal = FinalPathOf(app.c_str());
            sameImage = !imageFinal.empty() && _wcsicmp(imageFinal.c_str(), appFinal.c_str()) == 0;
        }
    }
    std::vector<BYTE> serverUser = UserOfProcess(server);
    // Never hand work to a Nax-Copy with more rights than Explorer: that would run it elevated without a UAC prompt.
    // An elevated Nax-Copy opens no pipe since 0.1.14; this keeps an older or tampered one out too (review 2026-10-28).
    // A level that can't be read on either side counts as a refusal, never as a pass (review 2026-10-28).
    DWORD serverLevel = IntegrityOf(server);
    DWORD ownLevel = IntegrityOf(GetCurrentProcess());
    bool notHigher = serverLevel != MAXDWORD && ownLevel != MAXDWORD && serverLevel <= ownLevel;
    CloseHandle(server);
    std::vector<BYTE> ownUser = UserOfProcess(GetCurrentProcess());
    bool sameUser = !serverUser.empty() && !ownUser.empty()
        && EqualSid(reinterpret_cast<TOKEN_USER*>(serverUser.data())->User.Sid, reinterpret_cast<TOKEN_USER*>(ownUser.data())->User.Sid);
    if (!sameImage || !sameUser || !notHigher)
        Log(L"pipe server refused: pid %lu, image \"%s\", same image=%d, same user=%d, not higher=%d", serverId, sameImage ? L"" : image, sameImage, sameUser, notHigher);
    return sameImage && sameUser && notHigher;
}

HANDLE ConnectPipe(const std::wstring& name, bool allowLaunch, DWORD timeoutMs)
{
    ULONGLONG deadline = GetTickCount64() + timeoutMs;
    bool launched = false;
    HANDLE started = nullptr; // the Nax-Copy.exe we launched; if it exits without listening, stop waiting
    auto finish = [&](HANDLE result) {
        if (started)
            CloseHandle(started);
        return result;
    };
    for (;;)
    {
        // Identification only: the server may learn who connects, but not act as Explorer's user.
        HANDLE pipe = CreateFileW(name.c_str(), GENERIC_READ | GENERIC_WRITE, 0, nullptr, OPEN_EXISTING,
                                  FILE_FLAG_OVERLAPPED | SECURITY_SQOS_PRESENT | SECURITY_IDENTIFICATION, nullptr);
        if (pipe != INVALID_HANDLE_VALUE)
        {
            if (ServerIsNaxCopy(pipe, AppPath()))
                return finish(pipe);
            CloseHandle(pipe);
            return finish(INVALID_HANDLE_VALUE);
        }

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

enum : DWORD { ModeCopy = 0, ModeMove = 1, ModeDelete = 2, ModeDeleteAsk = 3, ModeEmptyRecycleBin = 4 };
static const DWORD ConfirmsAnswerFlag = 0x100; // this client sends one more byte once it has the answer (0.1.14)

// Message: magic, operation (0 copy, 1 move, 2 delete, 3 delete after asking, 4 empty Recycle Bin), destination, count,
// sources; strings are length-prefixed UTF-16. For a delete the destination is the folder to remove once it is empty, or "".
// Nax-Copy answers one byte (1 = accepted) as soon as it has parsed the request.
bool HandOff(DWORD mode, const std::wstring& destination, const std::vector<std::wstring>& sources, const Timeouts& timeouts = HandlerTimeouts)
{
    HANDLE pipe = ConnectPipe(PipeName(), true, timeouts.connectMs);
    if (pipe == INVALID_HANDLE_VALUE)
        return false;

    // Explorer owns the foreground right now; pass that on so Nax-Copy's window can come to the front.
    ULONG server = 0;
    if (GetNamedPipeServerProcessId(pipe, &server))
        AllowSetForegroundWindow(server);

    std::vector<BYTE> message;
    AppendUInt32(message, mode >= ModeDelete ? HandoffMagicDelete : HandoffMagic);
    AppendUInt32(message, mode | ConfirmsAnswerFlag);
    AppendString(message, destination);
    AppendUInt32(message, static_cast<DWORD>(sources.size()));
    for (const auto& source : sources)
        AppendString(message, source);

    DWORD length = static_cast<DWORD>(message.size());
    BYTE ack = 0;
    ULONGLONG deadline = GetTickCount64() + timeouts.writeMs;
    auto left = [&] { ULONGLONG now = GetTickCount64(); return now >= deadline ? 0ul : static_cast<DWORD>(deadline - now); };
    bool accepted = OverlappedIo(pipe, true, &length, sizeof(length), left())
        && OverlappedIo(pipe, true, message.data(), length, left())
        && OverlappedIo(pipe, false, &ack, 1, timeouts.ackMs)
        && ack == 1;
    // Tell Nax-Copy that the answer arrived. Without this byte it drops the request, so an answer that came after this
    // side gave up (and lets Explorer do the work) never gets the work done twice (review 2026-10-28).
    BYTE confirm = 1;
    accepted = accepted && OverlappedIo(pipe, true, &confirm, 1, 1000);
    CloseHandle(pipe);
    static const wchar_t* names[] = {L"copy", L"move", L"delete", L"delete (ask)", L"empty recycle bin"};
    Log(L"hand-off %s: %s, %zu source(s) -> \"%s\"", accepted ? L"accepted" : L"FAILED", names[mode], sources.size(), destination.c_str());
    return accepted;
}

struct Work
{
    bool move;
    HWND owner;
    std::wstring destination;
    std::vector<std::wstring> sources;
};

// Runs on its own thread so the Explorer window never waits, not even while Nax-Copy.exe starts.
// Hand-off first; if Nax-Copy can't be reached, Explorer's own engine does the job.
DWORD WINAPI RunOperation(void* parameter)
{
    auto work = static_cast<Work*>(parameter);
    if (!HandOff(work->move ? ModeMove : ModeCopy, work->destination, work->sources)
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

// ---- permanent deletes (copy hook) ----

// Folders Explorer deletes itself, per operation (see Operation below). A folder reported below one of them is
// Explorer recursing, i.e. deleting that folder permanently. An operation whose hand-off failed takes nothing over.
// A window handle can outlive one operation (one progress window shows several), so each kept folder also carries its
// file ID: a folder recycled earlier and created again at the same path is a different folder, and something recycled
// inside it must not look like Explorer recursing into a permanent delete (review 2026-10-17).
struct FileIdentity
{
    bool valid = false;
    ULONGLONG volume = 0;
    FILE_ID_128 id = {};

    bool operator==(const FileIdentity& other) const
    {
        return valid && other.valid && volume == other.volume && memcmp(&id, &other.id, sizeof(id)) == 0;
    }
};

FileIdentity IdentityOf(const std::wstring& path)
{
    FileIdentity identity;
    HANDLE handle = CreateFileW(Extended(path).c_str(), FILE_READ_ATTRIBUTES, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
                                nullptr, OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT, nullptr);
    if (handle == INVALID_HANDLE_VALUE)
        return identity;
    FILE_ID_INFO info = {};
    if (GetFileInformationByHandleEx(handle, FileIdInfo, &info, sizeof(info)))
    {
        identity.valid = true;
        identity.volume = info.VolumeSerialNumber;
        identity.id = info.FileId;
    }
    CloseHandle(handle);
    return identity;
}

// One delete operation: Explorer runs each on its own thread, and the window alone is not enough, because a later
// operation from the same Explorer window (a Del inside a folder that stayed after "No") reported the same window and
// was taken for Explorer recursing, which turned a recycle into a permanent delete (review 2026-10-27). The entries
// also expire: an operation that waits longer than this for an answer only loses the take-over (Explorer deletes itself).
// Each kept entry holds a handle on its thread, so Windows can't give that thread ID to a later thread while the entry
// exists (a new operation on a new thread with a reused ID would otherwise match, review 2026-10-28), and an entry
// whose thread has ended is dropped. A later operation that Explorer runs on the very same thread is not told apart;
// ForgetOperation covers it when its first item is a top-level one.
struct Operation
{
    HWND window;
    DWORD thread;

    bool operator==(const Operation& other) const { return window == other.window && thread == other.thread; }
};

Operation CurrentOperation(HWND window)
{
    return {window, GetCurrentThreadId()};
}

static const ULONGLONG KeptLifetimeMs = 15 * 60 * 1000;

struct KeptFolder
{
    Operation operation;
    std::wstring path;
    FileIdentity identity;
    ULONGLONG kept;
    std::shared_ptr<void> thread; // SYNCHRONIZE handle on operation.thread; keeps its ID from being reused

    bool Alive(ULONGLONG now) const
    {
        return now - kept < KeptLifetimeMs && thread && WaitForSingleObject(thread.get(), 0) == WAIT_TIMEOUT;
    }
};

std::shared_ptr<void> CurrentThreadHandle()
{
    HANDLE handle = OpenThread(SYNCHRONIZE, FALSE, GetCurrentThreadId());
    return handle ? std::shared_ptr<void>(handle, CloseHandle) : nullptr;
}
struct FailedOperation
{
    Operation operation;
    ULONGLONG failed;
};
SRWLOCK g_deleteLock = SRWLOCK_INIT;
std::vector<KeptFolder> g_kept;
std::vector<FailedOperation> g_failedOperations;

bool IsInside(const std::wstring& path, const std::wstring& folder)
{
    return path.size() > folder.size() && path[folder.size()] == L'\\'
        && CompareStringOrdinal(path.c_str(), static_cast<int>(folder.size()), folder.c_str(), static_cast<int>(folder.size()), TRUE) == CSTR_EQUAL;
}

// The deepest folder this operation kept above path that is still the same folder (same file ID) as when it was kept.
std::wstring KeptFolderAbove(const Operation& operation, const std::wstring& path)
{
    std::vector<KeptFolder> candidates;
    ULONGLONG now = GetTickCount64();
    AcquireSRWLockShared(&g_deleteLock);
    for (const auto& kept : g_kept)
        if (kept.operation == operation && kept.Alive(now) && IsInside(path, kept.path))
            candidates.push_back(kept);
    ReleaseSRWLockShared(&g_deleteLock);

    std::wstring deepest;
    for (const auto& kept : candidates) // file system calls outside the lock
        if (kept.path.size() > deepest.size() && kept.identity == IdentityOf(kept.path))
            deepest = kept.path;
    return deepest;
}

void Keep(const Operation& operation, const std::wstring& path)
{
    FileIdentity identity = IdentityOf(path);
    std::shared_ptr<void> thread = CurrentThreadHandle();
    if (!thread)
        return; // without the handle the entry could match a later thread; not keeping it only loses a take-over
    ULONGLONG now = GetTickCount64();
    AcquireSRWLockExclusive(&g_deleteLock);
    std::erase_if(g_kept, [&](const KeptFolder& kept) { return !kept.Alive(now); });
    g_kept.push_back({operation, path, identity, now, std::move(thread)});
    if (g_kept.size() > 512)
        g_kept.erase(g_kept.begin());
    ReleaseSRWLockExclusive(&g_deleteLock);
}

// A top-level item (nothing kept above it): whatever this window and thread kept before belongs to an earlier
// operation that reused the thread, or to an earlier item whose recursion is over. At worst a later recursion is left
// to Explorer, never a recycle turned into a permanent delete.
void ForgetOperation(const Operation& operation)
{
    AcquireSRWLockExclusive(&g_deleteLock);
    std::erase_if(g_kept, [&](const KeptFolder& kept) { return kept.operation == operation; });
    ReleaseSRWLockExclusive(&g_deleteLock);
}

bool OperationFailed(const Operation& operation)
{
    bool failed = false;
    ULONGLONG now = GetTickCount64();
    AcquireSRWLockShared(&g_deleteLock);
    for (const auto& entry : g_failedOperations)
        failed = failed || (entry.operation == operation && now - entry.failed < KeptLifetimeMs);
    ReleaseSRWLockShared(&g_deleteLock);
    return failed;
}

void MarkOperationFailed(const Operation& operation)
{
    AcquireSRWLockExclusive(&g_deleteLock);
    g_failedOperations.push_back({operation, GetTickCount64()});
    if (g_failedOperations.size() > 64)
        g_failedOperations.erase(g_failedOperations.begin());
    ReleaseSRWLockExclusive(&g_deleteLock);
}

// explorer.exe only: other programs deleting through the shell expect the folder to be gone when the call returns.
// In a development build, HKCU\Software\NaxCopy\DeleteHookTestProcess names one more process (tests only).
bool DeleteProcessAllowed()
{
    wchar_t process[MAX_PATH] = L"";
    GetModuleFileNameW(nullptr, process, MAX_PATH);
    const wchar_t* name = PathFindFileNameW(process);
    if (_wcsicmp(name, L"explorer.exe") == 0)
        return true;
#ifdef NAXCOPY_DEV
    std::wstring test = ReadRegistryString(HKEY_CURRENT_USER, L"DeleteHookTestProcess");
    return !test.empty() && _wcsicmp(name, test.c_str()) == 0;
#else
    return false;
#endif
}

bool IsVolumeRoot(const std::wstring& path)
{
    std::wstring withSlash = path.back() == L'\\' ? path : path + L"\\";
    return _wcsicmp(VolumeOf(path).c_str(), withSlash.c_str()) == 0;
}

UINT DecideDelete(HWND window, UINT flags, const wchar_t* source, DWORD attributes)
{
    if (!source || !*source || !window || !DeleteProcessAllowed())
        return IDYES;
    std::wstring path = source;
    Operation operation = CurrentOperation(window);
    std::wstring above = KeptFolderAbove(operation, path);
    if (above.empty())
        ForgetOperation(operation);
    // Anything that may go to the Recycle Bin (FOF_ALLOWUNDO) stays with Explorer, even below a folder kept in this
    // operation. Explorer recursing into a folder too big for the bin sends its subfolders with the same flag as a
    // folder and its own subfolder selected together and recycled, and no signal tells the two apart (neither the
    // flags nor the time, review 2026-10-28). Such a folder is then deleted by Explorer itself, slower but never wrong.
    bool recycling = (flags & FOF_ALLOWUNDO) != 0;
    bool folder = (attributes & FILE_ATTRIBUTE_DIRECTORY) && !(attributes & FILE_ATTRIBUTE_REPARSE_POINT);
    // Recycle Bin deletes (emptying or deleting inside the bin) stay with Explorer so files and folders do not split
    // across two engines; "Empty Recycle Bin with Nax-Copy" empties the whole bin in one Nax-Copy job.
    bool inRecycleBin = StrStrIW(path.c_str(), L"\\$Recycle.Bin\\") != nullptr;
    if (recycling || !folder || !IntegrationEnabled() || !RegistrySwitch(L"DeleteIntegration") || AppPath().empty()
        || OperationFailed(operation) || !IsLocalExistingPath(path) || IsVolumeRoot(path) || inRecycleBin)
    {
        Keep(operation, path);
        Log(L"delete left to Explorer: \"%s\" flags=0x%X recycling=%d window=%p above=\"%s\"", path.c_str(), flags, recycling, window, above.c_str());
        return IDYES;
    }
    Log(L"delete taken over: \"%s\" flags=0x%X window=%p above=\"%s\"", path.c_str(), flags, window, above.c_str());
    if (HandOff(ModeDelete, above, {path}, HookTimeouts))
        return IDNO; // Explorer skips the folder; Nax-Copy deletes it
    MarkOperationFailed(operation);
    Keep(operation, path);
    return IDYES;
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

        // SHGetNameFromIDList, not SHGetPathFromIDList: the latter stops at MAX_PATH (review 2026-10-17).
        PWSTR destination = nullptr;
        if (FAILED(SHGetNameFromIDList(folder, SIGDN_FILESYSPATH, &destination)))
        {
            Log(L"Initialize: destination is not a file system folder");
            return S_OK;
        }
        // Targets that need administrator rights are taken over too: Nax-Copy asks for elevation itself (UAC).
        m_destination = destination;
        CoTaskMemFree(destination);
        if (!IsLocalExistingPath(m_destination))
        {
            Log(L"Initialize: destination is not a local folder");
            return S_OK;
        }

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

    IFACEMETHODIMP QueryContextMenu(HMENU menu, UINT index, UINT firstCommand, UINT lastCommand, UINT flags) override
    {
        if (!m_eligible || lastCommand < firstCommand + 1)
            return MAKE_HRESULT(SEVERITY_SUCCESS, FACILITY_NULL, 0);

        UINT defaultCommand = GetMenuDefaultItem(menu, FALSE, 0);
        bool copyOrMoveDefault = defaultCommand == CommandCopy || defaultCommand == CommandMove;
        if (!copyOrMoveDefault && (flags & CMF_DEFAULTONLY) != 0)
        {
            Log(L"QueryContextMenu: default %u is neither copy nor move", defaultCommand);
            return MAKE_HRESULT(SEVERITY_SUCCESS, FACILITY_NULL, 0); // e.g. Alt+drag = create shortcut
        }

        // A move within one volume is an instant rename; Explorer does that best (and keeps Ctrl+Z).
        bool takeDefault = copyOrMoveDefault;
        if (defaultCommand == CommandMove)
        {
            std::wstring destinationVolume = VolumeOf(m_destination);
            bool allKnown = !destinationVolume.empty();
            bool crossesVolumes = false;
            for (const auto& source : m_sources)
            {
                auto sourceVolume = VolumeOf(source);
                allKnown = allKnown && !sourceVolume.empty();
                crossesVolumes = crossesVolumes || _wcsicmp(sourceVolume.c_str(), destinationVolume.c_str()) != 0;
            }
            takeDefault = allKnown && crossesVolumes;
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

class DeleteHook final : public ICopyHookW
{
    LONG m_refs = 1;

public:
    DeleteHook() { InterlockedIncrement(&g_objects); }
    ~DeleteHook() { InterlockedDecrement(&g_objects); }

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

    STDMETHODIMP_(UINT) CopyCallback(HWND window, UINT func, UINT flags, PCWSTR source, DWORD sourceAttributes, PCWSTR, DWORD) override
    {
        return func == FO_DELETE ? DecideDelete(window, flags, source, sourceAttributes) : IDYES;
    }
};

// "Delete with Nax-Copy": the whole selection goes to Nax-Copy, which asks first. If Nax-Copy can't be reached
// nothing is deleted (the user chose Nax-Copy; deleting through Explorer instead would be a different operation).
struct DeleteWork
{
    std::vector<std::wstring> paths;
};

DWORD WINAPI RunDeleteCommand(void* parameter)
{
    auto work = static_cast<DeleteWork*>(parameter);
    if (!HandOff(ModeDeleteAsk, L"", work->paths))
    {
        MessageBoxW(nullptr,
                    GermanUi() ? L"Nax-Copy konnte nicht erreicht werden. Es wurde nichts gelöscht."
                               : L"Nax-Copy could not be reached. Nothing was deleted.",
                    L"Nax-Copy", MB_OK | MB_ICONWARNING | MB_SETFOREGROUND);
    }
    delete work;
    InterlockedDecrement(&g_objects);
    FreeLibraryAndExitThread(g_module, 0);
}

DWORD WINAPI RunDeleteUnsupported(void*)
{
    MessageBoxW(nullptr,
                GermanUi() ? L"„Mit Nax-Copy löschen“ unterstützt nur Dateien und Ordner auf lokalen Laufwerken. Es wurde nichts gelöscht."
                           : L"\"Delete with Nax-Copy\" only supports files and folders on local drives. Nothing was deleted.",
                L"Nax-Copy", MB_OK | MB_ICONINFORMATION | MB_SETFOREGROUND);
    InterlockedDecrement(&g_objects);
    FreeLibraryAndExitThread(g_module, 0);
}

class DeleteCommand final : public IExecuteCommand, public IObjectWithSelection
{
    LONG m_refs = 1;
    IShellItemArray* m_selection = nullptr;

public:
    DeleteCommand() { InterlockedIncrement(&g_objects); }
    ~DeleteCommand()
    {
        if (m_selection)
            m_selection->Release();
        InterlockedDecrement(&g_objects);
    }

    IFACEMETHODIMP QueryInterface(REFIID riid, void** ppv) override
    {
        static const QITAB table[] = {
            QITABENT(DeleteCommand, IExecuteCommand),
            QITABENT(DeleteCommand, IObjectWithSelection),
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

    IFACEMETHODIMP SetKeyState(DWORD) override { return S_OK; }
    IFACEMETHODIMP SetParameters(LPCWSTR) override { return S_OK; }
    IFACEMETHODIMP SetPosition(POINT) override { return S_OK; }
    IFACEMETHODIMP SetShowWindow(int) override { return S_OK; }
    IFACEMETHODIMP SetNoShowUI(BOOL) override { return S_OK; }
    IFACEMETHODIMP SetDirectory(LPCWSTR) override { return S_OK; }

    IFACEMETHODIMP Execute() override
    {
        if (!m_selection)
            return S_OK;
        auto work = new (std::nothrow) DeleteWork();
        if (!work)
            return E_OUTOFMEMORY;
        DWORD count = 0;
        m_selection->GetCount(&count);
        for (DWORD i = 0; i < count; i++)
        {
            IShellItem* item = nullptr;
            if (FAILED(m_selection->GetItemAt(i, &item)))
                continue;
            PWSTR path = nullptr;
            if (SUCCEEDED(item->GetDisplayName(SIGDN_FILESYSPATH, &path)))
            {
                std::wstring text = path;
                CoTaskMemFree(path);
                if (IsLocalExistingPath(text) && !IsVolumeRoot(text))
                    work->paths.push_back(std::move(text));
            }
            item->Release();
        }
        Log(L"delete command: %lu selected, %zu handed over", count, work->paths.size());
        if (work->paths.empty())
        {
            delete work;
            if (count > 0)
            {
                HMODULE self = nullptr;
                GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS, reinterpret_cast<LPCWSTR>(&RunDeleteUnsupported), &self);
                InterlockedIncrement(&g_objects);
                HANDLE thread = CreateThread(nullptr, 0, RunDeleteUnsupported, nullptr, 0, nullptr);
                if (thread)
                {
                    CloseHandle(thread);
                }
                else
                {
                    InterlockedDecrement(&g_objects);
                    if (self)
                        FreeLibrary(self);
                }
            }
            return S_OK;
        }
        // Explorer waits for Execute; the hand-off (and starting Nax-Copy.exe) runs on its own thread.
        HMODULE self = nullptr;
        GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS, reinterpret_cast<LPCWSTR>(&RunDeleteCommand), &self);
        InterlockedIncrement(&g_objects);
        HANDLE thread = CreateThread(nullptr, 0, RunDeleteCommand, work, 0, nullptr);
        if (thread)
        {
            CloseHandle(thread);
            return S_OK;
        }
        InterlockedDecrement(&g_objects);
        FreeLibrary(self);
        delete work;
        return HRESULT_FROM_WIN32(GetLastError());
    }

    IFACEMETHODIMP SetSelection(IShellItemArray* selection) override
    {
        if (m_selection)
            m_selection->Release();
        m_selection = selection;
        if (m_selection)
            m_selection->AddRef();
        return S_OK;
    }
    IFACEMETHODIMP GetSelection(REFIID riid, void** ppv) override
    {
        *ppv = nullptr;
        return m_selection ? m_selection->QueryInterface(riid, ppv) : E_FAIL;
    }
};

// "Empty Recycle Bin with Nax-Copy": deletes both files and folders across all local Recycle Bins after confirming.
DWORD WINAPI RunEmptyRecycleBinCommand(void*)
{
    if (!HandOff(ModeEmptyRecycleBin, L"", {}))
    {
        MessageBoxW(nullptr,
                    GermanUi() ? L"Nax-Copy konnte nicht erreicht werden. Es wurde nichts gelöscht."
                               : L"Nax-Copy could not be reached. Nothing was deleted.",
                    L"Nax-Copy", MB_OK | MB_ICONWARNING | MB_SETFOREGROUND);
    }
    InterlockedDecrement(&g_objects);
    FreeLibraryAndExitThread(g_module, 0);
}

class EmptyRecycleBinCommand final : public IExecuteCommand
{
    LONG m_refs = 1;

public:
    EmptyRecycleBinCommand() { InterlockedIncrement(&g_objects); }
    ~EmptyRecycleBinCommand() { InterlockedDecrement(&g_objects); }

    IFACEMETHODIMP QueryInterface(REFIID riid, void** ppv) override
    {
        static const QITAB table[] = {
            QITABENT(EmptyRecycleBinCommand, IExecuteCommand),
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

    IFACEMETHODIMP SetKeyState(DWORD) override { return S_OK; }
    IFACEMETHODIMP SetParameters(LPCWSTR) override { return S_OK; }
    IFACEMETHODIMP SetPosition(POINT) override { return S_OK; }
    IFACEMETHODIMP SetShowWindow(int) override { return S_OK; }
    IFACEMETHODIMP SetNoShowUI(BOOL) override { return S_OK; }
    IFACEMETHODIMP SetDirectory(LPCWSTR) override { return S_OK; }

    IFACEMETHODIMP Execute() override
    {
        HMODULE self = nullptr;
        GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS, reinterpret_cast<LPCWSTR>(&RunEmptyRecycleBinCommand), &self);
        InterlockedIncrement(&g_objects);
        HANDLE thread = CreateThread(nullptr, 0, RunEmptyRecycleBinCommand, nullptr, 0, nullptr);
        if (thread)
        {
            CloseHandle(thread);
            return S_OK;
        }
        InterlockedDecrement(&g_objects);
        if (self)
            FreeLibrary(self);
        return HRESULT_FROM_WIN32(GetLastError());
    }
};

enum class FactoryKind { Handler, DeleteHook, DeleteCommand, EmptyRecycleBin };

class Factory final : public IClassFactory
{
    FactoryKind m_kind;

public:
    constexpr explicit Factory(FactoryKind kind) : m_kind(kind) {}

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
        if (m_kind == FactoryKind::DeleteHook)
        {
            auto hook = new (std::nothrow) DeleteHook();
            if (!hook)
                return E_OUTOFMEMORY;
            HRESULT hr = hook->QueryInterface(riid, ppv);
            hook->Release();
            return hr;
        }
        if (m_kind == FactoryKind::DeleteCommand)
        {
            auto command = new (std::nothrow) DeleteCommand();
            if (!command)
                return E_OUTOFMEMORY;
            HRESULT hr = command->QueryInterface(riid, ppv);
            command->Release();
            return hr;
        }
        if (m_kind == FactoryKind::EmptyRecycleBin)
        {
            auto command = new (std::nothrow) EmptyRecycleBinCommand();
            if (!command)
                return E_OUTOFMEMORY;
            HRESULT hr = command->QueryInterface(riid, ppv);
            command->Release();
            return hr;
        }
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

static Factory g_handlerFactory(FactoryKind::Handler);
static Factory g_deleteHookFactory(FactoryKind::DeleteHook);
static Factory g_deleteCommandFactory(FactoryKind::DeleteCommand);
static Factory g_emptyRecycleBinFactory(FactoryKind::EmptyRecycleBin);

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
    if (IsEqualCLSID(clsid, CLSID_NaxCopyHandler))
        return g_handlerFactory.QueryInterface(riid, ppv);
    if (IsEqualCLSID(clsid, CLSID_NaxCopyDeleteHook))
        return g_deleteHookFactory.QueryInterface(riid, ppv);
    if (IsEqualCLSID(clsid, CLSID_NaxCopyDeleteCommand))
        return g_deleteCommandFactory.QueryInterface(riid, ppv);
    if (IsEqualCLSID(clsid, CLSID_NaxCopyEmptyRecycleBin))
        return g_emptyRecycleBinFactory.QueryInterface(riid, ppv);
    return CLASS_E_CLASSNOTAVAILABLE;
}

STDAPI DllCanUnloadNow()
{
    return g_objects == 0 && g_locks == 0 ? S_OK : S_FALSE;
}
