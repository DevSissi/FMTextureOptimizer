// 仅接收单张 2D 纹理的紧凑完整 mip 链。帧头布局见
// https://github.com/Unity-Technologies/crunch/blob/8708900eca8ec609d279270e72936258f81ddfb7/inc/crn_defs.h
#include "crn_core.h"
#include "crn_console.h"
#include "crn_defs.h"
#include <cstdint>

namespace {
struct Layout {
    int levels = 0;
    int rgbaBytes = 0;
    int blockBytes = 0;
    int rgbaOffset[cCRNMaxLevels];
    int pitch[cCRNMaxLevels];
    int size[cCRNMaxLevels];
    crn_format format;

    bool init(int width, int height, int alpha) {
        if (width < 4 || height < 4 || width > cCRNMaxLevelResolution || height > cCRNMaxLevelResolution ||
            width % 4 || height % 4 || (alpha != 0 && alpha != 1)) return false;
        format = alpha ? cCRNFmtDXT5 : cCRNFmtDXT1;
        while (true) {
            rgbaOffset[levels] = rgbaBytes;
            rgbaBytes += width * height * 4;
            pitch[levels] = (width + 3) / 4 * (alpha ? 16 : 8);
            size[levels] = pitch[levels] * ((height + 3) / 4);
            blockBytes += size[levels++];
            if (width == 1 && height == 1) return true;
            width = width > 1 ? width / 2 : 1;
            height = height > 1 ? height / 2 : 1;
        }
    }
};

// crnd_validate_file 会按文件头声明的长度计算校验值，须先限制长度和各段偏移。
bool valid(const void* data, int size, int width, int height, const Layout& layout) {
    unsigned pos = sizeof(crnd::crn_header) + (layout.levels - 1) * 4;
    if (!data || size <= static_cast<int>(pos)) return false;
    const auto& header = *static_cast<const crnd::crn_header*>(data);
    if (header.m_header_size != pos || header.m_data_size != size || header.m_levels != layout.levels ||
        header.m_width != width || header.m_height != height || header.m_format != layout.format ||
        header.m_faces != 1 || header.m_flags != 0) return false;

    auto palette = [&](const crnd::crn_palette& table, bool used) {
        if (!used) return !table.m_num && !table.m_size && !table.m_ofs;
        if (table.m_ofs != pos || !table.m_size || !table.m_num || table.m_num > cCRNMaxPaletteSize) return false;
        pos += table.m_size;
        return pos < static_cast<unsigned>(size);
    };
    const bool alpha = layout.format == cCRNFmtDXT5;
    if (!palette(header.m_color_endpoints, true) || !palette(header.m_color_selectors, true) ||
        !palette(header.m_alpha_endpoints, alpha) || !palette(header.m_alpha_selectors, alpha) ||
        header.m_tables_ofs != pos || !header.m_tables_size) return false;
    pos += header.m_tables_size;
    if (header.m_level_ofs[0] != pos) return false;
    for (int i = 0; i < layout.levels; ++i) {
        const unsigned offset = header.m_level_ofs[i];
        if (offset < pos || offset >= static_cast<unsigned>(size)) return false;
        pos = offset + 1;
    }
    return crnd::crnd_validate_file(data, size, nullptr);
}

struct Decoder {
    crnd::crnd_unpack_context context;
    ~Decoder() { if (context) crnd::crnd_unpack_end(context); }
};
}

// 由调用方控制并行度。Crunch 的控制台首次初始化非线程安全，且会污染转换器的 JSON 输出。
extern "C" __declspec(dllexport) int fmto_crunch_encode(const uint8_t* rgba, int inputBytes,
        int width, int height, int alpha, int quality, void** data, int* size) {
    if (!data || !size) return 0;
    *data = nullptr;
    *size = 0;
    Layout layout;
    if (!rgba || !layout.init(width, height, alpha) || layout.rgbaBytes != inputBytes ||
        quality < 0 || quality > cCRNMaxQualityLevel) return 0;
    try {
        static const bool initialized = [] {
            crnlib::console::init();
            crnlib::console::disable_output();
            return true;
        }();
        crn_comp_params params;
        params.m_width = width;
        params.m_height = height;
        params.m_levels = layout.levels;
        params.m_format = layout.format;
        params.m_quality_level = quality;
        params.m_num_helper_threads = 0;
        for (int i = 0; i < layout.levels; ++i)
            params.m_pImages[0][i] = reinterpret_cast<const crn_uint32*>(rgba + layout.rgbaOffset[i]);
        crn_uint32 bytes = 0;
        *data = crn_compress(params, bytes);
        *size = static_cast<int>(bytes);
        return *data != nullptr;
    } catch (...) {
        // 上游在 Windows 上通过 RaiseException 报告内部失败，不能跨过托管边界。
        return 0;
    }
}

extern "C" __declspec(dllexport) void fmto_crunch_free(void* data) {
    if (data) crn_free_block(data);
}

extern "C" __declspec(dllexport) int fmto_crunch_decode(const void* data, int size, int width,
        int height, int alpha, void* output, int outputBytes) {
    Layout layout;
    if (!output || !layout.init(width, height, alpha) || layout.blockBytes != outputBytes ||
        !valid(data, size, width, height, layout)) return 0;
    try {
        Decoder decoder{crnd::crnd_unpack_begin(data, size)};
        if (!decoder.context) return 0;
        for (int i = 0; i < layout.levels; ++i) {
            if (!crnd::crnd_unpack_level(decoder.context, &output, layout.size[i], layout.pitch[i], i))
                return 0;
            output = static_cast<uint8_t*>(output) + layout.size[i];
        }
        return 1;
    } catch (...) {
        return 0;
    }
}
