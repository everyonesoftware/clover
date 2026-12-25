#include <errno.h>

#include <jni.h>
#include <linux/filter.h>
#include <net/if.h>
#include <netinet/in.h>
#include <poll.h>
#include <stdint.h>
#include <string.h>
#include <sys/socket.h>

/* Keep diagnostic stage codes in sync with LanRouteListener.kt. */
enum ingress_stage {
    INGRESS_OK = 0,
    INGRESS_SET = 1,
    INGRESS_GET = 2,
    INGRESS_MISMATCH = 3,
    INGRESS_INVALID = 4,
    INGRESS_STRING = 5,
};

struct ingress_result {
    enum ingress_stage stage;
    int error;
};

/* Exact destination address alone does not scope ingress. If the OS denies this
 * device binding, the caller must omit the endpoint. */
static struct ingress_result bind_ingress_interface(JNIEnv *env, jint fd, jstring interface_name) {
    const char *name = (*env)->GetStringUTFChars(env, interface_name, NULL);
    if (!name) return (struct ingress_result){ INGRESS_STRING, ENOMEM };
    size_t length = strlen(name);
    struct ingress_result result = { INGRESS_OK, 0 };
    if (length == 0 || length >= IFNAMSIZ) {
        result = (struct ingress_result){ INGRESS_INVALID, EINVAL };
    } else if (setsockopt(fd, SOL_SOCKET, SO_BINDTODEVICE, name, length + 1) == -1) {
        result = (struct ingress_result){ INGRESS_SET, errno };
    } else {
        char bound[IFNAMSIZ] = {0};
        socklen_t size = sizeof(bound);
        if (getsockopt(fd, SOL_SOCKET, SO_BINDTODEVICE, bound, &size) == -1) {
            result = (struct ingress_result){ INGRESS_GET, errno };
        } else if (size != length + 1 || memcmp(bound, name, length + 1) != 0) {
            result = (struct ingress_result){ INGRESS_MISMATCH, ENODEV };
        }
    }
    (*env)->ReleaseStringUTFChars(env, interface_name, name);
    return result;
}

JNIEXPORT jint JNICALL
Java_com_everyonesoftware_clover_service_DescriptorIo_bindIngressInterface(
    JNIEnv *env, jclass klass, jint fd, jstring interface_name) {
    (void)klass;
    return bind_ingress_interface(env, fd, interface_name).error;
}

JNIEXPORT jlong JNICALL
Java_com_everyonesoftware_clover_service_DescriptorIo_bindIngressInterfaceDiagnostic(
    JNIEnv *env, jclass klass, jint fd, jstring interface_name) {
    (void)klass;
    struct ingress_result result = bind_ingress_interface(env, fd, interface_name);
    return ((jlong)result.stage << 32) | (uint32_t)result.error;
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

JNIEXPORT jint JNICALL
Java_com_everyonesoftware_clover_service_DescriptorIo_enableRecoveryPacketInfo(
    JNIEnv *env, jclass klass, jint fd) {
    (void)env;
    (void)klass;
    int on = 1;
    return setsockopt(fd, IPPROTO_IP, IP_PKTINFO, &on, sizeof(on)) == -1 ? errno : 0;
}

/* ipi_addr is the wire destination; ipi_spec_dst may name a different local address. */
JNIEXPORT jint JNICALL
Java_com_everyonesoftware_clover_service_DescriptorIo_receiveRecoveryDatagram(
    JNIEnv *env, jclass klass, jint fd, jint timeout, jint index, jint local, jint broadcast,
    jbyteArray payload, jbyteArray endpoint) {
    (void)klass;
    jbyte bytes[512];
    jsize capacity = (*env)->GetArrayLength(env, payload);
    if (index <= 0 || timeout <= 0 || capacity <= 0 || (size_t)capacity > sizeof(bytes) ||
        (*env)->GetArrayLength(env, endpoint) != 6) return -EINVAL;
    struct pollfd pollfd = { .fd = fd, .events = POLLIN };
    int ready = poll(&pollfd, 1, timeout);
    if (ready < 0) return errno == EINTR ? 0 : -errno;
    if (ready == 0) return 0;
    if (!(pollfd.revents & POLLIN)) return -EIO;

    struct sockaddr_storage peer = {0};
    struct iovec vector = { .iov_base = bytes, .iov_len = (size_t)capacity };
    union { struct cmsghdr align; unsigned char bytes[CMSG_SPACE(sizeof(struct in_pktinfo))]; } control;
    struct msghdr msg = { .msg_name = &peer, .msg_namelen = sizeof(peer), .msg_iov = &vector,
        .msg_iovlen = 1, .msg_control = control.bytes, .msg_controllen = sizeof(control.bytes) };
    ssize_t received = recvmsg(fd, &msg, MSG_DONTWAIT);
    if (received < 0) return errno == EAGAIN || errno == EINTR ? 0 : -errno;
    if (!received || (msg.msg_flags & (MSG_TRUNC | MSG_CTRUNC))) return 0;
    const struct in_pktinfo *info = NULL;
    for (struct cmsghdr *cmsg = CMSG_FIRSTHDR(&msg); cmsg; cmsg = CMSG_NXTHDR(&msg, cmsg)) {
        if (cmsg->cmsg_level == IPPROTO_IP && cmsg->cmsg_type == IP_PKTINFO &&
            cmsg->cmsg_len >= CMSG_LEN(sizeof(struct in_pktinfo))) {
            if (info) return 0;
            info = (const struct in_pktinfo *)CMSG_DATA(cmsg);
        }
    }
    if (!info || info->ipi_ifindex != index) return 0;
    uint32_t destination = ntohl(info->ipi_addr.s_addr);
    if (destination != (uint32_t)local && (!broadcast || destination != (uint32_t)broadcast)) return 0;

    jbyte source[6];
    if (peer.ss_family == AF_INET && msg.msg_namelen >= sizeof(struct sockaddr_in)) {
        const struct sockaddr_in *v4 = (const struct sockaddr_in *)&peer;
        memcpy(source, &v4->sin_addr, 4);
        memcpy(source + 4, &v4->sin_port, 2);
    } else if (peer.ss_family == AF_INET6 && msg.msg_namelen >= sizeof(struct sockaddr_in6)) {
        const struct sockaddr_in6 *v6 = (const struct sockaddr_in6 *)&peer;
        if (!IN6_IS_ADDR_V4MAPPED(&v6->sin6_addr)) return 0;
        memcpy(source, v6->sin6_addr.s6_addr + 12, 4);
        memcpy(source + 4, &v6->sin6_port, 2);
    } else return 0;
    (*env)->SetByteArrayRegion(env, endpoint, 0, sizeof(source), source);
    (*env)->SetByteArrayRegion(env, payload, 0, (jsize)received, bytes);
    return (jint)received;
}
