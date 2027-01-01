#include "aacenc_lib.h"
#include <cstring>
#ifdef APU_ELD
#define create apu_eld_create
#define release apu_eld_release
#define encode apu_eld_encode
#endif
#define API extern "C" __declspec(dllexport)
API void release(HANDLE_AACENCODER h) { if(h) aacEncClose(&h); }
API HANDLE_AACENCODER create(){
    HANDLE_AACENCODER h=nullptr;
    AACENC_InfoStruct info{};
    const unsigned char asc[]={0xf8,0xe6,0x50,0x00};
    if(aacEncOpen(&h,0,2) ||
       aacEncoder_SetParam(h,AACENC_AOT,39) ||
       aacEncoder_SetParam(h,AACENC_SAMPLERATE,48000) ||
       aacEncoder_SetParam(h,AACENC_CHANNELMODE,MODE_2) ||
       aacEncoder_SetParam(h,AACENC_BITRATE,256000) ||
       aacEncoder_SetParam(h,AACENC_PEAK_BITRATE,256000) ||
       aacEncoder_SetParam(h,AACENC_GRANULE_LENGTH,480) ||
       aacEncoder_SetParam(h,AACENC_TRANSMUX,TT_MP4_RAW) ||
       aacEncEncode(h,nullptr,nullptr,nullptr,nullptr) ||
       aacEncInfo(h,&info) || info.frameLength!=480 || info.confSize!=4 ||
       memcmp(info.confBuf,asc,4)) { release(h); return nullptr; }
    return h;
}
API int encode(HANDLE_AACENCODER h,short *pcm,unsigned char *au){
    void *p=pcm,*q=au;
    int a=IN_AUDIO_DATA,b=OUT_BITSTREAM_DATA,c=1920,d=1024,e=2,g=1;
    AACENC_BufDesc in{1,&p,&a,&c,&e},out{1,&q,&b,&d,&g};
    AACENC_InArgs args{960,0}; AACENC_OutArgs res{};
    if(!h || aacEncEncode(h,&in,&out,&args,&res) || res.numInSamples!=960)return -1;
    return res.numOutBytes;
}

