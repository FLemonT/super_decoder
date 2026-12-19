#include <stdint.h>
#include <stddef.h>

/*
 * SuperDecoder real-time timing recovery, hot interpolation and anti-tear kernels.
 * Freestanding C: no CRT math/headers, caller supplies _fltused/memcpy/memset.
 */

#if defined(_WIN32) || defined(__CYGWIN__)
#define SD_API __declspec(dllexport)
#define SD_CDECL __cdecl
#else
#define SD_API __attribute__((visibility("default")))
#define SD_CDECL
#endif

#define SD_MAX_HIST 16
#define SD_MAX_PAIRS 120
#define SD_STATE_DOUBLES 160

/* -------------------------------------------------------------------------- */
/* Small freestanding math helpers (no libm / no runtime 64-bit division)      */
/* -------------------------------------------------------------------------- */

static double sd_abs(double x) { return x < 0.0 ? -x : x; }

static int32_t sd_isfinite(double x)
{
    union {
        double d;
        uint64_t u;
    } v;
    v.d = x;
    return (v.u & 0x7ff0000000000000ULL) != 0x7ff0000000000000ULL;
}

static double sd_clamp(double x, double lo, double hi)
{
    if (x < lo) return lo;
    if (x > hi) return hi;
    return x;
}

static double sd_min(double a, double b) { return a < b ? a : b; }
static double sd_max(double a, double b) { return a > b ? a : b; }

static int32_t sd_clampi(int32_t x, int32_t lo, int32_t hi)
{
    if (x < lo) return lo;
    if (x > hi) return hi;
    return x;
}

/* Bounded floor to int32; relative positions are always inside a small ring window. */
static int32_t sd_floor_i32(double x)
{
    if (!(x > -100000000.0)) return -100000000;
    if (x > 100000000.0) return 100000000;
    int32_t i = (int32_t)x;
    if ((double)i > x) i -= 1;
    return i;
}

static float sd_clamp01f(float x)
{
    if (x < 0.0f) return 0.0f;
    if (x > 1.0f) return 1.0f;
    return x;
}

static float sd_catmull(float p0, float p1, float p2, float p3, float t)
{
    float a0 = -0.5f * p0 + 1.5f * p1 - 1.5f * p2 + 0.5f * p3;
    float a1 = p0 - 2.5f * p1 + 2.0f * p2 - 0.5f * p3;
    float a2 = -0.5f * p0 + 0.5f * p2;
    return ((a0 * t + a1) * t + a2) * t + p1;
}

static void sd_sort_asc(double *a, int32_t n)
{
    for (int32_t i = 1; i < n; i++)
    {
        double v = a[i];
        int32_t j = i - 1;
        while (j >= 0 && a[j] > v)
        {
            a[j + 1] = a[j];
            j--;
        }
        a[j + 1] = v;
    }
}

static double sd_median_copy(const double *src, int32_t n, double *tmp)
{
    if (n <= 0) return 0.0;
    for (int32_t i = 0; i < n; i++) tmp[i] = src[i];
    sd_sort_asc(tmp, n);
    if ((n & 1) != 0) return tmp[n / 2];
    return 0.5 * (tmp[n / 2 - 1] + tmp[n / 2]);
}

/*
 * Robust straight-line fit:
 *   1) Theil-Sen median pairwise slope (bounded),
 *   2) median-intercept seed,
 *   3) two Huber IRLS weighted least-squares refinements.
 * History arrays are chronological and x is monotonically increasing.
 */
static void sd_robust_fit(
    const double *xs, const double *ys, const double *ws, int32_t n,
    double query_x, double max_abs_slope, double huber_k, double scale_floor,
    double *out_slope, double *out_value, double *out_med_abs_res)
{
    double slopes[SD_MAX_PAIRS];
    double tmp[SD_MAX_HIST];
    double cbuf[SD_MAX_HIST];
    double abuf[SD_MAX_HIST];

    *out_slope = 0.0;
    *out_value = n > 0 ? ys[n - 1] : 0.0;
    *out_med_abs_res = 0.0;
    if (n <= 0) return;

    double sw0 = 0.0, sy0 = 0.0;
    for (int32_t i = 0; i < n; i++)
    {
        double w = ws[i] > 0.0 ? ws[i] : 0.0;
        sw0 += w;
        sy0 += w * ys[i];
    }
    if (n == 1 || sw0 <= 1e-12)
    {
        *out_value = sy0 > 1e-12 ? sy0 / sw0 : ys[n - 1];
        return;
    }

    int32_t np = 0;
    for (int32_t i = 0; i < n; i++)
    {
        for (int32_t j = i + 1; j < n; j++)
        {
            double dx = xs[j] - xs[i];
            if (dx > 1e-6)
            {
                double s = (ys[j] - ys[i]) / dx;
                if (sd_isfinite(s) && np < SD_MAX_PAIRS)
                {
                    slopes[np++] = s;
                }
            }
        }
    }

    double med_slope = 0.0;
    if (np > 0)
    {
        sd_sort_asc(slopes, np);
        med_slope = (np & 1) != 0
            ? slopes[np / 2]
            : 0.5 * (slopes[np / 2 - 1] + slopes[np / 2]);
    }
    med_slope = sd_clamp(med_slope, -max_abs_slope, max_abs_slope);

    for (int32_t i = 0; i < n; i++) cbuf[i] = ys[i] - med_slope * xs[i];
    double cur_c = sd_median_copy(cbuf, n, tmp);
    double cur_slope = med_slope;

    for (int32_t i = 0; i < n; i++)
    {
        abuf[i] = sd_abs(ys[i] - (cur_c + cur_slope * xs[i]));
    }
    double med_abs = sd_median_copy(abuf, n, tmp);
    double scale = 1.4826 * med_abs;
    if (scale < scale_floor) scale = scale_floor;
    double delta = huber_k * scale;
    if (delta < scale_floor) delta = scale_floor;

    for (int iter = 0; iter < 2; iter++)
    {
        double sw = 0.0, sx = 0.0, sy = 0.0, sxx = 0.0, sxy = 0.0;
        for (int32_t i = 0; i < n; i++)
        {
            double r = ys[i] - (cur_c + cur_slope * xs[i]);
            double ar = sd_abs(r);
            double hw = ar <= delta ? 1.0 : delta / ar;
            double w = (ws[i] > 0.0 ? ws[i] : 0.0) * hw;
            if (w < 1e-9) w = 1e-9;
            sw += w;
            sx += w * xs[i];
            sy += w * ys[i];
            sxx += w * xs[i] * xs[i];
            sxy += w * xs[i] * ys[i];
        }
        if (sw > 1e-12)
        {
            double den = sw * sxx - sx * sx;
            if (den > 1e-9)
            {
                double ns = (sw * sxy - sx * sy) / den;
                double nc = (sy - ns * sx) / sw;
                ns = sd_clamp(ns, med_slope - 0.5 * max_abs_slope, med_slope + 0.5 * max_abs_slope);
                ns = sd_clamp(ns, -max_abs_slope, max_abs_slope);
                if (sd_isfinite(ns) && sd_isfinite(nc))
                {
                    cur_slope = ns;
                    cur_c = nc;
                }
            }
            else
            {
                double nc = sy / sw;
                if (sd_isfinite(nc)) cur_c = nc;
            }
        }
    }

    for (int32_t i = 0; i < n; i++)
    {
        abuf[i] = sd_abs(ys[i] - (cur_c + cur_slope * xs[i]));
    }
    *out_med_abs_res = sd_median_copy(abuf, n, tmp);
    *out_slope = cur_slope;
    *out_value = cur_c + cur_slope * query_x;
}

/* -------------------------------------------------------------------------- */
/* SSTV timing recovery state: recent sync history + robust regression + PLL  */
/* -------------------------------------------------------------------------- */

typedef struct {
    double nominal;
    double period;
    double drift_ppm;
    double last_error;
    double miss_count;
    double history_count;
    double fast_acquire;
    double sign_run;
    double prev_raw_error;
    double last_line;
    double last_quality;
    double residual_scale;
    double pad0;
    double pad1;
    double pad2;
    double h_line[SD_MAX_HIST];
    double h_edge[SD_MAX_HIST];
    double h_weight[SD_MAX_HIST];
    double tail[8];
} SdSstvState;

typedef char sd_sstv_state_size_check[(sizeof(SdSstvState) <= SD_STATE_DOUBLES * 8) ? 1 : -1];

SD_API void SD_CDECL sd_sstv_reset(
    double *raw,
    double nominal_period,
    double initial_period,
    int32_t mode,
    double clock_ppm,
    double loop_gain,
    int32_t holdover_lines)
{
    (void)loop_gain;
    (void)holdover_lines;
    if (!raw) return;

    SdSstvState *s = (SdSstvState *)raw;
    double nom = (sd_isfinite(nominal_period) && nominal_period > 1.0) ? nominal_period : 1000.0;
    double ppm = sd_clamp(sd_isfinite(clock_ppm) ? clock_ppm : 0.0, -6000.0, 6000.0);
    int32_t m = sd_clampi(mode, 0, 2);
    double init = (sd_isfinite(initial_period) && initial_period > 1.0) ? initial_period : nom;
    double bound = nom * 0.006;
    double p = (m == 2) ? nom * (1.0 + ppm * 1e-6) : init;
    p = sd_clamp(p, nom - bound, nom + bound);

    s->nominal = nom;
    s->period = p;
    s->drift_ppm = sd_clamp((p / nom - 1.0) * 1e6, -6000.0, 6000.0);
    s->last_error = 0.0;
    s->miss_count = 0.0;
    s->history_count = 0.0;
    s->fast_acquire = 0.0;
    s->sign_run = 0.0;
    s->prev_raw_error = 0.0;
    s->last_line = -1.0;
    s->last_quality = 0.5;
    s->residual_scale = 1.0;
    s->pad0 = 0.0;
    s->pad1 = 0.0;
    s->pad2 = 0.0;
    for (int32_t i = 0; i < SD_MAX_HIST; i++)
    {
        s->h_line[i] = 0.0;
        s->h_edge[i] = 0.0;
        s->h_weight[i] = 0.0;
    }
    for (int32_t i = 0; i < 8; i++) s->tail[i] = 0.0;
}

SD_API int32_t SD_CDECL sd_sstv_align_update(
    double *raw,
    double line_index,
    double line_start,
    double period_in,
    int32_t found_sync,
    double measured_edge,
    double quality,
    double nominal_period,
    double sync_offset_nominal,
    int32_t mode,
    double clock_ppm,
    double loop_gain,
    int32_t holdover_lines,
    double *out_line_start,
    double *out_period,
    double *out_error_samples,
    double *out_drift_ppm,
    int32_t *out_missed,
    int32_t *out_locked,
    int32_t *out_step_detected)
{
    if (!raw) return -1;

    SdSstvState *s = (SdSstvState *)raw;
    double nom = (sd_isfinite(nominal_period) && nominal_period > 1.0)
        ? nominal_period
        : ((sd_isfinite(s->nominal) && s->nominal > 1.0) ? s->nominal : 1000.0);
    s->nominal = nom;

    int32_t m = sd_clampi(mode, 0, 2);
    double ppm = sd_clamp(sd_isfinite(clock_ppm) ? clock_ppm : 0.0, -6000.0, 6000.0);
    double gain = sd_clamp(sd_isfinite(loop_gain) ? loop_gain : 1.0, 0.1, 2.0);
    int32_t hold = sd_clampi(holdover_lines, 1, 40);
    double bound = nom * 0.006;
    double pmin = nom - bound;
    double pmax = nom + bound;

    double period = (sd_isfinite(period_in) && period_in > 1.0)
        ? period_in
        : ((sd_isfinite(s->period) && s->period > 1.0) ? s->period : nom);
    period = sd_clamp(period, pmin, pmax);
    if (!sd_isfinite(line_start)) line_start = 0.0;
    double offset_nom = sd_isfinite(sync_offset_nominal) ? sync_offset_nominal : 0.0;
    double expected = line_start + offset_nom * (period / nom);
    double err = 0.0;
    int32_t missed = 0;
    int32_t locked = 0;
    int32_t step_detected = 0;

    if (m == 2)
    {
        /* Manual: fixed clock nominal * (1 + ppm*1e-6), phase display handled outside detection. */
        period = sd_clamp(nom * (1.0 + ppm * 1e-6), pmin, pmax);
        if (found_sync)
        {
            s->miss_count = 0.0;
            if (sd_isfinite(measured_edge)) err = measured_edge - expected;
            missed = 0;
            locked = 1;
        }
        else
        {
            s->miss_count += 1.0;
            if (s->miss_count > 1000000.0) s->miss_count = 1000000.0;
            missed = (int32_t)s->miss_count;
            locked = missed <= hold ? 1 : 0;
        }
        double drift = sd_clamp((period / nom - 1.0) * 1e6, -6000.0, 6000.0);
        s->period = period;
        s->drift_ppm = drift;
        s->last_error = err;
        *out_line_start = line_start;
        *out_period = period;
        *out_error_samples = err;
        *out_drift_ppm = drift;
        *out_missed = missed;
        *out_locked = locked;
        *out_step_detected = 0;
        return 0;
    }

    if (!found_sync)
    {
        s->miss_count += 1.0;
        if (s->miss_count > 1000000.0) s->miss_count = 1000000.0;
        missed = (int32_t)s->miss_count;
        s->last_error = 0.0;
        s->sign_run = 0.0;
        locked = missed <= hold ? 1 : 0;
        double drift = sd_clamp((period / nom - 1.0) * 1e6, -6000.0, 6000.0);
        s->period = period;
        s->drift_ppm = drift;
        *out_line_start = line_start;
        *out_period = period;
        *out_error_samples = 0.0;
        *out_drift_ppm = drift;
        *out_missed = missed;
        *out_locked = locked;
        *out_step_detected = 0;
        return 0;
    }

    double was_missed = s->miss_count > 0.5 ? 1.0 : 0.0;
    s->miss_count = 0.0;
    missed = 0;
    locked = 1;
    if (!sd_isfinite(measured_edge)) measured_edge = expected;
    if (!sd_isfinite(quality)) quality = 0.5;
    quality = sd_clamp(quality, 0.0, 1.0);
    double weight = 0.40 + 0.60 * quality;
    double raw_err = measured_edge - expected;

    /* Persistent same-sign residuals indicate a clock step or phase jump. */
    double step_thr = sd_max(2.2, nom * 0.00045);
    if (m == 1) step_thr *= 1.5;
    if (was_missed == 0.0 && s->fast_acquire <= 0.5)
    {
        int32_t same = s->sign_run > 0.5 &&
            ((raw_err > 0.0 && s->prev_raw_error > 0.0) ||
             (raw_err < 0.0 && s->prev_raw_error < 0.0));
        double ae = sd_abs(raw_err);
        if (ae > step_thr && same)
            s->sign_run += 1.0;
        else if (ae > step_thr)
            s->sign_run = 1.0;
        else
            s->sign_run = 0.0;
    }
    else
    {
        s->sign_run = 0.0;
    }

    int32_t hc = (int32_t)s->history_count;
    if (hc < 0 || hc > SD_MAX_HIST) hc = 0;
    int32_t need_run = (m == 1) ? 3 : 2;
    if (s->sign_run >= (double)need_run)
    {
        step_detected = 1;
        /* The last two measured edges are in the new regime: recover clock slope before flushing. */
        if (hc > 0)
        {
            double dx = line_index - s->h_line[hc - 1];
            if (dx > 0.25)
            {
                double recent = (measured_edge - s->h_edge[hc - 1]) / dx;
                if (sd_isfinite(recent))
                {
                    recent = sd_clamp(recent, pmin, pmax);
                    double dev = recent - period;
                    if (sd_abs(dev) > sd_max(1.2, nom * 0.00025))
                    {
                        double pgain = (m == 1) ? 0.25 : 0.60;
                        period = sd_clamp(period + pgain * dev, pmin, pmax);
                    }
                }
            }
        }
        /* Snap phase toward the true new edge while keeping the slew bounded, then discard stale regime. */
        double snap = sd_clamp(raw_err, -nom * 0.05, nom * 0.05);
        line_start += ((m == 1) ? 0.45 : 0.75) * snap;
        expected = line_start + offset_nom * (period / nom);
        raw_err = measured_edge - expected;
        s->history_count = 0.0;
        s->fast_acquire = 6.0;
        s->sign_run = 0.0;
    }
    s->prev_raw_error = raw_err;

    hc = (int32_t)s->history_count;
    if (hc < 0 || hc > SD_MAX_HIST) hc = 0;
    if (hc > 0 && line_index <= s->last_line + 1e-9)
    {
        hc = 0;
    }
    if (hc >= SD_MAX_HIST)
    {
        for (int32_t i = 1; i < SD_MAX_HIST; i++)
        {
            s->h_line[i - 1] = s->h_line[i];
            s->h_edge[i - 1] = s->h_edge[i];
            s->h_weight[i - 1] = s->h_weight[i];
        }
        hc = SD_MAX_HIST - 1;
    }
    s->h_line[hc] = line_index;
    s->h_edge[hc] = measured_edge;
    s->h_weight[hc] = weight;
    hc++;
    s->history_count = (double)hc;
    s->last_line = line_index;
    s->last_quality = quality;

    double reg_period = period;
    double reg_edge = expected;
    double fit_q = 0.0;
    if (hc >= 2)
    {
        double huber_k = (m == 1) ? 1.0 : 1.5;
        double max_slope = bound;
        double slope = 0.0, val = expected, med_res = 0.0;
        sd_robust_fit(
            s->h_line, s->h_edge, s->h_weight, hc, line_index,
            max_slope, huber_k, 0.35, &slope, &val, &med_res);
        if (sd_isfinite(slope) && sd_isfinite(val))
        {
            reg_period = sd_clamp(slope, pmin, pmax);
            reg_edge = val;
            double tol = sd_max(0.75, nom * 0.0012);
            fit_q = 1.0 - med_res / (tol * 4.0);
            fit_q = sd_clamp(fit_q, 0.0, 1.0);
            if (hc < 3) fit_q *= 0.5;
        }
    }

    double fast = s->fast_acquire > 0.5 ? 1.0 : 0.0;
    double mode_scale = (m == 1) ? 0.45 : 1.0;
    if (fast > 0.5) mode_scale *= (m == 1) ? 1.35 : 1.55;

    /* Quality-gated Huber residual for the phase/period PLL. */
    double gate = (hc >= 4) ? ((m == 1) ? 5.0 : 8.0) : 28.0;
    if (fast > 0.5) gate *= 2.2;
    gate *= 0.55 + 0.45 * quality;
    double gated = raw_err;
    double ae = sd_abs(gated);
    if (ae > gate)
    {
        gated = (gated >= 0.0 ? 1.0 : -1.0) * (gate + 0.20 * (ae - gate));
    }
    double clamp_mag;
    if (fast > 0.5) clamp_mag = 32.0;
    else if (hc >= 4) clamp_mag = (m == 1) ? 6.0 : 10.0;
    else clamp_mag = 28.0;
    gated = sd_clamp(gated, -clamp_mag, clamp_mag);

    double reg_err = reg_edge - expected;
    double reg_gate = fast > 0.5 ? 36.0 : ((m == 1) ? 8.0 : 18.0);
    reg_err = sd_clamp(reg_err, -reg_gate, reg_gate);

    double phase_err = gated;
    if (hc >= 4 && fit_q > 0.10)
    {
        if (m == 1)
            phase_err = 0.15 * gated + 0.85 * reg_err;
        else if (fast > 0.5)
            phase_err = 0.80 * gated + 0.20 * reg_err;
        else
            phase_err = 0.65 * gated + 0.35 * reg_err;
    }
    else if (hc >= 3 && fit_q > 0.10)
    {
        phase_err = 0.80 * gated + 0.20 * reg_err;
    }

    double alpha = 0.20 * weight * gain * mode_scale;
    alpha = sd_clamp(alpha, 0.0, 0.85);
    double beta = 0.016 * weight * gain * ((m == 1) ? 0.45 : 1.0);
    if (fast > 0.5) beta *= 1.6;

    line_start += alpha * phase_err;
    period += beta * gated;

    /* Regression drift feed-forward; bounded and quality weighted. */
    if (hc >= 2 && fit_q > 0.05)
    {
        double reg_gain_base;
        if (m == 1)
        {
            reg_gain_base = fast > 0.5
                ? ((hc >= 4) ? 0.12 : 0.06)
                : ((hc >= 6) ? 0.05 : 0.02);
        }
        else
        {
            if (fast > 0.5)
                reg_gain_base = (hc <= 3) ? 0.65 : 0.35;
            else
            {
                reg_gain_base = 0.18;
                if (hc < 4) reg_gain_base *= 0.35;
            }
        }
        double reg_gain = reg_gain_base * gain * (0.45 + 0.55 * fit_q) * (0.60 + 0.40 * quality);
        reg_gain = sd_clamp(reg_gain, 0.0, 0.55);
        period += reg_gain * (reg_period - period);
    }
    period = sd_clamp(period, pmin, pmax);
    double drift = sd_clamp((period / nom - 1.0) * 1e6, -6000.0, 6000.0);

    s->period = period;
    s->drift_ppm = drift;
    s->last_error = raw_err;
    s->residual_scale = 1.0;
    if (s->fast_acquire > 0.0) s->fast_acquire -= 1.0;
    if (s->fast_acquire < 0.0) s->fast_acquire = 0.0;

    *out_line_start = line_start;
    *out_period = period;
    *out_error_samples = raw_err;
    *out_drift_ppm = drift;
    *out_missed = 0;
    *out_locked = 1;
    *out_step_detected = step_detected;
    return 0;
}

/* -------------------------------------------------------------------------- */
/* SSTV hot channel interpolation + fade/dropout anti-tear                    */
/* -------------------------------------------------------------------------- */

static int32_t sd_ring_slot(int32_t base_slot, int32_t local_idx, int32_t ring_mask)
{
    return (base_slot + local_idx) & ring_mask;
}

static float sd_sample_cubic_rel(
    const float *ring, int32_t mask, int32_t base, int32_t last, double pos)
{
    int32_t i = sd_floor_i32(pos);
    float t = (float)(pos - (double)i);
    int32_t c0 = sd_clampi(i - 1, 0, last);
    int32_t c1 = sd_clampi(i, 0, last);
    int32_t c2 = sd_clampi(i + 1, 0, last);
    int32_t c3 = sd_clampi(i + 2, 0, last);
    float p0 = ring[sd_ring_slot(base, c0, mask)];
    float p1 = ring[sd_ring_slot(base, c1, mask)];
    float p2 = ring[sd_ring_slot(base, c2, mask)];
    float p3 = ring[sd_ring_slot(base, c3, mask)];
    return sd_catmull(p0, p1, p2, p3, t);
}

SD_API int32_t SD_CDECL sd_sstv_extract_channel(
    const float *video_ring,
    const uint8_t *valid_ring,
    int32_t ring_mask,
    int32_t base_slot,
    double window_samples,
    double start_rel,
    double duration_samples,
    int32_t width,
    int32_t quality,
    int32_t clamp_to_ready,
    float missing_fill,
    int32_t anti_tear,
    const float *prev_clean,
    int32_t has_prev_clean,
    float *out_dest,
    uint8_t *out_drop_mask,
    int32_t *out_dropout_pixels)
{
    if (!video_ring || !out_dest || width <= 0) return -1;
    int32_t window_last = window_samples > 0.0 ? (int32_t)window_samples : 0;
    if (window_last < 0) window_last = 0;
    double step = duration_samples / (double)width;
    const float hz_to_byte = 255.0f / 800.0f;
    int32_t drops = 0;

    for (int32_t x = 0; x < width; x++)
    {
        double a = start_rel + (double)x * step;
        double b = a + step;
        if (clamp_to_ready && a > window_samples)
        {
            out_dest[x] = missing_fill;
            if (out_drop_mask) out_drop_mask[x] = 0;
            continue;
        }

        float hz = 0.0f;
        int32_t drop = 0;

        if (quality <= 0)
        {
            double pos = 0.5 * (a + b);
            int32_t i = sd_floor_i32(pos);
            float frac = (float)(pos - (double)i);
            int32_t c0 = sd_clampi(i, 0, window_last);
            int32_t c1 = sd_clampi(i + 1, 0, window_last);
            int32_t s0 = sd_ring_slot(base_slot, c0, ring_mask);
            int32_t s1 = sd_ring_slot(base_slot, c1, ring_mask);
            float v0 = video_ring[s0];
            float v1 = video_ring[s1];
            hz = v0 + frac * (v1 - v0);
            if (valid_ring)
            {
                int32_t inv = (valid_ring[s0] == 0 ? 1 : 0) + (valid_ring[s1] == 0 ? 1 : 0);
                drop = inv * 127;
            }
        }
        else if (quality == 2 && step < 3.4)
        {
            double mid = 0.5 * (a + b);
            double off = 0.2886751346 * step;
            float hz1 = sd_sample_cubic_rel(video_ring, ring_mask, base_slot, window_last, mid - off);
            float hz2 = sd_sample_cubic_rel(video_ring, ring_mask, base_slot, window_last, mid + off);
            hz = 0.5f * (hz1 + hz2);
            if (valid_ring)
            {
                int32_t im = sd_floor_i32(mid);
                int32_t inv = 0;
                for (int32_t d = -1; d <= 2; d++)
                {
                    int32_t c = sd_clampi(im + d, 0, window_last);
                    int32_t slot = sd_ring_slot(base_slot, c, ring_mask);
                    if (valid_ring[slot] == 0) inv++;
                }
                drop = inv * 63;
            }
        }
        else
        {
            double end = clamp_to_ready ? sd_min(b, window_samples) : b;
            if (end <= a + 1e-4)
            {
                double pos = a;
                int32_t i = sd_floor_i32(pos);
                float frac = (float)(pos - (double)i);
                int32_t c0 = sd_clampi(i, 0, window_last);
                int32_t c1 = sd_clampi(i + 1, 0, window_last);
                int32_t s0 = sd_ring_slot(base_slot, c0, ring_mask);
                int32_t s1 = sd_ring_slot(base_slot, c1, ring_mask);
                float v0 = video_ring[s0];
                float v1 = video_ring[s1];
                hz = v0 + frac * (v1 - v0);
                if (valid_ring)
                {
                    int32_t inv = (valid_ring[s0] == 0 ? 1 : 0) + (valid_ring[s1] == 0 ? 1 : 0);
                    drop = inv * 127;
                }
            }
            else
            {
                int32_t i0 = sd_floor_i32(a);
                int32_t i1 = sd_floor_i32(end);
                if (i0 == i1)
                {
                    double pos = 0.5 * (a + end);
                    int32_t i = sd_floor_i32(pos);
                    float frac = (float)(pos - (double)i);
                    int32_t c0 = sd_clampi(i, 0, window_last);
                    int32_t c1 = sd_clampi(i + 1, 0, window_last);
                    int32_t s0 = sd_ring_slot(base_slot, c0, ring_mask);
                    int32_t s1 = sd_ring_slot(base_slot, c1, ring_mask);
                    float v0 = video_ring[s0];
                    float v1 = video_ring[s1];
                    hz = v0 + frac * (v1 - v0);
                    if (valid_ring)
                    {
                        int32_t inv = (valid_ring[s0] == 0 ? 1 : 0) + (valid_ring[s1] == 0 ? 1 : 0);
                        drop = inv * 127;
                    }
                }
                else
                {
                    double total = end - a;
                    double sum = 0.0;
                    double invalid_weight = 0.0;
                    double w0 = (double)(i0 + 1) - a;
                    int32_t cFirst = sd_clampi(i0, 0, window_last);
                    int32_t slotFirst = sd_ring_slot(base_slot, cFirst, ring_mask);
                    sum += w0 * (double)video_ring[slotFirst];
                    if (valid_ring && valid_ring[slotFirst] == 0) invalid_weight += w0;
                    for (int32_t k = i0 + 1; k < i1; k++)
                    {
                        int32_t c = sd_clampi(k, 0, window_last);
                        int32_t slot = sd_ring_slot(base_slot, c, ring_mask);
                        sum += (double)video_ring[slot];
                        if (valid_ring && valid_ring[slot] == 0) invalid_weight += 1.0;
                    }
                    double tail = end - (double)i1;
                    if (tail > 0.0)
                    {
                        int32_t cLast = sd_clampi(i1, 0, window_last);
                        int32_t slotLast = sd_ring_slot(base_slot, cLast, ring_mask);
                        sum += tail * (double)video_ring[slotLast];
                        if (valid_ring && valid_ring[slotLast] == 0) invalid_weight += tail;
                    }
                    hz = (float)(sum / total);
                    if (valid_ring)
                    {
                        int32_t d = (int32_t)(255.0 * invalid_weight / total + 0.5);
                        drop = sd_clampi(d, 0, 255);
                    }
                }
            }
        }

        float v = (hz - 1500.0f) * hz_to_byte;
        v = v < 0.0f ? 0.0f : (v > 255.0f ? 255.0f : v);

        if (drop >= 96)
        {
            drops++;
            if (anti_tear && has_prev_clean && prev_clean)
            {
                float blend = quality == 2 ? 0.65f : 0.45f;
                v = (1.0f - blend) * v + blend * prev_clean[x];
            }
        }
        out_dest[x] = v;
        if (out_drop_mask) out_drop_mask[x] = (uint8_t)sd_clampi(drop, 0, 255);
    }

    if (out_dropout_pixels) *out_dropout_pixels = drops;
    return 0;
}

/* -------------------------------------------------------------------------- */
/* WEFAX adaptive drift feedback state + timing kernel                        */
/* -------------------------------------------------------------------------- */

typedef struct {
    double nominal;
    double period;
    double drift_ppm;
    double filtered_error;
    double last_error;
    double miss_count;
    double history_count;
    double fast_acquire;
    double sign_run;
    double prev_raw_error;
    double last_line;
    double last_quality;
    double residual_scale;
    double pad0;
    double pad1;
    double pad2;
    double h_line[SD_MAX_HIST];
    double h_err[SD_MAX_HIST];
    double h_weight[SD_MAX_HIST];
    double tail[8];
} SdFaxState;

typedef char sd_fax_state_size_check[(sizeof(SdFaxState) <= SD_STATE_DOUBLES * 8) ? 1 : -1];

SD_API void SD_CDECL sd_fax_reset(
    double *raw,
    double nominal_period,
    double initial_period,
    int32_t mode,
    double clock_ppm,
    double loop_gain,
    int32_t holdover_lines)
{
    (void)loop_gain;
    (void)holdover_lines;
    if (!raw) return;

    SdFaxState *s = (SdFaxState *)raw;
    double nom = (sd_isfinite(nominal_period) && nominal_period > 1.0) ? nominal_period : 6000.0;
    double ppm = sd_clamp(sd_isfinite(clock_ppm) ? clock_ppm : 0.0, -6000.0, 6000.0);
    int32_t m = sd_clampi(mode, 0, 2);
    double init = (sd_isfinite(initial_period) && initial_period > 1.0) ? initial_period : nom;
    double bound = nom * 0.006;
    double p = (m == 2) ? nom * (1.0 + ppm * 1e-6) : init;
    p = sd_clamp(p, nom - bound, nom + bound);

    s->nominal = nom;
    s->period = p;
    s->drift_ppm = sd_clamp((p / nom - 1.0) * 1e6, -6000.0, 6000.0);
    s->filtered_error = 0.0;
    s->last_error = 0.0;
    s->miss_count = 0.0;
    s->history_count = 0.0;
    s->fast_acquire = 0.0;
    s->sign_run = 0.0;
    s->prev_raw_error = 0.0;
    s->last_line = -1.0;
    s->last_quality = 0.0;
    s->residual_scale = 0.25;
    s->pad0 = 0.0;
    s->pad1 = 0.0;
    s->pad2 = 0.0;
    for (int32_t i = 0; i < SD_MAX_HIST; i++)
    {
        s->h_line[i] = 0.0;
        s->h_err[i] = 0.0;
        s->h_weight[i] = 0.0;
    }
    for (int32_t i = 0; i < 8; i++) s->tail[i] = 0.0;
}

SD_API int32_t SD_CDECL sd_fax_align_update(
    double *raw,
    double line_index,
    int32_t has_measurement,
    double phase_error_samples,
    double measurement_quality,
    double nominal_period,
    double samples_per_line,
    int32_t mode,
    double clock_ppm,
    double loop_gain,
    int32_t holdover_lines,
    int32_t quality_level,
    int32_t line_width,
    double *out_samples_per_line,
    double *out_phase_nudge_samples,
    double *out_error_samples,
    double *out_drift_ppm,
    int32_t *out_missed,
    int32_t *out_locked,
    int32_t *out_step_detected)
{
    if (!raw) return -1;

    SdFaxState *s = (SdFaxState *)raw;
    double nom = (sd_isfinite(nominal_period) && nominal_period > 1.0)
        ? nominal_period
        : ((sd_isfinite(s->nominal) && s->nominal > 1.0) ? s->nominal : 6000.0);
    s->nominal = nom;

    int32_t m = sd_clampi(mode, 0, 2);
    double ppm = sd_clamp(sd_isfinite(clock_ppm) ? clock_ppm : 0.0, -6000.0, 6000.0);
    double gain = sd_clamp(sd_isfinite(loop_gain) ? loop_gain : 1.0, 0.1, 2.0);
    int32_t hold = sd_clampi(holdover_lines, 1, 40);
    double bound = nom * 0.006;
    double pmin = nom - bound;
    double pmax = nom + bound;

    double period = (sd_isfinite(samples_per_line) && samples_per_line > 1.0)
        ? samples_per_line
        : ((sd_isfinite(s->period) && s->period > 1.0) ? s->period : nom);
    period = sd_clamp(period, pmin, pmax);

    double nudge = 0.0;
    double err_out = 0.0;
    int32_t missed = 0;
    int32_t locked = 0;
    int32_t step_detected = 0;

    if (m == 2)
    {
        period = sd_clamp(nom * (1.0 + ppm * 1e-6), pmin, pmax);
        if (has_measurement)
        {
            s->miss_count = 0.0;
            missed = 0;
            locked = 1;
            double max_err = period * 0.0035;
            err_out = sd_isfinite(phase_error_samples)
                ? sd_clamp(phase_error_samples, -max_err, max_err)
                : 0.0;
        }
        else
        {
            s->miss_count += 1.0;
            if (s->miss_count > 1000000.0) s->miss_count = 1000000.0;
            missed = (int32_t)s->miss_count;
            locked = missed <= hold ? 1 : 0;
        }
        double drift = sd_clamp((period / nom - 1.0) * 1e6, -6000.0, 6000.0);
        s->period = period;
        s->drift_ppm = drift;
        s->last_error = err_out;
        *out_samples_per_line = period;
        *out_phase_nudge_samples = 0.0;
        *out_error_samples = err_out;
        *out_drift_ppm = drift;
        *out_missed = missed;
        *out_locked = locked;
        *out_step_detected = 0;
        return 0;
    }

    if (!has_measurement)
    {
        s->miss_count += 1.0;
        if (s->miss_count > 1000000.0) s->miss_count = 1000000.0;
        missed = (int32_t)s->miss_count;
        locked = missed <= hold ? 1 : 0;
        s->sign_run = 0.0;
        s->last_error = 0.0;
        if (missed == hold + 1)
        {
            /* Just left holdover: drop stale pre-outage feedback for clean reacquisition. */
            s->history_count = 0.0;
            s->fast_acquire = 0.0;
            s->prev_raw_error = 0.0;
        }
        double drift = sd_clamp((period / nom - 1.0) * 1e6, -6000.0, 6000.0);
        s->period = period;
        s->drift_ppm = drift;
        *out_samples_per_line = period;
        *out_phase_nudge_samples = 0.0;
        *out_error_samples = 0.0;
        *out_drift_ppm = drift;
        *out_missed = missed;
        *out_locked = locked;
        *out_step_detected = 0;
        return 0;
    }

    s->miss_count = 0.0;
    missed = 0;
    locked = 1;
    if (!sd_isfinite(phase_error_samples)) phase_error_samples = 0.0;
    if (!sd_isfinite(measurement_quality)) measurement_quality = 0.5;
    double q = sd_clamp(measurement_quality, 0.0, 1.0);
    double weight = 0.35 + 0.65 * q;
    double max_err = period * 0.0035;
    double raw_err = sd_clamp(phase_error_samples, -max_err, max_err);
    err_out = raw_err;

    double step_thr = sd_max(0.30, period * 0.00055);
    if (m == 1) step_thr *= 1.5;
    int32_t same = s->sign_run > 0.5 &&
        ((raw_err > 0.0 && s->prev_raw_error > 0.0) ||
         (raw_err < 0.0 && s->prev_raw_error < 0.0));
    double ae = sd_abs(raw_err);
    if (ae > step_thr && same)
        s->sign_run += 1.0;
    else if (ae > step_thr)
        s->sign_run = 1.0;
    else
        s->sign_run = 0.0;
    int32_t need_run = (m == 1) ? 3 : 2;
    if (s->sign_run >= (double)need_run)
    {
        step_detected = 1;
        s->history_count = 0.0;
        s->fast_acquire = 6.0;
        s->sign_run = 0.0;
    }
    s->prev_raw_error = raw_err;

    int32_t hc = (int32_t)s->history_count;
    if (hc < 0 || hc > SD_MAX_HIST) hc = 0;
    if (hc > 0 && line_index <= s->last_line + 1e-9) hc = 0;
    if (hc >= SD_MAX_HIST)
    {
        for (int32_t i = 1; i < SD_MAX_HIST; i++)
        {
            s->h_line[i - 1] = s->h_line[i];
            s->h_err[i - 1] = s->h_err[i];
            s->h_weight[i - 1] = s->h_weight[i];
        }
        hc = SD_MAX_HIST - 1;
    }
    s->h_line[hc] = line_index;
    s->h_err[hc] = raw_err;
    s->h_weight[hc] = weight;
    hc++;
    s->history_count = (double)hc;
    s->last_line = line_index;
    s->last_quality = q;

    double robust_err = raw_err;
    double fit_q = 0.5;
    if (hc >= 2)
    {
        double max_slope = sd_max(0.05, period * 0.00008);
        double huber_k = (m == 1) ? 1.0 : 1.5;
        double slope = 0.0, val = raw_err, med_res = 0.0;
        sd_robust_fit(
            s->h_line, s->h_err, s->h_weight, hc, line_index,
            max_slope, huber_k, 0.20, &slope, &val, &med_res);
        if (sd_isfinite(val)) robust_err = sd_clamp(val, -max_err, max_err);
        double tol = sd_max(0.40, period * 0.0012);
        fit_q = 1.0 - med_res / (tol * 3.0);
        fit_q = sd_clamp(fit_q, 0.0, 1.0);
        if (hc < 3) fit_q *= 0.6;
    }

    double fast = s->fast_acquire > 0.5 ? 1.0 : 0.0;
    double mode_scale = (m == 1) ? 0.45 : 1.0;
    if (fast > 0.5) mode_scale *= (m == 1) ? 1.30 : 1.45;
    double qgate = 0.45 + 0.55 * q;
    double alpha_base = quality_level == 2 ? 0.075 : 0.055;
    double beta_base = quality_level == 2 ? 0.0024 : 0.0018;
    int32_t lw = line_width < 64 ? 1810 : line_width;
    double max_step = (period / (double)lw) * ((m == 1) ? 0.35 : 0.65);
    if (fast > 0.5) max_step *= (m == 1) ? 1.25 : 1.45;

    double nudge_raw = alpha_base * gain * mode_scale * qgate * robust_err;
    nudge = sd_clamp(nudge_raw, -max_step, max_step);

    double ff_base;
    if (m == 1)
        ff_base = fast > 0.5 ? 0.09 : 0.04;
    else
        ff_base = fast > 0.5 ? 0.25 : 0.14;
    double ff = ff_base * gain * (0.55 + 0.45 * fit_q) * qgate;
    ff = sd_clamp(ff, 0.0, 0.55);
    double beta = beta_base * gain * ((m == 1) ? 0.45 : 1.0) * weight * qgate;
    period += (beta + ff) * robust_err;
    period = sd_clamp(period, pmin, pmax);
    double drift = sd_clamp((period / nom - 1.0) * 1e6, -6000.0, 6000.0);

    s->period = period;
    s->drift_ppm = drift;
    s->filtered_error = robust_err;
    s->last_error = raw_err;
    s->residual_scale = 1.0;
    if (s->fast_acquire > 0.0) s->fast_acquire -= 1.0;
    if (s->fast_acquire < 0.0) s->fast_acquire = 0.0;

    *out_samples_per_line = period;
    *out_phase_nudge_samples = nudge;
    *out_error_samples = robust_err;
    *out_drift_ppm = drift;
    *out_missed = 0;
    *out_locked = 1;
    *out_step_detected = step_detected;
    return 0;
}

/* -------------------------------------------------------------------------- */
/* WEFAX hot interpolation + dropout anti-tear scanline resampler             */
/* -------------------------------------------------------------------------- */

SD_API int32_t SD_CDECL sd_fax_resample_line(
    const float *lum_ring,
    const uint8_t *drop_ring,
    int32_t ring_mask,
    int32_t base_slot,
    double window_samples,
    double line_start_rel,
    double line_len,
    int32_t width,
    int32_t quality,
    int32_t anti_tear,
    int32_t has_prev_clean,
    const float *prev_clean,
    float *out_line,
    int32_t *out_dropout_pixels)
{
    if (!lum_ring || !out_line || width <= 0) return -1;
    int32_t window_last = window_samples > 0.0 ? (int32_t)window_samples : 0;
    if (window_last < 0) window_last = 0;
    double spp = line_len / (double)width;
    int32_t drops = 0;

    if (quality <= 0)
    {
        for (int32_t x = 0; x < width; x++)
        {
            double pos = line_start_rel + ((double)x + 0.5) * spp;
            int32_t i0 = sd_floor_i32(pos);
            float frac = (float)(pos - (double)i0);
            int32_t c0 = sd_clampi(i0, 0, window_last);
            int32_t c1 = sd_clampi(i0 + 1, 0, window_last);
            int32_t s0 = sd_ring_slot(base_slot, c0, ring_mask);
            int32_t s1 = sd_ring_slot(base_slot, c1, ring_mask);
            float v = lum_ring[s0] * (1.0f - frac) + lum_ring[s1] * frac;
            out_line[x] = sd_clamp01f(v);
        }
        if (out_dropout_pixels) *out_dropout_pixels = 0;
        return 0;
    }

    double inv_spp = spp > 0.0 ? 1.0 / spp : 0.0;
    for (int32_t x = 0; x < width; x++)
    {
        double s0 = line_start_rel + (double)x * spp;
        double s1 = s0 + spp;
        int32_t i0 = sd_floor_i32(s0);
        int32_t i1 = sd_floor_i32(s1);
        double area = 0.0;
        int32_t has_drop = 0;

        if (i0 == i1)
        {
            int32_t c0 = sd_clampi(i0, 0, window_last);
            int32_t slot = sd_ring_slot(base_slot, c0, ring_mask);
            area = (s1 - s0) * (double)lum_ring[slot];
            if (drop_ring) has_drop = drop_ring[slot] != 0;
        }
        else
        {
            double w0 = 1.0 - (s0 - (double)i0);
            int32_t cFirst = sd_clampi(i0, 0, window_last);
            int32_t slotFirst = sd_ring_slot(base_slot, cFirst, ring_mask);
            area = w0 * (double)lum_ring[slotFirst];
            if (drop_ring) has_drop = drop_ring[slotFirst] != 0;

            for (int32_t idx = i0 + 1; idx < i1; idx++)
            {
                int32_t c = sd_clampi(idx, 0, window_last);
                int32_t slot = sd_ring_slot(base_slot, c, ring_mask);
                area += (double)lum_ring[slot];
                if (drop_ring && drop_ring[slot] != 0) has_drop = 1;
            }

            double tail = s1 - (double)i1;
            if (tail > 1e-9)
            {
                int32_t cLast = sd_clampi(i1, 0, window_last);
                int32_t slotLast = sd_ring_slot(base_slot, cLast, ring_mask);
                area += tail * (double)lum_ring[slotLast];
                if (drop_ring && drop_ring[slotLast] != 0) has_drop = 1;
            }
        }

        float v = (float)(area * inv_spp);

        if (quality == 2 && has_drop == 0)
        {
            double mid = 0.5 * (s0 + s1);
            int32_t im = sd_floor_i32(mid);
            float t = (float)(mid - (double)im);
            int32_t c0 = sd_clampi(im - 1, 0, window_last);
            int32_t c1 = sd_clampi(im, 0, window_last);
            int32_t c2 = sd_clampi(im + 1, 0, window_last);
            int32_t c3 = sd_clampi(im + 2, 0, window_last);
            float p0 = lum_ring[sd_ring_slot(base_slot, c0, ring_mask)];
            float p1 = lum_ring[sd_ring_slot(base_slot, c1, ring_mask)];
            float p2 = lum_ring[sd_ring_slot(base_slot, c2, ring_mask)];
            float p3 = lum_ring[sd_ring_slot(base_slot, c3, ring_mask)];
            float cubic = sd_catmull(p0, p1, p2, p3, t);
            float cubic_weight = spp < 2.5 ? 0.55f : (spp < 4.8 ? 0.30f : 0.15f);
            v = (1.0f - cubic_weight) * v + cubic_weight * cubic;
        }

        v = sd_clamp01f(v);

        if (has_drop != 0)
        {
            drops++;
            if (anti_tear && has_prev_clean && prev_clean)
            {
                float blend = quality == 2 ? 0.65f : 0.45f;
                v = (1.0f - blend) * v + blend * prev_clean[x];
            }
        }

        out_line[x] = v;
    }

    if (out_dropout_pixels) *out_dropout_pixels = drops;
    return 0;
}
