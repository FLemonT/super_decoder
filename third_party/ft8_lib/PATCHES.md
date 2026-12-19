# Local Patches to `ft8_lib`

- **Project**: `ft8_lib` (<https://github.com/kgoba/ft8_lib>), MIT License, Copyright (c) 2018 Kārlis Goba
- **Upstream source commit**: `9fec6ca39886edbf96f4f5e71edc76da5074e871`
- **Vendored subset**: `common/common.h`, `common/monitor.{c,h}`, `ft8/*.{c,h}`, `fft/*.{c,h}` plus the bundled KISS FFT license text `fft/BSD-3-Clause.txt`. Demo programs, audio device code and test WAV files are not vendored.
- **License files**: `third_party/ft8_lib/LICENSE` (MIT) and `third_party/ft8_lib/fft/BSD-3-Clause.txt` (KISS FFT, BSD-3-Clause; upstream KISS FFT source files are unmodified).

## Summary of Local Changes

### `ft8/message.c`

1. **Windows / Zig `cc` portability (`unpackgrid`)**:
   - Replaced POSIX `stpcpy(dst, "R ")` with portable C byte writes (`dst[0] = 'R'; dst[1] = ' '; dst += 2;`) to resolve implicit `stpcpy` declaration compile errors on Windows toolchains (e.g., `zig cc` targeting MSVC/MinGW).
2. **Decode error handling and scratch buffer initialization (`ftx_message_decode`)**:
   - Zero-initialized the scratch buffer `buf[35]` (`= { 0 }`) so partial/failed decodes cannot read uninitialized stack memory.
   - Guarded field joining with `(rc == FTX_MESSAGE_RC_OK) && (field1 != NULL)` and reset `offsets->types` / `offsets->offsets` on error so failed decodes leave `message` empty and `offsets` clean.
3. **Output field width and invalid grid/report validation (`unpackgrid`, `lookup_callsign`)**:
   - Rejected `igrid4 == MAXGRID4` (`32400`) instead of aliasing to `AA00`, and rejected out-of-range 2-digit signal reports (`report < -99 || report > 99`) with `-1` (`FTX_MESSAGE_RC_ERROR_GRID`) so `int_to_dd(..., 2, true)` never emits non-digit garbage or unsafe field widths.
   - Forced NUL termination on `c11[sizeof(c11) - 1]` in `lookup_callsign` before `add_brackets` so bracketed callsigns cannot exceed the 13-character (`14`-byte) field slot in `buf` / `FTX_MAX_MESSAGE_LENGTH`.

### `common/monitor.c`

1. **Header cleanup (`#include <string.h>`)**: added the missing `<string.h>` include for the `memset` call used by `monitor_init`.
2. **Suppress routine stderr logging (`LOG_LEVEL`)**:
   - Raised `LOG_LEVEL` from `LOG_INFO` to `LOG_ERROR` so `monitor_init` does not write routine `LOG_INFO` / `LOG_DEBUG` diagnostics to `stderr` on every receive cycle.
3. **Safe allocation handling and idempotent cleanup (`monitor_init`, `monitor_free`, `waterfall_init`, `waterfall_free`)**:
   - Guarded `monitor_init` against `NULL` arguments and invalid non-positive dimensions, and zero-initialized `*me` before allocating.
   - Added `NULL` / zero-size checks for `window`, `last_frame`, `fft_work`, `fft_cfg`, `ifft_work`/`ifft_cfg` (when `WATERFALL_USE_PHASE` is defined), and `wf.mag`, calling `monitor_free(me)` and returning early on any failure so allocation failures cannot dereference `NULL` or leak prior buffers.
   - Used `size_t` arithmetic for `mag_size` in `waterfall_init`.
   - Made `monitor_free` and `waterfall_free` `NULL`-safe and idempotent (nulling all freed pointers and freeing `ifft_work` when `WATERFALL_USE_PHASE` is enabled) so callers that detect `NULL` pointers after `monitor_init` can safely invoke `monitor_free`.
