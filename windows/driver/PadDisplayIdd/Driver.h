#pragma once

#define NOMINMAX
#include <windows.h>
#include <bugcodes.h>
#include <wudfwdm.h>
#include <wdf.h>
#include <iddcx.h>

#include <dxgi1_5.h>
#include <d3d11_2.h>
#include <avrt.h>
#include <wrl.h>

#include <memory>
#include <vector>

#include "Trace.h"
#include "Public/PadDisplayIoctl.h"

namespace Microsoft
{
    namespace WRL
    {
        namespace Wrappers
        {
            typedef HandleT<HandleTraits::HANDLENullTraits> Thread;
        }
    }
}

namespace PadDisplay
{
    struct Direct3DDevice
    {
        explicit Direct3DDevice(LUID adapterLuid);
        Direct3DDevice();
        HRESULT Init();

        LUID AdapterLuid;
        Microsoft::WRL::ComPtr<IDXGIFactory5> DxgiFactory;
        Microsoft::WRL::ComPtr<IDXGIAdapter1> Adapter;
        Microsoft::WRL::ComPtr<ID3D11Device> Device;
        Microsoft::WRL::ComPtr<ID3D11DeviceContext> DeviceContext;
    };

    class SwapChainProcessor
    {
    public:
        SwapChainProcessor(IDDCX_SWAPCHAIN swapChain, std::shared_ptr<Direct3DDevice> device, HANDLE newFrameEvent);
        ~SwapChainProcessor();

    private:
        static DWORD CALLBACK RunThread(LPVOID argument);
        void Run();
        void RunCore();

        IDDCX_SWAPCHAIN m_hSwapChain;
        std::shared_ptr<Direct3DDevice> m_Device;
        HANDLE m_hAvailableBufferEvent;
        Microsoft::WRL::Wrappers::Thread m_hThread;
        Microsoft::WRL::Wrappers::Event m_hTerminateEvent;
    };

    class IndirectMonitorContext
    {
    public:
        explicit IndirectMonitorContext(IDDCX_MONITOR monitor);
        ~IndirectMonitorContext();

        void AssignSwapChain(IDDCX_SWAPCHAIN swapChain, LUID renderAdapter, HANDLE newFrameEvent);
        void UnassignSwapChain();

    private:
        IDDCX_MONITOR m_Monitor;
        std::unique_ptr<SwapChainProcessor> m_ProcessingThread;
    };

    class IndirectDeviceContext
    {
    public:
        explicit IndirectDeviceContext(WDFDEVICE device);
        ~IndirectDeviceContext();

        void InitAdapter();
        void AdapterReady();

        NTSTATUS SetMode(UINT32 width, UINT32 height, UINT32 refreshHz);
        NTSTATUS Arrive();
        NTSTATUS Depart();
        void FillStatus(PADDISPLAY_STATUS* status) const;

    private:
        NTSTATUS PlugMonitorLocked();

        WDFDEVICE m_WdfDevice;
        IDDCX_ADAPTER m_Adapter;
        IDDCX_MONITOR m_Monitor;
        WDFWAITLOCK m_Lock;
        bool m_AdapterReady;
        bool m_Arrived;
        UINT32 m_Width;
        UINT32 m_Height;
        UINT32 m_RefreshHz;
        UINT32 m_PluggedWidth;
        UINT32 m_PluggedHeight;
        UINT32 m_PluggedHz;
        BYTE m_Edid[128];
    };
}
