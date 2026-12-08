#include <errno.h>
#include <fcntl.h>
#include <jni.h>
#include <linux/filter.h>
#include <net/if.h>
#include <string.h>
#include <sys/socket.h>

/* Public Os.fcntlInt is API 30+, but descriptor imports also run on API 26–29.
 * No paths or repository operations cross this helper. */
JNIEXPORT jint JNICALL
Java_com_everyonesoftware_clover_service_DescriptorIo_makeNonblocking(
    JNIEnv *env, jclass klass, jint fd) {
    (void)env;
    (void)klass;
    int flags = fcntl(fd, F_GETFL);
    if (flags == -1) return errno;
    return fcntl(fd, F_SETFL, flags | O_NONBLOCK) == -1 ? errno : 0;
}

/* Exact destination address alone does not scope ingress. If the OS denies this
 * device binding, the caller must omit the endpoint. */
JNIEXPORT jint JNICALL
Java_com_everyonesoftware_clover_service_DescriptorIo_bindIngressInterface(
    JNIEnv *env, jclass klass, jint fd, jstring interface_name) {
    (void)klass;
    const char *name = (*env)->GetStringUTFChars(env, interface_name, NULL);
    if (!name) return ENOMEM;
    size_t length = strlen(name);
    int status = 0;
    if (length == 0 || length >= IFNAMSIZ) {
        status = EINVAL;
    } else if (setsockopt(fd, SOL_SOCKET, SO_BINDTODEVICE, name, length + 1) == -1) {
        status = errno;
    } else {
        char bound[IFNAMSIZ] = {0};
        socklen_t size = sizeof(bound);
        if (getsockopt(fd, SOL_SOCKET, SO_BINDTODEVICE, bound, &size) == -1) status = errno;
        else if (size != length + 1 || memcmp(bound, name, length + 1) != 0) status = ENODEV;
    }
    (*env)->ReleaseStringUTFChars(env, interface_name, name);
    return status;
}

/* Classic socket filters can scope UDP ingress, but cannot substitute for
 * SO_BINDTODEVICE on TCP. Lock the datagram filter before use. */
JNIEXPORT jint JNICALL
Java_com_everyonesoftware_clover_service_DescriptorIo_filterUdpIngressInterface(
    JNIEnv *env, jclass klass, jint fd, jint index) {
    (void)env;
    (void)klass;
    if (index <= 0) return EINVAL;
    int type = 0;
    socklen_t size = sizeof(type);
    if (getsockopt(fd, SOL_SOCKET, SO_TYPE, &type, &size) == -1) return errno;
    if (type != SOCK_DGRAM) return EPROTOTYPE;
    struct sock_filter code[] = {
        BPF_STMT(BPF_LD | BPF_W | BPF_ABS, (unsigned)(SKF_AD_OFF + SKF_AD_IFINDEX)),
        BPF_JUMP(BPF_JMP | BPF_JEQ | BPF_K, (unsigned)index, 0, 1),
        BPF_STMT(BPF_RET | BPF_K, ~0U),
        BPF_STMT(BPF_RET | BPF_K, 0),
    };
    struct sock_fprog program = { sizeof(code) / sizeof(*code), code };
    if (setsockopt(fd, SOL_SOCKET, SO_ATTACH_FILTER, &program, sizeof(program)) == -1) return errno;
    int lock = 1;
    return setsockopt(fd, SOL_SOCKET, SO_LOCK_FILTER, &lock, sizeof(lock)) == -1 ? errno : 0;
}
