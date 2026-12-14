/*
 * usbmuxd.dll —— 兼容转发层
 *
 * 其余 24 个导出由 .def 转发到 libusbmuxd-2.0.dll；
 * 这里只补 4 个新版已删除的全局开关（新版改用 usbmuxd 连接参数）。
 * 应用本身不直接调用 usbmuxd 的这套接口，空实现只为入口点可解析。
 */
#include <stdint.h>

int usbmuxd_set_socket_type(int value) { (void)value; return 0; }

int usbmuxd_get_socket_type(int *value)
{
    if (value != NULL) *value = 0;
    return 0;
}

int usbmuxd_set_tcp_endpoint(const char *host, uint16_t port)
{
    (void)host; (void)port;
    return 0;
}

int usbmuxd_get_tcp_endpoint(char **host, uint16_t *port)
{
    if (host != NULL) *host = NULL;
    if (port != NULL) *port = 0;
    return 0;
}
