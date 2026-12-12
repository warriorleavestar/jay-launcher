#include <dlfcn.h>
#include <errno.h>
#include <fcntl.h>
#include <limits.h>
#include <signal.h>

#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/wait.h>
#include <unistd.h>
extern char **environ;

// Only the library next to this APK-installed bridge is used as an executable.
static pid_t physics_child = -1;
static void spawn_error(JNIEnv *env, int error) {
    jclass type = (*env)->FindClass(env, "java/io/IOException");
    if (type) (*env)->ThrowNew(env, type, strerror(error));
}
static void start_child(JNIEnv *env, jclass cls, jobjectArray input, jstring log_name) {
    if (physics_child > 0) { spawn_error(env, EBUSY); return; }
    Dl_info info;
    if (!dladdr((void *)&start_child, &info) || !info.dli_fname) { spawn_error(env, ENOENT); return; }
    char canonical[PATH_MAX];
    if (!realpath(info.dli_fname, canonical)) { spawn_error(env, errno); return; }
    const char *slash = strrchr(canonical, '/');
    if (!slash) { spawn_error(env, ENOENT); return; }
    char loader[PATH_MAX];
    int len = snprintf(loader, sizeof(loader), "%.*s/libguestloader.so", (int)(slash-canonical), canonical);
    if (len < 0 || (size_t)len >= sizeof(loader)) { spawn_error(env, ENAMETOOLONG); return; }
    jsize count = (*env)->GetArrayLength(env, input);
    if (count < 1 || count > 24) { spawn_error(env, EINVAL); return; }
    jstring strings[24] = {0}; char *args[26] = {loader};
    const char *log = NULL;
    int err = 0;
    for (jsize i = 0; i < count; i++) {
        strings[i] = (jstring)(*env)->GetObjectArrayElement(env, input, i);
        if (!strings[i]) { err = EINVAL; goto done; }
        args[i+1] = (char *)(*env)->GetStringUTFChars(env, strings[i], NULL);
        if (!args[i+1]) goto done;
    }
    log = (*env)->GetStringUTFChars(env, log_name, NULL);
    if (!log) goto done;
    int log_fd = open(log, O_WRONLY|O_CREAT|O_TRUNC|O_CLOEXEC, 0600);
    if (log_fd < 0) { err=errno; goto done; }
    int null_fd = open("/dev/null", O_RDONLY|O_CLOEXEC);
    if (null_fd < 0) { err=errno; close(log_fd); goto done; }
    int status_pipe[2];
    if (pipe2(status_pipe,O_CLOEXEC)<0) { err=errno; close(log_fd); close(null_fd); goto done; }
    // Only async-signal-safe operations run in the forked child before execve.
    pid_t pid=fork();
    if(pid==0){
        close(status_pipe[0]);
        if(dup2(null_fd,STDIN_FILENO)>=0 && dup2(log_fd,STDOUT_FILENO)>=0 &&
           dup2(log_fd,STDERR_FILENO)>=0) execve(loader,args,environ);
        int child_errno=errno;
        while(write(status_pipe[1],&child_errno,sizeof(child_errno))<0 && errno==EINTR){}
        _exit(127);
    }
    if(pid<0)err=errno;
    close(null_fd);close(log_fd);close(status_pipe[1]);
    if(pid>0){
        ssize_t received;
        do {received=read(status_pipe[0],&err,sizeof(err));} while(received<0 && errno==EINTR);
        if(received==0)physics_child=pid;
        else {
            if(received<0 || received!=(ssize_t)sizeof(err)){err=EIO;kill(pid,SIGKILL);}
            while(waitpid(pid,NULL,0)<0 && errno==EINTR){}
        }
    }
    close(status_pipe[0]);
done:
    if (log) (*env)->ReleaseStringUTFChars(env, log_name, log);
    for (jsize i = 0; i < count; i++) {
        if (args[i+1]) (*env)->ReleaseStringUTFChars(env, strings[i], args[i+1]);
        if (strings[i]) (*env)->DeleteLocalRef(env, strings[i]);
    }
    if (err && !(*env)->ExceptionCheck(env)) spawn_error(env, err);
}
static jboolean child_alive(JNIEnv *env, jclass cls) {
    if (physics_child <= 0) return JNI_FALSE;
    pid_t result;
    do {result = waitpid(physics_child, NULL, WNOHANG);} while (result < 0 && errno == EINTR);
    if (result == 0) return JNI_TRUE;
    physics_child = -1;
    return JNI_FALSE;
}
static void stop_child(JNIEnv *env, jclass cls) {
    if (!child_alive(env, cls)) return;
    kill(physics_child, SIGKILL);
    while (waitpid(physics_child,NULL,0)<0 && errno==EINTR) {}
    physics_child = -1;
}
