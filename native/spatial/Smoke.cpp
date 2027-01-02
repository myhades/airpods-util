#define NOMINMAX
#include <windows.h>
#include <mmreg.h>
#include <audioenginebaseapo.h>
#include <cassert>
#include <cstdio>
#include <iterator>
#include "Renderer.h"
#include "FixedField.h"

#include <mmdeviceapi.h>
#include <audioclient.h>

static void checkFieldLevel(unsigned rate) {
    FixedField field,endpoint;
    field.prepare(rate);
    endpoint.prepare(rate);
    bool aboveUnity=false;
    for (float amplitude : {.04f,1.f,.04f}) {
        field.reset();
        endpoint.reset();
        for(unsigned i=0;i<rate/4;++i) {
            float a=amplitude*std::sin(6.2831853f*80*i/rate);
            float b=.8f*a+.2f*amplitude*std::sin(6.2831853f*937*i/rate);
            float l,r,u,v;
            field.renderField(a,b,l,r);
            endpoint.sample(a,b,u,v);
            aboveUnity|=std::max(std::abs(l),std::abs(r))>1;
            assert(std::max(std::abs(u),std::abs(v))<=.94001f);
            assert(std::abs(l*v-r*u)<1.e-5f); // no image shift during gain changes
            if(amplitude<.1f) assert(l==u && r==v);
        }
    }
    assert(aboveUnity);
}

struct Host final : IUnknown {
    ULONG count{1};
    HRESULT STDMETHODCALLTYPE QueryInterface(REFIID iid, void** out) override {
        *out = nullptr;
        if (iid != IID_IUnknown) return E_NOINTERFACE;
        *out = static_cast<IUnknown*>(this);
        AddRef();
        return S_OK;
    }
    ULONG STDMETHODCALLTYPE AddRef() override { return ++count; }
    ULONG STDMETHODCALLTYPE Release() override { return --count; }
};

int wmain(int argc, wchar_t** argv) {
    _set_error_mode(_OUT_TO_STDERR);
    assert(SUCCEEDED(CoInitializeEx(nullptr,COINIT_MULTITHREADED)));
    WAVEFORMATEX* mix{};
    if (argc == 2) {
        IMMDeviceEnumerator* devices{};
        IMMDevice* device{};
        IAudioClient* client{};
        assert(SUCCEEDED(CoCreateInstance(__uuidof(MMDeviceEnumerator), nullptr, CLSCTX_ALL, IID_PPV_ARGS(&devices))));
        assert(SUCCEEDED(devices->GetDevice(argv[1], &device)));
        assert(SUCCEEDED(device->Activate(__uuidof(IAudioClient), CLSCTX_ALL, nullptr, (void**)&client)));
        assert(SUCCEEDED(client->GetMixFormat(&mix)));
        printf("Endpoint mix: %u Hz %u channels %u bits\n", mix->nSamplesPerSec,mix->nChannels,mix->wBitsPerSample);
        client->Release(); device->Release(); devices->Release();
    }
    CLSID cls{};
    CLSIDFromString(L"{9D842D04-758B-4AB7-838C-71D46394378E}",&cls);
    Host host;
    IUnknown *inner{}, *identity{};
    assert(CoCreateInstance(cls,&host,CLSCTX_INPROC_SERVER,IID_PPV_ARGS(&inner))==S_OK);
    IAudioProcessingObject* nested{};
    assert(inner->QueryInterface(IID_PPV_ARGS(&nested))==S_OK && host.count==2);
    assert(nested->QueryInterface(IID_PPV_ARGS(&identity))==S_OK && identity==&host);
    identity->Release();
    nested->Release();
    assert(host.count==1 && inner->Release()==0);
    IAudioProcessingObject* effect{};
    assert(CoCreateInstance(cls,nullptr,CLSCTX_INPROC_SERVER,IID_PPV_ARGS(&effect)) == S_OK);
    IAudioProcessingObjectConfiguration* config{};
    IAudioProcessingObjectRT* rt{};
    assert(effect->QueryInterface(IID_PPV_ARGS(&config)) == S_OK);
    assert(effect->QueryInterface(IID_PPV_ARGS(&rt)) == S_OK);
    wchar_t path[MAX_PATH]{};
    auto length=GetModuleFileNameW(nullptr,path,MAX_PATH);
    assert(length && length<MAX_PATH);
    auto name=wcsrchr(path,L'\\');
    assert(name && !wcscpy_s(name+1,MAX_PATH-(name+1-path),L"pose.bin"));
    auto file = CreateFileW(path,GENERIC_READ|GENERIC_WRITE,FILE_SHARE_READ|FILE_SHARE_WRITE,
        nullptr,CREATE_ALWAYS,FILE_ATTRIBUTE_NORMAL,nullptr);
    assert(file!=INVALID_HANDLE_VALUE);
    auto map = CreateFileMappingW(file,nullptr,PAGE_READWRITE,0,sizeof(PosePage),nullptr);
    auto p = static_cast<PosePage*>(MapViewOfFile(map,FILE_MAP_WRITE,0,0,sizeof(PosePage)));
    assert(p);
    *p = {};
    assert(effect->Initialize(0,nullptr)==S_OK && p->initialized == GetCurrentProcessId());
    YawPredictor predictor;
    assert(std::abs(predictor.offset(10,1,0,1000)-.091f)<1e-5f);
    assert(predictor.offset(20,.5f,0,1000)<.055f);
    assert(predictor.offset(30,0,0,1000)==0);
    assert(predictor.offset(40,-5,.04f,1000)==-.25f);
    for (unsigned rate : {44100u,48000u}) {
        checkFieldLevel(rate);
        FixedField rotating;
        rotating.prepare(rate);
        float maxStep=0,lastLeft=0,lastRight=0;
        for(int block=-30;block<=30;++block) {
            rotating.direction(float(block)*.055f,0);
            for(unsigned frame=0;frame<rate/100;++frame) {
                float l,r;
                rotating.sample(.5f,.5f,l,r);
                if(block>=-5 && block<=5)
                    maxStep=std::max({maxStep,std::abs(l-lastLeft),std::abs(r-lastRight)});
                lastLeft=l; lastRight=r;
            }
        }
        printf("center crossing peak DC step %.7f at %u Hz\n",maxStep,rate);
        assert(maxStep<.001f);
        for (float tilt : {0.f, .12f}) for (float sign : {-1.f,1.f}) {
            maxStep=0;
            for(int block=-50;block<=50;++block) {
                float raw=sign*(3.14159265f+float(block)*.015f);
                // Alternate sensor wrapping and prediction past pi.
                rotating.direction(block%2 ? std::remainder(raw,6.2831853f) : raw,tilt);
                for(unsigned frame=0;frame<rate/100;++frame) {
                    float l,r;
                    rotating.sample(.5f,.5f,l,r);
                    if(std::abs(block)<=5)
                        maxStep=std::max({maxStep,std::abs(l-lastLeft),std::abs(r-lastRight)});
                    lastLeft=l; lastRight=r;
                }
            }
            printf("rear crossing peak DC step %.7f at %u Hz\n",maxStep,rate);
            assert(maxStep<.001f);
        }
        assert(rate == 48000 || rate == 44100);
        WAVEFORMATEX fmt{WAVE_FORMAT_IEEE_FLOAT,2,rate,rate*8,8,32,0};
        auto wave = mix && rate==mix->nSamplesPerSec ? mix : &fmt;
        assert(wave->nChannels==2 && wave->nBlockAlign==8);
        IAudioMediaType *type{}, *outputType{};
        assert(SUCCEEDED(CreateAudioMediaType(wave,sizeof(WAVEFORMATEX)+wave->cbSize,&type)));
        assert(SUCCEEDED(CreateAudioMediaType(wave,sizeof(WAVEFORMATEX)+wave->cbSize,&outputType)));
        APO_CONNECTION_DESCRIPTOR desc{};
        desc.pFormat = type;
        desc.u32MaxFrameCount = 480;
        auto d = &desc;
        auto outputDesc = desc;
        outputDesc.pFormat = outputType;
        auto od = &outputDesc;
        assert(config->LockForProcess(1,&d,1,&od)==S_OK && p->locked == GetCurrentProcessId());
        float input[960]{}, output[960]{};
        APO_CONNECTION_PROPERTY in{}, out{};
        auto a = &in, b = &out;
        in.pBuffer = UINT_PTR(input);
        out.pBuffer = UINT_PTR(output);
        input[0] = input[1] = 1;
        in.u32ValidFrameCount = rate/100;
        in.u32BufferFlags = BUFFER_VALID;
        *p = {};
        rt->APOProcess(1,&a,1,&b);
        assert(output[0]==1 && output[1]==1 && p->callback && p->frames==rate/100);
        assert(p->audibleFrames==rate/100);
        input[0]=input[1]=1.f/32768;
        rt->APOProcess(1,&a,1,&b);
        assert(p->audibleFrames==rate/100);
        input[0]=input[1]=1;
        LARGE_INTEGER q{},t{},end{},hz{};
        QueryPerformanceFrequency(&hz);
        QueryPerformanceCounter(&t);
        // A centered tracked render must match Fixed, including the tail.
        for(int pass=0;pass<2;++pass) {
            float reference[960];
            for(int mode=0;mode<2;++mode) {
                effect->Reset();
                QueryPerformanceCounter(&q);
                p->stamp=mode ? q.QuadPart : -q.QuadPart;
                input[1]=pass ? 0.f : 1.f;
                rt->APOProcess(1,&a,1,&b);
                if(!mode) std::memcpy(reference,output,sizeof output);
                else assert(!std::memcmp(reference,output,sizeof(float)*2*rate/100));
            }
        }
        effect->Reset();
        p->stamp=-q.QuadPart;
        input[1]=0;
        rt->APOProcess(1,&a,1,&b);
        unsigned peak=0;
        float nearEnergy=0,farEnergy=0;
        for(unsigned j=0;j<rate/100;j++) {
            if(std::abs(output[2*j])>std::abs(output[2*peak])) peak=j;
            nearEnergy+=output[2*j]*output[2*j];
            farEnergy+=output[2*j+1]*output[2*j+1];
        }
        assert(peak==FixedField::delay && farEnergy>.01f && nearEnergy>farEnergy*2);
        HNSTIME latency{};
        assert(effect->GetLatency(&latency)==S_OK && latency>0 && latency<10000);
        printf("Fixed peak %u samples, %.3f ms at %u Hz\n",peak,latency/10000.,rate);
        in.u32BufferFlags=BUFFER_SILENT;
        rt->APOProcess(1,&a,1,&b);
        assert(out.u32BufferFlags==BUFFER_VALID);
        float tailPower=0;
        for(unsigned j=0;j<2*rate/100;++j) tailPower+=output[j]*output[j];
        assert(tailPower>1.e-6f && tailPower<.1f);
        for(unsigned j=0;j<22;++j) rt->APOProcess(1,&a,1,&b);
        assert(out.u32BufferFlags==BUFFER_SILENT);
        in.u32BufferFlags=BUFFER_VALID;
        // Exercise the fixed APO itself in-place with non-periodic full-scale
        // changes, including correlated and independent channel content.
        effect->Reset();
        in.pBuffer = out.pBuffer;
        unsigned seed=73;
        double costs[2000]{};
        float maxOutput=0;
        for (auto& cost : costs) {
            for(unsigned j=0;j<rate/100;++j) {
                seed=seed*1664525u+1013904223u;
                output[2*j]=float(seed>>8)/8388608.f-1.f;
                output[2*j+1]=(seed&0x10)?output[2*j]:.4f;
            }
            QueryPerformanceCounter(&t);
            p->stamp=-t.QuadPart;
            rt->APOProcess(1,&a,1,&b);
            QueryPerformanceCounter(&q);
            cost=(q.QuadPart-t.QuadPart)*1.e6/hz.QuadPart;
            for(unsigned j=0;j<rate/100*2;++j) {
                assert(std::isfinite(output[j]));
                maxOutput=std::max(maxOutput,std::abs(output[j]));
            }
        }
        std::sort(std::begin(costs),std::end(costs));
        printf("Fixed 10 ms block us P50 %.1f P95 %.1f P99 %.1f max %.1f peak %.4f\n",
            costs[999],costs[1899],costs[1979],costs[1999],maxOutput);
        assert(maxOutput<=1.f && maxOutput>.5f);
        in.pBuffer=UINT_PTR(input);
        p->stamp=0;
        rt->APOProcess(1,&a,1,&b);
        rt->APOProcess(1,&a,1,&b);
        assert(!memcmp(input,output,sizeof(float)*2*rate/100));
        input[1]=1;
        float pitchMag=0;
        for(float angle : {-.523599f, .523599f}) {
            effect->Reset();
            p->elevation=angle;
            QueryPerformanceCounter(&q);
            p->stamp=q.QuadPart;
            rt->APOProcess(1,&a,1,&b);
            rt->APOProcess(1,&a,1,&b);
            float power=0,imag=0;
            for(unsigned j=0;j<rate/100;j++){
                float phase=6283.1853f*j/rate;
                float mid=(output[2*j]+output[2*j+1])*.5f;
                power+=mid*std::cos(phase);
                imag+=mid*std::sin(phase);
            }
            float mag=std::hypot(power,imag);
            printf("Elevation %.0f deg, 1 kHz %.2f dB\n",angle*57.29578f,20*std::log10(mag));
            if(angle<0) pitchMag=mag;
            else assert(std::abs(mag-pitchMag)>.01f);
        }
        p->elevation=0;
        // A low-level broadband coherent source, away from limiter action.
        for(unsigned j=0;j<rate/100;++j) {
            seed=seed*1664525u+1013904223u;
            input[2*j]=input[2*j+1]=(float(seed>>8)/8388608.f-1.f)*.05f;
        }
        QueryPerformanceCounter(&t);
        for (int i=0;i<10000;i++) {
            QueryPerformanceCounter(&q);
            p->stamp = q.QuadPart;
            p->yaw = (i<5000 ? 1.f : -1.f) + .05f*std::sin(.03f*i);
            LARGE_INTEGER started{},finished{};
            QueryPerformanceCounter(&started);
            rt->APOProcess(1,&a,1,&b);
            QueryPerformanceCounter(&finished);
            if(i>=8000) costs[i-8000]=(finished.QuadPart-started.QuadPart)*1.e6/hz.QuadPart;
            if (i==4999) {
                float l{},r{};
                for (unsigned j=0;j<in.u32ValidFrameCount;j++){
                    l+=output[2*j]*output[2*j];r+=output[2*j+1]*output[2*j+1];
                }
                fprintf(stderr,"Right/left %.2f dB\n",10*std::log10(r/l));
                assert(r>l*4 && r>.1f);
            }
        }
        QueryPerformanceCounter(&end);
        float l{},r{};
        for (unsigned j=0;j<in.u32ValidFrameCount;j++){
            l+=output[2*j]*output[2*j];r+=output[2*j+1]*output[2*j+1];
        }
        fprintf(stderr,"Left/right %.2f dB\n",10*std::log10(l/r));
        assert(l>r*4 && l>.1f);
        assert(p->processed && p->updates > 0);
        std::sort(std::begin(costs),std::end(costs));
        printf("Moving 10 ms block us P50 %.1f P95 %.1f P99 %.1f max %.1f\n",
            costs[999],costs[1899],costs[1979],costs[1999]);
        printf("%u Hz: 100 s in %.2f ms\n",rate,1000.*(end.QuadPart-t.QuadPart)/hz.QuadPart);
        p->stamp -= hz.QuadPart;
        rt->APOProcess(1,&a,1,&b);
        rt->APOProcess(1,&a,1,&b);
        assert(!memcmp(input,output,sizeof(input)));
        in.u32BufferFlags = BUFFER_SILENT;
        rt->APOProcess(1,&a,1,&b);
        assert(out.u32BufferFlags==BUFFER_SILENT);
        config->UnlockForProcess();
        type->Release(); outputType->Release();
    }
    UnmapViewOfFile(p);
    CloseHandle(map);
    CloseHandle(file);
    config->Release(); rt->Release(); effect->Release();
    CoTaskMemFree(mix);
    CoUninitialize();
}
