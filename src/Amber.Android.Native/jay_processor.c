// Forge runs each processor in a separate JVM. Android permits starting an APK-native
// executable, while the JVM libraries and modules live in the verified runtime directory.
#include <dlfcn.h>
#include <jni.h>
#include <limits.h>
#include <malloc.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

typedef int (*launch_fn)(int, char **, int, const char **, int, const char **,
                         const char *, const char *, const char *, const char *,
                         jboolean, jboolean, jboolean, jint);

int main(int argc, char **argv) {
#if defined(__aarch64__)
    // The standalone HotSpot runtime stores native pointers without their top byte.
    // The executable starts outside the app's zygote and has its own allocator.
    mallopt(M_BIONIC_SET_HEAP_TAGGING_LEVEL, M_HEAP_TAGGING_LEVEL_NONE);
#endif
    const char *home = getenv("JAVA_HOME");
    char library[PATH_MAX];
    if (!home || snprintf(library, sizeof(library), "%s/lib/libjli.so", home) >= (int)sizeof(library))
        return 2;
    void *jli = dlopen(library, RTLD_NOW | RTLD_GLOBAL);
    launch_fn launch = jli ? (launch_fn)dlsym(jli, "JLI_Launch") : NULL;
    if (!launch) {
        fprintf(stderr, "Cannot initialize the Android Java launcher: %s\n", dlerror());
        return 1;
    }
    return launch(argc, argv, 0, NULL, 0, NULL, "", "", "java", "java",
                  JNI_FALSE, JNI_FALSE, JNI_FALSE, 0);
}
