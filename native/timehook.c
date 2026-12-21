/* Copyright (c) Thanh Duy-Steve Author (@thanhduykx) - original contributions. https://github.com/thanhduykx */
// FreezeTag time hook — patches IAT of every loaded module so the process
// sees a frozen point in time instead of the real clock.
//
// Target date is passed by the launcher via env var FREEZETAG_FREEZE_FT
// (a FILETIME expressed in decimal 100ns ticks).
//
// Build (x64): cl /LD /O2 timehook.c /Fe:timehook.dll

#include <windows.h>

static ULONGLONG g_ft = 0;

// ---------------- hooked implementations ----------------

__declspec(dllexport) void WINAPI FT_GetLocalTime(LPSYSTEMTIME st)
{
    FILETIME ft, lt;
    ft.dwLowDateTime  = (DWORD)g_ft;
    ft.dwHighDateTime = (DWORD)(g_ft >> 32);
    if (FileTimeToLocalFileTime(&ft, &lt))
        FileTimeToSystemTime(&lt, st);
}

__declspec(dllexport) void WINAPI FT_GetSystemTime(LPSYSTEMTIME st)
{
    FILETIME ft;
    ft.dwLowDateTime  = (DWORD)g_ft;
    ft.dwHighDateTime = (DWORD)(g_ft >> 32);
    FileTimeToSystemTime(&ft, st);
}

__declspec(dllexport) void WINAPI FT_GetSystemTimeAsFileTime(LPFILETIME out)
{
    out->dwLowDateTime  = (DWORD)g_ft;
    out->dwHighDateTime = (DWORD)(g_ft >> 32);
}

static void* TargetFor(const char* name)
{
    if (!lstrcmpiA(name, "GetLocalTime"))                    return (void*)&FT_GetLocalTime;
    if (!lstrcmpiA(name, "GetSystemTime"))                   return (void*)&FT_GetSystemTime;
    if (!lstrcmpiA(name, "GetSystemTimeAsFileTime"))         return (void*)&FT_GetSystemTimeAsFileTime;
    if (!lstrcmpiA(name, "GetSystemTimePreciseAsFileTime"))  return (void*)&FT_GetSystemTimeAsFileTime;
    return NULL;
}

// ---------------- IAT patching ----------------

static void PatchIAT(HMODULE mod)
{
    IMAGE_DOS_HEADER* dos = (IMAGE_DOS_HEADER*)mod;
    if (dos->e_magic != IMAGE_DOS_SIGNATURE) return;
    IMAGE_NT_HEADERS* nt = (IMAGE_NT_HEADERS*)((BYTE*)mod + dos->e_lfanew);
    if (nt->Signature != IMAGE_NT_SIGNATURE) return;

    DWORD rva = nt->OptionalHeader.DataDirectory[IMAGE_DIRECTORY_ENTRY_IMPORT].VirtualAddress;
    if (!rva) return;

    IMAGE_IMPORT_DESCRIPTOR* imp = (IMAGE_IMPORT_DESCRIPTOR*)((BYTE*)mod + rva);
    for (; imp->Name; imp++)
    {
        if (!imp->OriginalFirstThunk) continue;
        IMAGE_THUNK_DATA* orig = (IMAGE_THUNK_DATA*)((BYTE*)mod + imp->OriginalFirstThunk);
        IMAGE_THUNK_DATA* iat  = (IMAGE_THUNK_DATA*)((BYTE*)mod + imp->FirstThunk);

        for (int i = 0; orig[i].u1.AddressOfData; i++)
        {
            if (IMAGE_SNAP_BY_ORDINAL(orig[i].u1.Ordinal)) continue;
            IMAGE_IMPORT_BY_NAME* in =
                (IMAGE_IMPORT_BY_NAME*)((BYTE*)mod + (DWORD_PTR)orig[i].u1.AddressOfData);
            void* target = TargetFor((const char*)in->Name);
            if (!target) continue;

            DWORD oldProt;
            if (VirtualProtect(&iat[i].u1.Function, sizeof(void*), PAGE_READWRITE, &oldProt))
            {
                iat[i].u1.Function = (ULONG_PTR)target;
                VirtualProtect(&iat[i].u1.Function, sizeof(void*), oldProt, &oldProt);
            }
        }
    }
}

typedef struct _MY_LDR_ENTRY {
    LIST_ENTRY InLoadOrderLinks;
    LIST_ENTRY InMemoryOrderLinks;
    LIST_ENTRY InInitializationOrderLinks;
    PVOID DllBase;
    PVOID EntryPoint;
    ULONG SizeOfImage;
} MY_LDR_ENTRY;

static void PatchAll(void)
{
    // Walk PEB->Ldr->InLoadOrderModuleList (x64 only; FreezeTag targets x64 apps)
    BYTE* peb = (BYTE*)__readgsqword(0x60);
    BYTE* ldr = *(BYTE**)(peb + 0x18);
    LIST_ENTRY* head = (LIST_ENTRY*)(ldr + 0x10);
    for (LIST_ENTRY* e = head->Flink; e && e != head; e = e->Flink)
    {
        MY_LDR_ENTRY* entry = CONTAINING_RECORD(e, MY_LDR_ENTRY, InLoadOrderLinks);
        if (entry->DllBase)
            PatchIAT((HMODULE)entry->DllBase);
    }
}

static DWORD WINAPI PatchThread(LPVOID p)
{
    (void)p;
    // Keep patching for a few seconds so DLLs loaded after startup get covered too.
    for (int i = 0; i < 25; i++)
    {
        PatchAll();
        Sleep(200);
    }
    return 0;
}

static void ParseEnv(void)
{
    char buf[32];
    DWORD n = GetEnvironmentVariableA("FREEZETAG_FREEZE_FT", buf, sizeof(buf));
    if (n > 0 && n < sizeof(buf))
        g_ft = _strtoui64(buf, NULL, 10);
}

BOOL APIENTRY DllMain(HMODULE hModule, DWORD reason, LPVOID lpReserved)
{
    (void)lpReserved;
    if (reason == DLL_PROCESS_ATTACH)
    {
        ParseEnv();
        if (g_ft)
        {
            DisableThreadLibraryCalls(hModule);
            CreateThread(NULL, 0, PatchThread, NULL, 0, NULL);
        }
    }
    return TRUE;
}
