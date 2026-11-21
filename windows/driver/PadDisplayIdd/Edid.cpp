#include "Edid.h"

#include <cmath>
#include <cstring>

namespace
{
    void WriteTextDescriptor(uint8_t* d, uint8_t tag, const char* text)
    {
        memset(d, 0, 18);
        d[3] = tag;
        size_t n = strlen(text);
        if (n > 13)
        {
            n = 13;
        }
        memcpy(d + 5, text, n);
        if (n < 13)
        {
            d[5 + n] = 0x0A;
        }
        for (size_t i = n + 1; i < 13; ++i)
        {
            d[5 + i] = 0x20;
        }
    }

    void WriteDetailedTiming(uint8_t* d, uint32_t ha, uint32_t va, uint32_t hz)
    {
        const uint32_t hBlank = 160;
        const uint32_t hFront = 48;
        const uint32_t hSync = 32;
        const double vBlankFloat = (460.0 * hz * va) / (1000000.0 - 460.0 * hz);
        uint32_t vBlank = static_cast<uint32_t>(std::ceil(vBlankFloat));
        if (vBlank < 6)
        {
            vBlank = 6;
        }
        const uint32_t vFront = 3;
        const uint32_t vSync = 6;
        const uint32_t hTotal = ha + hBlank;
        const uint32_t vTotal = va + vBlank;
        const double clock10k = (static_cast<double>(hTotal) * vTotal * hz) / 10000.0;
        uint32_t pixelClock = static_cast<uint32_t>(std::llround(clock10k));
        if (pixelClock > 65535)
        {
            pixelClock = 65535;
        }

        const uint32_t hMm = ha;
        const uint32_t vMm = va;

        memset(d, 0, 18);
        d[0] = static_cast<uint8_t>(pixelClock & 0xFF);
        d[1] = static_cast<uint8_t>((pixelClock >> 8) & 0xFF);
        d[2] = static_cast<uint8_t>(ha & 0xFF);
        d[3] = static_cast<uint8_t>(hBlank & 0xFF);
        d[4] = static_cast<uint8_t>(((ha >> 8) << 4) | ((hBlank >> 8) & 0x0F));
        d[5] = static_cast<uint8_t>(va & 0xFF);
        d[6] = static_cast<uint8_t>(vBlank & 0xFF);
        d[7] = static_cast<uint8_t>(((va >> 8) << 4) | ((vBlank >> 8) & 0x0F));
        d[8] = static_cast<uint8_t>(hFront & 0xFF);
        d[9] = static_cast<uint8_t>(hSync & 0xFF);
        d[10] = static_cast<uint8_t>(((vFront & 0x0F) << 4) | (vSync & 0x0F));
        d[11] = static_cast<uint8_t>(((hFront >> 8) << 6) | ((hSync >> 8) << 4) | ((vFront >> 4) << 2) | ((vSync >> 4) & 0x03));
        d[12] = static_cast<uint8_t>(hMm & 0xFF);
        d[13] = static_cast<uint8_t>(vMm & 0xFF);
        d[14] = static_cast<uint8_t>(((hMm >> 8) << 4) | ((vMm >> 8) & 0x0F));
        d[17] = 0x1A;
    }
}

void PadDisplayBuildEdid(uint8_t edid[128], uint32_t width, uint32_t height, uint32_t hz)
{
    memset(edid, 0, 128);
    const uint8_t header[8] = { 0x00, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0x00 };
    memcpy(edid, header, 8);

    // Manufacturer "PDD"
    edid[8] = 0x40;
    edid[9] = 0x84;
    edid[10] = 0x01;
    edid[11] = 0x00;
    edid[12] = 0x01;
    edid[16] = 1;
    edid[17] = 36; // 2026
    edid[18] = 1;
    edid[19] = 4;
    edid[20] = 0xA5;
    uint32_t cmW = width / 10;
    uint32_t cmH = height / 10;
    if (cmW == 0) cmW = 1;
    if (cmH == 0) cmH = 1;
    if (cmW > 255) cmW = 255;
    if (cmH > 255) cmH = 255;
    edid[21] = static_cast<uint8_t>(cmW);
    edid[22] = static_cast<uint8_t>(cmH);
    edid[23] = 0x78;
    edid[24] = 0x06;

    const uint8_t chroma[10] = { 0xEE, 0x91, 0xA3, 0x54, 0x4C, 0x99, 0x26, 0x0F, 0x50, 0x54 };
    memcpy(edid + 25, chroma, 10);
    for (int i = 0; i < 8; ++i)
    {
        edid[38 + i * 2] = 0x01;
        edid[39 + i * 2] = 0x01;
    }

    WriteDetailedTiming(edid + 54, width, height, hz);
    WriteTextDescriptor(edid + 72, 0xFC, "PadDisplay");
    WriteTextDescriptor(edid + 90, 0xFF, "PD0001");

    uint8_t* range = edid + 108;
    memset(range, 0, 18);
    range[3] = 0xFD;
    range[5] = 50;
    range[6] = 76;
    range[7] = 30;
    range[8] = 200;
    range[9] = 40;
    range[10] = 0x01;
    range[11] = 0x0A;
    for (int i = 12; i < 18; ++i)
    {
        range[i] = 0x20;
    }

    uint32_t sum = 0;
    for (int i = 0; i < 127; ++i)
    {
        sum += edid[i];
    }
    edid[127] = static_cast<uint8_t>((256 - (sum & 0xFF)) & 0xFF);
}

bool PadDisplayReadDetailedTiming(const uint8_t* edid, uint32_t size, uint32_t* width, uint32_t* height, uint32_t* hz)
{
    if (edid == nullptr || size < 128 || width == nullptr || height == nullptr || hz == nullptr)
    {
        return false;
    }

    const uint8_t* d = edid + 54;
    const uint32_t ha = d[2] | (((d[4] >> 4) & 0x0F) << 8);
    const uint32_t hBlank = d[3] | ((d[4] & 0x0F) << 8);
    const uint32_t va = d[5] | (((d[7] >> 4) & 0x0F) << 8);
    const uint32_t vBlank = d[6] | ((d[7] & 0x0F) << 8);
    const uint32_t clock10k = d[0] | (d[1] << 8);
    if (ha < 640 || va < 480 || clock10k == 0)
    {
        return false;
    }

    const uint32_t hTotal = ha + hBlank;
    const uint32_t vTotal = va + vBlank;
    const uint32_t refresh = static_cast<uint32_t>((static_cast<uint64_t>(clock10k) * 10000ull) / (static_cast<uint64_t>(hTotal) * vTotal));
    *width = ha;
    *height = va;
    *hz = refresh == 0 ? 60 : refresh;
    return true;
}
