/*++

Copyright (c) Microsoft Corporation
Modifications Copyright (c) PadDisplay contributors

Derived from the Microsoft Windows-driver-samples Indirect Display driver (MIT).
This driver creates one virtual monitor on demand. Frames are acquired and released
so the desktop compositor stays live; capture and encode happen in PadDisplay.Host.

--*/

#include "Driver.h"
#include "Driver.tmh"
#include "Edid.h"

extern "C" const GUID GUID_DEVINTERFACE_PADDISPLAY =
{ 0xa7e5c3b1, 0x4d2f, 0x4a18, { 0x9c, 0x61, 0x7b, 0x0e, 0x5d, 0x11, 0xa4, 0xc2 } };

using namespace std;
using namespace PadDisplay;
using namespace Microsoft::WRL;

namespace
{
    struct Mode
    {
        DWORD Width;
        DWORD Height;
        DWORD VSync;
    };

    const Mode kModes[] =
    {
        { 2732, 2048, 60 },
        { 2388, 1668, 60 },
        { 2360, 1640, 60 },
        { 2266, 1488, 60 },
        { 2224, 1668, 60 },
        { 2160, 1620, 60 },
        { 2048, 1536, 60 },
        { 1920, 1080, 60 },
        { 1680, 1050, 60 },
        { 1600, 1200, 60 },
        { 1440,  900, 60 },
        { 1366,  768, 60 },
        { 1280,  800, 60 },
        { 1280,  720, 60 },
        { 1024,  768, 60 },
    };

    struct ActiveMode
    {
        UINT32 Width;
        UINT32 Height;
        UINT32 Hz;
    };

    ActiveMode g_ActiveMode = { 1920, 1080, 60 };
    IndirectDeviceContext* g_DeviceContext = nullptr;

    // Stable identity so Windows remembers this panel across replugs.
    // {C31A7E50-2B14-4D88-9A16-5E0D4B11C2A7}
    const GUID kMonitorContainerId =
    { 0xc31a7e50, 0x2b14, 0x4d88, { 0x9a, 0x16, 0x5e, 0x0d, 0x4b, 0x11, 0xc2, 0xa7 } };

    void FillSignalInfo(DISPLAYCONFIG_VIDEO_SIGNAL_INFO& mode, DWORD width, DWORD height, DWORD vsync, bool monitorMode)
    {
        mode.totalSize.cx = mode.activeSize.cx = width;
        mode.totalSize.cy = mode.activeSize.cy = height;
        mode.AdditionalSignalInfo.vSyncFreqDivider = monitorMode ? 0 : 1;
        mode.AdditionalSignalInfo.videoStandard = 255;
        mode.vSyncFreq.Numerator = vsync;
        mode.vSyncFreq.Denominator = 1;
        mode.hSyncFreq.Numerator = vsync * height;
        mode.hSyncFreq.Denominator = 1;
        mode.scanLineOrdering = DISPLAYCONFIG_SCANLINE_ORDERING_PROGRESSIVE;
        mode.pixelRate = (static_cast<UINT64>(vsync) * width) * height;
    }

    IDDCX_MONITOR_MODE CreateMonitorMode(DWORD width, DWORD height, DWORD vsync, IDDCX_MONITOR_MODE_ORIGIN origin)
    {
        IDDCX_MONITOR_MODE mode = {};
        mode.Size = sizeof(mode);
        mode.Origin = origin;
        FillSignalInfo(mode.MonitorVideoSignalInfo, width, height, vsync, true);
        return mode;
    }

    IDDCX_TARGET_MODE CreateTargetMode(DWORD width, DWORD height, DWORD vsync)
    {
        IDDCX_TARGET_MODE mode = {};
        mode.Size = sizeof(mode);
        FillSignalInfo(mode.TargetVideoSignalInfo.targetVideoSignalInfo, width, height, vsync, false);
        return mode;
    }

    bool SameMode(DWORD w, DWORD h, DWORD hz, DWORD ow, DWORD oh, DWORD oz)
    {
        return w == ow && h == oh && hz == oz;
    }
}

struct IndirectDeviceContextWrapper
{
    IndirectDeviceContext* pContext;

    void Cleanup()
    {
        delete pContext;
        pContext = nullptr;
    }
};

struct IndirectMonitorContextWrapper
{
    IndirectMonitorContext* pContext;

    void Cleanup()
    {
        delete pContext;
        pContext = nullptr;
    }
};

WDF_DECLARE_CONTEXT_TYPE(IndirectDeviceContextWrapper);
WDF_DECLARE_CONTEXT_TYPE(IndirectMonitorContextWrapper);

extern "C" DRIVER_INITIALIZE DriverEntry;
EVT_WDF_DRIVER_DEVICE_ADD PadDisplayDeviceAdd;
EVT_WDF_DEVICE_D0_ENTRY PadDisplayDeviceD0Entry;
EVT_IDD_CX_DEVICE_IO_CONTROL PadDisplayIoDeviceControl;
EVT_IDD_CX_ADAPTER_INIT_FINISHED PadDisplayAdapterInitFinished;
EVT_IDD_CX_ADAPTER_COMMIT_MODES PadDisplayAdapterCommitModes;
EVT_IDD_CX_PARSE_MONITOR_DESCRIPTION PadDisplayParseMonitorDescription;
EVT_IDD_CX_MONITOR_GET_DEFAULT_DESCRIPTION_MODES PadDisplayMonitorGetDefaultModes;
EVT_IDD_CX_MONITOR_QUERY_TARGET_MODES PadDisplayMonitorQueryModes;
EVT_IDD_CX_MONITOR_ASSIGN_SWAPCHAIN PadDisplayMonitorAssignSwapChain;
EVT_IDD_CX_MONITOR_UNASSIGN_SWAPCHAIN PadDisplayMonitorUnassignSwapChain;

extern "C" BOOL WINAPI DllMain(HINSTANCE, UINT, LPVOID)
{
    return TRUE;
}

_Use_decl_annotations_
extern "C" NTSTATUS DriverEntry(PDRIVER_OBJECT driverObject, PUNICODE_STRING registryPath)
{
    WDF_OBJECT_ATTRIBUTES attributes;
    WDF_OBJECT_ATTRIBUTES_INIT(&attributes);

    WDF_DRIVER_CONFIG config;
    WDF_DRIVER_CONFIG_INIT(&config, PadDisplayDeviceAdd);

    return WdfDriverCreate(driverObject, registryPath, &attributes, &config, WDF_NO_HANDLE);
}

_Use_decl_annotations_
NTSTATUS PadDisplayDeviceAdd(WDFDRIVER, PWDFDEVICE_INIT deviceInit)
{
    WDF_PNPPOWER_EVENT_CALLBACKS powerCallbacks;
    WDF_PNPPOWER_EVENT_CALLBACKS_INIT(&powerCallbacks);
    powerCallbacks.EvtDeviceD0Entry = PadDisplayDeviceD0Entry;
    WdfDeviceInitSetPnpPowerEventCallbacks(deviceInit, &powerCallbacks);

    IDD_CX_CLIENT_CONFIG iddConfig;
    IDD_CX_CLIENT_CONFIG_INIT(&iddConfig);
    iddConfig.EvtIddCxDeviceIoControl = PadDisplayIoDeviceControl;
    iddConfig.EvtIddCxAdapterInitFinished = PadDisplayAdapterInitFinished;
    iddConfig.EvtIddCxParseMonitorDescription = PadDisplayParseMonitorDescription;
    iddConfig.EvtIddCxMonitorGetDefaultDescriptionModes = PadDisplayMonitorGetDefaultModes;
    iddConfig.EvtIddCxMonitorQueryTargetModes = PadDisplayMonitorQueryModes;
    iddConfig.EvtIddCxAdapterCommitModes = PadDisplayAdapterCommitModes;
    iddConfig.EvtIddCxMonitorAssignSwapChain = PadDisplayMonitorAssignSwapChain;
    iddConfig.EvtIddCxMonitorUnassignSwapChain = PadDisplayMonitorUnassignSwapChain;

    NTSTATUS status = IddCxDeviceInitConfig(deviceInit, &iddConfig);
    if (!NT_SUCCESS(status))
    {
        return status;
    }

    WDF_OBJECT_ATTRIBUTES attributes;
    WDF_OBJECT_ATTRIBUTES_INIT_CONTEXT_TYPE(&attributes, IndirectDeviceContextWrapper);
    attributes.EvtCleanupCallback = [](WDFOBJECT object)
    {
        auto* context = WdfObjectGet_IndirectDeviceContextWrapper(object);
        if (context)
        {
            context->Cleanup();
        }
    };

    WDFDEVICE device = nullptr;
    status = WdfDeviceCreate(&deviceInit, &attributes, &device);
    if (!NT_SUCCESS(status))
    {
        return status;
    }

    status = WdfDeviceCreateDeviceInterface(device, &GUID_DEVINTERFACE_PADDISPLAY, nullptr);
    if (!NT_SUCCESS(status))
    {
        return status;
    }

    status = IddCxDeviceInitialize(device);
    if (!NT_SUCCESS(status))
    {
        return status;
    }

    auto* context = WdfObjectGet_IndirectDeviceContextWrapper(device);
    context->pContext = new IndirectDeviceContext(device);
    return STATUS_SUCCESS;
}

_Use_decl_annotations_
NTSTATUS PadDisplayDeviceD0Entry(WDFDEVICE device, WDF_POWER_DEVICE_STATE)
{
    auto* context = WdfObjectGet_IndirectDeviceContextWrapper(device);
    context->pContext->InitAdapter();
    return STATUS_SUCCESS;
}

_Use_decl_annotations_
NTSTATUS PadDisplayIoDeviceControl(
    WDFDEVICE device,
    WDFREQUEST request,
    size_t outputBufferLength,
    size_t inputBufferLength,
    ULONG ioControlCode)
{
    auto* wrapper = WdfObjectGet_IndirectDeviceContextWrapper(device);
    IndirectDeviceContext* context = wrapper->pContext;
    NTSTATUS status = STATUS_INVALID_DEVICE_REQUEST;
    ULONG_PTR information = 0;

    switch (ioControlCode)
    {
    case IOCTL_PADDISPLAY_SET_MODE:
    {
        PADDISPLAY_MODE* mode = nullptr;
        status = WdfRequestRetrieveInputBuffer(request, sizeof(PADDISPLAY_MODE), reinterpret_cast<PVOID*>(&mode), nullptr);
        if (NT_SUCCESS(status))
        {
            status = context->SetMode(mode->Width, mode->Height, mode->RefreshHz);
        }
        UNREFERENCED_PARAMETER(inputBufferLength);
        break;
    }
    case IOCTL_PADDISPLAY_ARRIVE:
        status = context->Arrive();
        break;
    case IOCTL_PADDISPLAY_DEPART:
        status = context->Depart();
        break;
    case IOCTL_PADDISPLAY_STATUS:
    {
        PADDISPLAY_STATUS* out = nullptr;
        status = WdfRequestRetrieveOutputBuffer(request, sizeof(PADDISPLAY_STATUS), reinterpret_cast<PVOID*>(&out), nullptr);
        if (NT_SUCCESS(status))
        {
            context->FillStatus(out);
            information = sizeof(PADDISPLAY_STATUS);
        }
        UNREFERENCED_PARAMETER(outputBufferLength);
        break;
    }
    default:
        break;
    }

    WdfRequestCompleteWithInformation(request, status, information);
    return STATUS_SUCCESS;
}

Direct3DDevice::Direct3DDevice(LUID adapterLuid) : AdapterLuid(adapterLuid) {}

Direct3DDevice::Direct3DDevice()
{
    AdapterLuid = {};
}

HRESULT Direct3DDevice::Init()
{
    HRESULT hr = CreateDXGIFactory2(0, IID_PPV_ARGS(&DxgiFactory));
    if (FAILED(hr))
    {
        return hr;
    }

    hr = DxgiFactory->EnumAdapterByLuid(AdapterLuid, IID_PPV_ARGS(&Adapter));
    if (FAILED(hr))
    {
        return hr;
    }

    hr = D3D11CreateDevice(
        Adapter.Get(),
        D3D_DRIVER_TYPE_UNKNOWN,
        nullptr,
        D3D11_CREATE_DEVICE_BGRA_SUPPORT,
        nullptr,
        0,
        D3D11_SDK_VERSION,
        &Device,
        nullptr,
        &DeviceContext);
    return hr;
}

SwapChainProcessor::SwapChainProcessor(IDDCX_SWAPCHAIN swapChain, shared_ptr<Direct3DDevice> device, HANDLE newFrameEvent)
    : m_hSwapChain(swapChain), m_Device(device), m_hAvailableBufferEvent(newFrameEvent)
{
    m_hTerminateEvent.Attach(CreateEvent(nullptr, FALSE, FALSE, nullptr));
    m_hThread.Attach(CreateThread(nullptr, 0, RunThread, this, 0, nullptr));
}

SwapChainProcessor::~SwapChainProcessor()
{
    SetEvent(m_hTerminateEvent.Get());
    if (m_hThread.Get())
    {
        WaitForSingleObject(m_hThread.Get(), INFINITE);
    }
}

DWORD CALLBACK SwapChainProcessor::RunThread(LPVOID argument)
{
    reinterpret_cast<SwapChainProcessor*>(argument)->Run();
    return 0;
}

void SwapChainProcessor::Run()
{
    DWORD avTask = 0;
    HANDLE avTaskHandle = AvSetMmThreadCharacteristicsW(L"Distribution", &avTask);
    RunCore();
    WdfObjectDelete(reinterpret_cast<WDFOBJECT>(m_hSwapChain));
    m_hSwapChain = nullptr;
    if (avTaskHandle)
    {
        AvRevertMmThreadCharacteristics(avTaskHandle);
    }
}

void SwapChainProcessor::RunCore()
{
    ComPtr<IDXGIDevice> dxgiDevice;
    HRESULT hr = m_Device->Device.As(&dxgiDevice);
    if (FAILED(hr))
    {
        return;
    }

    IDARG_IN_SWAPCHAINSETDEVICE setDevice = {};
    setDevice.pDevice = dxgiDevice.Get();
    hr = IddCxSwapChainSetDevice(m_hSwapChain, &setDevice);
    if (FAILED(hr))
    {
        return;
    }

    for (;;)
    {
        ComPtr<IDXGIResource> acquiredBuffer;
        IDARG_OUT_RELEASEANDACQUIREBUFFER buffer = {};
        hr = IddCxSwapChainReleaseAndAcquireBuffer(m_hSwapChain, &buffer);
        if (hr == E_PENDING)
        {
            HANDLE waits[] = { m_hAvailableBufferEvent, m_hTerminateEvent.Get() };
            DWORD wait = WaitForMultipleObjects(ARRAYSIZE(waits), waits, FALSE, 16);
            if (wait == WAIT_OBJECT_0 || wait == WAIT_TIMEOUT)
            {
                continue;
            }
            break;
        }

        if (SUCCEEDED(hr))
        {
            // Release immediately. PadDisplay.Host captures this desktop with DXGI duplication.
            acquiredBuffer.Attach(buffer.MetaData.pSurface);
            acquiredBuffer.Reset();
            hr = IddCxSwapChainFinishedProcessingFrame(m_hSwapChain);
            if (FAILED(hr))
            {
                break;
            }
        }
        else
        {
            break;
        }
    }
}

IndirectDeviceContext::IndirectDeviceContext(WDFDEVICE device)
    : m_WdfDevice(device)
    , m_Adapter{}
    , m_Monitor{}
    , m_Lock(nullptr)
    , m_AdapterReady(false)
    , m_Arrived(false)
    , m_Width(1920)
    , m_Height(1080)
    , m_RefreshHz(60)
    , m_PluggedWidth(0)
    , m_PluggedHeight(0)
    , m_PluggedHz(0)
{
    memset(m_Edid, 0, sizeof(m_Edid));
    g_DeviceContext = this;
    WDF_OBJECT_ATTRIBUTES attributes;
    WDF_OBJECT_ATTRIBUTES_INIT(&attributes);
    attributes.ParentObject = device;
    WdfWaitLockCreate(&attributes, &m_Lock);
}

IndirectDeviceContext::~IndirectDeviceContext() = default;

void IndirectDeviceContext::InitAdapter()
{
    if (m_Lock)
    {
        WdfWaitLockAcquire(m_Lock, nullptr);
    }
    const bool alreadyStarted = m_Adapter != nullptr;
    if (m_Lock)
    {
        WdfWaitLockRelease(m_Lock);
    }
    if (alreadyStarted)
    {
        return;
    }

    IDDCX_ADAPTER_CAPS caps = {};
    caps.Size = sizeof(caps);
    caps.MaxMonitorsSupported = 1;
    caps.EndPointDiagnostics.Size = sizeof(caps.EndPointDiagnostics);
    caps.EndPointDiagnostics.GammaSupport = IDDCX_FEATURE_IMPLEMENTATION_NONE;
    caps.EndPointDiagnostics.TransmissionType = IDDCX_TRANSMISSION_TYPE_WIRED_OTHER;
    caps.EndPointDiagnostics.pEndPointFriendlyName = L"PadDisplay";
    caps.EndPointDiagnostics.pEndPointManufacturerName = L"PadDisplay";
    caps.EndPointDiagnostics.pEndPointModelName = L"PadDisplay Virtual";

    IDDCX_ENDPOINT_VERSION version = {};
    version.Size = sizeof(version);
    version.MajorVer = 1;
    caps.EndPointDiagnostics.pFirmwareVersion = &version;
    caps.EndPointDiagnostics.pHardwareVersion = &version;

    WDF_OBJECT_ATTRIBUTES attributes;
    WDF_OBJECT_ATTRIBUTES_INIT_CONTEXT_TYPE(&attributes, IndirectDeviceContextWrapper);

    IDARG_IN_ADAPTER_INIT init = {};
    init.WdfDevice = m_WdfDevice;
    init.pCaps = &caps;
    init.ObjectAttributes = &attributes;

    IDARG_OUT_ADAPTER_INIT out = {};
    NTSTATUS status = IddCxAdapterInitAsync(&init, &out);
    if (!NT_SUCCESS(status))
    {
        return;
    }

    if (m_Lock)
    {
        WdfWaitLockAcquire(m_Lock, nullptr);
    }
    m_Adapter = out.AdapterObject;
    auto* wrapper = WdfObjectGet_IndirectDeviceContextWrapper(out.AdapterObject);
    wrapper->pContext = this;
    if (m_Lock)
    {
        WdfWaitLockRelease(m_Lock);
    }
}

void IndirectDeviceContext::AdapterReady()
{
    if (m_Lock)
    {
        WdfWaitLockAcquire(m_Lock, nullptr);
    }
    m_AdapterReady = true;
    if (m_Lock)
    {
        WdfWaitLockRelease(m_Lock);
    }
}

NTSTATUS IndirectDeviceContext::SetMode(UINT32 width, UINT32 height, UINT32 refreshHz)
{
    if (width < 640 || height < 480 || width > 4096 || height > 4096 || (width & 1) || (height & 1))
    {
        return STATUS_INVALID_PARAMETER;
    }
    if (refreshHz < 30 || refreshHz > 120)
    {
        return STATUS_INVALID_PARAMETER;
    }

    if (m_Lock)
    {
        WdfWaitLockAcquire(m_Lock, nullptr);
    }
    m_Width = width;
    m_Height = height;
    m_RefreshHz = refreshHz;
    if (m_Lock)
    {
        WdfWaitLockRelease(m_Lock);
    }
    return STATUS_SUCCESS;
}

NTSTATUS IndirectDeviceContext::Arrive()
{
    if (m_Lock)
    {
        WdfWaitLockAcquire(m_Lock, nullptr);
    }

    NTSTATUS status = STATUS_SUCCESS;
    if (!m_AdapterReady)
    {
        status = STATUS_DEVICE_NOT_READY;
    }
    else if (m_Arrived && m_Width == m_PluggedWidth && m_Height == m_PluggedHeight && m_RefreshHz == m_PluggedHz)
    {
        status = STATUS_SUCCESS;
    }
    else
    {
        if (m_Arrived)
        {
            status = IddCxMonitorDeparture(m_Monitor);
            m_Monitor = {};
            m_Arrived = false;
        }
        if (NT_SUCCESS(status))
        {
            status = PlugMonitorLocked();
        }
    }

    if (m_Lock)
    {
        WdfWaitLockRelease(m_Lock);
    }
    return status;
}

NTSTATUS IndirectDeviceContext::Depart()
{
    if (m_Lock)
    {
        WdfWaitLockAcquire(m_Lock, nullptr);
    }

    NTSTATUS status = STATUS_SUCCESS;
    if (m_Arrived)
    {
        status = IddCxMonitorDeparture(m_Monitor);
        m_Monitor = {};
        m_Arrived = false;
    }

    if (m_Lock)
    {
        WdfWaitLockRelease(m_Lock);
    }
    return status;
}

void IndirectDeviceContext::FillStatus(PADDISPLAY_STATUS* status) const
{
    status->Connected = m_Arrived ? 1u : 0u;
    status->Width = m_Width;
    status->Height = m_Height;
    status->RefreshHz = m_RefreshHz;
    status->AdapterReady = m_AdapterReady ? 1u : 0u;
}

NTSTATUS IndirectDeviceContext::PlugMonitorLocked()
{
    PadDisplayBuildEdid(m_Edid, m_Width, m_Height, m_RefreshHz);
    g_ActiveMode = { m_Width, m_Height, m_RefreshHz };

    WDF_OBJECT_ATTRIBUTES attributes;
    WDF_OBJECT_ATTRIBUTES_INIT_CONTEXT_TYPE(&attributes, IndirectMonitorContextWrapper);
    attributes.EvtCleanupCallback = [](WDFOBJECT object)
    {
        auto* context = WdfObjectGet_IndirectMonitorContextWrapper(object);
        if (context)
        {
            context->Cleanup();
        }
    };

    IDDCX_MONITOR_INFO info = {};
    info.Size = sizeof(info);
    info.MonitorType = DISPLAYCONFIG_OUTPUT_TECHNOLOGY_DISPLAYPORT_EMBEDDED;
    info.ConnectorIndex = 0;
    info.MonitorContainerId = kMonitorContainerId;
    info.MonitorDescription.Size = sizeof(info.MonitorDescription);
    info.MonitorDescription.Type = IDDCX_MONITOR_DESCRIPTION_TYPE_EDID;
    info.MonitorDescription.DataSize = sizeof(m_Edid);
    info.MonitorDescription.pData = m_Edid;

    IDARG_IN_MONITORCREATE create = {};
    create.ObjectAttributes = &attributes;
    create.pMonitorInfo = &info;

    IDARG_OUT_MONITORCREATE created = {};
    NTSTATUS status = IddCxMonitorCreate(m_Adapter, &create, &created);
    if (!NT_SUCCESS(status))
    {
        return status;
    }

    auto* monitorContext = WdfObjectGet_IndirectMonitorContextWrapper(created.MonitorObject);
    monitorContext->pContext = new IndirectMonitorContext(created.MonitorObject);

    IDARG_OUT_MONITORARRIVAL arrival = {};
    status = IddCxMonitorArrival(created.MonitorObject, &arrival);
    if (!NT_SUCCESS(status))
    {
        WdfObjectDelete(reinterpret_cast<WDFOBJECT>(created.MonitorObject));
        return status;
    }

    m_Monitor = created.MonitorObject;
    m_Arrived = true;
    m_PluggedWidth = m_Width;
    m_PluggedHeight = m_Height;
    m_PluggedHz = m_RefreshHz;
    return STATUS_SUCCESS;
}

IndirectMonitorContext::IndirectMonitorContext(IDDCX_MONITOR monitor) : m_Monitor(monitor) {}

IndirectMonitorContext::~IndirectMonitorContext()
{
    m_ProcessingThread.reset();
}

void IndirectMonitorContext::AssignSwapChain(IDDCX_SWAPCHAIN swapChain, LUID renderAdapter, HANDLE newFrameEvent)
{
    m_ProcessingThread.reset();
    auto device = make_shared<Direct3DDevice>(renderAdapter);
    if (FAILED(device->Init()))
    {
        WdfObjectDelete(reinterpret_cast<WDFOBJECT>(swapChain));
    }
    else
    {
        m_ProcessingThread.reset(new SwapChainProcessor(swapChain, device, newFrameEvent));
    }
}

void IndirectMonitorContext::UnassignSwapChain()
{
    m_ProcessingThread.reset();
}

_Use_decl_annotations_
NTSTATUS PadDisplayAdapterInitFinished(IDDCX_ADAPTER adapter, const IDARG_IN_ADAPTER_INIT_FINISHED* args)
{
    auto* wrapper = WdfObjectGet_IndirectDeviceContextWrapper(adapter);
    auto* context = wrapper->pContext != nullptr ? wrapper->pContext : g_DeviceContext;
    if (NT_SUCCESS(args->AdapterInitStatus) && context != nullptr)
    {
        if (wrapper->pContext == nullptr)
        {
            wrapper->pContext = context;
        }
        context->AdapterReady();
    }
    return STATUS_SUCCESS;
}

_Use_decl_annotations_
NTSTATUS PadDisplayAdapterCommitModes(IDDCX_ADAPTER, const IDARG_IN_COMMITMODES*)
{
    return STATUS_SUCCESS;
}

_Use_decl_annotations_
NTSTATUS PadDisplayParseMonitorDescription(
    const IDARG_IN_PARSEMONITORDESCRIPTION* inArgs,
    IDARG_OUT_PARSEMONITORDESCRIPTION* outArgs)
{
    uint32_t prefW = 1920, prefH = 1080, prefHz = 60;
    const bool hasPreferred = PadDisplayReadDetailedTiming(
        inArgs->MonitorDescription.pData,
        inArgs->MonitorDescription.DataSize,
        &prefW,
        &prefH,
        &prefHz);

    Mode modes[ARRAYSIZE(kModes) + 1] = {};
    DWORD count = 0;
    if (hasPreferred)
    {
        modes[count++] = { prefW, prefH, prefHz == 0 ? 60 : prefHz };
    }
    for (DWORD i = 0; i < ARRAYSIZE(kModes); ++i)
    {
        if (count > 0 && SameMode(kModes[i].Width, kModes[i].Height, kModes[i].VSync, modes[0].Width, modes[0].Height, modes[0].VSync))
        {
            continue;
        }
        modes[count++] = kModes[i];
    }

    outArgs->MonitorModeBufferOutputCount = count;
    if (inArgs->MonitorModeBufferInputCount < count)
    {
        return (inArgs->MonitorModeBufferInputCount > 0) ? STATUS_BUFFER_TOO_SMALL : STATUS_SUCCESS;
    }

    for (DWORD i = 0; i < count; ++i)
    {
        inArgs->pMonitorModes[i] = CreateMonitorMode(
            modes[i].Width,
            modes[i].Height,
            modes[i].VSync,
            IDDCX_MONITOR_MODE_ORIGIN_MONITORDESCRIPTOR);
    }
    outArgs->PreferredMonitorModeIdx = 0;
    return STATUS_SUCCESS;
}

_Use_decl_annotations_
NTSTATUS PadDisplayMonitorGetDefaultModes(
    IDDCX_MONITOR,
    const IDARG_IN_GETDEFAULTDESCRIPTIONMODES* inArgs,
    IDARG_OUT_GETDEFAULTDESCRIPTIONMODES* outArgs)
{
    outArgs->DefaultMonitorModeBufferOutputCount = ARRAYSIZE(kModes);
    if (inArgs->DefaultMonitorModeBufferInputCount == 0)
    {
        return STATUS_SUCCESS;
    }
    if (inArgs->DefaultMonitorModeBufferInputCount < ARRAYSIZE(kModes))
    {
        return STATUS_BUFFER_TOO_SMALL;
    }
    for (DWORD i = 0; i < ARRAYSIZE(kModes); ++i)
    {
        inArgs->pDefaultMonitorModes[i] = CreateMonitorMode(
            kModes[i].Width, kModes[i].Height, kModes[i].VSync, IDDCX_MONITOR_MODE_ORIGIN_DRIVER);
    }
    outArgs->PreferredMonitorModeIdx = 7; // 1920x1080
    return STATUS_SUCCESS;
}

_Use_decl_annotations_
NTSTATUS PadDisplayMonitorQueryModes(
    IDDCX_MONITOR,
    const IDARG_IN_QUERYTARGETMODES* inArgs,
    IDARG_OUT_QUERYTARGETMODES* outArgs)
{
    vector<IDDCX_TARGET_MODE> modes;
    modes.push_back(CreateTargetMode(g_ActiveMode.Width, g_ActiveMode.Height, g_ActiveMode.Hz));
    for (const Mode& mode : kModes)
    {
        if (!SameMode(mode.Width, mode.Height, mode.VSync, g_ActiveMode.Width, g_ActiveMode.Height, g_ActiveMode.Hz))
        {
            modes.push_back(CreateTargetMode(mode.Width, mode.Height, mode.VSync));
        }
    }

    outArgs->TargetModeBufferOutputCount = static_cast<UINT>(modes.size());
    if (inArgs->TargetModeBufferInputCount >= modes.size())
    {
        copy(modes.begin(), modes.end(), inArgs->pTargetModes);
    }
    return STATUS_SUCCESS;
}

_Use_decl_annotations_
NTSTATUS PadDisplayMonitorAssignSwapChain(IDDCX_MONITOR monitor, const IDARG_IN_SETSWAPCHAIN* inArgs)
{
    auto* wrapper = WdfObjectGet_IndirectMonitorContextWrapper(monitor);
    wrapper->pContext->AssignSwapChain(inArgs->hSwapChain, inArgs->RenderAdapterLuid, inArgs->hNextSurfaceAvailable);
    return STATUS_SUCCESS;
}

_Use_decl_annotations_
NTSTATUS PadDisplayMonitorUnassignSwapChain(IDDCX_MONITOR monitor)
{
    auto* wrapper = WdfObjectGet_IndirectMonitorContextWrapper(monitor);
    wrapper->pContext->UnassignSwapChain();
    return STATUS_SUCCESS;
}
