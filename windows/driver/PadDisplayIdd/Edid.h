#pragma once

#include <stdint.h>

// Builds a 128-byte EDID 1.4 block named "PadDisplay" whose preferred detailed timing is width x height @ hz.
void PadDisplayBuildEdid(uint8_t edid[128], uint32_t width, uint32_t height, uint32_t hz);

// Reads the preferred detailed timing back out of an EDID produced by PadDisplayBuildEdid.
bool PadDisplayReadDetailedTiming(const uint8_t* edid, uint32_t size, uint32_t* width, uint32_t* height, uint32_t* hz);
