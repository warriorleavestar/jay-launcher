#include <assert.h>
#include "../../src/Amber.Android.Native/jay_jit_options.h"

int main(void) {
    const char *game[] = {"-Djay.minecraft.baseVersion=1.20.1", "-Xmx1536m"};
    assert(jay_limit_jit_threads(game, 2, 4));
    assert(jay_limit_jit_threads(game, 2, 8));
    assert(!jay_limit_jit_threads(game, 2, 2));
    assert(!jay_limit_jit_threads(game, 2, 12));
    assert(!jay_limit_jit_threads(game, 0, 4));
    const char *override[] = {"-XX:CICompilerCount=4", game[0]};
    assert(!jay_limit_jit_threads(override, 2, 4));
    const char *custom[] = {game[0], "-XX:-TieredCompilation"};
    assert(!jay_limit_jit_threads(custom, 2, 4));
    const char *other[] = {"-Djay.minecraft.baseVersion=1.21.1"};
    assert(!jay_limit_jit_threads(other, 1, 4));
}
