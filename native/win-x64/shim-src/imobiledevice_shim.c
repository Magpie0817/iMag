/*
 * imobiledevice.dll —— 兼容转发层
 *
 * 目的：让 imobiledevice-net 1.3.17 的托管封装能直接吃新版（上游）libimobiledevice-1.0.dll。
 *
 * 做法：
 *   - 其余 296 个导出全部由 .def 用「转发」指向 libimobiledevice-1.0.dll（零代码、零拷贝）；
 *   - 只有下面这几个「托管层声明了、新版库里没有」的符号在这里真正实现。
 */
#include <stdint.h>
#include <stdlib.h>
#include <string.h>

/* ------------------------------------------------------------------
 * 1) 字符串封送辅助（libimobiledevice-win32 fork 私有，上游没有）
 *
 * 托管侧的 StringHelper 把 char* 转成 .NET string 时：
 *   pinvoke_get_string_length(ptr, out ulong len) -> 按 len 字节拷 UTF-8
 *   pinvoke_free_string(ptr)                      -> 释放
 * 语义就是 strlen + free，返回 0 表示成功。
 * ------------------------------------------------------------------ */
int pinvoke_get_string_length(const char *string, uint64_t *length)
{
    if (length == NULL) return -1;
    *length = (string == NULL) ? 0 : (uint64_t)strlen(string);
    return 0;
}

int pinvoke_free_string(void *string)
{
    if (string != NULL) free(string);   /* 与本机其余库同为 msvcrt 堆 */
    return 0;
}

/* ------------------------------------------------------------------
 * 2) 上游已删除的旧接口（socket type / tcp endpoint / debug 回调）
 *
 * 新版 libimobiledevice 用 idevice_options 位掩码取代了这些全局开关，
 * 由库自己决定走 USB 还是网络。应用从未调用它们，这里给无副作用的空实现，
 * 只为让 DllImport 能解析到入口点。
 * ------------------------------------------------------------------ */
void idevice_set_debug_callback(void *callback) { (void)callback; }

int idevice_set_socket_type(int value) { (void)value; return 0; }

int idevice_get_socket_type(int *value)
{
    /* 0 = USB（IDEVICE_SOCKET_TYPE_USB），与应用实际使用方式一致 */
    if (value != NULL) *value = 0;
    return 0;
}

int idevice_set_tcp_endpoint(const char *host, uint16_t port)
{
    (void)host; (void)port;
    return 0;
}

int idevice_get_tcp_endpoint(char **host, uint16_t *port)
{
    if (host != NULL) *host = NULL;
    if (port != NULL) *port = 0;
    return 0;
}

/* ------------------------------------------------------------------
 * 3) screenshotr 的释放函数（应用不截图，但托管层声明了）
 * ------------------------------------------------------------------ */
int screenshotr_screenshot_free(void *data)
{
    if (data != NULL) free(data);
    return 0;
}
