#pragma once

#include <algorithm>
#include <array>
#include <cstddef>
#include <cstdint>
#include <vector>

struct Size { int width, height; };
struct Rect { int x, y, width, height; };

inline Rect Whole(Size s) { return {0, 0, s.width, s.height}; }

struct Image {
    const unsigned char* pixels;
    Size size;
    std::size_t pitch;

    const unsigned char* At(int x, int y) const {
        return pixels + static_cast<std::size_t>(y) * pitch + 4 * x;
    }
    Image Crop(Rect r) const { return {At(r.x, r.y), {r.width, r.height}, pitch}; }
};

inline std::vector<unsigned char> TestCard(Size s, unsigned sequence, bool alternate) {
    std::vector<unsigned char> bgra(static_cast<std::size_t>(s.width) * s.height * 4);
    for (int y = 0; y < s.height; ++y) {
        for (int x = 0; x < s.width; ++x) {
            // Combine anisotropic noise, changing checker periods and one-pixel lines.
            std::uint32_t noise = (x * 0x9e3779b1u) ^ (y * 0x85ebca6bu) ^ (sequence * 0xc2b2ae35u);
            noise ^= noise >> 15;
            noise *= 0x27d4eb2du;
            const int checker = (x / (1 + 3 * y / s.height) + y / (1 + 4 * x / s.width)) & 1;
            auto* p = bgra.data() + 4 * (static_cast<std::size_t>(y) * s.width + x);
            p[0] = static_cast<unsigned char>(checker * 144 + (noise & 111u));
            p[2] = static_cast<unsigned char>((noise >> 16) ^ (x + 7 * y));
            if (x == 0 || x == s.width - 1 || (x + 2 * y) % 37 == 0) p[0] = 255;
            if (y == 0 || y == s.height - 1 || (2 * x + y) % 41 == 0) p[2] = 255;
            // Repeat a binary sequence marker at both ends. Green encodes the
            // phase in both halves of every row, even at large reduction ratios.
            if (y < s.height / 12 || y >= s.height - s.height / 12) {
                const unsigned bit = static_cast<unsigned>(x * 12 / s.width);
                p[2] = ((sequence >> bit) & 1u) ? 240 : 16;
            }
            const bool high = (x >= s.width / 2) != alternate;
            p[1] = static_cast<unsigned char>((high ? 192 : 32) + ((noise >> 8) & 31u));
            p[3] = 255;
        }
    }
    return bgra;
}

inline bool SameRgb(const unsigned char* a, const unsigned char* b) {
    return a[0] == b[0] && a[1] == b[1] && a[2] == b[2];
}

struct Metrics {
    std::uint64_t samples{}, absolute{}, squared{};
    unsigned maximum{};
};

struct Coverage {
    int left, right, unit;
    int First() const { return left / unit; }
    int Last() const { return (right - 1) / unit; }
    int Weight(int pixel) const {
        return std::min(right, (pixel + 1) * unit) - std::max(left, pixel * unit);
    }
};

inline Metrics AreaError(Image source, Image preview) {
    const auto area = static_cast<std::uint64_t>(source.size.width) * source.size.height;
    Metrics result;
    for (int y = 0; y < preview.size.height; ++y) {
        const Coverage rows{y * source.size.height, (y + 1) * source.size.height, preview.size.height};
        for (int x = 0; x < preview.size.width; ++x) {
            const Coverage cols{x * source.size.width, (x + 1) * source.size.width, preview.size.width};
            std::array<std::uint64_t, 3> sums{};
            for (int sy = rows.First(); sy <= rows.Last(); ++sy) {
                const auto weightY = static_cast<std::uint64_t>(rows.Weight(sy));
                for (int sx = cols.First(); sx <= cols.Last(); ++sx) {
                    const auto weight = weightY * cols.Weight(sx);
                    const auto* pixel = source.At(sx, sy);
                    for (int c = 0; c < 3; ++c) sums[c] += weight * pixel[c];
                }
            }
            const auto* pixel = preview.At(x, y);
            for (int c = 0; c < 3; ++c) {
                // Exact rational coverage in both axes, rounded once to RGB8.
                const unsigned wanted = static_cast<unsigned>((sums[c] + area / 2) / area);
                const auto error = static_cast<unsigned>(std::max<unsigned>(wanted, pixel[c]) -
                    std::min<unsigned>(wanted, pixel[c]));
                ++result.samples;
                result.absolute += error;
                result.squared += error * error;
                result.maximum = std::max(result.maximum, error);
            }
        }
    }
    return result;
}
