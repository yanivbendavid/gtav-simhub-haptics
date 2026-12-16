/*
  GTA V Haptics - XInput proxy for GTA V Enhanced (GTA5_Enhanced.exe).

  GTA5_Enhanced.exe imports XINPUT1_4.dll and sends controller rumble through
  XInputSetState. This DLL sits in the game folder as XInput1_4.dll, passes every call on
  to the real Windows DLL, and publishes the rumble in shared memory "Local\GTAVHaptics"
  for the SimHub plugin. No ScriptHookV and no dependence on the game version.
  Story mode only: GTA Online's BattlEye doesn't allow extra DLLs in the game.

  GTAVHaptics.ini (next to this DLL, optional):
    FakeController=1       no pad connected: report an idle one, so the game still sends rumble
    ForwardToController=1  a real pad still rumbles
    TestKey=119            virtual-key code of the in-game test key (119 = F8, 0 = off)
*/
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <stdio.h>
#include <stdarg.h>

#define ERROR_DEVICE_NOT_CONNECTED_ 1167

typedef struct { WORD wLeftMotorSpeed; WORD wRightMotorSpeed; } VIB;
typedef struct { WORD wButtons; BYTE bLeftTrigger; BYTE bRightTrigger; SHORT sThumbLX, sThumbLY, sThumbRX, sThumbRY; } PAD;
typedef struct { BYTE Type; BYTE SubType; WORD Flags; PAD Gamepad; VIB Vibration; } CAPS;

#define RING 256
#pragma pack(push, 4)
typedef struct {
    DWORD seq;          /* index + 1, written last */
    DWORD tickMs;
    WORD  left, right;
    DWORD flags;        /* 1 = test (F8) */
} ENTRY;

typedef struct {
    DWORD magic;        /* 'GVH1' */
    DWORD version;
    DWORD pid;
    volatile LONG heartbeat;
    volatile LONG setStateCalls;
    volatile LONG capsCalls;
    volatile LONG fakeController;
    volatile LONG left, right;
    volatile LONG testSeq;
    volatile LONG writeIndex;
    DWORD reserved[5];
    ENTRY ring[RING];
    WCHAR dllName[32];
} SHARED;
#pragma pack(pop)

static HMODULE g_self, g_real;
static SHARED *g_sh;
static INIT_ONCE g_once = INIT_ONCE_STATIC_INIT;
static int g_fake = 1, g_forward = 1, g_testKey = VK_F8;
static WCHAR g_dir[MAX_PATH], g_name[64];
static volatile LONG g_loggedSet, g_loggedFake;

static void Log(const char *fmt, ...)
{
    WCHAR path[MAX_PATH];
    char buf[512];
    SYSTEMTIME t;
    va_list ap;
    FILE *f;
    _snwprintf_s(path, MAX_PATH, _TRUNCATE, L"%sGTAVHaptics.log", g_dir);
    if (_wfopen_s(&f, path, L"a") != 0 || !f) return;
    GetLocalTime(&t);
    va_start(ap, fmt);
    _vsnprintf_s(buf, sizeof buf, _TRUNCATE, fmt, ap);
    va_end(ap);
    fprintf(f, "%02d:%02d:%02d [%ls] %s\n", t.wHour, t.wMinute, t.wSecond, g_name, buf);
    fclose(f);
}

static void Publish(WORD l, WORD r, DWORD flags)
{
    LONG idx;
    ENTRY *e;
    if (!g_sh) return;
    if (!flags)
    {
        if ((WORD)g_sh->left == l && (WORD)g_sh->right == r) return;
        InterlockedExchange(&g_sh->left, l);
        InterlockedExchange(&g_sh->right, r);
    }
    idx = InterlockedIncrement(&g_sh->writeIndex) - 1;
    e = &g_sh->ring[idx % RING];
    e->seq = 0;
    MemoryBarrier();
    e->tickMs = GetTickCount();
    e->left = l; e->right = r; e->flags = flags;
    MemoryBarrier();
    e->seq = (DWORD)idx + 1;
}

static DWORD WINAPI KeyThread(LPVOID p)
{
    int down = 0;
    DWORD pid = GetCurrentProcessId();
    (void)p;
    for (;;)
    {
        Sleep(20);
        InterlockedIncrement(&g_sh->heartbeat);
        if (g_testKey <= 0) continue;
        {
            int now = (GetAsyncKeyState(g_testKey) & 0x8000) != 0;
            if (now && !down)
            {
                DWORD fgPid = 0;
                GetWindowThreadProcessId(GetForegroundWindow(), &fgPid);
                if (fgPid == pid)
                {
                    InterlockedIncrement(&g_sh->testSeq);
                    Publish(0, 0, 1);
                    Log("test key pressed");
                }
            }
            down = now;
        }
    }
}

static BOOL CALLBACK Init(PINIT_ONCE o, PVOID p, PVOID *c)
{
    WCHAR path[MAX_PATH], ini[MAX_PATH], sys[MAX_PATH], *slash;
    HANDLE map;
    int created;
    (void)o; (void)p; (void)c;

    GetModuleFileNameW(g_self, path, MAX_PATH);
    slash = wcsrchr(path, L'\\');
    wcsncpy_s(g_name, 64, slash ? slash + 1 : path, _TRUNCATE);
    if (slash) { slash[1] = 0; wcscpy_s(g_dir, MAX_PATH, path); }

    _snwprintf_s(ini, MAX_PATH, _TRUNCATE, L"%sGTAVHaptics.ini", g_dir);
    g_fake = GetPrivateProfileIntW(L"Haptics", L"FakeController", 1, ini);
    g_forward = GetPrivateProfileIntW(L"Haptics", L"ForwardToController", 1, ini);
    g_testKey = GetPrivateProfileIntW(L"Haptics", L"TestKey", VK_F8, ini);

    GetSystemDirectoryW(sys, MAX_PATH);
    _snwprintf_s(path, MAX_PATH, _TRUNCATE, L"%s\\%s", sys, g_name);
    g_real = LoadLibraryW(path);
    if (!g_real) { _snwprintf_s(path, MAX_PATH, _TRUNCATE, L"%s\\XInput1_4.dll", sys); g_real = LoadLibraryW(path); }

    map = CreateFileMappingW(INVALID_HANDLE_VALUE, NULL, PAGE_READWRITE, 0, sizeof(SHARED), L"Local\\GTAVHaptics");
    created = map && GetLastError() != ERROR_ALREADY_EXISTS;
    if (map) g_sh = (SHARED *)MapViewOfFile(map, FILE_MAP_ALL_ACCESS, 0, 0, sizeof(SHARED));
    if (g_sh && (created || g_sh->magic != 0x31485647 || g_sh->pid != GetCurrentProcessId()))
    {
        ZeroMemory(g_sh, sizeof(SHARED));
        g_sh->version = 1;
        g_sh->pid = GetCurrentProcessId();
        wcsncpy_s(g_sh->dllName, 32, g_name, _TRUNCATE);
        MemoryBarrier();
        g_sh->magic = 0x31485647;
        CreateThread(NULL, 0, KeyThread, NULL, 0, NULL);
    }
    Log("loaded; real dll %ls; shared memory %s; FakeController=%d ForwardToController=%d TestKey=%d",
        g_real ? path : L"(NOT FOUND)", g_sh ? (created ? "created" : "joined") : "FAILED", g_fake, g_forward, g_testKey);
    return TRUE;
}

static void Ready(void) { InitOnceExecuteOnce(&g_once, Init, NULL, NULL); }

static FARPROC Real(LPCSTR name)
{
    Ready();
    return g_real ? GetProcAddress(g_real, name) : NULL;
}

/* ------------------------------------------------------------------ pad detection + rumble */

typedef struct { DWORD dwPacketNumber; PAD Gamepad; } STATE;

/* Shared by XInputGetState and XInputGetStateEx. With no real pad on slot 1 and
   FakeController on, report an idle pad: the packet number never changes, so the game
   never sees input from it (keyboard/mouse prompts stay) but knows a pad is there. */
static DWORD FakeState(DWORD r, DWORD user, STATE *st)
{
    if (r != ERROR_SUCCESS && user == 0 && g_fake && st)
    {
        ZeroMemory(st, sizeof *st);
        st->dwPacketNumber = 1;
        if (g_sh) InterlockedExchange(&g_sh->fakeController, 1);
        if (!InterlockedExchange(&g_loggedFake, 1)) Log("no pad on slot 1: reporting an idle virtual one so the game sends rumble");
        return ERROR_SUCCESS;
    }
    if (r == ERROR_SUCCESS && user == 0 && g_sh) InterlockedExchange(&g_sh->fakeController, 0);
    return r;
}

DWORD WINAPI XInputGetState(DWORD user, STATE *st)
{
    typedef DWORD (WINAPI *F)(DWORD, STATE *);
    static F f;
    if (!f) f = (F)Real("XInputGetState");
    return FakeState(f ? f(user, st) : ERROR_DEVICE_NOT_CONNECTED_, user, st);
}

DWORD WINAPI XInputGetStateEx(DWORD user, STATE *st)
{
    typedef DWORD (WINAPI *F)(DWORD, STATE *);
    static F f;
    if (!f) f = (F)Real((LPCSTR)(ULONG_PTR)100);
    return FakeState(f ? f(user, st) : ERROR_DEVICE_NOT_CONNECTED_, user, st);
}

DWORD WINAPI XInputGetCapabilities(DWORD user, DWORD flags, CAPS *caps)
{
    typedef DWORD (WINAPI *F)(DWORD, DWORD, CAPS *);
    static F f;
    DWORD r;
    if (!f) f = (F)Real("XInputGetCapabilities");
    r = f ? f(user, flags, caps) : ERROR_DEVICE_NOT_CONNECTED_;
    if (g_sh) InterlockedIncrement(&g_sh->capsCalls);
    if (r != ERROR_SUCCESS && user == 0 && g_fake && caps)
    {
        ZeroMemory(caps, sizeof *caps);
        caps->Type = 1;          /* XINPUT_DEVTYPE_GAMEPAD */
        caps->SubType = 1;       /* XINPUT_DEVSUBTYPE_GAMEPAD */
        caps->Vibration.wLeftMotorSpeed = caps->Vibration.wRightMotorSpeed = 0xFFFF;
        if (g_sh) InterlockedExchange(&g_sh->fakeController, 1);
        if (!InterlockedExchange(&g_loggedFake, 1)) Log("no pad on slot 1: reporting a virtual one so the game sends rumble");
        return ERROR_SUCCESS;
    }
    if (r == ERROR_SUCCESS && user == 0 && g_sh) InterlockedExchange(&g_sh->fakeController, 0);
    return r;
}

DWORD WINAPI XInputSetState(DWORD user, VIB *v)
{
    typedef DWORD (WINAPI *F)(DWORD, VIB *);
    static F f;
    DWORD r = ERROR_SUCCESS;
    if (!f) f = (F)Real("XInputSetState");
    if (v && user == 0)
    {
        if (g_sh) InterlockedIncrement(&g_sh->setStateCalls);
        if (!InterlockedExchange(&g_loggedSet, 1)) Log("game sends rumble (first XInputSetState %u/%u)", v->wLeftMotorSpeed, v->wRightMotorSpeed);
        Publish(v->wLeftMotorSpeed, v->wRightMotorSpeed, 0);
        if (!g_forward) return ERROR_SUCCESS;
    }
    if (f) r = f(user, v);
    else r = ERROR_DEVICE_NOT_CONNECTED_;
    if (r != ERROR_SUCCESS && user == 0 && g_fake && g_sh && g_sh->fakeController) r = ERROR_SUCCESS;
    return r;
}

/* ------------------------------------------------------------------ pass-through */

#define PASS(ret, name, args, call, fail) \
    ret WINAPI name args { typedef ret (WINAPI *F) args; static F f; if (!f) f = (F)Real(#name); return f ? f call : fail; }
#define PASSORD(ret, name, ord, args, call, fail) \
    ret WINAPI name args { typedef ret (WINAPI *F) args; static F f; if (!f) f = (F)Real((LPCSTR)(ULONG_PTR)ord); return f ? f call : fail; }

PASS(DWORD, XInputGetBatteryInformation, (DWORD u, BYTE t, void *b), (u, t, b), ERROR_DEVICE_NOT_CONNECTED_)
PASS(DWORD, XInputGetKeystroke, (DWORD u, DWORD r, void *k), (u, r, k), ERROR_DEVICE_NOT_CONNECTED_)
PASS(DWORD, XInputGetAudioDeviceIds, (DWORD u, LPWSTR a, UINT *b, LPWSTR c, UINT *d), (u, a, b, c, d), ERROR_DEVICE_NOT_CONNECTED_)
PASS(DWORD, XInputGetDSoundAudioDeviceGuids, (DWORD u, GUID *a, GUID *b), (u, a, b), ERROR_DEVICE_NOT_CONNECTED_)
PASSORD(DWORD, XInputWaitForGuideButton, 101, (DWORD u, DWORD fl, void *l), (u, fl, l), ERROR_DEVICE_NOT_CONNECTED_)
PASSORD(DWORD, XInputCancelGuideButtonWait, 102, (DWORD u), (u), ERROR_DEVICE_NOT_CONNECTED_)
PASSORD(DWORD, XInputPowerOffController, 103, (DWORD u), (u), ERROR_DEVICE_NOT_CONNECTED_)
PASSORD(DWORD, XInputGetBaseBusInformation, 104, (DWORD u, void *b), (u, b), ERROR_DEVICE_NOT_CONNECTED_)
PASSORD(DWORD, XInputGetCapabilitiesEx, 108, (DWORD a, DWORD u, DWORD fl, void *c), (a, u, fl, c), ERROR_DEVICE_NOT_CONNECTED_)

void WINAPI XInputEnable(BOOL on)
{
    typedef void (WINAPI *F)(BOOL);
    static F f;
    if (!f) f = (F)Real("XInputEnable");
    if (f) f(on);
}

BOOL WINAPI DllMain(HINSTANCE h, DWORD reason, LPVOID r)
{
    (void)r;
    if (reason == DLL_PROCESS_ATTACH) { g_self = h; DisableThreadLibraryCalls(h); }
    return TRUE;
}
