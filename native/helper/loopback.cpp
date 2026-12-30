// HD voice downlink: capture the paired device's playback as mono 48 kHz audio.
#include <windows.h>
#include <mmreg.h>
#include <cfgmgr32.h>
#include <mmdeviceapi.h>
#include <audioclient.h>
#include <audiopolicy.h>
#include <endpointvolume.h>
#include <ks.h>
#include <ksmedia.h>
#include <devicetopology.h>
#include <initguid.h>
#include <devpkey.h>
#include <functiondiscoverykeys_devpkey.h>

#include <algorithm>
#include <cmath>
#include <cstring>
#include <memory>
#include <string>
#include <utility>
#include <vector>

#include <winrt/base.h>

#include "internal.h"
#include "airpods_native.h"

namespace {

struct CoTaskMemFreer {
    void operator()(void* memory) const noexcept { CoTaskMemFree(memory); }
};
using MixFormat = std::unique_ptr<WAVEFORMATEX, CoTaskMemFreer>;

struct Format {
    uint32_t channels = 0;
    uint32_t rate = 0;
    uint32_t mask = 0; // SPEAKER_* positions, 0 = unknown
    uint32_t bits = 0;
    bool isFloat = false;
};

// Float32, or 16/32-bit integer PCM (24 bits in a 32-bit container reads as 32); false for anything else.
bool parse_format(WAVEFORMATEX const* format, Format& out)
{
    bool isFloat = format->wFormatTag == WAVE_FORMAT_IEEE_FLOAT;
    bool isPcm = format->wFormatTag == WAVE_FORMAT_PCM;
    out.mask = 0;
    if (format->wFormatTag == WAVE_FORMAT_EXTENSIBLE &&
        size_t{ format->cbSize } >= sizeof(WAVEFORMATEXTENSIBLE) - sizeof(WAVEFORMATEX)) {
        auto const* const extensible = reinterpret_cast<WAVEFORMATEXTENSIBLE const*>(format);
        isFloat = extensible->SubFormat == KSDATAFORMAT_SUBTYPE_IEEE_FLOAT;
        isPcm = extensible->SubFormat == KSDATAFORMAT_SUBTYPE_PCM;
        out.mask = extensible->dwChannelMask;
    }
    out.channels = format->nChannels;
    out.rate = format->nSamplesPerSec;
    out.bits = format->wBitsPerSample;
    out.isFloat = isFloat;
    return out.channels > 0 && out.rate > 0 && uint32_t{ format->nBlockAlign } == out.channels * out.bits / 8 &&
        (isFloat ? out.bits == 32 : isPcm && (out.bits == 16 || out.bits == 32));
}

float read_sample(BYTE const* data, size_t index, Format const& format)
{
    if (format.isFloat) {
        return reinterpret_cast<float const*>(data)[index];
    }
    if (format.bits == 16) {
        return reinterpret_cast<int16_t const*>(data)[index] * (1.0f / 32768);
    }
    return static_cast<float>(reinterpret_cast<int32_t const*>(data)[index] * (1.0 / 2147483648.0));
}

winrt::handle make_event()
{
    winrt::handle event{ CreateEventW(nullptr, FALSE, FALSE, nullptr) };
    if (!event) {
        winrt::throw_last_error();
    }
    return event;
}

// A fresh client per attempt: one whose Initialize failed may not take another.
winrt::com_ptr<IAudioClient> activate(IMMDevice* device)
{
    winrt::com_ptr<IAudioClient> client;
    winrt::check_hresult(device->Activate(__uuidof(IAudioClient), CLSCTX_ALL, nullptr, client.put_void()));
    return client;
}

MixFormat mix_format(IAudioClient* client)
{
    WAVEFORMATEX* format = nullptr;
    winrt::check_hresult(client->GetMixFormat(&format));
    return MixFormat(format);
}

// IAudioClient3 shared stream at the engine's minimum period for this format; returns that period in frames, or 0
// when IAudioClient3 is missing or refuses (e.g. another stream holds the engine at a different period).
uint32_t init_low_latency(winrt::com_ptr<IAudioClient> const& client, DWORD flags, WAVEFORMATEX const* format)
{
    auto const client3 = client.try_as<IAudioClient3>();
    UINT32 defaultPeriod = 0;
    UINT32 fundamentalPeriod = 0;
    UINT32 minPeriod = 0;
    UINT32 maxPeriod = 0;
    if (!client3 ||
        FAILED(client3->GetSharedModeEnginePeriod(format, &defaultPeriod, &fundamentalPeriod, &minPeriod, &maxPeriod)) ||
        FAILED(client3->InitializeSharedAudioStream(flags, minPeriod, format, nullptr))) {
        return 0;
    }
    return minPeriod;
}

// Legacy shared stream with the smallest buffer the engine allows; period = the engine period in this format's frames.
HRESULT init_legacy(IAudioClient* client, DWORD flags, WAVEFORMATEX const* format, uint32_t& period)
{
    HRESULT hr = client->Initialize(AUDCLNT_SHAREMODE_SHARED, flags, 0, 0, format, nullptr);
    REFERENCE_TIME devicePeriod = 0;
    if (SUCCEEDED(hr)) {
        hr = client->GetDevicePeriod(&devicePeriod, nullptr);
    }
    period = static_cast<uint32_t>((devicePeriod * format->nSamplesPerSec + 5'000'000) / 10'000'000);
    return hr;
}

bool container_of(IPropertyStore* properties, GUID& containerId)
{
    PROPVARIANT value;
    PropVariantInit(&value);
    bool const found = SUCCEEDED(properties->GetValue(PKEY_Device_ContainerId, &value)) && value.vt == VT_CLSID;
    if (found) {
        containerId = *value.puuid;
    }
    PropVariantClear(&value);
    return found;
}

// The endpoint's KS filter (its device interface path, lowercase), or empty when it has none (not present).
std::wstring filter_of(IMMDevice* endpoint)
{
    winrt::com_ptr<IDeviceTopology> topology;
    winrt::com_ptr<IConnector> connector;
    wchar_t* filterId = nullptr;
    if (FAILED(endpoint->Activate(__uuidof(IDeviceTopology), CLSCTX_ALL, nullptr, topology.put_void())) ||
        FAILED(topology->GetConnector(0, connector.put())) || FAILED(connector->GetDeviceIdConnectedTo(&filterId))) {
        return {};
    }
    std::wstring filter = filterId;
    CoTaskMemFree(filterId);
    _wcslwr_s(filter.data(), filter.size() + 1);
    return filter;
}

// The paired device's ACTIVE endpoint of the render flow whose KS filter is Hands-Free (BTHHFENUM) or A2DP (BTHENUM), or
// null.
winrt::com_ptr<IMMDevice> find_pair_endpoint(IMMDeviceEnumerator* enumerator, uint64_t address, bool handsFree)
{
    GUID containerId;
    if (!find_container_id(address, containerId)) {
        return nullptr;
    }
    winrt::com_ptr<IMMDeviceCollection> endpoints;
    winrt::check_hresult(enumerator->EnumAudioEndpoints(eRender, DEVICE_STATE_ACTIVE, endpoints.put()));
    UINT count = 0;
    winrt::check_hresult(endpoints->GetCount(&count));
    for (UINT i = 0; i < count; ++i) {
        winrt::com_ptr<IMMDevice> endpoint;
        winrt::com_ptr<IPropertyStore> properties;
        GUID endpointContainer;
        if (FAILED(endpoints->Item(i, endpoint.put())) || FAILED(endpoint->OpenPropertyStore(STGM_READ, properties.put())) ||
            !container_of(properties.get(), endpointContainer) || endpointContainer != containerId) {
            continue;
        }
        std::wstring const filter = filter_of(endpoint.get());
        // "bthenum" is no substring of "bthhfenum".
        if (filter.find(handsFree ? L"\\\\?\\bthhfenum" : L"\\\\?\\bthenum") != std::wstring::npos) {
            return endpoint;
        }
    }
    return nullptr;
}

constexpr uint32_t kLoopbackRate = 48000;

// One loopback stream: its packets averaged to mono and, when Windows cannot convert the rate, resampled here
// (linear). Used by one thread at a time.
class Loopback {
public:
    Loopback() = default;
    Loopback(Loopback const&) = delete;
    Loopback& operator=(Loopback const&) = delete;
    ~Loopback()
    {
        if (m_client) {
            m_client->Stop();
        }
    }

    // Throws on failure.
    void open(uint64_t address)
    {
        auto const enumerator = winrt::create_instance<IMMDeviceEnumerator>(__uuidof(MMDeviceEnumerator));
        winrt::com_ptr<IMMDevice> device = find_pair_endpoint(enumerator.get(), address, false);
        if (!device) {
            device = find_pair_endpoint(enumerator.get(), address, true);
        }
        if (!device) {
            winrt::throw_hresult(HRESULT_FROM_WIN32(ERROR_NOT_FOUND));
        }
        DWORD const flags = AUDCLNT_STREAMFLAGS_EVENTCALLBACK | AUDCLNT_STREAMFLAGS_LOOPBACK;
        m_client = activate(device.get());
        MixFormat const mix = mix_format(m_client.get());
        Format deviceFormat;
        bool const supported = parse_format(mix.get(), deviceFormat);
        uint32_t period = 0;
        if (supported && deviceFormat.rate == kLoopbackRate) {
            m_format = deviceFormat;
            period = init_low_latency(m_client, flags, mix.get());
            if (period == 0) {
                m_client = activate(device.get());
                winrt::check_hresult(init_legacy(m_client.get(), flags, mix.get(), period));
            }
        } else {
            // Windows converts to float32 at 48 kHz in the device's channels; else the device's format is read as is.
            WAVEFORMATEXTENSIBLE wanted{};
            wanted.Format.wFormatTag = WAVE_FORMAT_EXTENSIBLE;
            wanted.Format.nChannels = mix->nChannels;
            wanted.Format.nSamplesPerSec = kLoopbackRate;
            wanted.Format.wBitsPerSample = 32;
            wanted.Format.nBlockAlign = static_cast<WORD>(mix->nChannels * sizeof(float));
            wanted.Format.nAvgBytesPerSec = kLoopbackRate * wanted.Format.nBlockAlign;
            wanted.Format.cbSize = sizeof(WAVEFORMATEXTENSIBLE) - sizeof(WAVEFORMATEX);
            wanted.Samples.wValidBitsPerSample = 32;
            wanted.dwChannelMask = supported ? deviceFormat.mask : 0;
            wanted.SubFormat = KSDATAFORMAT_SUBTYPE_IEEE_FLOAT;
            DWORD const convert = AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM | AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY;
            m_client = activate(device.get());
            if (SUCCEEDED(init_legacy(m_client.get(), flags | convert, &wanted.Format, period))) {
                m_format = { mix->nChannels, kLoopbackRate, wanted.dwChannelMask, 32, true };
            } else {
                if (!supported) {
                    winrt::throw_hresult(AUDCLNT_E_UNSUPPORTED_FORMAT);
                }
                m_client = activate(device.get());
                winrt::check_hresult(init_legacy(m_client.get(), flags, mix.get(), period));
                m_format = deviceFormat;
            }
        }
        m_event = make_event();
        winrt::check_hresult(m_client->SetEventHandle(m_event.get()));
        winrt::check_hresult(m_client->GetService(__uuidof(IAudioCaptureClient), m_capture.put_void()));
        m_step = static_cast<double>(m_format.rate) / kLoopbackRate;
        m_period = static_cast<uint32_t>(uint64_t{ period } * kLoopbackRate / m_format.rate);
        winrt::check_hresult(m_client->Start());
    }

    uint32_t period() const { return m_period; }

    // Samples written, or a negative HRESULT.
    int32_t read(float* out, uint32_t capacity, uint32_t timeoutMs)
    {
        // The event may still be set for a packet an earlier drain took: 0 only once the timeout really ran out.
        ULONGLONG const deadline = GetTickCount64() + timeoutMs;
        while (m_next == m_pending.size()) {
            HRESULT const hr = drain();
            if (FAILED(hr)) {
                return hr;
            }
            if (m_next != m_pending.size()) {
                break;
            }
            ULONGLONG const now = GetTickCount64();
            if (now >= deadline) {
                return 0;
            }
            DWORD const wait = WaitForSingleObject(m_event.get(), static_cast<DWORD>(deadline - now));
            if (wait == WAIT_FAILED) {
                return HRESULT_FROM_WIN32(GetLastError());
            }
        }
        size_t const count = std::min<size_t>({ capacity, m_pending.size() - m_next, INT32_MAX });
        std::copy_n(m_pending.data() + m_next, count, out);
        m_next += count;
        if (m_next == m_pending.size()) {
            m_pending.clear();
            m_next = 0;
        }
        return static_cast<int32_t>(count);
    }

private:
    HRESULT drain()
    {
        while (true) {
            UINT32 packet = 0;
            HRESULT hr = m_capture->GetNextPacketSize(&packet);
            if (FAILED(hr) || packet == 0) {
                return hr;
            }
            BYTE* data = nullptr;
            UINT32 frames = 0;
            DWORD flags = 0;
            hr = m_capture->GetBuffer(&data, &frames, &flags, nullptr, nullptr);
            if (FAILED(hr)) {
                return hr;
            }
            push(data, frames, (flags & AUDCLNT_BUFFERFLAGS_SILENT) != 0);
            hr = m_capture->ReleaseBuffer(frames);
            if (FAILED(hr)) {
                return hr;
            }
        }
    }

    void push(BYTE const* data, uint32_t frames, bool silent)
    {
        uint32_t const channels = m_format.channels;
        float const scale = 1.0f / static_cast<float>(channels);
        for (uint32_t f = 0; f < frames; ++f) {
            float sample = 0;
            if (!silent) {
                for (uint32_t c = 0; c < channels; ++c) {
                    sample += read_sample(data, size_t{ f } * channels + c, m_format);
                }
                sample *= scale;
            }
            if (m_format.rate == kLoopbackRate) {
                m_pending.push_back(sample);
                continue;
            }
            // Output points between the previous input sample (0) and this one (1).
            for (; m_frac < 1; m_frac += m_step) {
                m_pending.push_back(m_previous + (sample - m_previous) * static_cast<float>(m_frac));
            }
            m_frac -= 1;
            m_previous = sample;
        }
    }

    winrt::com_ptr<IAudioClient> m_client;
    winrt::com_ptr<IAudioCaptureClient> m_capture;
    winrt::handle m_event;
    Format m_format;
    uint32_t m_period = 0;
    double m_step = 1; // input frames per output sample
    double m_frac = 0;
    float m_previous = 0;
    std::vector<float> m_pending; // mono 48 kHz not yet read, from m_next on
    size_t m_next = 0;
};

} // namespace

// IPolicyConfig is not a public Win32 contract. Only use its known interface
// to order the two trial endpoints, never to replace a different user selection.
namespace {
struct __declspec(uuid("f8679f50-850a-41cf-9c72-430f290290c8")) EndpointPolicy : IUnknown {
    virtual HRESULT STDMETHODCALLTYPE Unused0() = 0;
    virtual HRESULT STDMETHODCALLTYPE Unused1() = 0;
    virtual HRESULT STDMETHODCALLTYPE Unused2() = 0;
    virtual HRESULT STDMETHODCALLTYPE Unused3() = 0;
    virtual HRESULT STDMETHODCALLTYPE Unused4() = 0;
    virtual HRESULT STDMETHODCALLTYPE Unused5() = 0;
    virtual HRESULT STDMETHODCALLTYPE Unused6() = 0;
    virtual HRESULT STDMETHODCALLTYPE Unused7() = 0;
    virtual HRESULT STDMETHODCALLTYPE Unused8() = 0;
    virtual HRESULT STDMETHODCALLTYPE Unused9() = 0;
    virtual HRESULT STDMETHODCALLTYPE SetDefaultEndpoint(LPCWSTR id, ERole role) = 0;
};
class __declspec(uuid("870af99c-171d-4f9e-af0d-e63df40c2bc9")) PolicyClient;

std::wstring endpoint_id(IMMDevice* device)
{
    LPWSTR raw{};
    winrt::check_hresult(device->GetId(&raw));
    std::unique_ptr<wchar_t, CoTaskMemFreer> cleanup{raw};
    return raw;
}

winrt::com_ptr<IMMDevice> standby_device(IMMDeviceEnumerator* e)
{
    winrt::com_ptr<IMMDeviceCollection> devices;
    winrt::check_hresult(e->EnumAudioEndpoints(eRender, DEVICE_STATE_ACTIVE, devices.put()));
    UINT count{};
    winrt::check_hresult(devices->GetCount(&count));
    // USB composite child IDs are generated by Windows. Match the fixed
    // parent serial via ContainerId, not a localized name or VID/PID alone.
    wchar_t instance[] = L"USB\\VID_1209&PID_0002\\APUStandby01";
    DEVINST node{};
    DEVPROPTYPE type{};
    GUID expected{};
    ULONG size = sizeof(expected);
    bool const present = CM_Locate_DevNodeW(&node, instance, CM_LOCATE_DEVNODE_NORMAL) == CR_SUCCESS &&
        CM_Get_DevNode_PropertyW(node, &DEVPKEY_Device_ContainerId, &type,
            reinterpret_cast<PBYTE>(&expected), &size, 0) == CR_SUCCESS && type == DEVPROP_TYPE_GUID;
    for (UINT i = 0; present && i < count; ++i) {
        winrt::com_ptr<IMMDevice> dev;
        if (FAILED(devices->Item(i, dev.put()))) continue;
        GUID actual{};
        winrt::com_ptr<IPropertyStore> props;
        if (SUCCEEDED(dev->OpenPropertyStore(STGM_READ, props.put())) &&
            container_of(props.get(), actual) && actual == expected &&
            filter_of(dev.get()).find(L"usb#vid_1209&pid_0002") != std::wstring::npos) {
            return dev;
        }
    }
    return nullptr;
}
}

// 0 = observe, 1 = prime fallback ranking, 2 = restore from standby only, 3 = prefer current standby,
// 4 = keep a pending return on standby if Windows just promoted the physical pair.
// Results: 1 physical, 2 standby, 0 other, negative HRESULT on error.
int32_t __stdcall apu_standby_route(uint64_t address, int32_t action)
{
    try {
        winrt::check_hresult(ensure_mta());
        auto const e = winrt::create_instance<IMMDeviceEnumerator>(__uuidof(MMDeviceEnumerator));
        winrt::com_ptr<IMMDevice> current;
        winrt::check_hresult(e->GetDefaultAudioEndpoint(eRender, eMultimedia, current.put()));
        auto const id = endpoint_id(current.get());
        auto const real = find_pair_endpoint(e.get(), address, false);
        std::wstring const realId = real ? endpoint_id(real.get()) : L"";
        auto const fallback = standby_device(e.get());
        auto const standby = fallback ? endpoint_id(fallback.get()) : std::wstring{};
        int const active = id == realId ? 1 : id == standby ? 2 : 0;
        // An explicit switch-back click or Toggle may select this pair even
        // without a standby endpoint. Automatic return cannot use this path.
        if (action == 5 && (!real || active == 1)) return active;
        if (action == 5) {
            auto const select = winrt::create_instance<EndpointPolicy>(__uuidof(PolicyClient));
            winrt::check_hresult(select->SetDefaultEndpoint(realId.c_str(), eConsole));
            winrt::check_hresult(select->SetDefaultEndpoint(realId.c_str(), eMultimedia));
            return 1;
        }
        if (!action || !active || (action == 3 && active != 2)) return active;
        if (action != 3 && (!real || (action == 2 && active == 1))) return active;
        if (standby.empty()) return HRESULT_FROM_WIN32(ERROR_NOT_FOUND);
        auto const policy = winrt::create_instance<EndpointPolicy>(__uuidof(PolicyClient));
        // Snapshot both before any changes. Some Windows versions alias these roles.
        winrt::com_ptr<IMMDevice> console;
        bool const follow = SUCCEEDED(e->GetDefaultAudioEndpoint(eRender, eConsole, console.put())) &&
            (endpoint_id(console.get()) == id || endpoint_id(console.get()) == standby);
        if (action == 4 && active == 2) return 2;
        if (action == 3 || action == 4) {
            if (follow) policy->SetDefaultEndpoint(standby.c_str(), eConsole);
            winrt::check_hresult(policy->SetDefaultEndpoint(standby.c_str(), eMultimedia));
            return 2;
        }
        if (action == 1 && active == 1) {
            if (follow) policy->SetDefaultEndpoint(standby.c_str(), eConsole);
            policy->SetDefaultEndpoint(standby.c_str(), eMultimedia);
        }
        if (follow) policy->SetDefaultEndpoint(realId.c_str(), eConsole);
        winrt::check_hresult(policy->SetDefaultEndpoint(realId.c_str(), eMultimedia));
        return 1;
    } catch (...) {
        return winrt::to_hresult();
    }
}

namespace {
winrt::com_ptr<IAudioEndpointVolume> master_volume(IMMDevice* device)
{
    winrt::com_ptr<IAudioEndpointVolume> volume;
    winrt::check_hresult(device->Activate(__uuidof(IAudioEndpointVolume), CLSCTX_ALL, nullptr, volume.put_void()));
    return volume;
}

// A callback must never call back into the audio service or wait for our worker.
struct VolumeSignal : winrt::implements<VolumeSignal, IAudioEndpointVolumeCallback> {
    winrt::handle changed{make_event()};
    HRESULT STDMETHODCALLTYPE OnNotify(PAUDIO_VOLUME_NOTIFICATION_DATA) noexcept override
    {
        SetEvent(changed.get());
        return S_OK;
    }
};

void copy_level(IAudioEndpointVolume* from, IAudioEndpointVolume* to)
{
    float source{}, current{};
    winrt::check_hresult(from->GetMasterVolumeLevelScalar(&source));
    winrt::check_hresult(to->GetMasterVolumeLevelScalar(&current));
    if (std::abs(source - current) > .001f)
        winrt::check_hresult(to->SetMasterVolumeLevelScalar(source, nullptr));
}
}

// Follow the real endpoint while connected. During a return, read the user's
// last level from the virtual endpoint instead. Never touch mute or speakers.
int32_t __stdcall apu_standby_volume(uint64_t address, void* stop, void* synced)
{
    try {
        winrt::check_hresult(ensure_mta());
        auto const e = winrt::create_instance<IMMDeviceEnumerator>(__uuidof(MMDeviceEnumerator));
        auto const real = find_pair_endpoint(e.get(), address, false);
        auto const fallback = standby_device(e.get());
        if (!real || !fallback) return HRESULT_FROM_WIN32(ERROR_NOT_FOUND);
        auto source = master_volume(real.get());
        auto proxy = master_volume(fallback.get());
        if (!stop) {
            copy_level(proxy.get(), source.get());
            return S_OK;
        }
        auto notify = winrt::make_self<VolumeSignal>();
        winrt::check_hresult(source->RegisterControlChangeNotify(notify.get()));
        struct Registration {
            IAudioEndpointVolume* volume;
            IAudioEndpointVolumeCallback* callback;
            ~Registration() { volume->UnregisterControlChangeNotify(callback); }
        } registration{source.get(), notify.get()};
        HANDLE events[]{stop, notify->changed.get()};
        do {
            if (WaitForSingleObject(stop, 0) != WAIT_TIMEOUT) break;
            winrt::com_ptr<IMMDevice> current;
            winrt::check_hresult(e->GetDefaultAudioEndpoint(eRender, eMultimedia, current.put()));
            if (endpoint_id(current.get()) == endpoint_id(real.get())) {
                copy_level(source.get(), proxy.get());
                if (synced) SetEvent(synced);
            }
        } while (WaitForMultipleObjects(2, events, FALSE, INFINITE) == WAIT_OBJECT_0 + 1);
        return S_OK;
    } catch (...) { return winrt::to_hresult(); }
}

// Start an independent silent stream on the verified physical A2DP endpoint.
// The actual media remains clocked by Standby until the caller sees local 0x0E.
int32_t __stdcall apu_standby_prime(uint64_t address, void* stop)
{
    try {
        winrt::check_hresult(ensure_mta());
        auto const e = winrt::create_instance<IMMDeviceEnumerator>(__uuidof(MMDeviceEnumerator));
        auto const real = find_pair_endpoint(e.get(), address, false);
        if (!real || !stop) return E_INVALIDARG;
        auto audio = activate(real.get());
        auto fmt = mix_format(audio.get());
        auto ready = make_event();
        winrt::check_hresult(audio->Initialize(AUDCLNT_SHAREMODE_SHARED, AUDCLNT_STREAMFLAGS_EVENTCALLBACK,
            500000, 0, fmt.get(), nullptr));
        winrt::check_hresult(audio->SetEventHandle(ready.get()));
        winrt::com_ptr<IAudioRenderClient> writer;
        winrt::check_hresult(audio->GetService(__uuidof(IAudioRenderClient), writer.put_void()));
        UINT32 capacity{};
        winrt::check_hresult(audio->GetBufferSize(&capacity));
        auto fill = [&] {
            UINT32 used{};
            winrt::check_hresult(audio->GetCurrentPadding(&used));
            if (used >= capacity) return;
            BYTE* buffer{};
            winrt::check_hresult(writer->GetBuffer(capacity - used, &buffer));
            winrt::check_hresult(writer->ReleaseBuffer(capacity - used, AUDCLNT_BUFFERFLAGS_SILENT));
        };
        fill();
        winrt::check_hresult(audio->Start());
        HANDLE events[]{stop, ready.get()};
        // Safety ceiling only. The caller cancels at the original media deadline.
        auto const end = GetTickCount64() + 6000;
        while (GetTickCount64() < end &&
               WaitForMultipleObjects(2, events, FALSE, 500) == WAIT_OBJECT_0 + 1) fill();
        audio->Stop();
        return S_OK;
    } catch (...) { return winrt::to_hresult(); }
}

// Inspect session metadata only. Never open a capture stream to decide routing.
int32_t audio_intent(uint64_t btAddress, void** player, bool standby)
{
    try {
        winrt::check_hresult(ensure_mta());
        auto const enumerator = winrt::create_instance<IMMDeviceEnumerator>(__uuidof(MMDeviceEnumerator));
        // Zero is a local playback snapshot for a short post-handoff window.
        // Never open a stream or change the default device.
        winrt::com_ptr<IMMDevice> endpoint;
        if (standby) endpoint = standby_device(enumerator.get());
        else if (btAddress) endpoint = find_pair_endpoint(enumerator.get(), btAddress, false);
        else winrt::check_hresult(enumerator->GetDefaultAudioEndpoint(eRender, eMultimedia, endpoint.put()));
        if (!endpoint) return HRESULT_FROM_WIN32(ERROR_NOT_FOUND);
        winrt::com_ptr<IAudioSessionManager2> manager;
        winrt::com_ptr<IAudioSessionEnumerator> sessions;
        winrt::check_hresult(endpoint->Activate(__uuidof(IAudioSessionManager2), CLSCTX_ALL, nullptr, manager.put_void()));
        winrt::check_hresult(manager->GetSessionEnumerator(sessions.put()));
        int count = 0;
        winrt::check_hresult(sessions->GetCount(&count));
        HWND const foreground = GetForegroundWindow();
        DWORD frontPid = 0;
        if (foreground) GetWindowThreadProcessId(foreground, &frontPid);
        bool system = false, application = false, fullscreen = false, audible = false;
        std::vector<DWORD> processes;
        for (int i = 0; i < count; ++i) {
            winrt::com_ptr<IAudioSessionControl> control;
            AudioSessionState state;
            if (FAILED(sessions->GetSession(i, control.put())) || FAILED(control->GetState(&state)) ||
                state != AudioSessionStateActive) continue;
            auto const details = control.try_as<IAudioSessionControl2>();
            if (!details) continue;
            if (details->IsSystemSoundsSession() == S_OK) {
                system = true;
                continue;
            }
            auto const volume = control.try_as<ISimpleAudioVolume>();
            BOOL muted = FALSE;
            float level = 1;
            if (volume && ((SUCCEEDED(volume->GetMute(&muted)) && muted) ||
                (SUCCEEDED(volume->GetMasterVolume(&level)) && level == 0))) continue;
            application = true;
            auto const meter = control.try_as<IAudioMeterInformation>();
            float peak = 0;
            if (!meter || FAILED(meter->GetPeakValue(&peak)) || peak > 0.0001f) audible = true;
            DWORD pid = 0;
            if (FAILED(details->GetProcessId(&pid)) || !pid) continue;
            if (std::find(processes.begin(), processes.end(), pid) == processes.end()) processes.push_back(pid);
            if (frontPid && pid == frontPid) {
                RECT r{};
                MONITORINFO m{};
                m.cbSize = sizeof(m);
                if (GetWindowRect(foreground, &r) && GetMonitorInfoW(MonitorFromWindow(foreground, MONITOR_DEFAULTTONULL), &m)
                    && r.left <= m.rcMonitor.left && r.top <= m.rcMonitor.top
                    && r.right >= m.rcMonitor.right && r.bottom >= m.rcMonitor.bottom) fullscreen = true;
            }
        }
        if (!processes.empty() && collect_playing(processes, player)) return 3;
        if (!application) return system ? 1 : 0;
        if (!audible) return 0;
        return fullscreen ? 4 : 2;
    } catch (...) {
        return winrt::to_hresult();
    }
}

int32_t __stdcall apu_audio_intent(uint64_t btAddress)
{
    return audio_intent(btAddress, nullptr);
}

int32_t __stdcall apu_return_intent(void** player)
{
    if (!player) return E_POINTER;
    *player = nullptr;
    return audio_intent(0, player);
}

int32_t __stdcall apu_loopback_open(uint64_t btAddress, void** capture, uint32_t* period)
{
    if (!capture || !period) {
        return E_POINTER;
    }
    *capture = nullptr;
    *period = 0;
    try {
        winrt::check_hresult(ensure_mta());
        auto loopback = std::make_unique<Loopback>();
        loopback->open(btAddress);
        *period = loopback->period();
        *capture = loopback.release();
        return S_OK;
    } catch (...) {
        return winrt::to_hresult();
    }
}

int32_t __stdcall apu_loopback_read(void* capture, float* out, uint32_t capacity, uint32_t timeoutMs)
{
    if (!capture || (!out && capacity > 0)) {
        return E_POINTER;
    }
    try {
        return static_cast<Loopback*>(capture)->read(out, capacity, timeoutMs);
    } catch (...) {
        return winrt::to_hresult();
    }
}

void __stdcall apu_loopback_close(void* capture)
{
    delete static_cast<Loopback*>(capture);
}
