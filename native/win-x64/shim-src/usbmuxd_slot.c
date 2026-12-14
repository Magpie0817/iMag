/* 由 gen_thunks.py 生成，请勿手改。
 * 源库：libusbmuxd-2.0.dll
 *
 * shim_bind() 在 DLL 加载时（CRT 初始化）把每条 thunk 的 slot 指向真实库里的函数。
 * 真实库是本 DLL 的静态导入依赖（见 shim_anchor），所以此处它一定已经加载，
 * 这里只用 GetModuleHandleA —— 不在 DllMain 里触发加载器。 */
#include <windows.h>
#include <stddef.h>

extern void *__imp_libusbmuxd_set_debug_level;

/* 只为在导入表里留下一条指向真实库的记录，值本身不用 */
void *shim_anchor = (void *)&__imp_libusbmuxd_set_debug_level;

typedef struct { void *volatile *slot; const char *name; } shim_entry;

extern void *slot_libusbmuxd_set_debug_level, *slot_libusbmuxd_set_use_inotify, *slot_libusbmuxd_version, *slot_usbmuxd_connect, *slot_usbmuxd_delete_pair_record, *slot_usbmuxd_device_list_free, *slot_usbmuxd_disconnect, *slot_usbmuxd_events_subscribe, *slot_usbmuxd_events_unsubscribe, *slot_usbmuxd_get_device, *slot_usbmuxd_get_device_by_udid, *slot_usbmuxd_get_device_list, *slot_usbmuxd_read_buid, *slot_usbmuxd_read_pair_record, *slot_usbmuxd_recv, *slot_usbmuxd_recv_timeout, *slot_usbmuxd_save_pair_record, *slot_usbmuxd_save_pair_record_with_device_id, *slot_usbmuxd_send, *slot_usbmuxd_subscribe, *slot_usbmuxd_unsubscribe;

static const shim_entry g_entries[] = {
    { &slot_libusbmuxd_set_debug_level, "libusbmuxd_set_debug_level" },
    { &slot_libusbmuxd_set_use_inotify, "libusbmuxd_set_use_inotify" },
    { &slot_libusbmuxd_version, "libusbmuxd_version" },
    { &slot_usbmuxd_connect, "usbmuxd_connect" },
    { &slot_usbmuxd_delete_pair_record, "usbmuxd_delete_pair_record" },
    { &slot_usbmuxd_device_list_free, "usbmuxd_device_list_free" },
    { &slot_usbmuxd_disconnect, "usbmuxd_disconnect" },
    { &slot_usbmuxd_events_subscribe, "usbmuxd_events_subscribe" },
    { &slot_usbmuxd_events_unsubscribe, "usbmuxd_events_unsubscribe" },
    { &slot_usbmuxd_get_device, "usbmuxd_get_device" },
    { &slot_usbmuxd_get_device_by_udid, "usbmuxd_get_device_by_udid" },
    { &slot_usbmuxd_get_device_list, "usbmuxd_get_device_list" },
    { &slot_usbmuxd_read_buid, "usbmuxd_read_buid" },
    { &slot_usbmuxd_read_pair_record, "usbmuxd_read_pair_record" },
    { &slot_usbmuxd_recv, "usbmuxd_recv" },
    { &slot_usbmuxd_recv_timeout, "usbmuxd_recv_timeout" },
    { &slot_usbmuxd_save_pair_record, "usbmuxd_save_pair_record" },
    { &slot_usbmuxd_save_pair_record_with_device_id, "usbmuxd_save_pair_record_with_device_id" },
    { &slot_usbmuxd_send, "usbmuxd_send" },
    { &slot_usbmuxd_subscribe, "usbmuxd_subscribe" },
    { &slot_usbmuxd_unsubscribe, "usbmuxd_unsubscribe" },
};

__attribute__((constructor))
static void shim_bind(void)
{
    HMODULE real = GetModuleHandleA("libusbmuxd-2.0.dll");
    if (real == NULL) real = LoadLibraryA("libusbmuxd-2.0.dll");   /* 理论上走不到，兜底 */
    if (real == NULL) return;                            /* 绑定失败 -> 调用时才会暴露 */

    for (size_t i = 0; i < sizeof(g_entries) / sizeof(g_entries[0]); ++i)
        *g_entries[i].slot = (void *)GetProcAddress(real, g_entries[i].name);
}
