#include <stdint.h>
#include "child.inc"
static jclass channel, bridge;
static jmethodID remember, entries[114];
JNIEXPORT jint JNICALL JNI_OnLoad(JavaVM *vm, void *unused) {
    JNIEnv *e = NULL;
    if ((*vm)->GetEnv(vm, (void **)&e, JNI_VERSION_1_6) != JNI_OK) return JNI_ERR;
    jclass c = (*e)->FindClass(e,"nz/work/minecraft/jay/krunch/Calls");
    if (!c) return JNI_ERR;
    channel = (*e)->NewGlobalRef(e,c);
    c = (*e)->FindClass(e,"nz/work/minecraft/jay/krunch/Bridge");
    if (!c || !channel) return JNI_ERR;
    bridge = (*e)->NewGlobalRef(e,c);
    if (!bridge) return JNI_ERR;
    JNINativeMethod lifecycle[] = {
        {"startChild", "([Ljava/lang/String;Ljava/lang/String;)V", (void *)&start_child},
        {"childAlive", "()Z", (void *)&child_alive},
        {"stopChild", "()V", (void *)&stop_child}
    };
    if ((*e)->RegisterNatives(e,bridge,lifecycle,3) != JNI_OK) return JNI_ERR;
    remember = (*e)->GetStaticMethodID(e,bridge,"remember","(JLjava/nio/ByteBuffer;)V");
    if (!remember) return JNI_ERR;
    #include "entries.inc"
    jmethodID start = (*e)->GetStaticMethodID(e,bridge,"start","()V");
    if (!start) return JNI_ERR;
    (*e)->CallStaticVoidMethod(e,bridge,start);
    return (*e)->ExceptionCheck(e) ? JNI_ERR : JNI_VERSION_1_6;
}
