#pragma once
#include <algorithm>
#include <cmath>
#include <cstring>
#include <immintrin.h>

// Fixed stereo field. The FFT observes only the past; the audio path is a
// causal time-varying sum/difference FIR plus a separate diffuse room send.
class FixedField {
    static constexpr unsigned N=256, H=128, mask=N-1;
    struct Z {
        float x,y;
        Z operator+(Z b) const noexcept { return {x+b.x,y+b.y}; }
        Z operator-(Z b) const noexcept { return {x-b.x,y-b.y}; }
        Z operator*(float v) const noexcept { return {x*v,y*v}; }
        Z operator*(Z b) const noexcept { return {x*b.x-y*b.y,y*b.x+x*b.y}; }
        Z conj() const noexcept { return {x,-y}; }
        float power() const noexcept { return x*x+y*y; }
    };
    struct Band { Z sum, diff, center; };
    static constexpr Band table[] = {
        // 250 Hz anchors fitted by tools/fit-fixed.py, generic profile only.
#include "FixedBands.inc"
    };
    struct Energy { float mid, side, cross; };
    struct Kernel {
        alignas(16) float m[N],s[N];
    };
    // Incremental gains for L, coherent center and R to each ear.
    struct Response { Z path[6]; };
    static constexpr Response directions[][H+1] = {
#include "Directions.inc"
    };
    Response rotation[H+1]{};
    bool moving{}, crossActive{}, crossTail{};
    float lastYaw{},lastPitch{};
    Z crossSpectrum[N];
    Z roots[N], work[N];
    float window[N],taper[N];
    Band curves[H+1];
    unsigned reversed[N];
    float roomPole{},damping{},sidePole{};
    // The floating point field can exceed unity. Reserve headroom for
    // consistently hot input, without riding every beat or changing the
    // room send. Both envelopes control ONE gain after the stereo sum.
    struct OutputLevel {
        float rise{},fall{},release{};
        unsigned interval{};
        struct State {
            float peak,program,reduction,left,right;
            unsigned samples;
        };
        void prepare(unsigned hz) noexcept {
            interval=hz/100;
            rise=1-std::exp(-1.f/(.045f*hz));
            fall=1-std::exp(-1.f/(2.4f*hz));
            release=std::exp(-1.f/(.005f*hz));
        }
        void apply(State& s,float input,float& l,float& r) const noexcept {
            s.peak=std::max(s.peak,input);
            // Reserve about 3.3 dB only for sustained, full-scale input.
            float target=std::max(0.f,1.46f*s.peak-1);
            s.program+=(target-s.program)*(target>s.program ? rise : fall);
            if (s.program<1.e-7f) s.program=0;
            if (++s.samples==interval) { s.samples=0; s.peak=0; }
            float peak=std::max(std::abs(l),std::abs(r));
            // Leave extra space on steep edges for intersample peaks. This
            // causal estimate does not guarantee a true-peak ceiling.
            float slew=std::max(std::abs(l-s.left),std::abs(r-s.right));
            s.left=l;
            s.right=r;
            float ceiling=.94f-std::min(.20f,.2f*slew);
            s.reduction=s.reduction>1.e-7f ? s.reduction*release : 0;
            if (peak>ceiling) s.reduction=std::max(s.reduction,1-ceiling/peak);
            float gain=std::min(1-s.reduction,1/(1+s.program));
            l*=gain;
            r*=gain;
        }
    } level;
    struct Section {
        double b0,b1,b2,a1,a2;
        // (s^2 + p*s + q)/(s^2 + r*s + t), s normalized to 145 Hz.
        void prepare(double k,double p,double q,double r,double t) noexcept {
            double norm=1/(1+r*k+t*k*k);
            b0=(1+p*k+q*k*k)*norm;
            b1=2*(q*k*k-1)*norm;
            b2=(1-p*k+q*k*k)*norm;
            a1=2*(t*k*k-1)*norm;
            a2=(1-r*k+t*k*k)*norm;
        }
        float apply(float in,double* history) const noexcept {
            double y=b0*in+history[0];
            history[0]=b1*in-a1*y+history[1];
            history[1]=b2*in-a2*y;
            if (std::abs(history[0])+std::abs(history[1])<1.e-19) history[0]=history[1]=0;
            return float(y);
        }
    } bass,focusBass;
    float hp0{},hp1{},hp2{};
    struct Diffuser {
        float line[512];
        float scatter(unsigned now,unsigned length,float x,float g) noexcept {
            float y=line[(now-length)&511]-x*g;
            float next=x+g*y;
            line[now&511]=std::abs(next)>1.e-19f ? next : 0;
            return y;
        }
    };
    struct State {
        float mid[2*N],side[2*N];
        Kernel fir,delta,crossFir,crossDelta;
        Energy history[H+1];
        unsigned count;
        // Eight scattering paths. Four orthogonal sign patterns for the
        // stereo sends and returns; the loop matrix is a Householder reflection.
        float lines[8][1024], low[8];
        unsigned pos[8];
        float earlyL[512],earlyR[512];
        double lf[4];
        float sideLow,roomMid,roomSide;
        OutputLevel::State output;
        Diffuser diffuser[4];
        float warmMid,warmSide,hpA,hpB,hpC,hpD;
    } state{};
    unsigned lengths[8]{}, early[4]{}, diffuse[4]{};
    unsigned rate{};
    void fft() noexcept {
        for (unsigned i=0;i<N;++i)
            if (i<reversed[i]) std::swap(work[i],work[reversed[i]]);
        for (unsigned size=2;size<=N;size*=2) {
            unsigned half=size/2, step=N/size;
            for (unsigned k=0;k<N;k+=size) {
                for (unsigned j=0;j<half;++j) {
                    Z a=work[k+j],b=work[k+j+half]*roots[step*j];
                    work[k+j]=a+b;
                    work[k+j+half]=a-b;
                }
            }
        }
    }
    void update(bool initial) noexcept {
        auto& st=state;
        if (!initial) {
            unsigned offset=(0u-st.count)&mask;
            for (unsigned j=0;j<N;++j) {
                // Stored newest first. Relative real cross power is invariant
                // under time reversal. Pack two real transforms into one.
                work[j]={st.mid[offset+j]*window[j],st.side[offset+j]*window[j]};
            }
            fft();
            for(unsigned k=0;k<=H;++k) {
                Z a=work[k], b=work[(N-k)&mask].conj();
                Z m=(a+b)*.5f,d=a-b,s={d.y*.5f,-d.x*.5f};
                auto& e=st.history[k];
                float decay=.78f;
                e={e.mid*decay+m.power(), e.side*decay+s.power(),
                   e.cross*decay+2*(m.x*s.x+m.y*s.y)};
                if (e.mid+e.side<1.e-24f) e={};
            }
        }
        for(unsigned k=0;k<=H;++k) {
            auto& e=st.history[k];
            const auto& a=st.history[k ? k-1 : k];
            const auto& b=st.history[k==H ? k : k+1];
            float mid=e.mid+.25f*(a.mid+b.mid),side=e.side+.25f*(a.side+b.side);
            float cross=e.cross+.25f*(a.cross+b.cross);
            float inv=1.f/(mid+side+1.e-18f);
            float corr=(mid-side)*inv, balance=std::abs(cross)*inv;
            // Separate focused panning, in-phase center and diffuse energy.
            // Fixed virtual front speakers collapse to sum/difference kernels.
            float focus=std::min(1.f,std::sqrt(corr*corr+balance*balance));
            float pan=std::max(0.f,corr)/(focus+balance+1.e-8f);
            float c=pan*pan, lateral=1-c*c;
            float ambient=1-focus;
            float gm=lateral*focus+1.15f*ambient;
            float gc=c*focus+.10f*ambient;
            // Partially coherent bands contain less lateral program than
            // independent speakers. Preserve the hard-pan and pure side limits.
            float gs=1-.12f*std::abs(corr)+.10f*ambient-.24f*c*ambient;
            if (k==0) {
                // Bass belongs to the common field. Keep the sum gain stable
                // when a vocal and a centered bass note occupy the same bin.
                float mono=std::max(0.f,corr);
                gc=mono;
                gm=(1-mono)*(1+.12f*ambient);
            }
            if(mid+side<1.e-17f) { gm=.68f;gc=.41f;gs=1; }
            const auto& curve=curves[k];
            Z m=curve.sum*gm+curve.center*gc;
            Z s=curve.diff*gs;
            if (moving) {
                const auto& g=rotation[k].path;
                Z u=(g[0]+g[4])*gm+g[2]*gc;
                Z v=(g[1]+g[5])*gm+g[3]*gc;
                Z aSide=(g[0]-g[4])*gs;
                Z bSide=(g[1]-g[5])*gs;
                m=m+(u+v)*.5f;
                s=s+(aSide-bSide)*.5f;
                Z ms=(u-v)*.5f, sm=(aSide+bSide)*.5f;
                crossSpectrum[k]={ms.x-sm.y,-ms.y-sm.x};
                if(k && k<H) crossSpectrum[N-k]={ms.x+sm.y,ms.y-sm.x};
            }
            // Inverse via conjugation. Pack the two real FIRs together.
            work[k]={m.x-s.y,-m.y-s.x};
            if(k && k<H) work[N-k]={m.x+s.y,m.y-s.x};
        }
        build(st.fir,st.delta,initial);
        if (moving || crossActive) {
            if (moving) std::memcpy(work,crossSpectrum,sizeof work);
            else std::fill_n(work,N,Z{});
            build(st.crossFir,st.crossDelta,initial);
        }
        crossTail=crossActive && !moving;
        crossActive=moving;
    }
    void build(Kernel& fir,Kernel& delta,bool initial) noexcept {
        fft();
        for(unsigned j=0;j<N;++j) {
            auto z=work[(j-delay)&mask];
            float m=z.x*taper[j],s=-z.y*taper[j];
            if (initial) { fir.m[j]=m; fir.s[j]=s; }
            delta.m[j]=(m-fir.m[j])/H;
            delta.s[j]=(s-fir.s[j])/H;
        }
    }
    static float dot(const float* x,float* fir,const float* slope) noexcept {
        __m128 sum=_mm_setzero_ps();
        for(unsigned j=0;j<N;j+=4) {
            auto h=_mm_add_ps(_mm_load_ps(fir+j),_mm_load_ps(slope+j));
            _mm_store_ps(fir+j,h);
            sum=_mm_add_ps(sum,_mm_mul_ps(h,_mm_loadu_ps(x+j)));
        }
        sum=_mm_add_ps(sum,_mm_movehl_ps(sum,sum));
        return _mm_cvtss_f32(_mm_add_ss(sum,_mm_shuffle_ps(sum,sum,0x55)));
    }
    void room(float m,float s,float& l,float& r) noexcept {
        auto& st=state;
        st.roomMid+=roomPole*(m-st.roomMid);
        st.roomSide+=roomPole*(s-st.roomSide);
        m-=st.roomMid;
        s-=st.roomSide;
        unsigned i=st.count;
        st.earlyL[i&511]=m+s;
        st.earlyR[i&511]=m-s;
        l+=.024f*st.earlyR[(i-early[0])&511]-.022f*st.earlyL[(i-early[3])&511];
        r+=.024f*st.earlyL[(i-early[1])&511]-.022f*st.earlyR[(i-early[2])&511];
        float sum=0,left=0,right=0;
        for(unsigned j=0;j<8;++j) {
            float v=st.lines[j][st.pos[j]];
            sum+=v;
            left+=(j&2)?-v:v;
            right+=(j&4)?-v:v;
        }
        for(unsigned j=0;j<8;++j) {
            unsigned p=st.pos[j];
            float v=st.lines[j][p]-.25f*sum;
            float lp=st.low[j]+.45f*(v-st.low[j]);
            st.low[j]=std::abs(lp)>1.e-19f ? lp:0;
            float send=(j&1)?m-s:m+s;
            float w=send+.52f*v+.18f*st.low[j];
            st.lines[j][p]=std::abs(w)>1.e-19f ? w:0;
            st.pos[j]=(p+1==lengths[j])?0:p+1;
        }
        // Spread the first returns over 10-40 ms without delaying direct sound.
        left=st.diffuser[0].scatter(i,diffuse[0],left,.56f);
        left=st.diffuser[1].scatter(i,diffuse[1],left,-.63f);
        right=st.diffuser[2].scatter(i,diffuse[2],right,-.57f);
        right=st.diffuser[3].scatter(i,diffuse[3],right,.62f);
        float common=.5f*(left+right),width=.5f*(left-right);
        // Preserve coherent bass. The lateral field builds in the lower mids.
        float wide=hp0*width+st.hpA;
        st.hpA=-2*hp0*width-hp1*wide+st.hpB;
        st.hpB=hp0*width-hp2*wide;
        float high=hp0*wide+st.hpC;
        st.hpC=-2*hp0*wide-hp1*high+st.hpD;
        st.hpD=hp0*wide-hp2*high;
        if (std::abs(st.hpA)+std::abs(st.hpB)<1.e-19f) st.hpA=st.hpB=0;
        if (std::abs(st.hpC)+std::abs(st.hpD)<1.e-19f) st.hpC=st.hpD=0;
        st.warmMid+=damping*(common-st.warmMid);
        st.warmSide+=damping*(high-st.warmSide);
        if (std::abs(st.warmMid)<1.e-19f) st.warmMid=0;
        if (std::abs(st.warmSide)<1.e-19f) st.warmSide=0;
        float diffuseMid=.046f*common+.024f*st.warmMid;
        float diffuseSide=.043f*high+.031f*st.warmSide;
        l+=diffuseMid+diffuseSide;
        r+=diffuseMid-diffuseSide;
    }
public:
    static constexpr unsigned delay=32;
    void prepare(unsigned hz) noexcept {
        if (rate==hz) return;
        rate=hz;
        constexpr unsigned taps[8]={557,619,673,727,797,857,929,1009};
        constexpr unsigned walls[4]={257,269,425,443};
        constexpr unsigned scatter[4]={211,331,173,383};
        for(unsigned j=0;j<8;++j) lengths[j]=(taps[j]*hz+24000)/48000;
        for(unsigned j=0;j<4;++j) early[j]=(walls[j]*hz+24000)/48000;
        for(unsigned j=0;j<4;++j) diffuse[j]=(scatter[j]*hz+24000)/48000;
        constexpr float pi=3.14159265f;
        // A short FIR cannot resolve low-bass phase. Two stable sections
        // fitted to the generic moving-source scene, no block lookahead.
        double warp=std::tan(3.141592653589793*145/hz);
        bass.prepare(warp,-.343,0,.294,.012);
        focusBass.prepare(warp,.860,.993,.485,.636);
        sidePole=1-std::exp(-2*pi*112/hz);
        roomPole=1-std::exp(-2*pi*145/hz);
        damping=1-std::exp(-2*pi*1300/hz);
        float cut=std::tan(pi*291/hz);
        hp0=1/(1+cut/1.35f+cut*cut);
        hp1=2*(cut*cut-1)*hp0;
        hp2=(1-cut/1.35f+cut*cut)*hp0;
        level.prepare(hz);
        for(unsigned j=0;j<N;++j) {
            float angle=2*pi*j/N;
            roots[j]={std::cos(angle),-std::sin(angle)};
            window[j]=.5f-.5f*roots[j].x;
            float edge=std::min({1.f,j/16.f,(N-1-j)/36.f});
            taper[j]=(.5f-.5f*std::cos(pi*edge))/N;
            unsigned rev=0;
            for(unsigned b=0;b<8;++b) rev=(rev<<1)|((j>>b)&1);
            reversed[j]=rev;
        }
        for(unsigned k=0;k<=H;++k) {
            float freq=float(k*hz)/N, bin=std::min(freq/250.f,58.f);
            unsigned i=std::min(unsigned(bin),57u);
            float t=bin-i, dry=std::clamp((freq-14500)/4500,0.f,1.f);
            auto interp=[&](Z a,Z b) {
                Z z=a+(b-a)*t;
                // Unmeasured top octave: smoothly return to a dry signal.
                if (dry>0) {
                    float amp=std::sqrt(z.power())*(1-dry)+dry;
                    float angle=std::atan2(z.y,z.x)*(1-dry);
                    z={amp*std::cos(angle),amp*std::sin(angle)};
                }
                return z;
            };
            auto a=table[i],b=table[i+1];
            curves[k]={interp(a.sum,b.sum),interp(a.diff,b.diff),interp(a.center,b.center)};
            // Correct for the finite aperture in the existing speaker basis.
            if (k==0) curves[k].center={1.11f,0};
            if (k==1) {
                curves[k].center={.807f,-.019f};
                curves[k].sum={.874f,.186f};
                curves[k].diff=curves[k].diff*1.11f;
            }
            if (k==2) {
                curves[k].center={.82f,.232f};
                curves[k].diff=curves[k].diff*1.22f;
            }
            if (k>=4 && k<=10) curves[k].diff=curves[k].diff*1.035f;
        }
        reset();
    }
    // Signed source angles in radians. Fit each axis independently and
    // bound compound rotations to the measured angular envelope.
    void direction(float yaw,float pitch) noexcept {
        // Prediction can cross +/-pi before the next sensor sample. Outside
        // the measured field, let the lateral cue fall back to zero behind
        // the head. Preserve all frontal measurements; no rear HRTF was fitted.
        constexpr float side = 81.f * 3.14159265f / 180.f;
        if (std::abs(yaw) > side) {
            float wrapped = std::remainder(yaw, 2.f * 3.14159265f);
            float rear = std::max(0.f, 3.14159265f - std::abs(wrapped));
            yaw = std::copysign(std::min(side, rear), wrapped);
        }
        if (yaw==lastYaw && pitch==lastPitch) return;
        lastYaw=yaw; lastPitch=pitch;
        moving=yaw!=0 || pitch!=0;
        if(!moving) return;
        float x=std::abs(yaw)*57.29578f, y=std::abs(pitch)*57.29578f;
        constexpr float angles[]={0,24,37,53,63,81};
        unsigned hi=1;
        while(hi<5 && x>angles[hi]) ++hi;
        float tx=std::min(1.f,(x-angles[hi-1])/(angles[hi]-angles[hi-1]));
        unsigned base=pitch>=0 ? 5 : 7;
        float first=base==5 ? 27.f : 31.f, last=base==5 ? 63.f : 54.f;
        float ty=std::min(1.f,y/first);
        float blend=std::clamp((y-first)/(last-first),0.f,1.f);
        float scale=1.f/std::max(1.f,std::hypot(std::min(x/37,1.f),ty));
        for(unsigned k=0;k<=H;++k) {
            float bin=float(k*rate)/48000;
            unsigned i=std::min(H-1,unsigned(bin));
            float f=bin-i;
            for(unsigned a=0;a<6;++a) {
                auto at=[&](unsigned idx,unsigned ear) {
                    const auto* row=directions[idx];
                    Z z=row[i].path[ear];
                    return z+(row[i+1].path[ear]-z)*f;
                };
                unsigned ear=yaw<0 ? 5-a : a;
                Z low=hi==1 ? Z{} : at(hi-2,ear);
                Z horizontal=low+(at(hi-1,ear)-low)*tx;
                Z vertical=at(base,a)*(ty-blend)+at(base+1,a)*blend;
                // Lateral energy was over-separated on moving
                // stereo material, especially below 1 kHz and above 6 kHz.
                float weight=.94f-.11f*std::clamp((6-bin)/3,0.f,1.f)
                    -.14f*std::clamp((bin-30)/12,0.f,1.f);
                // Preserve the independently calibrated coherent center.
                if (a==2 || a==3) weight=1;
                rotation[k].path[a]=(horizontal*weight+vertical)*scale;
            }
        }
    }
    void reset() noexcept {
        moving=crossActive=crossTail=false;
        lastYaw=lastPitch=0;
        std::memset(&state,0,sizeof state);
        if(rate) update(true);
    }
    void renderField(float a,float b,float& l,float& r) noexcept {
        auto& st=state;
        // Never feed non-finite mixer data into recursive room/shelf state.
        if (!(std::abs(a)<=32.f)) a=0;
        if (!(std::abs(b)<=32.f)) b=0;
        float m=(a+b)*.5f,s=(a-b)*.5f;
        unsigned offset=(0u-st.count)&mask;
        st.mid[offset]=st.mid[offset+N]=m;
        st.side[offset]=st.side[offset+N]=s;
        if((st.count&(H-1))==H-1) update(false);
        float x=dot(st.mid+offset,st.fir.m,st.delta.m);
        float y=dot(st.side+offset,st.fir.s,st.delta.s);
        float sideToMid=0,midToSide=0;
        if (crossActive || crossTail) {
            midToSide=dot(st.mid+offset,st.crossFir.m,st.crossDelta.m);
            sideToMid=dot(st.side+offset,st.crossFir.s,st.crossDelta.s);
        }
        x=focusBass.apply(bass.apply(x,st.lf),st.lf+2);
        st.sideLow+=sidePole*(y-st.sideLow);
        if (std::abs(st.sideLow)<1.e-19f) st.sideLow=0;
        y-=.82f*st.sideLow;
        if (std::abs(st.roomMid)+std::abs(st.roomSide)<1.e-19f)
            st.roomMid=st.roomSide=0;
        l=x+y; r=x-y;
        l+=sideToMid+midToSide; r+=sideToMid-midToSide;
        room(x,y,l,r);
        ++st.count;
    }
    void sample(float a,float b,float& l,float& r) noexcept {
        renderField(a,b,l,r);
        float peak=std::max(std::abs(a),std::abs(b));
        level.apply(state.output,peak<=32.f ? peak : 0,l,r);
    }
};
