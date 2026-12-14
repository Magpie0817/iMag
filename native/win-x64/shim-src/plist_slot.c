/* 由 gen_thunks.py 生成，请勿手改。
 * 源库：libplist-2.0.dll
 *
 * shim_bind() 在 DLL 加载时（CRT 初始化）把每条 thunk 的 slot 指向真实库里的函数。
 * 真实库是本 DLL 的静态导入依赖（见 shim_anchor），所以此处它一定已经加载，
 * 这里只用 GetModuleHandleA —— 不在 DllMain 里触发加载器。 */
#include <windows.h>
#include <stddef.h>

extern void *__imp_libplist_version;

/* 只为在导入表里留下一条指向真实库的记录，值本身不用 */
void *shim_anchor = (void *)&__imp_libplist_version;

typedef struct { void *volatile *slot; const char *name; } shim_entry;

extern void *slot_libplist_version, *slot_plist_access_path, *slot_plist_access_pathv, *slot_plist_array_append_item, *slot_plist_array_get_item, *slot_plist_array_get_item_index, *slot_plist_array_get_size, *slot_plist_array_insert_item, *slot_plist_array_item_remove, *slot_plist_array_new_iter, *slot_plist_array_next_item, *slot_plist_array_remove_item, *slot_plist_array_set_item, *slot_plist_bool_val_is_true, *slot_plist_compare_node_value, *slot_plist_copy, *slot_plist_data_val_compare, *slot_plist_data_val_compare_with_size, *slot_plist_data_val_contains, *slot_plist_date_val_compare, *slot_plist_dict_copy_bool, *slot_plist_dict_copy_data, *slot_plist_dict_copy_int, *slot_plist_dict_copy_item, *slot_plist_dict_copy_string, *slot_plist_dict_copy_uint, *slot_plist_dict_get_bool, *slot_plist_dict_get_int, *slot_plist_dict_get_item, *slot_plist_dict_get_item_key, *slot_plist_dict_get_size, *slot_plist_dict_get_uint, *slot_plist_dict_item_get_key, *slot_plist_dict_merge, *slot_plist_dict_new_iter, *slot_plist_dict_next_item, *slot_plist_dict_remove_item, *slot_plist_dict_set_item, *slot_plist_free, *slot_plist_from_bin, *slot_plist_from_json, *slot_plist_from_memory, *slot_plist_from_openstep, *slot_plist_from_xml, *slot_plist_get_bool_val, *slot_plist_get_data_ptr, *slot_plist_get_data_val, *slot_plist_get_date_val, *slot_plist_get_int_val, *slot_plist_get_key_val, *slot_plist_get_node_type, *slot_plist_get_parent, *slot_plist_get_real_val, *slot_plist_get_string_ptr, *slot_plist_get_string_val, *slot_plist_get_uid_val, *slot_plist_get_uint_val, *slot_plist_get_unix_date_val, *slot_plist_int_val_compare, *slot_plist_int_val_is_negative, *slot_plist_is_binary, *slot_plist_key_val_compare, *slot_plist_key_val_compare_with_size, *slot_plist_key_val_contains, *slot_plist_mem_free, *slot_plist_new_array, *slot_plist_new_bool, *slot_plist_new_data, *slot_plist_new_date, *slot_plist_new_dict, *slot_plist_new_int, *slot_plist_new_null, *slot_plist_new_real, *slot_plist_new_string, *slot_plist_new_uid, *slot_plist_new_uint, *slot_plist_new_unix_date, *slot_plist_print, *slot_plist_read_from_file, *slot_plist_real_val_compare, *slot_plist_set_bool_val, *slot_plist_set_data_val, *slot_plist_set_date_val, *slot_plist_set_debug, *slot_plist_set_int_val, *slot_plist_set_key_val, *slot_plist_set_real_val, *slot_plist_set_string_val, *slot_plist_set_uid_val, *slot_plist_set_uint_val, *slot_plist_set_unix_date_val, *slot_plist_sort, *slot_plist_string_val_compare, *slot_plist_string_val_compare_with_size, *slot_plist_string_val_contains, *slot_plist_to_bin, *slot_plist_to_json, *slot_plist_to_openstep, *slot_plist_to_xml, *slot_plist_uid_val_compare, *slot_plist_uint_val_compare, *slot_plist_unix_date_val_compare, *slot_plist_write_to_file, *slot_plist_write_to_stream, *slot_plist_write_to_string;

static const shim_entry g_entries[] = {
    { &slot_libplist_version, "libplist_version" },
    { &slot_plist_access_path, "plist_access_path" },
    { &slot_plist_access_pathv, "plist_access_pathv" },
    { &slot_plist_array_append_item, "plist_array_append_item" },
    { &slot_plist_array_get_item, "plist_array_get_item" },
    { &slot_plist_array_get_item_index, "plist_array_get_item_index" },
    { &slot_plist_array_get_size, "plist_array_get_size" },
    { &slot_plist_array_insert_item, "plist_array_insert_item" },
    { &slot_plist_array_item_remove, "plist_array_item_remove" },
    { &slot_plist_array_new_iter, "plist_array_new_iter" },
    { &slot_plist_array_next_item, "plist_array_next_item" },
    { &slot_plist_array_remove_item, "plist_array_remove_item" },
    { &slot_plist_array_set_item, "plist_array_set_item" },
    { &slot_plist_bool_val_is_true, "plist_bool_val_is_true" },
    { &slot_plist_compare_node_value, "plist_compare_node_value" },
    { &slot_plist_copy, "plist_copy" },
    { &slot_plist_data_val_compare, "plist_data_val_compare" },
    { &slot_plist_data_val_compare_with_size, "plist_data_val_compare_with_size" },
    { &slot_plist_data_val_contains, "plist_data_val_contains" },
    { &slot_plist_date_val_compare, "plist_date_val_compare" },
    { &slot_plist_dict_copy_bool, "plist_dict_copy_bool" },
    { &slot_plist_dict_copy_data, "plist_dict_copy_data" },
    { &slot_plist_dict_copy_int, "plist_dict_copy_int" },
    { &slot_plist_dict_copy_item, "plist_dict_copy_item" },
    { &slot_plist_dict_copy_string, "plist_dict_copy_string" },
    { &slot_plist_dict_copy_uint, "plist_dict_copy_uint" },
    { &slot_plist_dict_get_bool, "plist_dict_get_bool" },
    { &slot_plist_dict_get_int, "plist_dict_get_int" },
    { &slot_plist_dict_get_item, "plist_dict_get_item" },
    { &slot_plist_dict_get_item_key, "plist_dict_get_item_key" },
    { &slot_plist_dict_get_size, "plist_dict_get_size" },
    { &slot_plist_dict_get_uint, "plist_dict_get_uint" },
    { &slot_plist_dict_item_get_key, "plist_dict_item_get_key" },
    { &slot_plist_dict_merge, "plist_dict_merge" },
    { &slot_plist_dict_new_iter, "plist_dict_new_iter" },
    { &slot_plist_dict_next_item, "plist_dict_next_item" },
    { &slot_plist_dict_remove_item, "plist_dict_remove_item" },
    { &slot_plist_dict_set_item, "plist_dict_set_item" },
    { &slot_plist_free, "plist_free" },
    { &slot_plist_from_bin, "plist_from_bin" },
    { &slot_plist_from_json, "plist_from_json" },
    { &slot_plist_from_memory, "plist_from_memory" },
    { &slot_plist_from_openstep, "plist_from_openstep" },
    { &slot_plist_from_xml, "plist_from_xml" },
    { &slot_plist_get_bool_val, "plist_get_bool_val" },
    { &slot_plist_get_data_ptr, "plist_get_data_ptr" },
    { &slot_plist_get_data_val, "plist_get_data_val" },
    { &slot_plist_get_date_val, "plist_get_date_val" },
    { &slot_plist_get_int_val, "plist_get_int_val" },
    { &slot_plist_get_key_val, "plist_get_key_val" },
    { &slot_plist_get_node_type, "plist_get_node_type" },
    { &slot_plist_get_parent, "plist_get_parent" },
    { &slot_plist_get_real_val, "plist_get_real_val" },
    { &slot_plist_get_string_ptr, "plist_get_string_ptr" },
    { &slot_plist_get_string_val, "plist_get_string_val" },
    { &slot_plist_get_uid_val, "plist_get_uid_val" },
    { &slot_plist_get_uint_val, "plist_get_uint_val" },
    { &slot_plist_get_unix_date_val, "plist_get_unix_date_val" },
    { &slot_plist_int_val_compare, "plist_int_val_compare" },
    { &slot_plist_int_val_is_negative, "plist_int_val_is_negative" },
    { &slot_plist_is_binary, "plist_is_binary" },
    { &slot_plist_key_val_compare, "plist_key_val_compare" },
    { &slot_plist_key_val_compare_with_size, "plist_key_val_compare_with_size" },
    { &slot_plist_key_val_contains, "plist_key_val_contains" },
    { &slot_plist_mem_free, "plist_mem_free" },
    { &slot_plist_new_array, "plist_new_array" },
    { &slot_plist_new_bool, "plist_new_bool" },
    { &slot_plist_new_data, "plist_new_data" },
    { &slot_plist_new_date, "plist_new_date" },
    { &slot_plist_new_dict, "plist_new_dict" },
    { &slot_plist_new_int, "plist_new_int" },
    { &slot_plist_new_null, "plist_new_null" },
    { &slot_plist_new_real, "plist_new_real" },
    { &slot_plist_new_string, "plist_new_string" },
    { &slot_plist_new_uid, "plist_new_uid" },
    { &slot_plist_new_uint, "plist_new_uint" },
    { &slot_plist_new_unix_date, "plist_new_unix_date" },
    { &slot_plist_print, "plist_print" },
    { &slot_plist_read_from_file, "plist_read_from_file" },
    { &slot_plist_real_val_compare, "plist_real_val_compare" },
    { &slot_plist_set_bool_val, "plist_set_bool_val" },
    { &slot_plist_set_data_val, "plist_set_data_val" },
    { &slot_plist_set_date_val, "plist_set_date_val" },
    { &slot_plist_set_debug, "plist_set_debug" },
    { &slot_plist_set_int_val, "plist_set_int_val" },
    { &slot_plist_set_key_val, "plist_set_key_val" },
    { &slot_plist_set_real_val, "plist_set_real_val" },
    { &slot_plist_set_string_val, "plist_set_string_val" },
    { &slot_plist_set_uid_val, "plist_set_uid_val" },
    { &slot_plist_set_uint_val, "plist_set_uint_val" },
    { &slot_plist_set_unix_date_val, "plist_set_unix_date_val" },
    { &slot_plist_sort, "plist_sort" },
    { &slot_plist_string_val_compare, "plist_string_val_compare" },
    { &slot_plist_string_val_compare_with_size, "plist_string_val_compare_with_size" },
    { &slot_plist_string_val_contains, "plist_string_val_contains" },
    { &slot_plist_to_bin, "plist_to_bin" },
    { &slot_plist_to_json, "plist_to_json" },
    { &slot_plist_to_openstep, "plist_to_openstep" },
    { &slot_plist_to_xml, "plist_to_xml" },
    { &slot_plist_uid_val_compare, "plist_uid_val_compare" },
    { &slot_plist_uint_val_compare, "plist_uint_val_compare" },
    { &slot_plist_unix_date_val_compare, "plist_unix_date_val_compare" },
    { &slot_plist_write_to_file, "plist_write_to_file" },
    { &slot_plist_write_to_stream, "plist_write_to_stream" },
    { &slot_plist_write_to_string, "plist_write_to_string" },
};

__attribute__((constructor))
static void shim_bind(void)
{
    HMODULE real = GetModuleHandleA("libplist-2.0.dll");
    if (real == NULL) real = LoadLibraryA("libplist-2.0.dll");   /* 理论上走不到，兜底 */
    if (real == NULL) return;                            /* 绑定失败 -> 调用时才会暴露 */

    for (size_t i = 0; i < sizeof(g_entries) / sizeof(g_entries[0]); ++i)
        *g_entries[i].slot = (void *)GetProcAddress(real, g_entries[i].name);
}
