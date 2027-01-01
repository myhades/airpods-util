#define NOMINMAX
#include <windows.h>
#include <mmreg.h>
#include <audioenginebaseapo.h>
#include <atomic>
#include <new>
#include "Renderer.h"
#include "FixedField.h"

namespace {
constexpr GUID id{0x9d842d04,0x758b,0x4ab7,{0x83,0x8c,0x71,0xd4,0x63,0x94,0x37,0x8e}};
std::atomic<long> objects{};
HMODULE module;

struct Counted {
    std::atomic<ULONG> refs{1};
    Counted() { ++objects; }
    ~Counted() { --objects; }
};

class Effect final : public IAudioProcessingObject, public IAudioProcessingObjectRT,
                     public IAudioProcessingObjectConfiguration, public IAudioSystemEffects2, Counted {
    // AudioDG can aggregate a system effect. Only the private IUnknown owns
    // the inner lifetime. All other interfaces share the host's identity.
    struct Inner final : IUnknown {
        Effect* owner;
        explicit Inner(Effect* effect) : owner(effect) {}
        HRESULT STDMETHODCALLTYPE QueryInterface(REFIID iid, void** out) override {
            return owner->queryInner(iid,out);
        }
        ULONG STDMETHODCALLTYPE AddRef() override { return ++owner->refs; }
        ULONG STDMETHODCALLTYPE Release() override {
            auto n = --owner->refs;
            if (!n) delete owner;
            return n;
        }
    } inner{this};
    IUnknown* controller;
    FixedField field;
    float fieldMix{};
    unsigned tailFrames{};
    bool fresh{true};
    YawPredictor predictor, pitchPredictor;
    volatile PosePage* page{};
    UINT32 rate{}, stride{}, limit{}, channels{};
    int64_t freq{};
    bool initialized{};

    // One writer on the installed stereo endpoint. Never wait for the
    // transport or open a handle in APOProcess.
    struct AudioRing {
        volatile LONG64 until, frames;
        LONG64 reserved[6];
        float pcm[8192][2];
    };
    AudioRing* ring{};
    void openAudio() noexcept {
        if (ring || rate != 48000 || !page) return;
        auto map = OpenFileMappingW(FILE_MAP_WRITE, FALSE, L"Global\\AirPodsUtility.Eld.v1");
        if (!map) { page->format=0xA1000000 | GetLastError(); return; }
        auto p = MapViewOfFile(map, FILE_MAP_WRITE, 0, 0, sizeof(AudioRing));
        auto error = GetLastError();
        CloseHandle(map);
        if (!p) { page->format=0xA2000000 | error; return; }
        if (!VirtualLock(p, sizeof(AudioRing))) {
            page->format=0xA3000000 | GetLastError();
            UnmapViewOfFile(p);
            return;
        }
        ring = static_cast<AudioRing*>(p);
        InterlockedExchange64(&ring->reserved[0],GetCurrentProcessId());
    }
    void publish(const float* pcm, UINT32 n) noexcept {
        if (!ring || ring->until <= static_cast<LONG64>(GetTickCount64()) || n > 8192) return;
        auto start = ring->frames;
        auto offset = static_cast<unsigned>(start & 8191);
        auto first = std::min(n,8192u-offset);
        if (pcm) {
            memcpy(ring->pcm[offset],pcm,first*8);
            if (n>first) memcpy(ring->pcm,pcm+2*first,(n-first)*8);
        } else {
            memset(ring->pcm[offset],0,first*8);
            if (n>first) memset(ring->pcm,0,(n-first)*8);
        }
        InterlockedExchange64(&ring->frames,start+n);
    }

    void openPage() noexcept {
        if (page) return;
        wchar_t path[MAX_PATH]{};
        DWORD n = GetModuleFileNameW(module, path, MAX_PATH);
        if (!n || n >= MAX_PATH) return;
        auto name = wcsrchr(path, L'\\');
        if (!name || wcscpy_s(name+1, MAX_PATH-(name+1-path), L"pose.bin")) return;
        HANDLE f = CreateFileW(path, GENERIC_READ | GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE,
            nullptr, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
        if (f == INVALID_HANDLE_VALUE) return;
        HANDLE m = CreateFileMappingW(f, nullptr, PAGE_READWRITE, 0, 0, nullptr);
        CloseHandle(f);
        if (!m) return;
        auto p = MapViewOfFile(m, FILE_MAP_WRITE, 0, 0, sizeof(PosePage));
        CloseHandle(m);
        if (!p) return;
        if (!VirtualLock(p, sizeof(PosePage))) { UnmapViewOfFile(p); return; }
        page = static_cast<PosePage*>(p);
    }
    void closePage() noexcept {
        if (ring) {
            VirtualUnlock(ring,sizeof(AudioRing));
            UnmapViewOfFile(ring);
            ring=nullptr;
        }
        if (!page) return;
        auto p = const_cast<PosePage*>(page);
        VirtualUnlock(p, sizeof(PosePage));
        UnmapViewOfFile(p);
        page = nullptr;
    }
    static HRESULT format(IAudioMediaType* other, IAudioMediaType* req, IAudioMediaType** out) {
        if (!req || !out) return E_POINTER;
        *out = nullptr;
        DWORD flags{};
        bool same = !other || req->IsEqual(other, &flags) == S_OK;
        *out = same ? req : other;
        (*out)->AddRef();
        return same ? S_OK : S_FALSE;
    }
public:
    explicit Effect(IUnknown* outer) : controller(outer ? outer : &inner) {}
    ~Effect() { closePage(); }
    IUnknown* identity() { return &inner; }
    HRESULT queryInner(REFIID iid, void** out) {
        if (!out) return E_POINTER;
        *out = nullptr;
        if (iid == IID_IUnknown) {
            *out = identity();
            inner.AddRef();
            return S_OK;
        }
        if (iid == __uuidof(IAudioProcessingObject)) *out = static_cast<IAudioProcessingObject*>(this);
        else if (iid == __uuidof(IAudioProcessingObjectRT)) *out = static_cast<IAudioProcessingObjectRT*>(this);
        else if (iid == __uuidof(IAudioProcessingObjectConfiguration)) *out = static_cast<IAudioProcessingObjectConfiguration*>(this);
        else if (iid == __uuidof(IAudioSystemEffects) || iid == __uuidof(IAudioSystemEffects2)) *out = static_cast<IAudioSystemEffects2*>(this);
        else return E_NOINTERFACE;
        AddRef();
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE QueryInterface(REFIID iid, void** out) override { return controller->QueryInterface(iid,out); }
    ULONG STDMETHODCALLTYPE AddRef() override { return controller->AddRef(); }
    ULONG STDMETHODCALLTYPE Release() override { return controller->Release(); }
    HRESULT STDMETHODCALLTYPE GetEffectsList(GUID** list, UINT* n, HANDLE) override {
        if (!list || !n) return E_POINTER;
        *n = 0;
        *list = static_cast<GUID*>(CoTaskMemAlloc(sizeof(GUID)));
        if (!*list) return E_OUTOFMEMORY;
        **list = id;
        *n = 1;
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE Initialize(UINT32, BYTE*) override {
        if (initialized) return APOERR_ALREADY_INITIALIZED;
        LARGE_INTEGER q{};
        QueryPerformanceFrequency(&q);
        freq = q.QuadPart;
        openPage();
        if (page) page->initialized = GetCurrentProcessId();
        initialized = true;
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE Reset() override {
        if (fieldMix>0) field.reset();
        fieldMix=0; tailFrames=0; fresh=true;
        predictor = {}; pitchPredictor = {}; return S_OK;
    }
    HRESULT STDMETHODCALLTYPE GetLatency(HNSTIME* t) override {
        if (!t) return E_POINTER;
        *t = rate && fieldMix>0 ? (10000000LL*FixedField::delay+rate/2)/rate : 0;
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE GetInputChannelCount(UINT32* n) override { if (!n) return E_POINTER; *n = channels; return S_OK; }
    HRESULT STDMETHODCALLTYPE GetRegistrationProperties(APO_REG_PROPERTIES** out) override {
        if (!out) return E_POINTER;
        auto p = static_cast<APO_REG_PROPERTIES*>(CoTaskMemAlloc(sizeof(APO_REG_PROPERTIES)));
        *out = p;
        if (!p) return E_OUTOFMEMORY;
        *p = {id, APO_FLAG(15), L"AirPods Utility Spatial", L"AirPods Utility",
            1,0,1,1,1,1,UINT32_MAX,1,{__uuidof(IAudioProcessingObject)}};
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE IsInputFormatSupported(IAudioMediaType* a, IAudioMediaType* b, IAudioMediaType** c) override { return format(a,b,c); }
    HRESULT STDMETHODCALLTYPE IsOutputFormatSupported(IAudioMediaType* a, IAudioMediaType* b, IAudioMediaType** c) override { return format(a,b,c); }
    UINT32 STDMETHODCALLTYPE CalcInputFrames(UINT32 n) override { return n; }
    UINT32 STDMETHODCALLTYPE CalcOutputFrames(UINT32 n) override { return n; }
    HRESULT STDMETHODCALLTYPE LockForProcess(UINT32 ni, APO_CONNECTION_DESCRIPTOR** in, UINT32 no, APO_CONNECTION_DESCRIPTOR** out) override {
        if (!initialized) return APOERR_NOT_INITIALIZED;
        if (limit) return APOERR_APO_LOCKED;
        if (ni != 1 || no != 1 || !in || !out || !*in || !*out) return APOERR_NUM_CONNECTIONS_INVALID;
        auto a = (*in)->pFormat, b = (*out)->pFormat;
        DWORD flags{};
        if (!a || !b || a->IsEqual(b,&flags) != S_OK) return APOERR_INVALID_CONNECTION_FORMAT;
        auto fmt = a->GetAudioFormat();
        if (!fmt || !fmt->nBlockAlign) return APOERR_FORMAT_NOT_SUPPORTED;
        if ((*out)->u32MaxFrameCount < (*in)->u32MaxFrameCount || !(*in)->u32MaxFrameCount)
            return APOERR_INVALID_OUTPUT_MAXFRAMECOUNT;
        stride = fmt->nBlockAlign;
        channels = fmt->nChannels;
        limit = (*in)->u32MaxFrameCount;
        openPage();
        if (page) {
            page->locked = GetCurrentProcessId();
            page->format = fmt->nSamplesPerSec*10000u + channels*100u + fmt->wBitsPerSample;
        }
        UNCOMPRESSEDAUDIOFORMAT u{};
        constexpr GUID ieee{3,0,0x10,{0x80,0,0,0xaa,0,0x38,0x9b,0x71}};
        if (channels == 2 && stride == 8 && SUCCEEDED(a->GetUncompressedAudioFormat(&u)) &&
            u.guidFormatType == ieee && (fmt->nSamplesPerSec == 44100 || fmt->nSamplesPerSec == 48000)) {
            rate = fmt->nSamplesPerSec;
            field.prepare(rate);
            openAudio();
        }
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE UnlockForProcess() override {
        closePage();
        limit = rate = 0;
        return Reset();
    }
    void STDMETHODCALLTYPE APOProcess(UINT32 ni, APO_CONNECTION_PROPERTY** in, UINT32 no, APO_CONNECTION_PROPERTY** out) override {
        if (ni != 1 || no != 1 || !in || !out || !*in || !*out) return;
        auto& a = **in;
        auto& b = **out;
        auto n = std::min(a.u32ValidFrameCount, limit);
        b.u32ValidFrameCount = n;
        b.u32BufferFlags = a.u32BufferFlags;
        bool silence=a.u32BufferFlags==BUFFER_SILENT;
        if (!n) return;
        if (a.u32BufferFlags!=BUFFER_VALID && !(silence && tailFrames && fieldMix>0)) {
            if (silence) publish(nullptr,n);
            Reset(); return;
        }
        if (!page || !rate) {
            if (a.pBuffer != b.pBuffer) memmove(reinterpret_cast<void*>(b.pBuffer), reinterpret_cast<void*>(a.pBuffer), size_t(n)*stride);
            return;
        }
        LARGE_INTEGER q{};
        QueryPerformanceCounter(&q);
        auto now = q.QuadPart;
        auto stamp = page->stamp;
        float yaw = page->yaw, velocity = page->speed;
        float elevation = page->elevation, vertical = page->verticalSpeed;
        auto age = now - std::max<int64_t>(0,stamp);
        bool complete = stamp == page->stamp;
        bool fixed = complete && stamp < -1 && now+stamp >= 0 && now+stamp < freq*2;
        bool valid = complete && stamp > 0 && age >= 0 && age < freq * 15 / 100 &&
            std::isfinite(yaw) && std::abs(yaw) <= 3.142f && std::abs(velocity) < 1000.f &&
            std::abs(elevation) <= 1.571f && std::abs(vertical) < 1000.f;
        page->callback = now;
        page->frames = page->frames + n;
        // A single-host session can lack source reports. Only count actual
        // program material, excluding silence and the 1-LSB keep-alive tone.
        auto samples = reinterpret_cast<const float*>(a.pBuffer);
        for (UINT32 i=0; !silence && i<n*2; ++i) {
            if (std::abs(samples[i]) > .00025f) {
                page->audibleFrames = page->audibleFrames + n;
                break;
            }
        }
        if (valid) {
            page->processed = now;
            if (page->lastPose != stamp) {
                page->ageTicks = age;
                page->ageSum = page->ageSum + age;
                page->updates = page->updates + 1;
                page->lastPose = stamp;
            }
            yaw += predictor.offset(stamp, velocity, float(age)/float(freq), freq);
            elevation = std::clamp(elevation + pitchPredictor.offset(stamp, vertical, float(age)/float(freq), freq),
                -1.570796f, 1.570796f);
        } else { predictor = {}; pitchPredictor = {}; }
        auto output=reinterpret_cast<float*>(b.pBuffer);
        const bool active=fixed || valid;
        if (silence) {
            if (!active) { publish(nullptr,n); Reset(); return; }
            tailFrames-=std::min<unsigned>(n,tailFrames);
            b.u32BufferFlags=BUFFER_VALID;
        } else if (active) tailFrames=rate/5;
        if (fixed) page->processed = now;
        if (fresh && active) fieldMix=1;
        fresh=false;
        if (!active && fieldMix==0) {
            if(samples!=output) std::memcpy(output,samples,size_t(n)*stride);
            publish(output,n);
            return;
        }
        field.direction(valid ? yaw : 0,valid ? elevation : 0);
        const float delta=(active ? 1.f : -1.f)/(.006f*rate);
        for(unsigned i=0;i<2*n;i+=2) {
            float aL=silence ? 0 : samples[i], aR=silence ? 0 : samples[i+1];
            float l,r;
            field.sample(aL,aR,l,r);
            fieldMix=std::clamp(fieldMix+delta,0.f,1.f);
            output[i]=fieldMix*l+(1-fieldMix)*aL;
            output[i+1]=fieldMix*r+(1-fieldMix)*aR;
        }
        publish(output,n);
        if (fieldMix==0) { field.reset(); tailFrames=0; }
    }
};

class Factory final : public IClassFactory, Counted {
public:
    HRESULT STDMETHODCALLTYPE QueryInterface(REFIID iid, void** out) override {
        if (!out) return E_POINTER;
        *out = nullptr;
        if (iid != IID_IUnknown && iid != IID_IClassFactory) return E_NOINTERFACE;
        *out = static_cast<IClassFactory*>(this);
        AddRef(); return S_OK;
    }
    ULONG STDMETHODCALLTYPE AddRef() override { return ++refs; }
    ULONG STDMETHODCALLTYPE Release() override { auto n = --refs; if (!n) delete this; return n; }
    HRESULT STDMETHODCALLTYPE LockServer(BOOL lock) override { objects += lock ? 1 : -1; return S_OK; }
    HRESULT STDMETHODCALLTYPE CreateInstance(IUnknown* outer, REFIID iid, void** out) override {
        if (!out) return E_POINTER;
        *out = nullptr;
        if (outer && iid != IID_IUnknown) return CLASS_E_NOAGGREGATION;
        auto p = new(std::nothrow) Effect(outer);
        if (!p) return E_OUTOFMEMORY;
        auto hr = p->identity()->QueryInterface(iid,out);
        p->identity()->Release(); return hr;
    }
};
}

BOOL WINAPI DllMain(HMODULE h, DWORD reason, void*) {
    if (reason == DLL_PROCESS_ATTACH) module = h;
    return TRUE;
}
extern "C" HRESULT __stdcall DllGetClassObject(REFCLSID c, REFIID iid, void** out) {
    if (c != id) return CLASS_E_CLASSNOTAVAILABLE;
    auto p = new(std::nothrow) Factory;
    if (!p) return E_OUTOFMEMORY;
    auto hr = p->QueryInterface(iid,out);
    p->Release(); return hr;
}
extern "C" HRESULT __stdcall DllCanUnloadNow() { return objects ? S_FALSE : S_OK; }

