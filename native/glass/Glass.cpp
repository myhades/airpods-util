#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <d3d11_3.h>
#include <dxgi1_3.h>
#include <wrl/client.h>
#include <algorithm>
#include <atomic>
#include <memory>
#include <thread>
#include <chrono>
#include <vector>
#include <mutex>
#include <cmath>
#include "Vertex.h"
#include "Geometry.h"
#include "Prefilter.h"
#include "Horizontal.h"
#include "Material.h"
#include "CloseLens.h"
#include "Pattern.h"
#include "Compare.h"

using Microsoft::WRL::ComPtr;
namespace {
constexpr auto BGRA = DXGI_FORMAT_B8G8R8A8_UNORM;

void check(HRESULT hr) { if (FAILED(hr)) throw hr; }

struct Surface {
    ComPtr<ID3D11Texture2D> texture;
    ComPtr<ID3D11RenderTargetView> target;
    ComPtr<ID3D11ShaderResourceView> source;
    void create(ID3D11Device* device, UINT w, UINT h, DXGI_FORMAT format = BGRA, UINT flags = 0) {
        D3D11_TEXTURE2D_DESC desc{w,h,1,1,format,{1,0},D3D11_USAGE_DEFAULT,
            D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE,0,flags};
        check(device->CreateTexture2D(&desc, nullptr, &texture));
        check(device->CreateRenderTargetView(texture.Get(), nullptr, &target));
        check(device->CreateShaderResourceView(texture.Get(), nullptr, &source));
    }
};

struct Statistics {
    UINT acquired{}, skipped{}, draws{}, timed{};
    double copyUs{}, materialUs{};
    HRESULT status{};
    UINT textureBytes{}, fullscreenFrames{};
};

// GPU timestamps on the diagnostic path only. Never flush or stall a frame waiting for a query.
struct Timing {
    ComPtr<ID3D11Query> disjoint, start, copied, shading, finished;
    bool pending = false;
    void init(ID3D11Device* dev) {
        D3D11_QUERY_DESC q{D3D11_QUERY_TIMESTAMP_DISJOINT,0};
        check(dev->CreateQuery(&q,&disjoint));
        q.Query = D3D11_QUERY_TIMESTAMP;
        for (auto* item : {start.GetAddressOf(), copied.GetAddressOf(), shading.GetAddressOf(), finished.GetAddressOf()}) check(dev->CreateQuery(&q,item));
    }
    void poll(ID3D11DeviceContext* ctx, Statistics& stats) {
        if (!pending) return;
        D3D11_QUERY_DATA_TIMESTAMP_DISJOINT interval{};
        UINT64 a,b,s,c;
        auto get = [ctx](ID3D11Query* q, auto& result) {
            return ctx->GetData(q,&result,sizeof(result),D3D11_ASYNC_GETDATA_DONOTFLUSH) == S_OK;
        };
        if (!get(disjoint.Get(),interval) || !get(start.Get(),a) || !get(copied.Get(),b) || !get(shading.Get(),s) || !get(finished.Get(),c)) return;
        pending = false;
        if (!interval.Disjoint && interval.Frequency && c >= s && b >= a) {
            stats.timed++;
            stats.copyUs += double(b-a) * 1e6 / interval.Frequency;
            stats.materialUs += double(c-s) * 1e6 / interval.Frequency;
        }
    }
};

// UI thread only. The WinUI layout window never reaches the desktop. Present
// a single, premultiplied BGRA capsule on a borderless per-pixel alpha HWND.
struct Layer {
    HWND window{}, hit{};
    using Action = void (__stdcall *)();
    Action click{};
    bool closeHit = false;
    static LRESULT CALLBACK actionProc(HWND hwnd, UINT msg, WPARAM wp, LPARAM lp) {
        auto layer = reinterpret_cast<Layer*>(GetWindowLongPtrW(hwnd,GWLP_USERDATA));
        switch (msg) {
            case WM_MOUSEACTIVATE: return MA_NOACTIVATE;
            case WM_SETCURSOR:
                SetCursor(LoadCursorW(nullptr,MAKEINTRESOURCEW(layer && layer->closeHit ? 32512 : 32649)));
                return TRUE;
            case WM_LBUTTONDOWN: SetCapture(hwnd); return 0;
            case WM_LBUTTONUP: {
                if (GetCapture()!=hwnd) return 0;
                ReleaseCapture();
                RECT rc{};
                POINT pt{short(LOWORD(lp)),short(HIWORD(lp))};
                GetClientRect(hwnd,&rc);
                if (layer && layer->click && PtInRect(&rc,pt)) layer->click();
                return 0;
            }
        }
        return DefWindowProcW(hwnd,msg,wp,lp);
    }

    // The alpha-shaped main HWND consumes clicks without activating. Only
    // the separate circular controls run actions. The badge shadow passes through.
    static LRESULT CALLBACK capsuleProc(HWND hwnd, UINT msg, WPARAM wp, LPARAM lp) {
        if (msg == WM_MOUSEACTIVATE) return MA_NOACTIVATE;
        if (msg == WM_SETCURSOR) { SetCursor(LoadCursorW(nullptr, MAKEINTRESOURCEW(32512))); return TRUE; }
        if (msg >= WM_MOUSEFIRST && msg <= WM_MOUSELAST) return 0;
        return DefWindowProcW(hwnd,msg,wp,lp);
    }
    HRESULT action(Action callback, int centeredDiameter = 0) {
        closeHit = centeredDiameter != 0;
        click = callback;
        if (hit) { DestroyWindow(hit); hit = nullptr; }
        if (!click) return S_OK;
        int diameter = centeredDiameter ? centeredDiameter : ((h-2*rim) * 24 + 26) / 52;
        int left = centeredDiameter ? (w-diameter)/2 : w-(h+diameter)/2;
        hit = CreateWindowExW(WS_EX_LAYERED | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW | WS_EX_TOPMOST,
            L"STATIC",L"",WS_POPUP,origin.x+left,origin.y+(h-diameter)/2,
            diameter,diameter,window,nullptr,GetModuleHandleW(nullptr),nullptr);
        if (!hit) return E_FAIL;
        SetWindowLongPtrW(hit,GWLP_USERDATA,reinterpret_cast<LONG_PTR>(this));
        SetWindowLongPtrW(hit,GWLP_WNDPROC,reinterpret_cast<LONG_PTR>(actionProc));
        HRGN region = CreateEllipticRgn(0,0,diameter,diameter);
        if (!SetWindowRgn(hit,region,FALSE)) DeleteObject(region);
        SetLayeredWindowAttributes(hit,0,1,LWA_ALPHA);
        ShowWindow(hit,SW_SHOWNOACTIVATE);
        return S_OK;
    }
    HDC dc{};
    HBITMAP bitmap{};
    HGDIOBJ original{};
    BYTE* bits{};
    POINT origin{};
    int w{},h{},rim{};
    std::vector<BYTE> content, flat, material;
    float lastScale = -1, lastY = 0, lastFocus = 1;
    int lastAlpha = -1;
    bool visible = false;

    std::unique_ptr<Layer> badge;
    std::vector<BYTE> badgePixels;
    bool badgeDirty = false;
    bool light = false;
    ~Layer() {
        badge.reset();
        if (hit) DestroyWindow(hit);
        if (window) DestroyWindow(window);
        if (original) SelectObject(dc,original);
        if (bitmap) DeleteObject(bitmap);
        if (dc) DeleteDC(dc);
    }
    void init(int x, int y, int width, int height, bool hidden, int border = 0) {
        rim = border;
        w = width; h = height;
        origin = hidden ? POINT{-16000,-16000} : POINT{x,y};
        content.resize(4*w*h);
        flat.resize(4*w*h);
        material.resize(4*w*h);
        // No non-client frame, redirection surface, activation, caption or class shadow.
        window = CreateWindowExW(WS_EX_LAYERED | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW |
            (border ? 0 : WS_EX_TRANSPARENT) | (hidden ? 0 : WS_EX_TOPMOST),L"STATIC",L"",WS_POPUP,
            origin.x,origin.y,w,h,nullptr,nullptr,GetModuleHandleW(nullptr),nullptr);
        if (!window) throw HRESULT(E_FAIL);
        if (border) SetWindowLongPtrW(window,GWLP_WNDPROC,reinterpret_cast<LONG_PTR>(capsuleProc));
        BITMAPINFO info{};
        auto& b = info.bmiHeader;
        b.biSize = sizeof(b); b.biWidth = w; b.biHeight = -h;
        b.biPlanes = 1; b.biBitCount = 32; b.biCompression = BI_RGB;
        dc = CreateCompatibleDC(nullptr);
        if (!dc) throw HRESULT(E_FAIL);
        bitmap = CreateDIBSection(dc,&info,DIB_RGB_COLORS,reinterpret_cast<void**>(&bits),nullptr,0);
        if (!bitmap || !bits) throw HRESULT(E_FAIL);
        original = SelectObject(dc,bitmap);
        if (!original) throw HRESULT(E_FAIL);
    }

    void setInk(const BYTE* ink, bool /*vectorButton*/) {
        // WinUI supplies only the lens interior. The exterior stays transparent.
        int stride = 4*(w-2*rim);
        for (int y=0;y<h-2*rim;++y)
            memcpy(content.data()+4*((y+rim)*w+rim),ink+y*stride,stride);
    }

    void blend(const BYTE* glass) {
        memcpy(material.data(),glass,material.size());
        for (int i=0;i<4*w*h;i+=4) {
            if (light && !content[i+3] && content[i]) {
                for (int c=0;c<3;++c) flat[i+c] = BYTE(std::max(0,glass[i+c]-content[i+c]));
                flat[i+3] = glass[i+3];
                continue;
            }
            unsigned remain = 255-content[i+3];
            for (int c=0;c<4;++c)
                flat[i+c] = BYTE(std::min(255u, content[i+c]+(glass[i+c]*remain+127)/255));
        }
    }

    // Scale ink and the refracting rim, keeping the centre of the lens in
    // desktop coordinates. Scaling a flattened screenshot drags the scene.
    void resize(float zoom, float dy, float focus) {
        if (zoom == 1 && dy == 0) { memcpy(bits,flat.data(),flat.size()); return; }
        memset(bits,0,flat.size());
        float contrast = focus*(2-focus);
        float shade = 1 - .40f*(1-focus);
        for (int y=0;y<h;++y) {
            float v = (y+.5f-h*.5f-dy)/zoom+h*.5f-.5f;
            int y0 = int(floorf(v));
            if (y0 < -1 || y0 >= h) continue;
            float b = v-y0;
            for (int x=0;x<w;++x) {
                float u = (x+.5f-w*.5f)/zoom+w*.5f-.5f;
                int x0 = int(floorf(u));
                if (x0 < -1 || x0 >= w) continue;
                float a = u-x0;
                int dst = (y*w+x)*4;
                int p = (y0*w+x0)*4;
                if (x0<0 || y0<0 || x0+1>=w || y0+1>=h) {
                    // The subpixel fringe has no foreground ink.
                    float coverage = (x0<0 ? a : x0+1>=w ? 1-a : 1) *
                                     (y0<0 ? b : y0+1>=h ? 1-b : 1);
                    p = (std::clamp(y0,0,h-1)*w+std::clamp(x0,0,w-1))*4;
                    for (int c=0;c<4;++c) bits[dst+c] = BYTE(material[p+c]*coverage+.5f);
                    continue;
                }
                auto sample = [&](const BYTE* src, int c) {
                    auto s = src+p+c;
                    return (s[0]*(1-a)+s[4]*a)*(1-b)+(s[4*w]*(1-a)+s[4*w+4]*a)*b;
                };
                float depth = std::min((std::min(u,w-1-u)-rim)*.5f,std::min(v,h-1-v)-rim)/(h-2*rim);
                float anchored = std::clamp((depth-.115f)*9.f,0.f,1.f);
                bool text = focus < 1 && u > .91f*h && u < w-.91f*h;
                auto ink = [&](int c) {
                    float value = sample(content.data(),c);
                    if (text) value *= contrast;
                    return value;
                };
                float remain = 1-ink(3)/255;
                for (int c=0;c<4;++c) {
                    float glass = material[dst+c]*anchored+sample(material.data(),c)*(1-anchored);
                    if (c!=3) glass *= shade;
                    float sign = light && remain == 1 && c != 3 ? -1.f : 1.f;
                    bits[dst+c] = BYTE(std::clamp(sign*ink(c)+glass*remain+.5f,0.f,255.f));
                }
            }
        }
    }
    void present(float zoom, float dy, int alpha, float focus, bool dirty, BYTE* preview) {
        bool resized = dirty || zoom != lastScale || dy != lastY || focus != lastFocus;
        if (resized) resize(zoom,dy,focus);
        if (resized || alpha != lastAlpha) {
            SIZE size{w,h};
            POINT zero{};
            BLENDFUNCTION blendFn{AC_SRC_OVER,0,BYTE(alpha),AC_SRC_ALPHA};
            if (!UpdateLayeredWindow(window,nullptr,&origin,&size,dc,&zero,0,&blendFn,ULW_ALPHA))
                throw HRESULT_FROM_WIN32(GetLastError());
            if (!visible && alpha > 0) {
                ShowWindow(window,SW_SHOWNOACTIVATE);
                visible = true;
            }
            lastScale = zoom; lastY = dy; lastAlpha = alpha; lastFocus = focus;
        }
        if (preview) {
            // The caller owns a buffer sized to the original ink rectangle.
            for (int y=rim;y<h-rim;++y) {
                auto row = bits+4*(y*w+rim);
                for (int i=0;i<4*(w-2*rim);++i) *preview++ = BYTE((row[i]*alpha+127)/255);
            }
        }
    }

    // Separate backing store: the 18 pt button overlaps the bounds of the
    // 235 x 52 pt lens. Keep its shadow out of the refraction capture.
    HRESULT closeBadge(int alpha, Action callback) {
        if (!alpha) { badge.reset(); return S_OK; }
        float dpi = (h-2*rim) / 52.f;
        int side = 2 * int(std::round(15*dpi));
        int left = origin.x + int(std::round(w*.5f - 110.5f*dpi*lastScale)) - side/2;
        int top = origin.y + int(std::round(h*.5f - 19*dpi*lastScale + lastY)) - side/2;
        if (!badge) {
            badge = std::make_unique<Layer>();
            badge->init(left,top,side,side,false);
            SetWindowLongPtrW(badge->window,GWLP_HWNDPARENT,reinterpret_cast<LONG_PTR>(window));
            SetWindowDisplayAffinity(badge->window,WDA_EXCLUDEFROMCAPTURE);
            badgeDirty = true;
        }
        bool redraw = badgeDirty;
        if (redraw) {
            badge->flat = badgePixels;
            badgeDirty = false;
        }
        bool moved = left!=badge->origin.x || top!=badge->origin.y;
        badge->origin = {left,top};
        badge->present(1,0,alpha,1,moved || redraw,nullptr);
        int diameter = int(std::round(18*dpi));
        if (callback != badge->click) return badge->action(callback,diameter);
        if (moved && badge->hit)
            SetWindowPos(badge->hit,nullptr,left+(side-diameter)/2,top+(side-diameter)/2,
                0,0,SWP_NOACTIVATE | SWP_NOZORDER | SWP_NOSIZE);
        return S_OK;
    }
};

struct Renderer {
    ComPtr<IDXGIFactory2> factory;
    ComPtr<IDXGIOutput1> output;
    bool fullscreen = false;
    ComPtr<ID3D11Device> device;
    ComPtr<ID3D11DeviceContext> ctx;
    Layer layer;
    ComPtr<ID3D11Texture2D> staging;
    std::mutex pixels;
    // Measurement only. Each published background carries its sample time.
    std::chrono::steady_clock::time_point sampled{}, published{};
    UINT presentations{};
    double totalAgeUs{}, maximumAgeUs{};
    std::vector<BYTE> background, nextFrame, badgeFrame, nextBadge;
    std::atomic<bool> wantBadge{false};
    bool badgeChanged = false;
    UINT badgeSide{};
    bool changed = false, synthetic = false;
    ComPtr<ID3D11VertexShader> vertex;
    ComPtr<ID3D11PixelShader> geometry, prefilter, horizontal, material, closeLens, pattern;
    ComPtr<ID3D11Buffer> constants;
    ComPtr<ID3D11SamplerState> sampler;
    Surface patch, previous, diffuse, scratch, field, result, badgeResult;
    ComPtr<ID3D11DeviceContext3> submit;
    ComPtr<ID3D11PixelShader> compare;
    ComPtr<ID3D11Query> differences;
    HANDLE completed{};
    Timing timings[6];
    Statistics stats{};
    bool measure = false;
    UINT width, height, pw, ph, dw, dh;
    int rim{};
    float scale;
    RECT crop{};
    void (__stdcall *notify)() = nullptr;
    HANDLE stop{}, wake{};
    UINT refresh = 60;
    std::thread worker;

    ~Renderer() {
        shutdown();
        if (wake) CloseHandle(wake);
        if (stop) CloseHandle(stop);
        if (completed) CloseHandle(completed);
    }

    void shutdown() {
        if (worker.joinable()) {
            SetEvent(stop);
            worker.join();
        }
    }

    void selectOutput(RECT rect) {
        check(CreateDXGIFactory1(IID_PPV_ARGS(&factory)));
        ComPtr<IDXGIAdapter1> adapter;
        DXGI_OUTPUT_DESC desc{};
        for (UINT i=0; !output; ++i) {
            check(factory->EnumAdapters1(i, adapter.ReleaseAndGetAddressOf()));
            for (UINT j=0; ; ++j) {
                ComPtr<IDXGIOutput> current;
                HRESULT hr = adapter->EnumOutputs(j,&current);
                if (hr == DXGI_ERROR_NOT_FOUND) break;
                check(hr);
                check(current->GetDesc(&desc));
                const RECT& r = desc.DesktopCoordinates;
                if (desc.AttachedToDesktop && rect.left >= r.left && rect.top >= r.top &&
                        rect.right <= r.right && rect.bottom <= r.bottom) {
                    check(current.As(&output));
                    break;
                }
            }
        }
        const auto& r = desc.DesktopCoordinates;
        DEVMODEW mode{};
        mode.dmSize = sizeof(mode);
        if (EnumDisplaySettingsW(desc.DeviceName, ENUM_CURRENT_SETTINGS, &mode) && mode.dmDisplayFrequency > 1)
            refresh = std::min<UINT>(mode.dmDisplayFrequency, 240);
        LONG pad = LONG(16 * scale + .5f);
        crop = {std::max(r.left,rect.left-pad),std::max(r.top,rect.top-pad),
            std::min(r.right,rect.right+pad),std::min(r.bottom,rect.bottom+pad)};
        pw = crop.right-crop.left;
        ph = crop.bottom-crop.top;
        RECT client{};
        HWND foreground = GetForegroundWindow();
        if (foreground && foreground != GetShellWindow() && foreground != GetDesktopWindow() &&
            GetClientRect(foreground, &client) && desc.Rotation == DXGI_MODE_ROTATION_IDENTITY) {
            POINT origin{};
            fullscreen = ClientToScreen(foreground, &origin) && origin.x == r.left && origin.y == r.top &&
                client.right == r.right-r.left && client.bottom == r.bottom-r.top;
        }
        D3D_FEATURE_LEVEL level = D3D_FEATURE_LEVEL_11_0;
        check(D3D11CreateDevice(adapter.Get(),D3D_DRIVER_TYPE_UNKNOWN,nullptr,D3D11_CREATE_DEVICE_BGRA_SUPPORT,
            &level,1,D3D11_SDK_VERSION,&device,nullptr,&ctx));
        const float data[] = {float(width),float(height),float(pw),float(ph),
            float(rect.left-crop.left),float(rect.top-crop.top),scale,light ? 1.f : 0.f};
        D3D11_BUFFER_DESC cb{sizeof(data),D3D11_USAGE_IMMUTABLE,D3D11_BIND_CONSTANT_BUFFER,0,0,0};
        D3D11_SUBRESOURCE_DATA init{data,0,0};
        check(device->CreateBuffer(&cb,&init,&constants));
    }

    bool light;
    void init(int x, int y, UINT w, UINT h, bool isLight) {
        if (w < 1 || h < 1 || w > 4096 || h > 1024) throw HRESULT(E_INVALIDARG);
        width = w; height = h; scale = h / 52.f; light = isLight;
        selectOutput({x,y,x+LONG(w),y+LONG(h)});
        // Preserve the capture rectangle, DPI and lens constants. Only the
        // material target and layered HWND need the extra half-point outside.
        rim = int(std::ceil(scale * .5f));
        width += 2*rim;
        height += 2*rim;
        check(device->CreateVertexShader(g_Vertex,sizeof(g_Vertex),nullptr,&vertex));
        check(device->CreatePixelShader(g_Geometry,sizeof(g_Geometry),nullptr,&geometry));
        check(device->CreatePixelShader(g_Prefilter,sizeof(g_Prefilter),nullptr,&prefilter));
        check(device->CreatePixelShader(g_Horizontal,sizeof(g_Horizontal),nullptr,&horizontal));
        check(device->CreatePixelShader(g_Material,sizeof(g_Material),nullptr,&material));
        check(device->CreatePixelShader(g_CloseLens,sizeof(g_CloseLens),nullptr,&closeLens));
        check(device->CreatePixelShader(g_Pattern,sizeof(g_Pattern),nullptr,&pattern));
        D3D11_SAMPLER_DESC sd{};
        sd.Filter = D3D11_FILTER_MIN_MAG_LINEAR_MIP_POINT;
        sd.AddressU = sd.AddressV = sd.AddressW = D3D11_TEXTURE_ADDRESS_CLAMP;
        sd.ComparisonFunc = D3D11_COMPARISON_NEVER;
        check(device->CreateSamplerState(&sd,&sampler));
        patch.create(device.Get(),pw,ph,BGRA,D3D11_RESOURCE_MISC_GDI_COMPATIBLE);
        // Only the broad illumination field is prefiltered. Refracted
        // samples and reflections still read the full desktop patch.
        dw = UINT(std::ceil(pw / std::min(4.f, 2 * scale)));
        dh = UINT(std::ceil(ph / std::min(4.f, 2 * scale)));
        diffuse.create(device.Get(),dw,dh);
        scratch.create(device.Get(),dw,dh);
        field.create(device.Get(),width,height,DXGI_FORMAT_R16G16B16A16_FLOAT);
        ctx->IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
        ctx->VSSetShader(vertex.Get(),nullptr,0);
        ctx->PSSetConstantBuffers(0,1,constants.GetAddressOf());
        ctx->PSSetSamplers(0,1,sampler.GetAddressOf());
        draw(geometry.Get(),field.target.Get(),width,height);
        stats.textureBytes = 4*(pw*ph + 2*dw*dh + 4*width*height); // patch, blur, RGBA16F field and result + staging
    }

    void draw(ID3D11PixelShader* shader, ID3D11RenderTargetView* target, UINT w, UINT h,
              ID3D11ShaderResourceView* a=nullptr, ID3D11ShaderResourceView* b=nullptr,
              ID3D11ShaderResourceView* c=nullptr) {
        D3D11_VIEWPORT viewport{0,0,float(w),float(h),0,1};
        ctx->RSSetViewports(1,&viewport);
        ctx->OMSetRenderTargets(1,&target,nullptr);
        ctx->PSSetShader(shader,nullptr,0);
        ID3D11ShaderResourceView* sources[]{a,b,c};
        ctx->PSSetShaderResources(0,3,sources);
        ctx->Draw(3,0);
        ctx->OMSetRenderTargets(0,nullptr,nullptr);
        ID3D11ShaderResourceView* none[]{nullptr,nullptr,nullptr};
        ctx->PSSetShaderResources(0,3,none);
    }

    void renderBadge() {
        draw(closeLens.Get(),badgeResult.target.Get(),badgeSide,badgeSide,scratch.source.Get(),result.source.Get(),patch.source.Get());
    }

    void render(bool withBadge) {
        draw(prefilter.Get(),diffuse.target.Get(),dw,dh,patch.source.Get());
        draw(horizontal.Get(),scratch.target.Get(),dw,dh,diffuse.source.Get());
        draw(material.Get(),result.target.Get(),width,height,scratch.source.Get(),field.source.Get(),patch.source.Get());
        if (withBadge) renderBadge();
    }
    // Copy only the padded lens area. Avoid changing the game's presentation mode.
    bool sample() {
        ComPtr<IDXGISurface1> surface;
        check(patch.texture.As(&surface));
        HDC dest{};
        check(surface->GetDC(TRUE,&dest));
        HDC screen = GetDC(nullptr);
        BOOL ok = screen && BitBlt(dest,0,0,pw,ph,screen,crop.left,crop.top,SRCCOPY);
        if (screen) ReleaseDC(nullptr,screen);
        check(surface->ReleaseDC(nullptr));
        return ok != FALSE;
    }

    bool identical() {
        // Wait on a GPU event on the capture thread. Never map the desktop or
        // synchronously read pixels. Only a count crosses back to the CPU.
        ctx->Begin(differences.Get());
        draw(compare.Get(),nullptr,pw,ph,patch.source.Get(),previous.source.Get());
        ctx->End(differences.Get());
        submit->Flush1(D3D11_CONTEXT_TYPE_ALL,completed);
        // A busy GPU is not a lost device. Never end capture on a slow frame.
        HANDLE signals[]{stop, completed};
        for (;;) {
            DWORD resultCode = WaitForMultipleObjects(2, signals, FALSE, 250);
            if (resultCode == WAIT_OBJECT_0) return true;
            if (resultCode == WAIT_OBJECT_0+1) break;
            if (resultCode != WAIT_TIMEOUT) throw HRESULT_FROM_WIN32(GetLastError());
            check(device->GetDeviceRemovedReason());
        }
        UINT64 count = 0;
        HRESULT hr = ctx->GetData(differences.Get(),&count,sizeof(count),D3D11_ASYNC_GETDATA_DONOTFLUSH);
        check(hr);
        return hr == S_OK && count == 0;
    }

    void capture() {
        using namespace std::chrono;
        unsigned idle = 0;
        bool lensCurrent = false;
        auto next = steady_clock::now();
        HANDLE events[]{stop, wake};
        // Pace the small background sample separately from the compositor.
        // Skip missed deadlines and sleep interruptibly, without changing system timer resolution.
        while (WaitForSingleObject(stop,0) == WAIT_TIMEOUT) {
            auto now = steady_clock::now();
            if (now < next) {
                LARGE_INTEGER due{};
                due.QuadPart = -std::max<LONGLONG>(1, duration_cast<nanoseconds>(next-now).count()/100);
                if (!SetWaitableTimer(wake,&due,0,nullptr,nullptr,FALSE)) throw HRESULT_FROM_WIN32(GetLastError());
                if (WaitForMultipleObjects(2,events,FALSE,INFINITE) != WAIT_OBJECT_0+1) break;
                now = steady_clock::now();
            }
            auto period = microseconds(1000000 / (idle >= 8 ? std::min<UINT>(refresh, 30) : refresh));
            next += period;
            if (next <= now) next = now + period;
            Timing* timer = nullptr;
            if (measure) {
                for (auto& sample : timings) sample.poll(ctx.Get(),stats);
                auto& slot = timings[stats.draws % 6];
                if (!slot.pending) {
                    timer = &slot;
                    ctx->Begin(timer->disjoint.Get());
                    ctx->End(timer->start.Get());
                }
            }
            if (measure) sampled = steady_clock::now();
            if (!sample()) {
                if (timer) ctx->End(timer->disjoint.Get());
                continue;
            }
            stats.acquired++;
            if (timer) ctx->End(timer->copied.Get());
            // A changing desktop needs only the final material readback.
            // Pay for the pre-shading fence only after consecutive static frames.
            // Refresh on hover even when the last desktop patch was identical.
            bool withBadge = wantBadge.load(std::memory_order_relaxed) || !stats.draws;
            if (!fullscreen && idle >= 3 && (!withBadge || lensCurrent) && identical()) {
                ++idle;
                if (timer) ctx->End(timer->disjoint.Get());
                stats.skipped++;
                continue;
            }
            if (timer) ctx->End(timer->shading.Get());
            render(withBadge);
            lensCurrent = withBadge;
            std::swap(patch,previous);
            if (timer) {
                ctx->End(timer->finished.Get());
                ctx->End(timer->disjoint.Get());
                timer->pending = true;
            }
            bool updated = readMaterial(withBadge);
            stats.draws++;
            if (fullscreen) ++stats.fullscreenFrames;
            if (!updated) { ++idle; ++stats.skipped; continue; }
            if (idle >= 8) next = now + microseconds(1000000 / refresh);
            idle = 0;
            if (notify) notify();
        }
        if (measure) for (auto& sample : timings) sample.poll(ctx.Get(),stats);
    }

    void run() noexcept {
        try { capture(); }
        catch (HRESULT error) { stats.status = error; }
        catch (...) { stats.status = E_FAIL; }
    }

    bool readMaterial(bool withBadge) {
        // Both windows share one staging map and one GPU synchronization.
        ctx->CopySubresourceRegion(staging.Get(),0,0,0,0,result.texture.Get(),0,nullptr);
        if (withBadge)
            ctx->CopySubresourceRegion(staging.Get(),0,width,0,0,badgeResult.texture.Get(),0,nullptr);
        D3D11_MAPPED_SUBRESOURCE mapped{};
        check(ctx->Map(staging.Get(),0,D3D11_MAP_READ,0,&mapped));
        for (UINT y=0;y<height;++y)
            memcpy(nextFrame.data()+y*width*4, static_cast<BYTE*>(mapped.pData)+mapped.RowPitch*y,width*4);
        if (withBadge)
            for (UINT y=0;y<badgeSide;++y)
                memcpy(nextBadge.data()+y*badgeSide*4, static_cast<BYTE*>(mapped.pData)+mapped.RowPitch*y+width*4,badgeSide*4);
        ctx->Unmap(staging.Get(),0);
        std::lock_guard lock(pixels);
        bool newBadge = withBadge && badgeFrame != nextBadge;
        if (!newBadge && background == nextFrame) return false;
        if (newBadge) {
            badgeFrame.swap(nextBadge);
            badgeChanged = true;
        }
        background.swap(nextFrame);
        if (measure) published = sampled;
        changed = true;
        return true;
    }

    void present(const BYTE* foreground, float zoom, float dy, int alpha, float focus, BYTE* preview, bool vectorButton) {
        if (foreground) layer.setInk(foreground,vectorButton);
        bool update;
        std::chrono::steady_clock::time_point stamp{};
        {
            std::lock_guard lock(pixels);
            if (measure && changed) stamp = published;
            update = changed || foreground;
            if (update) layer.blend(background.data());
            if (badgeChanged) {
                layer.badgePixels = badgeFrame;
                layer.badgeDirty = true;
                badgeChanged = false;
            }
            changed = false;
        }
        layer.present(zoom,dy*scale,alpha,focus,update,synthetic ? preview : nullptr);
        if (measure && stamp.time_since_epoch().count()) {
            double us = std::chrono::duration<double,std::micro>(std::chrono::steady_clock::now()-stamp).count();
            ++presentations;
            totalAgeUs += us;
            maximumAgeUs = std::max(maximumAgeUs,us);
        }
    }

    void attach(int x, int y, bool hidden, int test, bool diagnostics) {
        layer.light = light;
        layer.init(x-rim,y-rim,int(width),int(height),hidden,rim);
        synthetic = test != 0;
        background.resize(width*height*4);
        nextFrame.resize(background.size());
        result.create(device.Get(),width,height);
        badgeSide = 2 * UINT(std::round(15 * scale));
        badgeResult.create(device.Get(),badgeSide,badgeSide);
        badgeFrame.resize(badgeSide*badgeSide*4);
        nextBadge.resize(badgeFrame.size());
        stats.textureBytes += 4*badgeSide*(badgeSide+height);
        D3D11_TEXTURE2D_DESC desc{};
        result.texture->GetDesc(&desc);
        desc.Width += badgeSide;
        desc.BindFlags = 0; desc.Usage = D3D11_USAGE_STAGING; desc.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
        check(device->CreateTexture2D(&desc,nullptr,&staging));
        if (test) {
            draw(pattern.Get(),patch.target.Get(),pw,ph);
            if (test == 2) {
                // A white bar crosses the midpoint in the locality regression test.
                ComPtr<ID3D11DeviceContext1> context;
                check(ctx.As(&context));
                D3D11_RECT bar{LONG(pw/2)-16,0,LONG(pw/2)+16,LONG(ph)};
                const float white[]{1,1,1,1};
                context->ClearView(patch.target.Get(),white,&bar,1);
            }
        } else {
            // A neutral capsule remains readable even when the sample is unavailable.
            float grey = light ? .76f : .19f;
            float clear[]{grey,grey,grey,1};
            ctx->ClearRenderTargetView(patch.target.Get(),clear);
        }
        render(true);
        readMaterial(true);
        layer.badgePixels = badgeFrame;
        badgeChanged = false;
        if (test && scale == 2 && width == 472) {
            // The public preview is cropped to the ink bounds. Verify the
            // exterior directly in the premultiplied surface before cropping.
            for (UINT column : {0u,width-1}) {
                auto edge = background.data()+4*((height/2)*width+column);
                if (edge[0] || edge[1] || edge[2] || edge[3] < 115 || edge[3] > 128)
                    throw HRESULT(E_FAIL);
            }
            if (test == 2) {
                // A white spot five pixels inward must light the left rim.
                // A flat overlay or an undisplaced desktop sample fails here.
                ComPtr<ID3D11DeviceContext1> context;
                check(ctx.As(&context));
                LONG sx = x - crop.left, sy = y - crop.top;
                D3D11_RECT spot{sx+2,sy+12,sx+6,sy+16};
                const float white[]{1,1,1,1};
                context->ClearView(patch.target.Get(),white,&spot,1);
                renderBadge();
                readMaterial(true);
                UINT red = 4*(30*badgeSide+14)+2;
                if (badgeFrame[red] < layer.badgePixels[red]+40) throw HRESULT(E_FAIL);
            }
        }
        measure = diagnostics;
        if (measure) for (auto& sample : timings) sample.init(device.Get());
        // Even SRCCOPY can include a layered HWND on a composed desktop.
        // Never feed the last presentation back through the lens.
        if (!test && !SetWindowDisplayAffinity(layer.window, WDA_EXCLUDEFROMCAPTURE)) {
            // Without self-exclusion use live compositor transparency. A
            // single opaque snapshot would freeze the scene behind the HUD.
            for (auto& component : background) component = BYTE((component*3u+2)/5);
            return;
        }
        if (!test) {
            previous.create(device.Get(),pw,ph,BGRA,D3D11_RESOURCE_MISC_GDI_COMPATIBLE);
            stats.textureBytes += 4*pw*ph;
            check(ctx.As(&submit));
            check(device->CreatePixelShader(g_Compare,sizeof(g_Compare),nullptr,&compare));
            D3D11_QUERY_DESC query{D3D11_QUERY_OCCLUSION,0};
            check(device->CreateQuery(&query,&differences));
            completed = CreateEventW(nullptr,FALSE,FALSE,nullptr);
            if (!completed) throw HRESULT(E_OUTOFMEMORY);
            stop = CreateEventW(nullptr,TRUE,FALSE,nullptr);
            wake = CreateWaitableTimerExW(nullptr,nullptr,CREATE_WAITABLE_TIMER_HIGH_RESOLUTION,TIMER_ALL_ACCESS);
            if (!wake) wake = CreateWaitableTimerW(nullptr,FALSE,nullptr);
            if (!stop || !wake) throw HRESULT(E_OUTOFMEMORY);
            worker = std::thread([this] { run(); });
        }
    }

};
}

extern "C" __declspec(dllexport) HRESULT GlassStart(int x, int y, UINT width, UINT height,
        int light, int hidden, int test, int measure, void (__stdcall *notify)(), Renderer** instance) noexcept {
    try {
        auto glass = std::make_unique<Renderer>();
        glass->init(x,y,width,height,light!=0);
        glass->notify = notify;
        glass->attach(x,y,hidden!=0,test,measure!=0);
        *instance = glass.release();
        return S_OK;
    } catch (HRESULT hr) { return hr; } catch (...) { return E_FAIL; }
}

extern "C" __declspec(dllexport) HRESULT GlassAction(Renderer* glass, Layer::Action callback) noexcept {
    return glass->layer.action(callback);
}

extern "C" __declspec(dllexport) HRESULT GlassClose(Renderer* glass, int alpha, Layer::Action callback) noexcept {
    glass->wantBadge.store(alpha > 0,std::memory_order_relaxed);
    try { return glass->layer.closeBadge(alpha,callback); }
    catch (HRESULT hr) { return hr; } catch (...) { return E_FAIL; }
}

extern "C" __declspec(dllexport) UINT GlassTiming(Renderer* glass, double* mean, double* longest) noexcept {
    *mean = glass->totalAgeUs / std::max<UINT>(1,glass->presentations);
    *longest = glass->maximumAgeUs;
    return glass->presentations;
}

extern "C" __declspec(dllexport) void GlassStop(Renderer* glass, Statistics* stats) noexcept {
    glass->shutdown();
    *stats = glass->stats;
    delete glass;
}

extern "C" __declspec(dllexport) HRESULT GlassPresent(Renderer* glass, const BYTE* foreground,
        float scale, float y, int alpha, float focus, BYTE* preview, int vectorButton) noexcept {
    try {
        glass->present(foreground,scale,y,alpha,focus,preview,vectorButton != 0);
        return S_OK;
    } catch (HRESULT hr) { return hr; } catch (...) { return E_FAIL; }
}
