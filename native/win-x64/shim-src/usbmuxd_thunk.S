/* 由 gen_thunks.py 生成，请勿手改。
 * 源库：libusbmuxd-2.0.dll
 * 每个导出一条 jmp，目标地址在 DLL 加载时由 usbmuxd_slot.c 的构造函数填好。 */

    .text

    .p2align 4
    .globl libusbmuxd_set_debug_level
libusbmuxd_set_debug_level:
    jmp *slot_libusbmuxd_set_debug_level(%rip)

    .p2align 4
    .globl libusbmuxd_set_use_inotify
libusbmuxd_set_use_inotify:
    jmp *slot_libusbmuxd_set_use_inotify(%rip)

    .p2align 4
    .globl libusbmuxd_version
libusbmuxd_version:
    jmp *slot_libusbmuxd_version(%rip)

    .p2align 4
    .globl usbmuxd_connect
usbmuxd_connect:
    jmp *slot_usbmuxd_connect(%rip)

    .p2align 4
    .globl usbmuxd_delete_pair_record
usbmuxd_delete_pair_record:
    jmp *slot_usbmuxd_delete_pair_record(%rip)

    .p2align 4
    .globl usbmuxd_device_list_free
usbmuxd_device_list_free:
    jmp *slot_usbmuxd_device_list_free(%rip)

    .p2align 4
    .globl usbmuxd_disconnect
usbmuxd_disconnect:
    jmp *slot_usbmuxd_disconnect(%rip)

    .p2align 4
    .globl usbmuxd_events_subscribe
usbmuxd_events_subscribe:
    jmp *slot_usbmuxd_events_subscribe(%rip)

    .p2align 4
    .globl usbmuxd_events_unsubscribe
usbmuxd_events_unsubscribe:
    jmp *slot_usbmuxd_events_unsubscribe(%rip)

    .p2align 4
    .globl usbmuxd_get_device
usbmuxd_get_device:
    jmp *slot_usbmuxd_get_device(%rip)

    .p2align 4
    .globl usbmuxd_get_device_by_udid
usbmuxd_get_device_by_udid:
    jmp *slot_usbmuxd_get_device_by_udid(%rip)

    .p2align 4
    .globl usbmuxd_get_device_list
usbmuxd_get_device_list:
    jmp *slot_usbmuxd_get_device_list(%rip)

    .p2align 4
    .globl usbmuxd_read_buid
usbmuxd_read_buid:
    jmp *slot_usbmuxd_read_buid(%rip)

    .p2align 4
    .globl usbmuxd_read_pair_record
usbmuxd_read_pair_record:
    jmp *slot_usbmuxd_read_pair_record(%rip)

    .p2align 4
    .globl usbmuxd_recv
usbmuxd_recv:
    jmp *slot_usbmuxd_recv(%rip)

    .p2align 4
    .globl usbmuxd_recv_timeout
usbmuxd_recv_timeout:
    jmp *slot_usbmuxd_recv_timeout(%rip)

    .p2align 4
    .globl usbmuxd_save_pair_record
usbmuxd_save_pair_record:
    jmp *slot_usbmuxd_save_pair_record(%rip)

    .p2align 4
    .globl usbmuxd_save_pair_record_with_device_id
usbmuxd_save_pair_record_with_device_id:
    jmp *slot_usbmuxd_save_pair_record_with_device_id(%rip)

    .p2align 4
    .globl usbmuxd_send
usbmuxd_send:
    jmp *slot_usbmuxd_send(%rip)

    .p2align 4
    .globl usbmuxd_subscribe
usbmuxd_subscribe:
    jmp *slot_usbmuxd_subscribe(%rip)

    .p2align 4
    .globl usbmuxd_unsubscribe
usbmuxd_unsubscribe:
    jmp *slot_usbmuxd_unsubscribe(%rip)

    .data

    .p2align 3
    .globl slot_libusbmuxd_set_debug_level
slot_libusbmuxd_set_debug_level:
    .quad 0

    .p2align 3
    .globl slot_libusbmuxd_set_use_inotify
slot_libusbmuxd_set_use_inotify:
    .quad 0

    .p2align 3
    .globl slot_libusbmuxd_version
slot_libusbmuxd_version:
    .quad 0

    .p2align 3
    .globl slot_usbmuxd_connect
slot_usbmuxd_connect:
    .quad 0

    .p2align 3
    .globl slot_usbmuxd_delete_pair_record
slot_usbmuxd_delete_pair_record:
    .quad 0

    .p2align 3
    .globl slot_usbmuxd_device_list_free
slot_usbmuxd_device_list_free:
    .quad 0

    .p2align 3
    .globl slot_usbmuxd_disconnect
slot_usbmuxd_disconnect:
    .quad 0

    .p2align 3
    .globl slot_usbmuxd_events_subscribe
slot_usbmuxd_events_subscribe:
    .quad 0

    .p2align 3
    .globl slot_usbmuxd_events_unsubscribe
slot_usbmuxd_events_unsubscribe:
    .quad 0

    .p2align 3
    .globl slot_usbmuxd_get_device
slot_usbmuxd_get_device:
    .quad 0

    .p2align 3
    .globl slot_usbmuxd_get_device_by_udid
slot_usbmuxd_get_device_by_udid:
    .quad 0

    .p2align 3
    .globl slot_usbmuxd_get_device_list
slot_usbmuxd_get_device_list:
    .quad 0

    .p2align 3
    .globl slot_usbmuxd_read_buid
slot_usbmuxd_read_buid:
    .quad 0

    .p2align 3
    .globl slot_usbmuxd_read_pair_record
slot_usbmuxd_read_pair_record:
    .quad 0

    .p2align 3
    .globl slot_usbmuxd_recv
slot_usbmuxd_recv:
    .quad 0

    .p2align 3
    .globl slot_usbmuxd_recv_timeout
slot_usbmuxd_recv_timeout:
    .quad 0

    .p2align 3
    .globl slot_usbmuxd_save_pair_record
slot_usbmuxd_save_pair_record:
    .quad 0

    .p2align 3
    .globl slot_usbmuxd_save_pair_record_with_device_id
slot_usbmuxd_save_pair_record_with_device_id:
    .quad 0

    .p2align 3
    .globl slot_usbmuxd_send
slot_usbmuxd_send:
    .quad 0

    .p2align 3
    .globl slot_usbmuxd_subscribe
slot_usbmuxd_subscribe:
    .quad 0

    .p2align 3
    .globl slot_usbmuxd_unsubscribe
slot_usbmuxd_unsubscribe:
    .quad 0
