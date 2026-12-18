// Freestanding Windows support. The DSP has no C runtime or global constructors.
#include <stddef.h>
int _fltused = 0;
void *memcpy(void *dest, const void *src, size_t n) {
    unsigned char *d = dest;
    const unsigned char *s = src;
    for (size_t j = 0; j < n; j++) d[j] = s[j];
    return dest;
}
void *memset(void *dest, int value, size_t n) {
    unsigned char *d = dest;
    for (size_t j = 0; j < n; j++) d[j] = (unsigned char)value;
    return dest;
}
void *memmove(void *dest, const void *src, size_t n) {
    if ((size_t)dest <= (size_t)src) return memcpy(dest, src, n);
    unsigned char *d = dest;
    const unsigned char *s = src;
    while (n) { --n; d[n] = s[n]; }
    return dest;
}
