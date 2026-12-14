/* 由 gen_thunks.py 生成，请勿手改。
 * 源库：libplist-2.0.dll
 * 每个导出一条 jmp，目标地址在 DLL 加载时由 plist_slot.c 的构造函数填好。 */

    .text

    .p2align 4
    .globl libplist_version
libplist_version:
    jmp *slot_libplist_version(%rip)

    .p2align 4
    .globl plist_access_path
plist_access_path:
    jmp *slot_plist_access_path(%rip)

    .p2align 4
    .globl plist_access_pathv
plist_access_pathv:
    jmp *slot_plist_access_pathv(%rip)

    .p2align 4
    .globl plist_array_append_item
plist_array_append_item:
    jmp *slot_plist_array_append_item(%rip)

    .p2align 4
    .globl plist_array_get_item
plist_array_get_item:
    jmp *slot_plist_array_get_item(%rip)

    .p2align 4
    .globl plist_array_get_item_index
plist_array_get_item_index:
    jmp *slot_plist_array_get_item_index(%rip)

    .p2align 4
    .globl plist_array_get_size
plist_array_get_size:
    jmp *slot_plist_array_get_size(%rip)

    .p2align 4
    .globl plist_array_insert_item
plist_array_insert_item:
    jmp *slot_plist_array_insert_item(%rip)

    .p2align 4
    .globl plist_array_item_remove
plist_array_item_remove:
    jmp *slot_plist_array_item_remove(%rip)

    .p2align 4
    .globl plist_array_new_iter
plist_array_new_iter:
    jmp *slot_plist_array_new_iter(%rip)

    .p2align 4
    .globl plist_array_next_item
plist_array_next_item:
    jmp *slot_plist_array_next_item(%rip)

    .p2align 4
    .globl plist_array_remove_item
plist_array_remove_item:
    jmp *slot_plist_array_remove_item(%rip)

    .p2align 4
    .globl plist_array_set_item
plist_array_set_item:
    jmp *slot_plist_array_set_item(%rip)

    .p2align 4
    .globl plist_bool_val_is_true
plist_bool_val_is_true:
    jmp *slot_plist_bool_val_is_true(%rip)

    .p2align 4
    .globl plist_compare_node_value
plist_compare_node_value:
    jmp *slot_plist_compare_node_value(%rip)

    .p2align 4
    .globl plist_copy
plist_copy:
    jmp *slot_plist_copy(%rip)

    .p2align 4
    .globl plist_data_val_compare
plist_data_val_compare:
    jmp *slot_plist_data_val_compare(%rip)

    .p2align 4
    .globl plist_data_val_compare_with_size
plist_data_val_compare_with_size:
    jmp *slot_plist_data_val_compare_with_size(%rip)

    .p2align 4
    .globl plist_data_val_contains
plist_data_val_contains:
    jmp *slot_plist_data_val_contains(%rip)

    .p2align 4
    .globl plist_date_val_compare
plist_date_val_compare:
    jmp *slot_plist_date_val_compare(%rip)

    .p2align 4
    .globl plist_dict_copy_bool
plist_dict_copy_bool:
    jmp *slot_plist_dict_copy_bool(%rip)

    .p2align 4
    .globl plist_dict_copy_data
plist_dict_copy_data:
    jmp *slot_plist_dict_copy_data(%rip)

    .p2align 4
    .globl plist_dict_copy_int
plist_dict_copy_int:
    jmp *slot_plist_dict_copy_int(%rip)

    .p2align 4
    .globl plist_dict_copy_item
plist_dict_copy_item:
    jmp *slot_plist_dict_copy_item(%rip)

    .p2align 4
    .globl plist_dict_copy_string
plist_dict_copy_string:
    jmp *slot_plist_dict_copy_string(%rip)

    .p2align 4
    .globl plist_dict_copy_uint
plist_dict_copy_uint:
    jmp *slot_plist_dict_copy_uint(%rip)

    .p2align 4
    .globl plist_dict_get_bool
plist_dict_get_bool:
    jmp *slot_plist_dict_get_bool(%rip)

    .p2align 4
    .globl plist_dict_get_int
plist_dict_get_int:
    jmp *slot_plist_dict_get_int(%rip)

    .p2align 4
    .globl plist_dict_get_item
plist_dict_get_item:
    jmp *slot_plist_dict_get_item(%rip)

    .p2align 4
    .globl plist_dict_get_item_key
plist_dict_get_item_key:
    jmp *slot_plist_dict_get_item_key(%rip)

    .p2align 4
    .globl plist_dict_get_size
plist_dict_get_size:
    jmp *slot_plist_dict_get_size(%rip)

    .p2align 4
    .globl plist_dict_get_uint
plist_dict_get_uint:
    jmp *slot_plist_dict_get_uint(%rip)

    .p2align 4
    .globl plist_dict_item_get_key
plist_dict_item_get_key:
    jmp *slot_plist_dict_item_get_key(%rip)

    .p2align 4
    .globl plist_dict_merge
plist_dict_merge:
    jmp *slot_plist_dict_merge(%rip)

    .p2align 4
    .globl plist_dict_new_iter
plist_dict_new_iter:
    jmp *slot_plist_dict_new_iter(%rip)

    .p2align 4
    .globl plist_dict_next_item
plist_dict_next_item:
    jmp *slot_plist_dict_next_item(%rip)

    .p2align 4
    .globl plist_dict_remove_item
plist_dict_remove_item:
    jmp *slot_plist_dict_remove_item(%rip)

    .p2align 4
    .globl plist_dict_set_item
plist_dict_set_item:
    jmp *slot_plist_dict_set_item(%rip)

    .p2align 4
    .globl plist_free
plist_free:
    jmp *slot_plist_free(%rip)

    .p2align 4
    .globl plist_from_bin
plist_from_bin:
    jmp *slot_plist_from_bin(%rip)

    .p2align 4
    .globl plist_from_json
plist_from_json:
    jmp *slot_plist_from_json(%rip)

    .p2align 4
    .globl plist_from_memory
plist_from_memory:
    jmp *slot_plist_from_memory(%rip)

    .p2align 4
    .globl plist_from_openstep
plist_from_openstep:
    jmp *slot_plist_from_openstep(%rip)

    .p2align 4
    .globl plist_from_xml
plist_from_xml:
    jmp *slot_plist_from_xml(%rip)

    .p2align 4
    .globl plist_get_bool_val
plist_get_bool_val:
    jmp *slot_plist_get_bool_val(%rip)

    .p2align 4
    .globl plist_get_data_ptr
plist_get_data_ptr:
    jmp *slot_plist_get_data_ptr(%rip)

    .p2align 4
    .globl plist_get_data_val
plist_get_data_val:
    jmp *slot_plist_get_data_val(%rip)

    .p2align 4
    .globl plist_get_date_val
plist_get_date_val:
    jmp *slot_plist_get_date_val(%rip)

    .p2align 4
    .globl plist_get_int_val
plist_get_int_val:
    jmp *slot_plist_get_int_val(%rip)

    .p2align 4
    .globl plist_get_key_val
plist_get_key_val:
    jmp *slot_plist_get_key_val(%rip)

    .p2align 4
    .globl plist_get_node_type
plist_get_node_type:
    jmp *slot_plist_get_node_type(%rip)

    .p2align 4
    .globl plist_get_parent
plist_get_parent:
    jmp *slot_plist_get_parent(%rip)

    .p2align 4
    .globl plist_get_real_val
plist_get_real_val:
    jmp *slot_plist_get_real_val(%rip)

    .p2align 4
    .globl plist_get_string_ptr
plist_get_string_ptr:
    jmp *slot_plist_get_string_ptr(%rip)

    .p2align 4
    .globl plist_get_string_val
plist_get_string_val:
    jmp *slot_plist_get_string_val(%rip)

    .p2align 4
    .globl plist_get_uid_val
plist_get_uid_val:
    jmp *slot_plist_get_uid_val(%rip)

    .p2align 4
    .globl plist_get_uint_val
plist_get_uint_val:
    jmp *slot_plist_get_uint_val(%rip)

    .p2align 4
    .globl plist_get_unix_date_val
plist_get_unix_date_val:
    jmp *slot_plist_get_unix_date_val(%rip)

    .p2align 4
    .globl plist_int_val_compare
plist_int_val_compare:
    jmp *slot_plist_int_val_compare(%rip)

    .p2align 4
    .globl plist_int_val_is_negative
plist_int_val_is_negative:
    jmp *slot_plist_int_val_is_negative(%rip)

    .p2align 4
    .globl plist_is_binary
plist_is_binary:
    jmp *slot_plist_is_binary(%rip)

    .p2align 4
    .globl plist_key_val_compare
plist_key_val_compare:
    jmp *slot_plist_key_val_compare(%rip)

    .p2align 4
    .globl plist_key_val_compare_with_size
plist_key_val_compare_with_size:
    jmp *slot_plist_key_val_compare_with_size(%rip)

    .p2align 4
    .globl plist_key_val_contains
plist_key_val_contains:
    jmp *slot_plist_key_val_contains(%rip)

    .p2align 4
    .globl plist_mem_free
plist_mem_free:
    jmp *slot_plist_mem_free(%rip)

    .p2align 4
    .globl plist_new_array
plist_new_array:
    jmp *slot_plist_new_array(%rip)

    .p2align 4
    .globl plist_new_bool
plist_new_bool:
    jmp *slot_plist_new_bool(%rip)

    .p2align 4
    .globl plist_new_data
plist_new_data:
    jmp *slot_plist_new_data(%rip)

    .p2align 4
    .globl plist_new_date
plist_new_date:
    jmp *slot_plist_new_date(%rip)

    .p2align 4
    .globl plist_new_dict
plist_new_dict:
    jmp *slot_plist_new_dict(%rip)

    .p2align 4
    .globl plist_new_int
plist_new_int:
    jmp *slot_plist_new_int(%rip)

    .p2align 4
    .globl plist_new_null
plist_new_null:
    jmp *slot_plist_new_null(%rip)

    .p2align 4
    .globl plist_new_real
plist_new_real:
    jmp *slot_plist_new_real(%rip)

    .p2align 4
    .globl plist_new_string
plist_new_string:
    jmp *slot_plist_new_string(%rip)

    .p2align 4
    .globl plist_new_uid
plist_new_uid:
    jmp *slot_plist_new_uid(%rip)

    .p2align 4
    .globl plist_new_uint
plist_new_uint:
    jmp *slot_plist_new_uint(%rip)

    .p2align 4
    .globl plist_new_unix_date
plist_new_unix_date:
    jmp *slot_plist_new_unix_date(%rip)

    .p2align 4
    .globl plist_print
plist_print:
    jmp *slot_plist_print(%rip)

    .p2align 4
    .globl plist_read_from_file
plist_read_from_file:
    jmp *slot_plist_read_from_file(%rip)

    .p2align 4
    .globl plist_real_val_compare
plist_real_val_compare:
    jmp *slot_plist_real_val_compare(%rip)

    .p2align 4
    .globl plist_set_bool_val
plist_set_bool_val:
    jmp *slot_plist_set_bool_val(%rip)

    .p2align 4
    .globl plist_set_data_val
plist_set_data_val:
    jmp *slot_plist_set_data_val(%rip)

    .p2align 4
    .globl plist_set_date_val
plist_set_date_val:
    jmp *slot_plist_set_date_val(%rip)

    .p2align 4
    .globl plist_set_debug
plist_set_debug:
    jmp *slot_plist_set_debug(%rip)

    .p2align 4
    .globl plist_set_int_val
plist_set_int_val:
    jmp *slot_plist_set_int_val(%rip)

    .p2align 4
    .globl plist_set_key_val
plist_set_key_val:
    jmp *slot_plist_set_key_val(%rip)

    .p2align 4
    .globl plist_set_real_val
plist_set_real_val:
    jmp *slot_plist_set_real_val(%rip)

    .p2align 4
    .globl plist_set_string_val
plist_set_string_val:
    jmp *slot_plist_set_string_val(%rip)

    .p2align 4
    .globl plist_set_uid_val
plist_set_uid_val:
    jmp *slot_plist_set_uid_val(%rip)

    .p2align 4
    .globl plist_set_uint_val
plist_set_uint_val:
    jmp *slot_plist_set_uint_val(%rip)

    .p2align 4
    .globl plist_set_unix_date_val
plist_set_unix_date_val:
    jmp *slot_plist_set_unix_date_val(%rip)

    .p2align 4
    .globl plist_sort
plist_sort:
    jmp *slot_plist_sort(%rip)

    .p2align 4
    .globl plist_string_val_compare
plist_string_val_compare:
    jmp *slot_plist_string_val_compare(%rip)

    .p2align 4
    .globl plist_string_val_compare_with_size
plist_string_val_compare_with_size:
    jmp *slot_plist_string_val_compare_with_size(%rip)

    .p2align 4
    .globl plist_string_val_contains
plist_string_val_contains:
    jmp *slot_plist_string_val_contains(%rip)

    .p2align 4
    .globl plist_to_bin
plist_to_bin:
    jmp *slot_plist_to_bin(%rip)

    .p2align 4
    .globl plist_to_json
plist_to_json:
    jmp *slot_plist_to_json(%rip)

    .p2align 4
    .globl plist_to_openstep
plist_to_openstep:
    jmp *slot_plist_to_openstep(%rip)

    .p2align 4
    .globl plist_to_xml
plist_to_xml:
    jmp *slot_plist_to_xml(%rip)

    .p2align 4
    .globl plist_uid_val_compare
plist_uid_val_compare:
    jmp *slot_plist_uid_val_compare(%rip)

    .p2align 4
    .globl plist_uint_val_compare
plist_uint_val_compare:
    jmp *slot_plist_uint_val_compare(%rip)

    .p2align 4
    .globl plist_unix_date_val_compare
plist_unix_date_val_compare:
    jmp *slot_plist_unix_date_val_compare(%rip)

    .p2align 4
    .globl plist_write_to_file
plist_write_to_file:
    jmp *slot_plist_write_to_file(%rip)

    .p2align 4
    .globl plist_write_to_stream
plist_write_to_stream:
    jmp *slot_plist_write_to_stream(%rip)

    .p2align 4
    .globl plist_write_to_string
plist_write_to_string:
    jmp *slot_plist_write_to_string(%rip)

    .data

    .p2align 3
    .globl slot_libplist_version
slot_libplist_version:
    .quad 0

    .p2align 3
    .globl slot_plist_access_path
slot_plist_access_path:
    .quad 0

    .p2align 3
    .globl slot_plist_access_pathv
slot_plist_access_pathv:
    .quad 0

    .p2align 3
    .globl slot_plist_array_append_item
slot_plist_array_append_item:
    .quad 0

    .p2align 3
    .globl slot_plist_array_get_item
slot_plist_array_get_item:
    .quad 0

    .p2align 3
    .globl slot_plist_array_get_item_index
slot_plist_array_get_item_index:
    .quad 0

    .p2align 3
    .globl slot_plist_array_get_size
slot_plist_array_get_size:
    .quad 0

    .p2align 3
    .globl slot_plist_array_insert_item
slot_plist_array_insert_item:
    .quad 0

    .p2align 3
    .globl slot_plist_array_item_remove
slot_plist_array_item_remove:
    .quad 0

    .p2align 3
    .globl slot_plist_array_new_iter
slot_plist_array_new_iter:
    .quad 0

    .p2align 3
    .globl slot_plist_array_next_item
slot_plist_array_next_item:
    .quad 0

    .p2align 3
    .globl slot_plist_array_remove_item
slot_plist_array_remove_item:
    .quad 0

    .p2align 3
    .globl slot_plist_array_set_item
slot_plist_array_set_item:
    .quad 0

    .p2align 3
    .globl slot_plist_bool_val_is_true
slot_plist_bool_val_is_true:
    .quad 0

    .p2align 3
    .globl slot_plist_compare_node_value
slot_plist_compare_node_value:
    .quad 0

    .p2align 3
    .globl slot_plist_copy
slot_plist_copy:
    .quad 0

    .p2align 3
    .globl slot_plist_data_val_compare
slot_plist_data_val_compare:
    .quad 0

    .p2align 3
    .globl slot_plist_data_val_compare_with_size
slot_plist_data_val_compare_with_size:
    .quad 0

    .p2align 3
    .globl slot_plist_data_val_contains
slot_plist_data_val_contains:
    .quad 0

    .p2align 3
    .globl slot_plist_date_val_compare
slot_plist_date_val_compare:
    .quad 0

    .p2align 3
    .globl slot_plist_dict_copy_bool
slot_plist_dict_copy_bool:
    .quad 0

    .p2align 3
    .globl slot_plist_dict_copy_data
slot_plist_dict_copy_data:
    .quad 0

    .p2align 3
    .globl slot_plist_dict_copy_int
slot_plist_dict_copy_int:
    .quad 0

    .p2align 3
    .globl slot_plist_dict_copy_item
slot_plist_dict_copy_item:
    .quad 0

    .p2align 3
    .globl slot_plist_dict_copy_string
slot_plist_dict_copy_string:
    .quad 0

    .p2align 3
    .globl slot_plist_dict_copy_uint
slot_plist_dict_copy_uint:
    .quad 0

    .p2align 3
    .globl slot_plist_dict_get_bool
slot_plist_dict_get_bool:
    .quad 0

    .p2align 3
    .globl slot_plist_dict_get_int
slot_plist_dict_get_int:
    .quad 0

    .p2align 3
    .globl slot_plist_dict_get_item
slot_plist_dict_get_item:
    .quad 0

    .p2align 3
    .globl slot_plist_dict_get_item_key
slot_plist_dict_get_item_key:
    .quad 0

    .p2align 3
    .globl slot_plist_dict_get_size
slot_plist_dict_get_size:
    .quad 0

    .p2align 3
    .globl slot_plist_dict_get_uint
slot_plist_dict_get_uint:
    .quad 0

    .p2align 3
    .globl slot_plist_dict_item_get_key
slot_plist_dict_item_get_key:
    .quad 0

    .p2align 3
    .globl slot_plist_dict_merge
slot_plist_dict_merge:
    .quad 0

    .p2align 3
    .globl slot_plist_dict_new_iter
slot_plist_dict_new_iter:
    .quad 0

    .p2align 3
    .globl slot_plist_dict_next_item
slot_plist_dict_next_item:
    .quad 0

    .p2align 3
    .globl slot_plist_dict_remove_item
slot_plist_dict_remove_item:
    .quad 0

    .p2align 3
    .globl slot_plist_dict_set_item
slot_plist_dict_set_item:
    .quad 0

    .p2align 3
    .globl slot_plist_free
slot_plist_free:
    .quad 0

    .p2align 3
    .globl slot_plist_from_bin
slot_plist_from_bin:
    .quad 0

    .p2align 3
    .globl slot_plist_from_json
slot_plist_from_json:
    .quad 0

    .p2align 3
    .globl slot_plist_from_memory
slot_plist_from_memory:
    .quad 0

    .p2align 3
    .globl slot_plist_from_openstep
slot_plist_from_openstep:
    .quad 0

    .p2align 3
    .globl slot_plist_from_xml
slot_plist_from_xml:
    .quad 0

    .p2align 3
    .globl slot_plist_get_bool_val
slot_plist_get_bool_val:
    .quad 0

    .p2align 3
    .globl slot_plist_get_data_ptr
slot_plist_get_data_ptr:
    .quad 0

    .p2align 3
    .globl slot_plist_get_data_val
slot_plist_get_data_val:
    .quad 0

    .p2align 3
    .globl slot_plist_get_date_val
slot_plist_get_date_val:
    .quad 0

    .p2align 3
    .globl slot_plist_get_int_val
slot_plist_get_int_val:
    .quad 0

    .p2align 3
    .globl slot_plist_get_key_val
slot_plist_get_key_val:
    .quad 0

    .p2align 3
    .globl slot_plist_get_node_type
slot_plist_get_node_type:
    .quad 0

    .p2align 3
    .globl slot_plist_get_parent
slot_plist_get_parent:
    .quad 0

    .p2align 3
    .globl slot_plist_get_real_val
slot_plist_get_real_val:
    .quad 0

    .p2align 3
    .globl slot_plist_get_string_ptr
slot_plist_get_string_ptr:
    .quad 0

    .p2align 3
    .globl slot_plist_get_string_val
slot_plist_get_string_val:
    .quad 0

    .p2align 3
    .globl slot_plist_get_uid_val
slot_plist_get_uid_val:
    .quad 0

    .p2align 3
    .globl slot_plist_get_uint_val
slot_plist_get_uint_val:
    .quad 0

    .p2align 3
    .globl slot_plist_get_unix_date_val
slot_plist_get_unix_date_val:
    .quad 0

    .p2align 3
    .globl slot_plist_int_val_compare
slot_plist_int_val_compare:
    .quad 0

    .p2align 3
    .globl slot_plist_int_val_is_negative
slot_plist_int_val_is_negative:
    .quad 0

    .p2align 3
    .globl slot_plist_is_binary
slot_plist_is_binary:
    .quad 0

    .p2align 3
    .globl slot_plist_key_val_compare
slot_plist_key_val_compare:
    .quad 0

    .p2align 3
    .globl slot_plist_key_val_compare_with_size
slot_plist_key_val_compare_with_size:
    .quad 0

    .p2align 3
    .globl slot_plist_key_val_contains
slot_plist_key_val_contains:
    .quad 0

    .p2align 3
    .globl slot_plist_mem_free
slot_plist_mem_free:
    .quad 0

    .p2align 3
    .globl slot_plist_new_array
slot_plist_new_array:
    .quad 0

    .p2align 3
    .globl slot_plist_new_bool
slot_plist_new_bool:
    .quad 0

    .p2align 3
    .globl slot_plist_new_data
slot_plist_new_data:
    .quad 0

    .p2align 3
    .globl slot_plist_new_date
slot_plist_new_date:
    .quad 0

    .p2align 3
    .globl slot_plist_new_dict
slot_plist_new_dict:
    .quad 0

    .p2align 3
    .globl slot_plist_new_int
slot_plist_new_int:
    .quad 0

    .p2align 3
    .globl slot_plist_new_null
slot_plist_new_null:
    .quad 0

    .p2align 3
    .globl slot_plist_new_real
slot_plist_new_real:
    .quad 0

    .p2align 3
    .globl slot_plist_new_string
slot_plist_new_string:
    .quad 0

    .p2align 3
    .globl slot_plist_new_uid
slot_plist_new_uid:
    .quad 0

    .p2align 3
    .globl slot_plist_new_uint
slot_plist_new_uint:
    .quad 0

    .p2align 3
    .globl slot_plist_new_unix_date
slot_plist_new_unix_date:
    .quad 0

    .p2align 3
    .globl slot_plist_print
slot_plist_print:
    .quad 0

    .p2align 3
    .globl slot_plist_read_from_file
slot_plist_read_from_file:
    .quad 0

    .p2align 3
    .globl slot_plist_real_val_compare
slot_plist_real_val_compare:
    .quad 0

    .p2align 3
    .globl slot_plist_set_bool_val
slot_plist_set_bool_val:
    .quad 0

    .p2align 3
    .globl slot_plist_set_data_val
slot_plist_set_data_val:
    .quad 0

    .p2align 3
    .globl slot_plist_set_date_val
slot_plist_set_date_val:
    .quad 0

    .p2align 3
    .globl slot_plist_set_debug
slot_plist_set_debug:
    .quad 0

    .p2align 3
    .globl slot_plist_set_int_val
slot_plist_set_int_val:
    .quad 0

    .p2align 3
    .globl slot_plist_set_key_val
slot_plist_set_key_val:
    .quad 0

    .p2align 3
    .globl slot_plist_set_real_val
slot_plist_set_real_val:
    .quad 0

    .p2align 3
    .globl slot_plist_set_string_val
slot_plist_set_string_val:
    .quad 0

    .p2align 3
    .globl slot_plist_set_uid_val
slot_plist_set_uid_val:
    .quad 0

    .p2align 3
    .globl slot_plist_set_uint_val
slot_plist_set_uint_val:
    .quad 0

    .p2align 3
    .globl slot_plist_set_unix_date_val
slot_plist_set_unix_date_val:
    .quad 0

    .p2align 3
    .globl slot_plist_sort
slot_plist_sort:
    .quad 0

    .p2align 3
    .globl slot_plist_string_val_compare
slot_plist_string_val_compare:
    .quad 0

    .p2align 3
    .globl slot_plist_string_val_compare_with_size
slot_plist_string_val_compare_with_size:
    .quad 0

    .p2align 3
    .globl slot_plist_string_val_contains
slot_plist_string_val_contains:
    .quad 0

    .p2align 3
    .globl slot_plist_to_bin
slot_plist_to_bin:
    .quad 0

    .p2align 3
    .globl slot_plist_to_json
slot_plist_to_json:
    .quad 0

    .p2align 3
    .globl slot_plist_to_openstep
slot_plist_to_openstep:
    .quad 0

    .p2align 3
    .globl slot_plist_to_xml
slot_plist_to_xml:
    .quad 0

    .p2align 3
    .globl slot_plist_uid_val_compare
slot_plist_uid_val_compare:
    .quad 0

    .p2align 3
    .globl slot_plist_uint_val_compare
slot_plist_uint_val_compare:
    .quad 0

    .p2align 3
    .globl slot_plist_unix_date_val_compare
slot_plist_unix_date_val_compare:
    .quad 0

    .p2align 3
    .globl slot_plist_write_to_file
slot_plist_write_to_file:
    .quad 0

    .p2align 3
    .globl slot_plist_write_to_stream
slot_plist_write_to_stream:
    .quad 0

    .p2align 3
    .globl slot_plist_write_to_string
slot_plist_write_to_string:
    .quad 0
