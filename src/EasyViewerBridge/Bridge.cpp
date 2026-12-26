// EasyViewerBridge — 通过 AMD Ryzen Master Monitoring SDK 读取 CPU 温度
//
// 为什么必须用 C++：ICPUEx::GetPMTableData(PMTable&) 的 PMTable 含 std::vector 成员，
// 且接口是纯虚 C++ 类，C# 无法安全构造/编组。GPU 那边不需要桥接（ADLX 可从 C# 直调）。
//
// 编译见同目录 build-bridge.ps1。

#include <windows.h>
#include <cstdio>

#include "IPlatform.h"
#include "IDeviceManager.h"
#include "ICPUEx.h"
#include "IDevice.h"

namespace {

IPlatform* g_platform = nullptr;
ICPUEx* g_cpu = nullptr;
char g_lastError[512] = { 0 };

void SetError(const char* text)
{
    if (!text) { g_lastError[0] = 0; return; }
    strncpy_s(g_lastError, sizeof(g_lastError), text, _TRUNCATE);
}

} // namespace

extern "C" {

/// 0=成功；1=已初始化；3=SDK 初始化失败
__declspec(dllexport) int __stdcall EV_Init(void)
{
    if (g_cpu) return 0;

    SetError(nullptr);

    IPlatform& platform = GetPlatform();
    if (!platform.Init(nullptr, true))
    {
        SetError("IPlatform::Init 失败");
        return 3;
    }

    IDeviceManager& manager = platform.GetIDeviceManager();
    g_cpu = static_cast<ICPUEx*>(manager.GetDevice(dtCPU, 0));
    if (!g_cpu)
    {
        SetError("GetDevice(dtCPU, 0) 返回空");
        platform.UnInit();
        return 3;
    }

    g_platform = &platform;
    return 0;
}

/// 0=成功；1=值无效；2=未初始化；3=SDK 报错
__declspec(dllexport) int __stdcall EV_GetCpuTemp(double* outCelsius)
{
    if (!outCelsius) return 1;
    if (!g_cpu) { SetError("未初始化"); return 2; }

    PMTable table;
    const int rc = g_cpu->GetPMTableData(table);
    if (rc != 0)
    {
        SetError("GetPMTableData 失败");
        return 3;
    }

    const double temperature = table.dTemperature;
    if (temperature <= 0.0 || temperature > 125.0) return 1;

    *outCelsius = temperature;
    return 0;
}

/// 0=成功；其它=未初始化
__declspec(dllexport) int __stdcall EV_GetCpuName(char* buffer, int capacity)
{
    if (!buffer || capacity <= 1) return 1;
    if (!g_cpu) return 2;

    // GetName 返回 std::wstring，转成 UTF-8 更省事
    const std::wstring name = g_cpu->GetName();
    const int needed = ::WideCharToMultiByte(CP_UTF8, 0, name.c_str(), -1, buffer, capacity, nullptr, nullptr);
    return needed > 0 ? 0 : 3;
}

__declspec(dllexport) void __stdcall EV_Shutdown(void)
{
    if (g_platform)
    {
        g_platform->UnInit();
        g_platform = nullptr;
        g_cpu = nullptr;
    }
}

/// 返回最近一次错误描述（UTF-8），供 C# 写日志
__declspec(dllexport) const char* __stdcall EV_LastError(void)
{
    return g_lastError;
}

} // extern "C"

BOOL APIENTRY DllMain(HMODULE, DWORD, LPVOID)
{
    return TRUE;
}
