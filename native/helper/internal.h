// Helpers of airpods_native.cpp shared with loopback.cpp.
#ifndef APU_INTERNAL_H
#define APU_INTERNAL_H

#include <windows.h>
#include <stdint.h>
#include <vector>

// CoIncrementMTAUsage once per process (never released), so threads without COM init run as implicit MTA.
HRESULT ensure_mta();
// BTHENUM\DEV_<address> devnode (present only) -> container ID shared by the device's audio endpoints. Throws on a
// CM failure.
bool find_container_id(uint64_t address, GUID& containerId);

int32_t audio_intent(uint64_t btAddress, void** player, bool standby = false);
bool collect_playing(const std::vector<DWORD>& processes, void** players) noexcept;

#endif
