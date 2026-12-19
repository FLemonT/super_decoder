#include <limits.h>
#include <math.h>
#include <stdbool.h>
#include <stddef.h>
#include <stdint.h>
#include <stdio.h>
#include <string.h>

#include <common/monitor.h>
#include <ft8/constants.h>
#include <ft8/decode.h>
#include <ft8/encode.h>
#include <ft8/message.h>

#if defined(_WIN32)
#define SD_FTX_EXPORT __declspec(dllexport)
#define SD_FTX_CALL __cdecl
#else
#define SD_FTX_EXPORT __attribute__((visibility("default")))
#define SD_FTX_CALL
#endif

#define SD_FTX_SAMPLE_RATE       12000
#define SD_FTX_FT8_SLOT_SAMPLES  180000
#define SD_FTX_FT4_SLOT_SAMPLES  90000
#define SD_FTX_MIN_FREQ_HZ       150.0f
#define SD_FTX_MAX_FREQ_HZ       3500.0f
#define SD_FTX_MAX_CANDIDATES    480
#define SD_FTX_TEXT_BUF_LEN      64
#define SD_FTX_LINE_BUF_LEN      96
#define SD_FTX_PI                3.14159265358979323846f

typedef struct
{
    int time_osr;
    int freq_osr;
    int max_candidates;
    int max_ldpc_iterations;
    int min_score;
} sd_ftx_quality_params_t;

static const sd_ftx_quality_params_t k_quality_params[3] = {
    { 2, 2, 60, 15, 12 },
    { 3, 3, 240, 35, 8 },
    { 4, 4, SD_FTX_MAX_CANDIDATES, 50, 5 }
};

static void sd_ftx_configure_window(monitor_t *mon)
{
    if (mon->block_size <= 0 || mon->block_size > INT_MAX / 2)
    {
        return;
    }

    const int win_len = 2 * mon->block_size;
    if (win_len >= mon->nfft)
    {
        return;
    }

    // Keep the 2-symbol Hann support when freq_osr > 2 by zero-padding the
    // leading samples so FFT frequency bins are interpolated without smearing
    // adjacent FSK symbols in time or shifting frame alignment.
    const int pad = mon->nfft - win_len;
    const float norm = 2.0f / (float)win_len;
    mon->fft_norm = norm;
    for (int i = 0; i < pad; ++i)
    {
        mon->window[i] = 0.0f;
    }
    for (int i = 0; i < win_len; ++i)
    {
        const float x = sinf(SD_FTX_PI * (float)i / (float)win_len);
        mon->window[pad + i] = norm * x * x;
    }
}

static bool sd_ftx_is_duplicate(
    const uint16_t *seen_hashes,
    const uint8_t seen_payloads[][FTX_PAYLOAD_LENGTH_BYTES],
    int seen_count,
    uint16_t hash,
    const uint8_t payload_key[FTX_PAYLOAD_LENGTH_BYTES])
{
    for (int i = 0; i < seen_count; ++i)
    {
        if (seen_hashes[i] == hash &&
            memcmp(seen_payloads[i], payload_key, FTX_PAYLOAD_LENGTH_BYTES) == 0)
        {
            return true;
        }
    }
    return false;
}

SD_FTX_EXPORT int SD_FTX_CALL sd_ftx_decode(
    const float *samples,
    int count,
    int ft4,
    int quality,
    char *out,
    int capacity)
{
    if (samples == NULL || out == NULL || capacity <= 0)
    {
        return -1;
    }
    if (ft4 != 0 && ft4 != 1)
    {
        return -2;
    }
    if (quality < 0 || quality > 2)
    {
        return -3;
    }

    const int expected_samples = ft4 ? SD_FTX_FT4_SLOT_SAMPLES : SD_FTX_FT8_SLOT_SAMPLES;
    if (count != expected_samples)
    {
        return -4;
    }

    out[0] = '\0';

    const sd_ftx_quality_params_t params = k_quality_params[quality];

    monitor_config_t cfg;
    cfg.f_min = SD_FTX_MIN_FREQ_HZ;
    cfg.f_max = SD_FTX_MAX_FREQ_HZ;
    cfg.sample_rate = SD_FTX_SAMPLE_RATE;
    cfg.time_osr = params.time_osr;
    cfg.freq_osr = params.freq_osr;
    cfg.protocol = ft4 ? FTX_PROTOCOL_FT4 : FTX_PROTOCOL_FT8;

    monitor_t mon;
    memset(&mon, 0, sizeof(mon));
    monitor_init(&mon, &cfg);

    if (mon.window == NULL ||
        mon.last_frame == NULL ||
        mon.fft_work == NULL ||
        mon.fft_cfg == NULL ||
        mon.wf.mag == NULL ||
        mon.block_size <= 0 ||
        mon.subblock_size <= 0 ||
        mon.nfft <= 0 ||
        mon.wf.time_osr <= 0 ||
        mon.wf.freq_osr <= 0 ||
        mon.symbol_period <= 0.0f)
    {
        monitor_free(&mon);
        return -5;
    }

    sd_ftx_configure_window(&mon);

    if (mon.subblock_size > INT_MAX / mon.wf.time_osr)
    {
        monitor_free(&mon);
        return -6;
    }

    const int frame_stride = mon.wf.time_osr * mon.subblock_size;
    if (frame_stride <= 0 || frame_stride > count)
    {
        monitor_free(&mon);
        return -6;
    }

    for (int pos = 0;
         pos <= count - frame_stride && mon.wf.num_blocks < mon.wf.max_blocks;
         pos += frame_stride)
    {
        monitor_process(&mon, samples + pos);
    }

    ftx_candidate_t candidates[SD_FTX_MAX_CANDIDATES];
    const int num_candidates = ftx_find_candidates(
        &mon.wf,
        params.max_candidates,
        candidates,
        params.min_score);

    uint16_t seen_hashes[SD_FTX_MAX_CANDIDATES];
    uint8_t seen_payloads[SD_FTX_MAX_CANDIDATES][FTX_PAYLOAD_LENGTH_BYTES];
    int seen_count = 0;

    const size_t cap = (size_t)capacity;
    size_t written = 0u;

    for (int i = 0; i < num_candidates; ++i)
    {
        const ftx_candidate_t *cand = &candidates[i];

        ftx_message_t msg;
        ftx_message_init(&msg);

        ftx_decode_status_t status;
        memset(&status, 0, sizeof(status));

        if (!ftx_decode_candidate(&mon.wf, cand, params.max_ldpc_iterations, &msg, &status))
        {
            continue;
        }
        if (status.ldpc_errors != 0 || status.crc_extracted != status.crc_calculated)
        {
            continue;
        }

        uint8_t payload_key[FTX_PAYLOAD_LENGTH_BYTES];
        memcpy(payload_key, msg.payload, FTX_PAYLOAD_LENGTH_BYTES);
        payload_key[FTX_PAYLOAD_LENGTH_BYTES - 1] &= 0xF8u;

        if (sd_ftx_is_duplicate(seen_hashes, seen_payloads, seen_count, msg.hash, payload_key))
        {
            continue;
        }

        char text[SD_FTX_TEXT_BUF_LEN];
        ftx_message_offsets_t offsets;
        memset(text, 0, sizeof(text));
        memset(&offsets, 0, sizeof(offsets));

        const ftx_message_rc_t rc = ftx_message_decode(&msg, NULL, text, &offsets);
        if (rc != FTX_MESSAGE_RC_OK || text[0] == '\0')
        {
            continue;
        }

        if (seen_count < SD_FTX_MAX_CANDIDATES)
        {
            seen_hashes[seen_count] = msg.hash;
            memcpy(seen_payloads[seen_count], payload_key, FTX_PAYLOAD_LENGTH_BYTES);
            ++seen_count;
        }

        const float freq_hz_f =
            ((float)(mon.min_bin + cand->freq_offset) +
             ((float)cand->freq_sub / (float)mon.wf.freq_osr)) /
            mon.symbol_period;
        const int freq_hz = (freq_hz_f >= 0.0f) ? (int)(freq_hz_f + 0.5f) : 0;

        char line[SD_FTX_LINE_BUF_LEN];
        const int line_len = snprintf(line, sizeof(line), "%d Hz  %s", freq_hz, text);
        if (line_len <= 0 || (size_t)line_len >= sizeof(line))
        {
            continue;
        }

        const size_t sep = (written > 0u) ? 1u : 0u;
        const size_t rem = cap - written;
        if (rem < sep || (size_t)line_len > rem - sep)
        {
            break;
        }

        if (sep > 0u)
        {
            out[written++] = '\n';
        }
        memcpy(out + written, line, (size_t)line_len);
        written += (size_t)line_len;
    }

    if (written < cap)
    {
        out[written] = '\0';
    }

    monitor_free(&mon);
    return (int)written;
}

SD_FTX_EXPORT int SD_FTX_CALL sd_ftx_tones(int ft4, unsigned char *tones, int capacity)
{
    if (ft4 != 0 && ft4 != 1)
    {
        return -1;
    }
    if (tones == NULL)
    {
        return -2;
    }

    const int required = ft4 ? FT4_NN : FT8_NN;
    if (capacity < required)
    {
        return -3;
    }

    ftx_message_t msg;
    ftx_message_init(&msg);

    const ftx_message_rc_t rc = ftx_message_encode_std(&msg, NULL, "CQ", "K1ABC", "FN42");
    if (rc != FTX_MESSAGE_RC_OK)
    {
        return -4;
    }

    if (ft4)
    {
        ft4_encode(msg.payload, (uint8_t *)tones);
        return FT4_NN;
    }

    ft8_encode(msg.payload, (uint8_t *)tones);
    return FT8_NN;
}
