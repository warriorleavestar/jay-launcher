#ifndef JAY_JIT_OPTIONS_H
#define JAY_JIT_OPTIONS_H

#include <string.h>

// On small Android CPUs, keep one C1 and one C2 compiler for 1.20.1. A third
// compiler can compete with input, rendering and terrain generation during play.
static inline int jay_limit_jit_threads(const char *const *options, int count, long cpus) {
    if (cpus < 3 || cpus > 8) return 0;
    int supported_game = 0;
    for (int i = 0; i < count; i++) {
        const char *opt = options[i];
        if (!opt) continue;
        if (strcmp(opt, "-Djay.minecraft.baseVersion=1.20.1") == 0) supported_game = 1;
        if (strstr(opt, "CICompilerCount") || strstr(opt, "TieredCompilation") ||
            strstr(opt, "TieredStopAtLevel") || strstr(opt, "ActiveProcessorCount") ||
            strcmp(opt, "-Xint") == 0) return 0;
    }
    return supported_game;
}

#endif
