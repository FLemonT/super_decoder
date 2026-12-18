#include <stdint.h>
#include <stddef.h>

#if defined(_WIN32)
#define SD_API __declspec(dllexport)
#else
#define SD_API
#endif

#if defined(_M_IX86) || defined(__i386__)
#define SD_CDECL __cdecl
#else
#define SD_CDECL
#endif

#define SD_MAX_HALFBAND_PAIRS 0x0FFFFFFF

/*
 * Native kernels for the streaming half-band decimator and polyphase
 * resampler. All buffers are supplied by the caller; no CRT, heap, or
 * large stack storage is used.
 */

/* ------------------------------------------------------------------------- */
/* Vectorizable dot products                                                 */
/* ------------------------------------------------------------------------- */

#if defined(__clang__)
#pragma clang fp reassociate(on)
#endif

static inline float sd_dot_product(const float *restrict a,
                                   const float *restrict b,
                                   int32_t n)
{
    float s0 = 0.0f, s1 = 0.0f, s2 = 0.0f, s3 = 0.0f;
    float s4 = 0.0f, s5 = 0.0f, s6 = 0.0f, s7 = 0.0f;
    int32_t i = 0;
    int32_t limit = n - 8;

    for (; i <= limit; i += 8) {
        s0 += a[i + 0] * b[i + 0];
        s1 += a[i + 1] * b[i + 1];
        s2 += a[i + 2] * b[i + 2];
        s3 += a[i + 3] * b[i + 3];
        s4 += a[i + 4] * b[i + 4];
        s5 += a[i + 5] * b[i + 5];
        s6 += a[i + 6] * b[i + 6];
        s7 += a[i + 7] * b[i + 7];
    }

    float sum = ((s0 + s1) + (s2 + s3)) + ((s4 + s5) + (s6 + s7));
    for (; i < n; ++i) {
        sum += a[i] * b[i];
    }

    return sum;
}

static inline void sd_dot_product2(const float *restrict a,
                                   const float *restrict b,
                                   const float *restrict w,
                                   int32_t n,
                                   float *y0,
                                   float *y1)
{
    float a0 = 0.0f, a1 = 0.0f, a2 = 0.0f, a3 = 0.0f;
    float a4 = 0.0f, a5 = 0.0f, a6 = 0.0f, a7 = 0.0f;
    float b0 = 0.0f, b1 = 0.0f, b2 = 0.0f, b3 = 0.0f;
    float b4 = 0.0f, b5 = 0.0f, b6 = 0.0f, b7 = 0.0f;
    int32_t i = 0;
    int32_t limit = n - 8;

    for (; i <= limit; i += 8) {
        float w0 = w[i + 0], w1 = w[i + 1], w2 = w[i + 2], w3 = w[i + 3];
        float w4 = w[i + 4], w5 = w[i + 5], w6 = w[i + 6], w7 = w[i + 7];
        a0 += a[i + 0] * w0;
        a1 += a[i + 1] * w1;
        a2 += a[i + 2] * w2;
        a3 += a[i + 3] * w3;
        a4 += a[i + 4] * w4;
        a5 += a[i + 5] * w5;
        a6 += a[i + 6] * w6;
        a7 += a[i + 7] * w7;
        b0 += b[i + 0] * w0;
        b1 += b[i + 1] * w1;
        b2 += b[i + 2] * w2;
        b3 += b[i + 3] * w3;
        b4 += b[i + 4] * w4;
        b5 += b[i + 5] * w5;
        b6 += b[i + 6] * w6;
        b7 += b[i + 7] * w7;
    }

    float sa = ((a0 + a1) + (a2 + a3)) + ((a4 + a5) + (a6 + a7));
    float sb = ((b0 + b1) + (b2 + b3)) + ((b4 + b5) + (b6 + b7));
    for (; i < n; ++i) {
        float wv = w[i];
        sa += a[i] * wv;
        sb += b[i] * wv;
    }

    *y0 = sa;
    *y1 = sb;
}

#if defined(__clang__)
#pragma clang fp reassociate(off)
#endif

/* ------------------------------------------------------------------------- */
/* Shared drain-buffer compaction                                            */
/* ------------------------------------------------------------------------- */

static inline void sd_compact_buffer(float *buf, int32_t count, int64_t pos,
                                     int32_t *new_count)
{
    if (pos <= 0) {
        *new_count = count;
        return;
    }
    if (pos >= (int64_t)count) {
        *new_count = 0;
        return;
    }

    int32_t shift = (int32_t)pos;
    int32_t remaining = count - shift;
    /* Volatile scalar forward copy: overlap-safe and avoids memmove libcalls. */
    volatile float *dst = buf;
    const volatile float *src = buf + shift;
    for (int32_t i = 0; i < remaining; ++i) {
        dst[i] = src[i];
    }
    *new_count = remaining;
}

/* ------------------------------------------------------------------------- */
/* Half-band 2:1 FIR decimator                                               */
/* ------------------------------------------------------------------------- */

SD_API int32_t SD_CDECL sd_halfband_drain(
    const float *pairs, int32_t pair_count,
    float *buf, int32_t buf_capacity, int32_t *count_io,
    float *output, int32_t output_capacity)
{
    if (pairs == 0 || buf == 0 || count_io == 0) {
        return -1;
    }
    if (pair_count <= 0 || pair_count > SD_MAX_HALFBAND_PAIRS) {
        return -1;
    }
    if (buf_capacity < 0 || output_capacity < 0) {
        return -1;
    }

    int32_t count = *count_io;
    if (count < 0 || count > buf_capacity) {
        return -1;
    }

    int32_t tap_length = (pair_count * 4) - 1;
    int32_t required = count >= tap_length
        ? (((count - tap_length) >> 1) + 1)
        : 0;
    if (required > output_capacity) {
        return -3;
    }
    if (required > 0 && output == 0) {
        return -1;
    }
    if (required == 0) {
        return 0;
    }

    int32_t limit = count - tap_length;
    int32_t pos = 0;
    int32_t out_idx = 0;

    if (pair_count == 5) {
        /* Fixed 19-tap half-band kernel (center tap 9, odd offsets 1..9). */
        const float *c = pairs;
        while (pos <= limit) {
            const float *x = buf + pos + 9;
            float acc = x[0] * 0.5f;
            acc += c[0] * (x[-1] + x[1]);
            acc += c[1] * (x[-3] + x[3]);
            acc += c[2] * (x[-5] + x[5]);
            acc += c[3] * (x[-7] + x[7]);
            acc += c[4] * (x[-9] + x[9]);
            output[out_idx++] = acc;
            pos += 2;
        }
    } else if (pair_count == 8) {
        /* Fixed 31-tap half-band kernel (center tap 15, odd offsets 1..15). */
        const float *c = pairs;
        while (pos <= limit) {
            const float *x = buf + pos + 15;
            float acc = x[0] * 0.5f;
            acc += c[0] * (x[-1] + x[1]);
            acc += c[1] * (x[-3] + x[3]);
            acc += c[2] * (x[-5] + x[5]);
            acc += c[3] * (x[-7] + x[7]);
            acc += c[4] * (x[-9] + x[9]);
            acc += c[5] * (x[-11] + x[11]);
            acc += c[6] * (x[-13] + x[13]);
            acc += c[7] * (x[-15] + x[15]);
            output[out_idx++] = acc;
            pos += 2;
        }
    } else {
        int32_t center = (pair_count * 2) - 1;
        while (pos <= limit) {
            int32_t idx = pos + center;
            float acc = buf[idx] * 0.5f;
            for (int32_t j = 0; j < pair_count; ++j) {
                int32_t offset = (j * 2) + 1;
                acc += pairs[j] * (buf[idx - offset] + buf[idx + offset]);
            }
            output[out_idx++] = acc;
            pos += 2;
        }
    }

    int32_t new_count;
    sd_compact_buffer(buf, count, pos, &new_count);
    *count_io = new_count;
    return out_idx;
}

/* ------------------------------------------------------------------------- */
/* Polyphase FIR resampler                                                   */
/* ------------------------------------------------------------------------- */

/* Common 24 kHz intermediate rate: independent vector accumulators avoid
   a serial floating point reduction and work on SSE2 and NEON alike. */
typedef float unaligned4 __attribute__((vector_size(16), aligned(1), may_alias));
static inline float fixed112(const float *a, const float *b)
{
    unaligned4 x = {0}, y = {0}, z = {0}, w = {0};
    const unaligned4 *u = (const unaligned4 *)a;
    const unaligned4 *v = (const unaligned4 *)b;
    #pragma clang loop unroll(full)
    for (int i = 0; i < 28; i += 4) {
        x += u[i] * v[i];
        y += u[i+1] * v[i+1];
        z += u[i+2] * v[i+2];
        w += u[i+3] * v[i+3];
    }
    x = (x + y) + (z + w);
    return (x[0] + x[1]) + (x[2] + x[3]);
}

SD_API int32_t SD_CDECL sd_polyphase_exact(
    const float *coeffs, int32_t coeff_count,
    int32_t phase_count, int32_t taps,
    float *buf, int32_t buf_capacity, int32_t *count_io,
    int32_t base_advance, int32_t phase_step, int32_t *phase_io,
    float *output, int32_t output_capacity)
{
    if (coeffs == 0 || buf == 0 || count_io == 0 || phase_io == 0) {
        return -1;
    }
    if (phase_count <= 0 || phase_count > (INT32_MAX / 2)) {
        return -1;
    }
    if (taps <= 0 || buf_capacity < 0 || output_capacity < 0) {
        return -1;
    }
    if ((int64_t)phase_count * (int64_t)taps > (int64_t)coeff_count) {
        return -1;
    }
    if (base_advance < 0 || phase_step < 0 || phase_step >= phase_count) {
        return -1;
    }
    if (base_advance == 0 && phase_step == 0) {
        return -1;
    }

    int32_t count = *count_io;
    int32_t phase = *phase_io;
    if (count < 0 || count > buf_capacity) {
        return -1;
    }
    if (phase < 0 || phase >= phase_count) {
        return -1;
    }

    int32_t limit = count - taps;
    if (limit < 0) {
        return 0;
    }
    if (output == 0) {
        return -1;
    }

    int64_t pos = 0;
    int64_t limit64 = (int64_t)limit;
    int32_t out_idx = 0;

    while (pos <= limit64) {
        if (out_idx >= output_capacity) {
            return -3;
        }
        const float *row = coeffs + ((size_t)phase * (size_t)taps);
        const float *window = buf + (size_t)pos;
        output[out_idx++] = taps == 112 ? fixed112(row, window) : sd_dot_product(row, window, taps);

        pos += (int64_t)base_advance;
        phase += phase_step;
        if (phase >= phase_count) {
            phase -= phase_count;
            pos += 1;
        }
    }

    int32_t new_count;
    sd_compact_buffer(buf, count, pos, &new_count);
    *count_io = new_count;
    *phase_io = phase;
    return out_idx;
}

SD_API int32_t SD_CDECL sd_polyphase_interp(
    const float *coeffs, int32_t coeff_count,
    int32_t phase_count, int32_t taps,
    float *buf, int32_t buf_capacity, int32_t *count_io,
    double ratio, double *frac_io,
    float *output, int32_t output_capacity)
{
    if (coeffs == 0 || buf == 0 || count_io == 0 || frac_io == 0) {
        return -1;
    }
    if (phase_count <= 0 || taps <= 0 || buf_capacity < 0 || output_capacity < 0) {
        return -1;
    }
    if ((((int64_t)phase_count + 1) * (int64_t)taps) > (int64_t)coeff_count) {
        return -1;
    }
    if (!(ratio > 0.0 && ratio < 1048576.0)) {
        return -1;
    }

    int32_t count = *count_io;
    double frac = *frac_io;
    if (count < 0 || count > buf_capacity) {
        return -1;
    }
    if (!(frac >= 0.0 && frac < 1.0)) {
        return -1;
    }

    int32_t limit = count - taps;
    if (limit < 0) {
        return 0;
    }
    if (output == 0) {
        return -1;
    }

    int64_t pos = 0;
    int64_t limit64 = (int64_t)limit;
    int32_t out_idx = 0;
    double phase_scale = (double)phase_count;

    while (pos <= limit64) {
        if (out_idx >= output_capacity) {
            return -3;
        }

        double scaled = frac * phase_scale;
        int32_t p = (int32_t)scaled;
        if (p < 0 || p >= phase_count) {
            return -1;
        }
        float alpha = (float)(scaled - (double)p);

        const float *row0 = coeffs + ((size_t)p * (size_t)taps);
        const float *row1 = row0 + taps;
        const float *window = buf + (size_t)pos;
        float y0, y1;
        sd_dot_product2(row0, row1, window, taps, &y0, &y1);
        output[out_idx++] = y0 + (alpha * (y1 - y0));

        frac += ratio;
        int32_t advance = (int32_t)frac;
        pos += (int64_t)advance;
        frac -= (double)advance;
    }

    int32_t new_count;
    sd_compact_buffer(buf, count, pos, &new_count);
    *count_io = new_count;
    *frac_io = frac;
    return out_idx;
}
