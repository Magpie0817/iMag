/* 由 gen_thunks.py 生成，请勿手改。
 * 源库：libimobiledevice-1.0.dll
 * 每个导出一条 jmp，目标地址在 DLL 加载时由 imobiledevice_slot.c 的构造函数填好。 */

    .text

    .p2align 4
    .globl afc_client_free
afc_client_free:
    jmp *slot_afc_client_free(%rip)

    .p2align 4
    .globl afc_client_new
afc_client_new:
    jmp *slot_afc_client_new(%rip)

    .p2align 4
    .globl afc_client_new_from_house_arrest_client
afc_client_new_from_house_arrest_client:
    jmp *slot_afc_client_new_from_house_arrest_client(%rip)

    .p2align 4
    .globl afc_client_start_service
afc_client_start_service:
    jmp *slot_afc_client_start_service(%rip)

    .p2align 4
    .globl afc_dictionary_free
afc_dictionary_free:
    jmp *slot_afc_dictionary_free(%rip)

    .p2align 4
    .globl afc_file_close
afc_file_close:
    jmp *slot_afc_file_close(%rip)

    .p2align 4
    .globl afc_file_lock
afc_file_lock:
    jmp *slot_afc_file_lock(%rip)

    .p2align 4
    .globl afc_file_open
afc_file_open:
    jmp *slot_afc_file_open(%rip)

    .p2align 4
    .globl afc_file_read
afc_file_read:
    jmp *slot_afc_file_read(%rip)

    .p2align 4
    .globl afc_file_seek
afc_file_seek:
    jmp *slot_afc_file_seek(%rip)

    .p2align 4
    .globl afc_file_tell
afc_file_tell:
    jmp *slot_afc_file_tell(%rip)

    .p2align 4
    .globl afc_file_truncate
afc_file_truncate:
    jmp *slot_afc_file_truncate(%rip)

    .p2align 4
    .globl afc_file_write
afc_file_write:
    jmp *slot_afc_file_write(%rip)

    .p2align 4
    .globl afc_get_device_info
afc_get_device_info:
    jmp *slot_afc_get_device_info(%rip)

    .p2align 4
    .globl afc_get_device_info_key
afc_get_device_info_key:
    jmp *slot_afc_get_device_info_key(%rip)

    .p2align 4
    .globl afc_get_device_info_plist
afc_get_device_info_plist:
    jmp *slot_afc_get_device_info_plist(%rip)

    .p2align 4
    .globl afc_get_file_info
afc_get_file_info:
    jmp *slot_afc_get_file_info(%rip)

    .p2align 4
    .globl afc_get_file_info_plist
afc_get_file_info_plist:
    jmp *slot_afc_get_file_info_plist(%rip)

    .p2align 4
    .globl afc_make_directory
afc_make_directory:
    jmp *slot_afc_make_directory(%rip)

    .p2align 4
    .globl afc_make_link
afc_make_link:
    jmp *slot_afc_make_link(%rip)

    .p2align 4
    .globl afc_read_directory
afc_read_directory:
    jmp *slot_afc_read_directory(%rip)

    .p2align 4
    .globl afc_remove_path
afc_remove_path:
    jmp *slot_afc_remove_path(%rip)

    .p2align 4
    .globl afc_remove_path_and_contents
afc_remove_path_and_contents:
    jmp *slot_afc_remove_path_and_contents(%rip)

    .p2align 4
    .globl afc_rename_path
afc_rename_path:
    jmp *slot_afc_rename_path(%rip)

    .p2align 4
    .globl afc_set_file_time
afc_set_file_time:
    jmp *slot_afc_set_file_time(%rip)

    .p2align 4
    .globl afc_strerror
afc_strerror:
    jmp *slot_afc_strerror(%rip)

    .p2align 4
    .globl afc_truncate
afc_truncate:
    jmp *slot_afc_truncate(%rip)

    .p2align 4
    .globl bt_packet_logger_client_free
bt_packet_logger_client_free:
    jmp *slot_bt_packet_logger_client_free(%rip)

    .p2align 4
    .globl bt_packet_logger_client_new
bt_packet_logger_client_new:
    jmp *slot_bt_packet_logger_client_new(%rip)

    .p2align 4
    .globl bt_packet_logger_client_start_service
bt_packet_logger_client_start_service:
    jmp *slot_bt_packet_logger_client_start_service(%rip)

    .p2align 4
    .globl bt_packet_logger_receive_with_timeout
bt_packet_logger_receive_with_timeout:
    jmp *slot_bt_packet_logger_receive_with_timeout(%rip)

    .p2align 4
    .globl bt_packet_logger_start_capture
bt_packet_logger_start_capture:
    jmp *slot_bt_packet_logger_start_capture(%rip)

    .p2align 4
    .globl bt_packet_logger_stop_capture
bt_packet_logger_stop_capture:
    jmp *slot_bt_packet_logger_stop_capture(%rip)

    .p2align 4
    .globl companion_proxy_client_free
companion_proxy_client_free:
    jmp *slot_companion_proxy_client_free(%rip)

    .p2align 4
    .globl companion_proxy_client_new
companion_proxy_client_new:
    jmp *slot_companion_proxy_client_new(%rip)

    .p2align 4
    .globl companion_proxy_client_start_service
companion_proxy_client_start_service:
    jmp *slot_companion_proxy_client_start_service(%rip)

    .p2align 4
    .globl companion_proxy_get_device_registry
companion_proxy_get_device_registry:
    jmp *slot_companion_proxy_get_device_registry(%rip)

    .p2align 4
    .globl companion_proxy_get_value_from_registry
companion_proxy_get_value_from_registry:
    jmp *slot_companion_proxy_get_value_from_registry(%rip)

    .p2align 4
    .globl companion_proxy_receive
companion_proxy_receive:
    jmp *slot_companion_proxy_receive(%rip)

    .p2align 4
    .globl companion_proxy_send
companion_proxy_send:
    jmp *slot_companion_proxy_send(%rip)

    .p2align 4
    .globl companion_proxy_start_forwarding_service_port
companion_proxy_start_forwarding_service_port:
    jmp *slot_companion_proxy_start_forwarding_service_port(%rip)

    .p2align 4
    .globl companion_proxy_start_listening_for_devices
companion_proxy_start_listening_for_devices:
    jmp *slot_companion_proxy_start_listening_for_devices(%rip)

    .p2align 4
    .globl companion_proxy_stop_forwarding_service_port
companion_proxy_stop_forwarding_service_port:
    jmp *slot_companion_proxy_stop_forwarding_service_port(%rip)

    .p2align 4
    .globl companion_proxy_stop_listening_for_devices
companion_proxy_stop_listening_for_devices:
    jmp *slot_companion_proxy_stop_listening_for_devices(%rip)

    .p2align 4
    .globl debugserver_client_free
debugserver_client_free:
    jmp *slot_debugserver_client_free(%rip)

    .p2align 4
    .globl debugserver_client_new
debugserver_client_new:
    jmp *slot_debugserver_client_new(%rip)

    .p2align 4
    .globl debugserver_client_receive
debugserver_client_receive:
    jmp *slot_debugserver_client_receive(%rip)

    .p2align 4
    .globl debugserver_client_receive_response
debugserver_client_receive_response:
    jmp *slot_debugserver_client_receive_response(%rip)

    .p2align 4
    .globl debugserver_client_receive_with_timeout
debugserver_client_receive_with_timeout:
    jmp *slot_debugserver_client_receive_with_timeout(%rip)

    .p2align 4
    .globl debugserver_client_send
debugserver_client_send:
    jmp *slot_debugserver_client_send(%rip)

    .p2align 4
    .globl debugserver_client_send_command
debugserver_client_send_command:
    jmp *slot_debugserver_client_send_command(%rip)

    .p2align 4
    .globl debugserver_client_set_ack_mode
debugserver_client_set_ack_mode:
    jmp *slot_debugserver_client_set_ack_mode(%rip)

    .p2align 4
    .globl debugserver_client_set_argv
debugserver_client_set_argv:
    jmp *slot_debugserver_client_set_argv(%rip)

    .p2align 4
    .globl debugserver_client_set_environment_hex_encoded
debugserver_client_set_environment_hex_encoded:
    jmp *slot_debugserver_client_set_environment_hex_encoded(%rip)

    .p2align 4
    .globl debugserver_client_set_receive_params
debugserver_client_set_receive_params:
    jmp *slot_debugserver_client_set_receive_params(%rip)

    .p2align 4
    .globl debugserver_client_start_service
debugserver_client_start_service:
    jmp *slot_debugserver_client_start_service(%rip)

    .p2align 4
    .globl debugserver_command_free
debugserver_command_free:
    jmp *slot_debugserver_command_free(%rip)

    .p2align 4
    .globl debugserver_command_new
debugserver_command_new:
    jmp *slot_debugserver_command_new(%rip)

    .p2align 4
    .globl debugserver_decode_string
debugserver_decode_string:
    jmp *slot_debugserver_decode_string(%rip)

    .p2align 4
    .globl debugserver_encode_string
debugserver_encode_string:
    jmp *slot_debugserver_encode_string(%rip)

    .p2align 4
    .globl diagnostics_relay_client_free
diagnostics_relay_client_free:
    jmp *slot_diagnostics_relay_client_free(%rip)

    .p2align 4
    .globl diagnostics_relay_client_new
diagnostics_relay_client_new:
    jmp *slot_diagnostics_relay_client_new(%rip)

    .p2align 4
    .globl diagnostics_relay_client_start_service
diagnostics_relay_client_start_service:
    jmp *slot_diagnostics_relay_client_start_service(%rip)

    .p2align 4
    .globl diagnostics_relay_goodbye
diagnostics_relay_goodbye:
    jmp *slot_diagnostics_relay_goodbye(%rip)

    .p2align 4
    .globl diagnostics_relay_query_ioregistry_entry
diagnostics_relay_query_ioregistry_entry:
    jmp *slot_diagnostics_relay_query_ioregistry_entry(%rip)

    .p2align 4
    .globl diagnostics_relay_query_ioregistry_plane
diagnostics_relay_query_ioregistry_plane:
    jmp *slot_diagnostics_relay_query_ioregistry_plane(%rip)

    .p2align 4
    .globl diagnostics_relay_query_mobilegestalt
diagnostics_relay_query_mobilegestalt:
    jmp *slot_diagnostics_relay_query_mobilegestalt(%rip)

    .p2align 4
    .globl diagnostics_relay_request_diagnostics
diagnostics_relay_request_diagnostics:
    jmp *slot_diagnostics_relay_request_diagnostics(%rip)

    .p2align 4
    .globl diagnostics_relay_restart
diagnostics_relay_restart:
    jmp *slot_diagnostics_relay_restart(%rip)

    .p2align 4
    .globl diagnostics_relay_shutdown
diagnostics_relay_shutdown:
    jmp *slot_diagnostics_relay_shutdown(%rip)

    .p2align 4
    .globl diagnostics_relay_sleep
diagnostics_relay_sleep:
    jmp *slot_diagnostics_relay_sleep(%rip)

    .p2align 4
    .globl file_relay_client_free
file_relay_client_free:
    jmp *slot_file_relay_client_free(%rip)

    .p2align 4
    .globl file_relay_client_new
file_relay_client_new:
    jmp *slot_file_relay_client_new(%rip)

    .p2align 4
    .globl file_relay_client_start_service
file_relay_client_start_service:
    jmp *slot_file_relay_client_start_service(%rip)

    .p2align 4
    .globl file_relay_request_sources
file_relay_request_sources:
    jmp *slot_file_relay_request_sources(%rip)

    .p2align 4
    .globl file_relay_request_sources_timeout
file_relay_request_sources_timeout:
    jmp *slot_file_relay_request_sources_timeout(%rip)

    .p2align 4
    .globl heartbeat_client_free
heartbeat_client_free:
    jmp *slot_heartbeat_client_free(%rip)

    .p2align 4
    .globl heartbeat_client_new
heartbeat_client_new:
    jmp *slot_heartbeat_client_new(%rip)

    .p2align 4
    .globl heartbeat_client_start_service
heartbeat_client_start_service:
    jmp *slot_heartbeat_client_start_service(%rip)

    .p2align 4
    .globl heartbeat_receive
heartbeat_receive:
    jmp *slot_heartbeat_receive(%rip)

    .p2align 4
    .globl heartbeat_receive_with_timeout
heartbeat_receive_with_timeout:
    jmp *slot_heartbeat_receive_with_timeout(%rip)

    .p2align 4
    .globl heartbeat_send
heartbeat_send:
    jmp *slot_heartbeat_send(%rip)

    .p2align 4
    .globl house_arrest_client_free
house_arrest_client_free:
    jmp *slot_house_arrest_client_free(%rip)

    .p2align 4
    .globl house_arrest_client_new
house_arrest_client_new:
    jmp *slot_house_arrest_client_new(%rip)

    .p2align 4
    .globl house_arrest_client_start_service
house_arrest_client_start_service:
    jmp *slot_house_arrest_client_start_service(%rip)

    .p2align 4
    .globl house_arrest_get_result
house_arrest_get_result:
    jmp *slot_house_arrest_get_result(%rip)

    .p2align 4
    .globl house_arrest_send_command
house_arrest_send_command:
    jmp *slot_house_arrest_send_command(%rip)

    .p2align 4
    .globl house_arrest_send_request
house_arrest_send_request:
    jmp *slot_house_arrest_send_request(%rip)

    .p2align 4
    .globl idevice_connect
idevice_connect:
    jmp *slot_idevice_connect(%rip)

    .p2align 4
    .globl idevice_connection_disable_bypass_ssl
idevice_connection_disable_bypass_ssl:
    jmp *slot_idevice_connection_disable_bypass_ssl(%rip)

    .p2align 4
    .globl idevice_connection_disable_ssl
idevice_connection_disable_ssl:
    jmp *slot_idevice_connection_disable_ssl(%rip)

    .p2align 4
    .globl idevice_connection_enable_ssl
idevice_connection_enable_ssl:
    jmp *slot_idevice_connection_enable_ssl(%rip)

    .p2align 4
    .globl idevice_connection_get_fd
idevice_connection_get_fd:
    jmp *slot_idevice_connection_get_fd(%rip)

    .p2align 4
    .globl idevice_connection_receive
idevice_connection_receive:
    jmp *slot_idevice_connection_receive(%rip)

    .p2align 4
    .globl idevice_connection_receive_timeout
idevice_connection_receive_timeout:
    jmp *slot_idevice_connection_receive_timeout(%rip)

    .p2align 4
    .globl idevice_connection_send
idevice_connection_send:
    jmp *slot_idevice_connection_send(%rip)

    .p2align 4
    .globl idevice_device_list_extended_free
idevice_device_list_extended_free:
    jmp *slot_idevice_device_list_extended_free(%rip)

    .p2align 4
    .globl idevice_device_list_free
idevice_device_list_free:
    jmp *slot_idevice_device_list_free(%rip)

    .p2align 4
    .globl idevice_disconnect
idevice_disconnect:
    jmp *slot_idevice_disconnect(%rip)

    .p2align 4
    .globl idevice_event_subscribe
idevice_event_subscribe:
    jmp *slot_idevice_event_subscribe(%rip)

    .p2align 4
    .globl idevice_event_unsubscribe
idevice_event_unsubscribe:
    jmp *slot_idevice_event_unsubscribe(%rip)

    .p2align 4
    .globl idevice_events_subscribe
idevice_events_subscribe:
    jmp *slot_idevice_events_subscribe(%rip)

    .p2align 4
    .globl idevice_events_unsubscribe
idevice_events_unsubscribe:
    jmp *slot_idevice_events_unsubscribe(%rip)

    .p2align 4
    .globl idevice_free
idevice_free:
    jmp *slot_idevice_free(%rip)

    .p2align 4
    .globl idevice_get_device_list
idevice_get_device_list:
    jmp *slot_idevice_get_device_list(%rip)

    .p2align 4
    .globl idevice_get_device_list_extended
idevice_get_device_list_extended:
    jmp *slot_idevice_get_device_list_extended(%rip)

    .p2align 4
    .globl idevice_get_device_version
idevice_get_device_version:
    jmp *slot_idevice_get_device_version(%rip)

    .p2align 4
    .globl idevice_get_handle
idevice_get_handle:
    jmp *slot_idevice_get_handle(%rip)

    .p2align 4
    .globl idevice_get_udid
idevice_get_udid:
    jmp *slot_idevice_get_udid(%rip)

    .p2align 4
    .globl idevice_new
idevice_new:
    jmp *slot_idevice_new(%rip)

    .p2align 4
    .globl idevice_new_with_options
idevice_new_with_options:
    jmp *slot_idevice_new_with_options(%rip)

    .p2align 4
    .globl idevice_set_debug_level
idevice_set_debug_level:
    jmp *slot_idevice_set_debug_level(%rip)

    .p2align 4
    .globl idevice_strerror
idevice_strerror:
    jmp *slot_idevice_strerror(%rip)

    .p2align 4
    .globl instproxy_archive
instproxy_archive:
    jmp *slot_instproxy_archive(%rip)

    .p2align 4
    .globl instproxy_browse
instproxy_browse:
    jmp *slot_instproxy_browse(%rip)

    .p2align 4
    .globl instproxy_browse_with_callback
instproxy_browse_with_callback:
    jmp *slot_instproxy_browse_with_callback(%rip)

    .p2align 4
    .globl instproxy_check_capabilities_match
instproxy_check_capabilities_match:
    jmp *slot_instproxy_check_capabilities_match(%rip)

    .p2align 4
    .globl instproxy_client_free
instproxy_client_free:
    jmp *slot_instproxy_client_free(%rip)

    .p2align 4
    .globl instproxy_client_get_path_for_bundle_identifier
instproxy_client_get_path_for_bundle_identifier:
    jmp *slot_instproxy_client_get_path_for_bundle_identifier(%rip)

    .p2align 4
    .globl instproxy_client_new
instproxy_client_new:
    jmp *slot_instproxy_client_new(%rip)

    .p2align 4
    .globl instproxy_client_options_add
instproxy_client_options_add:
    jmp *slot_instproxy_client_options_add(%rip)

    .p2align 4
    .globl instproxy_client_options_free
instproxy_client_options_free:
    jmp *slot_instproxy_client_options_free(%rip)

    .p2align 4
    .globl instproxy_client_options_new
instproxy_client_options_new:
    jmp *slot_instproxy_client_options_new(%rip)

    .p2align 4
    .globl instproxy_client_options_set_return_attributes
instproxy_client_options_set_return_attributes:
    jmp *slot_instproxy_client_options_set_return_attributes(%rip)

    .p2align 4
    .globl instproxy_client_start_service
instproxy_client_start_service:
    jmp *slot_instproxy_client_start_service(%rip)

    .p2align 4
    .globl instproxy_command_get_name
instproxy_command_get_name:
    jmp *slot_instproxy_command_get_name(%rip)

    .p2align 4
    .globl instproxy_install
instproxy_install:
    jmp *slot_instproxy_install(%rip)

    .p2align 4
    .globl instproxy_lookup
instproxy_lookup:
    jmp *slot_instproxy_lookup(%rip)

    .p2align 4
    .globl instproxy_lookup_archives
instproxy_lookup_archives:
    jmp *slot_instproxy_lookup_archives(%rip)

    .p2align 4
    .globl instproxy_remove_archive
instproxy_remove_archive:
    jmp *slot_instproxy_remove_archive(%rip)

    .p2align 4
    .globl instproxy_restore
instproxy_restore:
    jmp *slot_instproxy_restore(%rip)

    .p2align 4
    .globl instproxy_status_get_current_list
instproxy_status_get_current_list:
    jmp *slot_instproxy_status_get_current_list(%rip)

    .p2align 4
    .globl instproxy_status_get_error
instproxy_status_get_error:
    jmp *slot_instproxy_status_get_error(%rip)

    .p2align 4
    .globl instproxy_status_get_name
instproxy_status_get_name:
    jmp *slot_instproxy_status_get_name(%rip)

    .p2align 4
    .globl instproxy_status_get_percent_complete
instproxy_status_get_percent_complete:
    jmp *slot_instproxy_status_get_percent_complete(%rip)

    .p2align 4
    .globl instproxy_uninstall
instproxy_uninstall:
    jmp *slot_instproxy_uninstall(%rip)

    .p2align 4
    .globl instproxy_upgrade
instproxy_upgrade:
    jmp *slot_instproxy_upgrade(%rip)

    .p2align 4
    .globl libimobiledevice_version
libimobiledevice_version:
    jmp *slot_libimobiledevice_version(%rip)

    .p2align 4
    .globl lockdownd_activate
lockdownd_activate:
    jmp *slot_lockdownd_activate(%rip)

    .p2align 4
    .globl lockdownd_client_free
lockdownd_client_free:
    jmp *slot_lockdownd_client_free(%rip)

    .p2align 4
    .globl lockdownd_client_new
lockdownd_client_new:
    jmp *slot_lockdownd_client_new(%rip)

    .p2align 4
    .globl lockdownd_client_new_with_handshake
lockdownd_client_new_with_handshake:
    jmp *slot_lockdownd_client_new_with_handshake(%rip)

    .p2align 4
    .globl lockdownd_client_set_label
lockdownd_client_set_label:
    jmp *slot_lockdownd_client_set_label(%rip)

    .p2align 4
    .globl lockdownd_cu_pairing_create
lockdownd_cu_pairing_create:
    jmp *slot_lockdownd_cu_pairing_create(%rip)

    .p2align 4
    .globl lockdownd_cu_send_request_and_get_reply
lockdownd_cu_send_request_and_get_reply:
    jmp *slot_lockdownd_cu_send_request_and_get_reply(%rip)

    .p2align 4
    .globl lockdownd_data_classes_free
lockdownd_data_classes_free:
    jmp *slot_lockdownd_data_classes_free(%rip)

    .p2align 4
    .globl lockdownd_deactivate
lockdownd_deactivate:
    jmp *slot_lockdownd_deactivate(%rip)

    .p2align 4
    .globl lockdownd_enter_recovery
lockdownd_enter_recovery:
    jmp *slot_lockdownd_enter_recovery(%rip)

    .p2align 4
    .globl lockdownd_get_device_name
lockdownd_get_device_name:
    jmp *slot_lockdownd_get_device_name(%rip)

    .p2align 4
    .globl lockdownd_get_device_udid
lockdownd_get_device_udid:
    jmp *slot_lockdownd_get_device_udid(%rip)

    .p2align 4
    .globl lockdownd_get_sync_data_classes
lockdownd_get_sync_data_classes:
    jmp *slot_lockdownd_get_sync_data_classes(%rip)

    .p2align 4
    .globl lockdownd_get_value
lockdownd_get_value:
    jmp *slot_lockdownd_get_value(%rip)

    .p2align 4
    .globl lockdownd_get_value_cu
lockdownd_get_value_cu:
    jmp *slot_lockdownd_get_value_cu(%rip)

    .p2align 4
    .globl lockdownd_goodbye
lockdownd_goodbye:
    jmp *slot_lockdownd_goodbye(%rip)

    .p2align 4
    .globl lockdownd_pair
lockdownd_pair:
    jmp *slot_lockdownd_pair(%rip)

    .p2align 4
    .globl lockdownd_pair_cu
lockdownd_pair_cu:
    jmp *slot_lockdownd_pair_cu(%rip)

    .p2align 4
    .globl lockdownd_pair_with_options
lockdownd_pair_with_options:
    jmp *slot_lockdownd_pair_with_options(%rip)

    .p2align 4
    .globl lockdownd_query_type
lockdownd_query_type:
    jmp *slot_lockdownd_query_type(%rip)

    .p2align 4
    .globl lockdownd_receive
lockdownd_receive:
    jmp *slot_lockdownd_receive(%rip)

    .p2align 4
    .globl lockdownd_remove_value
lockdownd_remove_value:
    jmp *slot_lockdownd_remove_value(%rip)

    .p2align 4
    .globl lockdownd_send
lockdownd_send:
    jmp *slot_lockdownd_send(%rip)

    .p2align 4
    .globl lockdownd_service_descriptor_free
lockdownd_service_descriptor_free:
    jmp *slot_lockdownd_service_descriptor_free(%rip)

    .p2align 4
    .globl lockdownd_set_value
lockdownd_set_value:
    jmp *slot_lockdownd_set_value(%rip)

    .p2align 4
    .globl lockdownd_start_service
lockdownd_start_service:
    jmp *slot_lockdownd_start_service(%rip)

    .p2align 4
    .globl lockdownd_start_service_with_escrow_bag
lockdownd_start_service_with_escrow_bag:
    jmp *slot_lockdownd_start_service_with_escrow_bag(%rip)

    .p2align 4
    .globl lockdownd_start_session
lockdownd_start_session:
    jmp *slot_lockdownd_start_session(%rip)

    .p2align 4
    .globl lockdownd_stop_session
lockdownd_stop_session:
    jmp *slot_lockdownd_stop_session(%rip)

    .p2align 4
    .globl lockdownd_strerror
lockdownd_strerror:
    jmp *slot_lockdownd_strerror(%rip)

    .p2align 4
    .globl lockdownd_unpair
lockdownd_unpair:
    jmp *slot_lockdownd_unpair(%rip)

    .p2align 4
    .globl lockdownd_validate_pair
lockdownd_validate_pair:
    jmp *slot_lockdownd_validate_pair(%rip)

    .p2align 4
    .globl misagent_client_free
misagent_client_free:
    jmp *slot_misagent_client_free(%rip)

    .p2align 4
    .globl misagent_client_new
misagent_client_new:
    jmp *slot_misagent_client_new(%rip)

    .p2align 4
    .globl misagent_client_start_service
misagent_client_start_service:
    jmp *slot_misagent_client_start_service(%rip)

    .p2align 4
    .globl misagent_copy
misagent_copy:
    jmp *slot_misagent_copy(%rip)

    .p2align 4
    .globl misagent_copy_all
misagent_copy_all:
    jmp *slot_misagent_copy_all(%rip)

    .p2align 4
    .globl misagent_get_status_code
misagent_get_status_code:
    jmp *slot_misagent_get_status_code(%rip)

    .p2align 4
    .globl misagent_install
misagent_install:
    jmp *slot_misagent_install(%rip)

    .p2align 4
    .globl misagent_remove
misagent_remove:
    jmp *slot_misagent_remove(%rip)

    .p2align 4
    .globl mobile_image_mounter_free
mobile_image_mounter_free:
    jmp *slot_mobile_image_mounter_free(%rip)

    .p2align 4
    .globl mobile_image_mounter_hangup
mobile_image_mounter_hangup:
    jmp *slot_mobile_image_mounter_hangup(%rip)

    .p2align 4
    .globl mobile_image_mounter_lookup_image
mobile_image_mounter_lookup_image:
    jmp *slot_mobile_image_mounter_lookup_image(%rip)

    .p2align 4
    .globl mobile_image_mounter_mount_image
mobile_image_mounter_mount_image:
    jmp *slot_mobile_image_mounter_mount_image(%rip)

    .p2align 4
    .globl mobile_image_mounter_mount_image_with_options
mobile_image_mounter_mount_image_with_options:
    jmp *slot_mobile_image_mounter_mount_image_with_options(%rip)

    .p2align 4
    .globl mobile_image_mounter_new
mobile_image_mounter_new:
    jmp *slot_mobile_image_mounter_new(%rip)

    .p2align 4
    .globl mobile_image_mounter_query_developer_mode_status
mobile_image_mounter_query_developer_mode_status:
    jmp *slot_mobile_image_mounter_query_developer_mode_status(%rip)

    .p2align 4
    .globl mobile_image_mounter_query_nonce
mobile_image_mounter_query_nonce:
    jmp *slot_mobile_image_mounter_query_nonce(%rip)

    .p2align 4
    .globl mobile_image_mounter_query_personalization_identifiers
mobile_image_mounter_query_personalization_identifiers:
    jmp *slot_mobile_image_mounter_query_personalization_identifiers(%rip)

    .p2align 4
    .globl mobile_image_mounter_query_personalization_manifest
mobile_image_mounter_query_personalization_manifest:
    jmp *slot_mobile_image_mounter_query_personalization_manifest(%rip)

    .p2align 4
    .globl mobile_image_mounter_roll_cryptex_nonce
mobile_image_mounter_roll_cryptex_nonce:
    jmp *slot_mobile_image_mounter_roll_cryptex_nonce(%rip)

    .p2align 4
    .globl mobile_image_mounter_roll_personalization_nonce
mobile_image_mounter_roll_personalization_nonce:
    jmp *slot_mobile_image_mounter_roll_personalization_nonce(%rip)

    .p2align 4
    .globl mobile_image_mounter_start_service
mobile_image_mounter_start_service:
    jmp *slot_mobile_image_mounter_start_service(%rip)

    .p2align 4
    .globl mobile_image_mounter_unmount_image
mobile_image_mounter_unmount_image:
    jmp *slot_mobile_image_mounter_unmount_image(%rip)

    .p2align 4
    .globl mobile_image_mounter_upload_image
mobile_image_mounter_upload_image:
    jmp *slot_mobile_image_mounter_upload_image(%rip)

    .p2align 4
    .globl mobileactivation_activate
mobileactivation_activate:
    jmp *slot_mobileactivation_activate(%rip)

    .p2align 4
    .globl mobileactivation_activate_with_session
mobileactivation_activate_with_session:
    jmp *slot_mobileactivation_activate_with_session(%rip)

    .p2align 4
    .globl mobileactivation_client_free
mobileactivation_client_free:
    jmp *slot_mobileactivation_client_free(%rip)

    .p2align 4
    .globl mobileactivation_client_new
mobileactivation_client_new:
    jmp *slot_mobileactivation_client_new(%rip)

    .p2align 4
    .globl mobileactivation_client_start_service
mobileactivation_client_start_service:
    jmp *slot_mobileactivation_client_start_service(%rip)

    .p2align 4
    .globl mobileactivation_create_activation_info
mobileactivation_create_activation_info:
    jmp *slot_mobileactivation_create_activation_info(%rip)

    .p2align 4
    .globl mobileactivation_create_activation_info_with_session
mobileactivation_create_activation_info_with_session:
    jmp *slot_mobileactivation_create_activation_info_with_session(%rip)

    .p2align 4
    .globl mobileactivation_create_activation_session_info
mobileactivation_create_activation_session_info:
    jmp *slot_mobileactivation_create_activation_session_info(%rip)

    .p2align 4
    .globl mobileactivation_deactivate
mobileactivation_deactivate:
    jmp *slot_mobileactivation_deactivate(%rip)

    .p2align 4
    .globl mobileactivation_get_activation_state
mobileactivation_get_activation_state:
    jmp *slot_mobileactivation_get_activation_state(%rip)

    .p2align 4
    .globl mobilebackup2_client_free
mobilebackup2_client_free:
    jmp *slot_mobilebackup2_client_free(%rip)

    .p2align 4
    .globl mobilebackup2_client_new
mobilebackup2_client_new:
    jmp *slot_mobilebackup2_client_new(%rip)

    .p2align 4
    .globl mobilebackup2_client_start_service
mobilebackup2_client_start_service:
    jmp *slot_mobilebackup2_client_start_service(%rip)

    .p2align 4
    .globl mobilebackup2_receive_message
mobilebackup2_receive_message:
    jmp *slot_mobilebackup2_receive_message(%rip)

    .p2align 4
    .globl mobilebackup2_receive_raw
mobilebackup2_receive_raw:
    jmp *slot_mobilebackup2_receive_raw(%rip)

    .p2align 4
    .globl mobilebackup2_send_message
mobilebackup2_send_message:
    jmp *slot_mobilebackup2_send_message(%rip)

    .p2align 4
    .globl mobilebackup2_send_raw
mobilebackup2_send_raw:
    jmp *slot_mobilebackup2_send_raw(%rip)

    .p2align 4
    .globl mobilebackup2_send_request
mobilebackup2_send_request:
    jmp *slot_mobilebackup2_send_request(%rip)

    .p2align 4
    .globl mobilebackup2_send_status_response
mobilebackup2_send_status_response:
    jmp *slot_mobilebackup2_send_status_response(%rip)

    .p2align 4
    .globl mobilebackup2_version_exchange
mobilebackup2_version_exchange:
    jmp *slot_mobilebackup2_version_exchange(%rip)

    .p2align 4
    .globl mobilebackup_client_free
mobilebackup_client_free:
    jmp *slot_mobilebackup_client_free(%rip)

    .p2align 4
    .globl mobilebackup_client_new
mobilebackup_client_new:
    jmp *slot_mobilebackup_client_new(%rip)

    .p2align 4
    .globl mobilebackup_client_start_service
mobilebackup_client_start_service:
    jmp *slot_mobilebackup_client_start_service(%rip)

    .p2align 4
    .globl mobilebackup_receive
mobilebackup_receive:
    jmp *slot_mobilebackup_receive(%rip)

    .p2align 4
    .globl mobilebackup_receive_restore_application_received
mobilebackup_receive_restore_application_received:
    jmp *slot_mobilebackup_receive_restore_application_received(%rip)

    .p2align 4
    .globl mobilebackup_receive_restore_file_received
mobilebackup_receive_restore_file_received:
    jmp *slot_mobilebackup_receive_restore_file_received(%rip)

    .p2align 4
    .globl mobilebackup_request_backup
mobilebackup_request_backup:
    jmp *slot_mobilebackup_request_backup(%rip)

    .p2align 4
    .globl mobilebackup_request_restore
mobilebackup_request_restore:
    jmp *slot_mobilebackup_request_restore(%rip)

    .p2align 4
    .globl mobilebackup_send
mobilebackup_send:
    jmp *slot_mobilebackup_send(%rip)

    .p2align 4
    .globl mobilebackup_send_backup_file_received
mobilebackup_send_backup_file_received:
    jmp *slot_mobilebackup_send_backup_file_received(%rip)

    .p2align 4
    .globl mobilebackup_send_error
mobilebackup_send_error:
    jmp *slot_mobilebackup_send_error(%rip)

    .p2align 4
    .globl mobilebackup_send_restore_complete
mobilebackup_send_restore_complete:
    jmp *slot_mobilebackup_send_restore_complete(%rip)

    .p2align 4
    .globl mobilesync_acknowledge_changes_from_device
mobilesync_acknowledge_changes_from_device:
    jmp *slot_mobilesync_acknowledge_changes_from_device(%rip)

    .p2align 4
    .globl mobilesync_actions_add
mobilesync_actions_add:
    jmp *slot_mobilesync_actions_add(%rip)

    .p2align 4
    .globl mobilesync_actions_free
mobilesync_actions_free:
    jmp *slot_mobilesync_actions_free(%rip)

    .p2align 4
    .globl mobilesync_actions_new
mobilesync_actions_new:
    jmp *slot_mobilesync_actions_new(%rip)

    .p2align 4
    .globl mobilesync_anchors_free
mobilesync_anchors_free:
    jmp *slot_mobilesync_anchors_free(%rip)

    .p2align 4
    .globl mobilesync_anchors_new
mobilesync_anchors_new:
    jmp *slot_mobilesync_anchors_new(%rip)

    .p2align 4
    .globl mobilesync_cancel
mobilesync_cancel:
    jmp *slot_mobilesync_cancel(%rip)

    .p2align 4
    .globl mobilesync_clear_all_records_on_device
mobilesync_clear_all_records_on_device:
    jmp *slot_mobilesync_clear_all_records_on_device(%rip)

    .p2align 4
    .globl mobilesync_client_free
mobilesync_client_free:
    jmp *slot_mobilesync_client_free(%rip)

    .p2align 4
    .globl mobilesync_client_new
mobilesync_client_new:
    jmp *slot_mobilesync_client_new(%rip)

    .p2align 4
    .globl mobilesync_client_start_service
mobilesync_client_start_service:
    jmp *slot_mobilesync_client_start_service(%rip)

    .p2align 4
    .globl mobilesync_finish
mobilesync_finish:
    jmp *slot_mobilesync_finish(%rip)

    .p2align 4
    .globl mobilesync_get_all_records_from_device
mobilesync_get_all_records_from_device:
    jmp *slot_mobilesync_get_all_records_from_device(%rip)

    .p2align 4
    .globl mobilesync_get_changes_from_device
mobilesync_get_changes_from_device:
    jmp *slot_mobilesync_get_changes_from_device(%rip)

    .p2align 4
    .globl mobilesync_ready_to_send_changes_from_computer
mobilesync_ready_to_send_changes_from_computer:
    jmp *slot_mobilesync_ready_to_send_changes_from_computer(%rip)

    .p2align 4
    .globl mobilesync_receive
mobilesync_receive:
    jmp *slot_mobilesync_receive(%rip)

    .p2align 4
    .globl mobilesync_receive_changes
mobilesync_receive_changes:
    jmp *slot_mobilesync_receive_changes(%rip)

    .p2align 4
    .globl mobilesync_remap_identifiers
mobilesync_remap_identifiers:
    jmp *slot_mobilesync_remap_identifiers(%rip)

    .p2align 4
    .globl mobilesync_send
mobilesync_send:
    jmp *slot_mobilesync_send(%rip)

    .p2align 4
    .globl mobilesync_send_changes
mobilesync_send_changes:
    jmp *slot_mobilesync_send_changes(%rip)

    .p2align 4
    .globl mobilesync_start
mobilesync_start:
    jmp *slot_mobilesync_start(%rip)

    .p2align 4
    .globl np_client_free
np_client_free:
    jmp *slot_np_client_free(%rip)

    .p2align 4
    .globl np_client_new
np_client_new:
    jmp *slot_np_client_new(%rip)

    .p2align 4
    .globl np_client_start_service
np_client_start_service:
    jmp *slot_np_client_start_service(%rip)

    .p2align 4
    .globl np_observe_notification
np_observe_notification:
    jmp *slot_np_observe_notification(%rip)

    .p2align 4
    .globl np_observe_notifications
np_observe_notifications:
    jmp *slot_np_observe_notifications(%rip)

    .p2align 4
    .globl np_post_notification
np_post_notification:
    jmp *slot_np_post_notification(%rip)

    .p2align 4
    .globl np_set_notify_callback
np_set_notify_callback:
    jmp *slot_np_set_notify_callback(%rip)

    .p2align 4
    .globl ostrace_client_free
ostrace_client_free:
    jmp *slot_ostrace_client_free(%rip)

    .p2align 4
    .globl ostrace_client_new
ostrace_client_new:
    jmp *slot_ostrace_client_new(%rip)

    .p2align 4
    .globl ostrace_client_start_service
ostrace_client_start_service:
    jmp *slot_ostrace_client_start_service(%rip)

    .p2align 4
    .globl ostrace_create_archive
ostrace_create_archive:
    jmp *slot_ostrace_create_archive(%rip)

    .p2align 4
    .globl ostrace_get_pid_list
ostrace_get_pid_list:
    jmp *slot_ostrace_get_pid_list(%rip)

    .p2align 4
    .globl ostrace_start_activity
ostrace_start_activity:
    jmp *slot_ostrace_start_activity(%rip)

    .p2align 4
    .globl ostrace_stop_activity
ostrace_stop_activity:
    jmp *slot_ostrace_stop_activity(%rip)

    .p2align 4
    .globl preboard_client_free
preboard_client_free:
    jmp *slot_preboard_client_free(%rip)

    .p2align 4
    .globl preboard_client_new
preboard_client_new:
    jmp *slot_preboard_client_new(%rip)

    .p2align 4
    .globl preboard_client_start_service
preboard_client_start_service:
    jmp *slot_preboard_client_start_service(%rip)

    .p2align 4
    .globl preboard_commit_stashbag
preboard_commit_stashbag:
    jmp *slot_preboard_commit_stashbag(%rip)

    .p2align 4
    .globl preboard_create_stashbag
preboard_create_stashbag:
    jmp *slot_preboard_create_stashbag(%rip)

    .p2align 4
    .globl preboard_receive
preboard_receive:
    jmp *slot_preboard_receive(%rip)

    .p2align 4
    .globl preboard_receive_with_timeout
preboard_receive_with_timeout:
    jmp *slot_preboard_receive_with_timeout(%rip)

    .p2align 4
    .globl preboard_send
preboard_send:
    jmp *slot_preboard_send(%rip)

    .p2align 4
    .globl property_list_service_client_free
property_list_service_client_free:
    jmp *slot_property_list_service_client_free(%rip)

    .p2align 4
    .globl property_list_service_client_new
property_list_service_client_new:
    jmp *slot_property_list_service_client_new(%rip)

    .p2align 4
    .globl property_list_service_disable_ssl
property_list_service_disable_ssl:
    jmp *slot_property_list_service_disable_ssl(%rip)

    .p2align 4
    .globl property_list_service_enable_ssl
property_list_service_enable_ssl:
    jmp *slot_property_list_service_enable_ssl(%rip)

    .p2align 4
    .globl property_list_service_get_service_client
property_list_service_get_service_client:
    jmp *slot_property_list_service_get_service_client(%rip)

    .p2align 4
    .globl property_list_service_receive_plist
property_list_service_receive_plist:
    jmp *slot_property_list_service_receive_plist(%rip)

    .p2align 4
    .globl property_list_service_receive_plist_with_timeout
property_list_service_receive_plist_with_timeout:
    jmp *slot_property_list_service_receive_plist_with_timeout(%rip)

    .p2align 4
    .globl property_list_service_send_binary_plist
property_list_service_send_binary_plist:
    jmp *slot_property_list_service_send_binary_plist(%rip)

    .p2align 4
    .globl property_list_service_send_xml_plist
property_list_service_send_xml_plist:
    jmp *slot_property_list_service_send_xml_plist(%rip)

    .p2align 4
    .globl restored_client_free
restored_client_free:
    jmp *slot_restored_client_free(%rip)

    .p2align 4
    .globl restored_client_new
restored_client_new:
    jmp *slot_restored_client_new(%rip)

    .p2align 4
    .globl restored_client_set_label
restored_client_set_label:
    jmp *slot_restored_client_set_label(%rip)

    .p2align 4
    .globl restored_get_value
restored_get_value:
    jmp *slot_restored_get_value(%rip)

    .p2align 4
    .globl restored_goodbye
restored_goodbye:
    jmp *slot_restored_goodbye(%rip)

    .p2align 4
    .globl restored_query_type
restored_query_type:
    jmp *slot_restored_query_type(%rip)

    .p2align 4
    .globl restored_query_value
restored_query_value:
    jmp *slot_restored_query_value(%rip)

    .p2align 4
    .globl restored_reboot
restored_reboot:
    jmp *slot_restored_reboot(%rip)

    .p2align 4
    .globl restored_receive
restored_receive:
    jmp *slot_restored_receive(%rip)

    .p2align 4
    .globl restored_send
restored_send:
    jmp *slot_restored_send(%rip)

    .p2align 4
    .globl restored_start_restore
restored_start_restore:
    jmp *slot_restored_start_restore(%rip)

    .p2align 4
    .globl reverse_proxy_client_create_with_port
reverse_proxy_client_create_with_port:
    jmp *slot_reverse_proxy_client_create_with_port(%rip)

    .p2align 4
    .globl reverse_proxy_client_create_with_service
reverse_proxy_client_create_with_service:
    jmp *slot_reverse_proxy_client_create_with_service(%rip)

    .p2align 4
    .globl reverse_proxy_client_free
reverse_proxy_client_free:
    jmp *slot_reverse_proxy_client_free(%rip)

    .p2align 4
    .globl reverse_proxy_client_set_data_callback
reverse_proxy_client_set_data_callback:
    jmp *slot_reverse_proxy_client_set_data_callback(%rip)

    .p2align 4
    .globl reverse_proxy_client_set_log_callback
reverse_proxy_client_set_log_callback:
    jmp *slot_reverse_proxy_client_set_log_callback(%rip)

    .p2align 4
    .globl reverse_proxy_client_set_status_callback
reverse_proxy_client_set_status_callback:
    jmp *slot_reverse_proxy_client_set_status_callback(%rip)

    .p2align 4
    .globl reverse_proxy_client_start_proxy
reverse_proxy_client_start_proxy:
    jmp *slot_reverse_proxy_client_start_proxy(%rip)

    .p2align 4
    .globl reverse_proxy_get_type
reverse_proxy_get_type:
    jmp *slot_reverse_proxy_get_type(%rip)

    .p2align 4
    .globl sbservices_client_free
sbservices_client_free:
    jmp *slot_sbservices_client_free(%rip)

    .p2align 4
    .globl sbservices_client_new
sbservices_client_new:
    jmp *slot_sbservices_client_new(%rip)

    .p2align 4
    .globl sbservices_client_start_service
sbservices_client_start_service:
    jmp *slot_sbservices_client_start_service(%rip)

    .p2align 4
    .globl sbservices_get_home_screen_wallpaper_pngdata
sbservices_get_home_screen_wallpaper_pngdata:
    jmp *slot_sbservices_get_home_screen_wallpaper_pngdata(%rip)

    .p2align 4
    .globl sbservices_get_icon_pngdata
sbservices_get_icon_pngdata:
    jmp *slot_sbservices_get_icon_pngdata(%rip)

    .p2align 4
    .globl sbservices_get_icon_state
sbservices_get_icon_state:
    jmp *slot_sbservices_get_icon_state(%rip)

    .p2align 4
    .globl sbservices_get_interface_orientation
sbservices_get_interface_orientation:
    jmp *slot_sbservices_get_interface_orientation(%rip)

    .p2align 4
    .globl sbservices_set_icon_state
sbservices_set_icon_state:
    jmp *slot_sbservices_set_icon_state(%rip)

    .p2align 4
    .globl screenshotr_client_free
screenshotr_client_free:
    jmp *slot_screenshotr_client_free(%rip)

    .p2align 4
    .globl screenshotr_client_new
screenshotr_client_new:
    jmp *slot_screenshotr_client_new(%rip)

    .p2align 4
    .globl screenshotr_client_start_service
screenshotr_client_start_service:
    jmp *slot_screenshotr_client_start_service(%rip)

    .p2align 4
    .globl screenshotr_take_screenshot
screenshotr_take_screenshot:
    jmp *slot_screenshotr_take_screenshot(%rip)

    .p2align 4
    .globl service_client_factory_start_service
service_client_factory_start_service:
    jmp *slot_service_client_factory_start_service(%rip)

    .p2align 4
    .globl service_client_free
service_client_free:
    jmp *slot_service_client_free(%rip)

    .p2align 4
    .globl service_client_new
service_client_new:
    jmp *slot_service_client_new(%rip)

    .p2align 4
    .globl service_disable_bypass_ssl
service_disable_bypass_ssl:
    jmp *slot_service_disable_bypass_ssl(%rip)

    .p2align 4
    .globl service_disable_ssl
service_disable_ssl:
    jmp *slot_service_disable_ssl(%rip)

    .p2align 4
    .globl service_enable_ssl
service_enable_ssl:
    jmp *slot_service_enable_ssl(%rip)

    .p2align 4
    .globl service_get_connection
service_get_connection:
    jmp *slot_service_get_connection(%rip)

    .p2align 4
    .globl service_receive
service_receive:
    jmp *slot_service_receive(%rip)

    .p2align 4
    .globl service_receive_with_timeout
service_receive_with_timeout:
    jmp *slot_service_receive_with_timeout(%rip)

    .p2align 4
    .globl service_send
service_send:
    jmp *slot_service_send(%rip)

    .p2align 4
    .globl syslog_relay_client_free
syslog_relay_client_free:
    jmp *slot_syslog_relay_client_free(%rip)

    .p2align 4
    .globl syslog_relay_client_new
syslog_relay_client_new:
    jmp *slot_syslog_relay_client_new(%rip)

    .p2align 4
    .globl syslog_relay_client_start_service
syslog_relay_client_start_service:
    jmp *slot_syslog_relay_client_start_service(%rip)

    .p2align 4
    .globl syslog_relay_receive
syslog_relay_receive:
    jmp *slot_syslog_relay_receive(%rip)

    .p2align 4
    .globl syslog_relay_receive_with_timeout
syslog_relay_receive_with_timeout:
    jmp *slot_syslog_relay_receive_with_timeout(%rip)

    .p2align 4
    .globl syslog_relay_start_capture
syslog_relay_start_capture:
    jmp *slot_syslog_relay_start_capture(%rip)

    .p2align 4
    .globl syslog_relay_start_capture_raw
syslog_relay_start_capture_raw:
    jmp *slot_syslog_relay_start_capture_raw(%rip)

    .p2align 4
    .globl syslog_relay_stop_capture
syslog_relay_stop_capture:
    jmp *slot_syslog_relay_stop_capture(%rip)

    .p2align 4
    .globl webinspector_client_free
webinspector_client_free:
    jmp *slot_webinspector_client_free(%rip)

    .p2align 4
    .globl webinspector_client_new
webinspector_client_new:
    jmp *slot_webinspector_client_new(%rip)

    .p2align 4
    .globl webinspector_client_start_service
webinspector_client_start_service:
    jmp *slot_webinspector_client_start_service(%rip)

    .p2align 4
    .globl webinspector_receive
webinspector_receive:
    jmp *slot_webinspector_receive(%rip)

    .p2align 4
    .globl webinspector_receive_with_timeout
webinspector_receive_with_timeout:
    jmp *slot_webinspector_receive_with_timeout(%rip)

    .p2align 4
    .globl webinspector_send
webinspector_send:
    jmp *slot_webinspector_send(%rip)

    .data

    .p2align 3
    .globl slot_afc_client_free
slot_afc_client_free:
    .quad 0

    .p2align 3
    .globl slot_afc_client_new
slot_afc_client_new:
    .quad 0

    .p2align 3
    .globl slot_afc_client_new_from_house_arrest_client
slot_afc_client_new_from_house_arrest_client:
    .quad 0

    .p2align 3
    .globl slot_afc_client_start_service
slot_afc_client_start_service:
    .quad 0

    .p2align 3
    .globl slot_afc_dictionary_free
slot_afc_dictionary_free:
    .quad 0

    .p2align 3
    .globl slot_afc_file_close
slot_afc_file_close:
    .quad 0

    .p2align 3
    .globl slot_afc_file_lock
slot_afc_file_lock:
    .quad 0

    .p2align 3
    .globl slot_afc_file_open
slot_afc_file_open:
    .quad 0

    .p2align 3
    .globl slot_afc_file_read
slot_afc_file_read:
    .quad 0

    .p2align 3
    .globl slot_afc_file_seek
slot_afc_file_seek:
    .quad 0

    .p2align 3
    .globl slot_afc_file_tell
slot_afc_file_tell:
    .quad 0

    .p2align 3
    .globl slot_afc_file_truncate
slot_afc_file_truncate:
    .quad 0

    .p2align 3
    .globl slot_afc_file_write
slot_afc_file_write:
    .quad 0

    .p2align 3
    .globl slot_afc_get_device_info
slot_afc_get_device_info:
    .quad 0

    .p2align 3
    .globl slot_afc_get_device_info_key
slot_afc_get_device_info_key:
    .quad 0

    .p2align 3
    .globl slot_afc_get_device_info_plist
slot_afc_get_device_info_plist:
    .quad 0

    .p2align 3
    .globl slot_afc_get_file_info
slot_afc_get_file_info:
    .quad 0

    .p2align 3
    .globl slot_afc_get_file_info_plist
slot_afc_get_file_info_plist:
    .quad 0

    .p2align 3
    .globl slot_afc_make_directory
slot_afc_make_directory:
    .quad 0

    .p2align 3
    .globl slot_afc_make_link
slot_afc_make_link:
    .quad 0

    .p2align 3
    .globl slot_afc_read_directory
slot_afc_read_directory:
    .quad 0

    .p2align 3
    .globl slot_afc_remove_path
slot_afc_remove_path:
    .quad 0

    .p2align 3
    .globl slot_afc_remove_path_and_contents
slot_afc_remove_path_and_contents:
    .quad 0

    .p2align 3
    .globl slot_afc_rename_path
slot_afc_rename_path:
    .quad 0

    .p2align 3
    .globl slot_afc_set_file_time
slot_afc_set_file_time:
    .quad 0

    .p2align 3
    .globl slot_afc_strerror
slot_afc_strerror:
    .quad 0

    .p2align 3
    .globl slot_afc_truncate
slot_afc_truncate:
    .quad 0

    .p2align 3
    .globl slot_bt_packet_logger_client_free
slot_bt_packet_logger_client_free:
    .quad 0

    .p2align 3
    .globl slot_bt_packet_logger_client_new
slot_bt_packet_logger_client_new:
    .quad 0

    .p2align 3
    .globl slot_bt_packet_logger_client_start_service
slot_bt_packet_logger_client_start_service:
    .quad 0

    .p2align 3
    .globl slot_bt_packet_logger_receive_with_timeout
slot_bt_packet_logger_receive_with_timeout:
    .quad 0

    .p2align 3
    .globl slot_bt_packet_logger_start_capture
slot_bt_packet_logger_start_capture:
    .quad 0

    .p2align 3
    .globl slot_bt_packet_logger_stop_capture
slot_bt_packet_logger_stop_capture:
    .quad 0

    .p2align 3
    .globl slot_companion_proxy_client_free
slot_companion_proxy_client_free:
    .quad 0

    .p2align 3
    .globl slot_companion_proxy_client_new
slot_companion_proxy_client_new:
    .quad 0

    .p2align 3
    .globl slot_companion_proxy_client_start_service
slot_companion_proxy_client_start_service:
    .quad 0

    .p2align 3
    .globl slot_companion_proxy_get_device_registry
slot_companion_proxy_get_device_registry:
    .quad 0

    .p2align 3
    .globl slot_companion_proxy_get_value_from_registry
slot_companion_proxy_get_value_from_registry:
    .quad 0

    .p2align 3
    .globl slot_companion_proxy_receive
slot_companion_proxy_receive:
    .quad 0

    .p2align 3
    .globl slot_companion_proxy_send
slot_companion_proxy_send:
    .quad 0

    .p2align 3
    .globl slot_companion_proxy_start_forwarding_service_port
slot_companion_proxy_start_forwarding_service_port:
    .quad 0

    .p2align 3
    .globl slot_companion_proxy_start_listening_for_devices
slot_companion_proxy_start_listening_for_devices:
    .quad 0

    .p2align 3
    .globl slot_companion_proxy_stop_forwarding_service_port
slot_companion_proxy_stop_forwarding_service_port:
    .quad 0

    .p2align 3
    .globl slot_companion_proxy_stop_listening_for_devices
slot_companion_proxy_stop_listening_for_devices:
    .quad 0

    .p2align 3
    .globl slot_debugserver_client_free
slot_debugserver_client_free:
    .quad 0

    .p2align 3
    .globl slot_debugserver_client_new
slot_debugserver_client_new:
    .quad 0

    .p2align 3
    .globl slot_debugserver_client_receive
slot_debugserver_client_receive:
    .quad 0

    .p2align 3
    .globl slot_debugserver_client_receive_response
slot_debugserver_client_receive_response:
    .quad 0

    .p2align 3
    .globl slot_debugserver_client_receive_with_timeout
slot_debugserver_client_receive_with_timeout:
    .quad 0

    .p2align 3
    .globl slot_debugserver_client_send
slot_debugserver_client_send:
    .quad 0

    .p2align 3
    .globl slot_debugserver_client_send_command
slot_debugserver_client_send_command:
    .quad 0

    .p2align 3
    .globl slot_debugserver_client_set_ack_mode
slot_debugserver_client_set_ack_mode:
    .quad 0

    .p2align 3
    .globl slot_debugserver_client_set_argv
slot_debugserver_client_set_argv:
    .quad 0

    .p2align 3
    .globl slot_debugserver_client_set_environment_hex_encoded
slot_debugserver_client_set_environment_hex_encoded:
    .quad 0

    .p2align 3
    .globl slot_debugserver_client_set_receive_params
slot_debugserver_client_set_receive_params:
    .quad 0

    .p2align 3
    .globl slot_debugserver_client_start_service
slot_debugserver_client_start_service:
    .quad 0

    .p2align 3
    .globl slot_debugserver_command_free
slot_debugserver_command_free:
    .quad 0

    .p2align 3
    .globl slot_debugserver_command_new
slot_debugserver_command_new:
    .quad 0

    .p2align 3
    .globl slot_debugserver_decode_string
slot_debugserver_decode_string:
    .quad 0

    .p2align 3
    .globl slot_debugserver_encode_string
slot_debugserver_encode_string:
    .quad 0

    .p2align 3
    .globl slot_diagnostics_relay_client_free
slot_diagnostics_relay_client_free:
    .quad 0

    .p2align 3
    .globl slot_diagnostics_relay_client_new
slot_diagnostics_relay_client_new:
    .quad 0

    .p2align 3
    .globl slot_diagnostics_relay_client_start_service
slot_diagnostics_relay_client_start_service:
    .quad 0

    .p2align 3
    .globl slot_diagnostics_relay_goodbye
slot_diagnostics_relay_goodbye:
    .quad 0

    .p2align 3
    .globl slot_diagnostics_relay_query_ioregistry_entry
slot_diagnostics_relay_query_ioregistry_entry:
    .quad 0

    .p2align 3
    .globl slot_diagnostics_relay_query_ioregistry_plane
slot_diagnostics_relay_query_ioregistry_plane:
    .quad 0

    .p2align 3
    .globl slot_diagnostics_relay_query_mobilegestalt
slot_diagnostics_relay_query_mobilegestalt:
    .quad 0

    .p2align 3
    .globl slot_diagnostics_relay_request_diagnostics
slot_diagnostics_relay_request_diagnostics:
    .quad 0

    .p2align 3
    .globl slot_diagnostics_relay_restart
slot_diagnostics_relay_restart:
    .quad 0

    .p2align 3
    .globl slot_diagnostics_relay_shutdown
slot_diagnostics_relay_shutdown:
    .quad 0

    .p2align 3
    .globl slot_diagnostics_relay_sleep
slot_diagnostics_relay_sleep:
    .quad 0

    .p2align 3
    .globl slot_file_relay_client_free
slot_file_relay_client_free:
    .quad 0

    .p2align 3
    .globl slot_file_relay_client_new
slot_file_relay_client_new:
    .quad 0

    .p2align 3
    .globl slot_file_relay_client_start_service
slot_file_relay_client_start_service:
    .quad 0

    .p2align 3
    .globl slot_file_relay_request_sources
slot_file_relay_request_sources:
    .quad 0

    .p2align 3
    .globl slot_file_relay_request_sources_timeout
slot_file_relay_request_sources_timeout:
    .quad 0

    .p2align 3
    .globl slot_heartbeat_client_free
slot_heartbeat_client_free:
    .quad 0

    .p2align 3
    .globl slot_heartbeat_client_new
slot_heartbeat_client_new:
    .quad 0

    .p2align 3
    .globl slot_heartbeat_client_start_service
slot_heartbeat_client_start_service:
    .quad 0

    .p2align 3
    .globl slot_heartbeat_receive
slot_heartbeat_receive:
    .quad 0

    .p2align 3
    .globl slot_heartbeat_receive_with_timeout
slot_heartbeat_receive_with_timeout:
    .quad 0

    .p2align 3
    .globl slot_heartbeat_send
slot_heartbeat_send:
    .quad 0

    .p2align 3
    .globl slot_house_arrest_client_free
slot_house_arrest_client_free:
    .quad 0

    .p2align 3
    .globl slot_house_arrest_client_new
slot_house_arrest_client_new:
    .quad 0

    .p2align 3
    .globl slot_house_arrest_client_start_service
slot_house_arrest_client_start_service:
    .quad 0

    .p2align 3
    .globl slot_house_arrest_get_result
slot_house_arrest_get_result:
    .quad 0

    .p2align 3
    .globl slot_house_arrest_send_command
slot_house_arrest_send_command:
    .quad 0

    .p2align 3
    .globl slot_house_arrest_send_request
slot_house_arrest_send_request:
    .quad 0

    .p2align 3
    .globl slot_idevice_connect
slot_idevice_connect:
    .quad 0

    .p2align 3
    .globl slot_idevice_connection_disable_bypass_ssl
slot_idevice_connection_disable_bypass_ssl:
    .quad 0

    .p2align 3
    .globl slot_idevice_connection_disable_ssl
slot_idevice_connection_disable_ssl:
    .quad 0

    .p2align 3
    .globl slot_idevice_connection_enable_ssl
slot_idevice_connection_enable_ssl:
    .quad 0

    .p2align 3
    .globl slot_idevice_connection_get_fd
slot_idevice_connection_get_fd:
    .quad 0

    .p2align 3
    .globl slot_idevice_connection_receive
slot_idevice_connection_receive:
    .quad 0

    .p2align 3
    .globl slot_idevice_connection_receive_timeout
slot_idevice_connection_receive_timeout:
    .quad 0

    .p2align 3
    .globl slot_idevice_connection_send
slot_idevice_connection_send:
    .quad 0

    .p2align 3
    .globl slot_idevice_device_list_extended_free
slot_idevice_device_list_extended_free:
    .quad 0

    .p2align 3
    .globl slot_idevice_device_list_free
slot_idevice_device_list_free:
    .quad 0

    .p2align 3
    .globl slot_idevice_disconnect
slot_idevice_disconnect:
    .quad 0

    .p2align 3
    .globl slot_idevice_event_subscribe
slot_idevice_event_subscribe:
    .quad 0

    .p2align 3
    .globl slot_idevice_event_unsubscribe
slot_idevice_event_unsubscribe:
    .quad 0

    .p2align 3
    .globl slot_idevice_events_subscribe
slot_idevice_events_subscribe:
    .quad 0

    .p2align 3
    .globl slot_idevice_events_unsubscribe
slot_idevice_events_unsubscribe:
    .quad 0

    .p2align 3
    .globl slot_idevice_free
slot_idevice_free:
    .quad 0

    .p2align 3
    .globl slot_idevice_get_device_list
slot_idevice_get_device_list:
    .quad 0

    .p2align 3
    .globl slot_idevice_get_device_list_extended
slot_idevice_get_device_list_extended:
    .quad 0

    .p2align 3
    .globl slot_idevice_get_device_version
slot_idevice_get_device_version:
    .quad 0

    .p2align 3
    .globl slot_idevice_get_handle
slot_idevice_get_handle:
    .quad 0

    .p2align 3
    .globl slot_idevice_get_udid
slot_idevice_get_udid:
    .quad 0

    .p2align 3
    .globl slot_idevice_new
slot_idevice_new:
    .quad 0

    .p2align 3
    .globl slot_idevice_new_with_options
slot_idevice_new_with_options:
    .quad 0

    .p2align 3
    .globl slot_idevice_set_debug_level
slot_idevice_set_debug_level:
    .quad 0

    .p2align 3
    .globl slot_idevice_strerror
slot_idevice_strerror:
    .quad 0

    .p2align 3
    .globl slot_instproxy_archive
slot_instproxy_archive:
    .quad 0

    .p2align 3
    .globl slot_instproxy_browse
slot_instproxy_browse:
    .quad 0

    .p2align 3
    .globl slot_instproxy_browse_with_callback
slot_instproxy_browse_with_callback:
    .quad 0

    .p2align 3
    .globl slot_instproxy_check_capabilities_match
slot_instproxy_check_capabilities_match:
    .quad 0

    .p2align 3
    .globl slot_instproxy_client_free
slot_instproxy_client_free:
    .quad 0

    .p2align 3
    .globl slot_instproxy_client_get_path_for_bundle_identifier
slot_instproxy_client_get_path_for_bundle_identifier:
    .quad 0

    .p2align 3
    .globl slot_instproxy_client_new
slot_instproxy_client_new:
    .quad 0

    .p2align 3
    .globl slot_instproxy_client_options_add
slot_instproxy_client_options_add:
    .quad 0

    .p2align 3
    .globl slot_instproxy_client_options_free
slot_instproxy_client_options_free:
    .quad 0

    .p2align 3
    .globl slot_instproxy_client_options_new
slot_instproxy_client_options_new:
    .quad 0

    .p2align 3
    .globl slot_instproxy_client_options_set_return_attributes
slot_instproxy_client_options_set_return_attributes:
    .quad 0

    .p2align 3
    .globl slot_instproxy_client_start_service
slot_instproxy_client_start_service:
    .quad 0

    .p2align 3
    .globl slot_instproxy_command_get_name
slot_instproxy_command_get_name:
    .quad 0

    .p2align 3
    .globl slot_instproxy_install
slot_instproxy_install:
    .quad 0

    .p2align 3
    .globl slot_instproxy_lookup
slot_instproxy_lookup:
    .quad 0

    .p2align 3
    .globl slot_instproxy_lookup_archives
slot_instproxy_lookup_archives:
    .quad 0

    .p2align 3
    .globl slot_instproxy_remove_archive
slot_instproxy_remove_archive:
    .quad 0

    .p2align 3
    .globl slot_instproxy_restore
slot_instproxy_restore:
    .quad 0

    .p2align 3
    .globl slot_instproxy_status_get_current_list
slot_instproxy_status_get_current_list:
    .quad 0

    .p2align 3
    .globl slot_instproxy_status_get_error
slot_instproxy_status_get_error:
    .quad 0

    .p2align 3
    .globl slot_instproxy_status_get_name
slot_instproxy_status_get_name:
    .quad 0

    .p2align 3
    .globl slot_instproxy_status_get_percent_complete
slot_instproxy_status_get_percent_complete:
    .quad 0

    .p2align 3
    .globl slot_instproxy_uninstall
slot_instproxy_uninstall:
    .quad 0

    .p2align 3
    .globl slot_instproxy_upgrade
slot_instproxy_upgrade:
    .quad 0

    .p2align 3
    .globl slot_libimobiledevice_version
slot_libimobiledevice_version:
    .quad 0

    .p2align 3
    .globl slot_lockdownd_activate
slot_lockdownd_activate:
    .quad 0

    .p2align 3
    .globl slot_lockdownd_client_free
slot_lockdownd_client_free:
    .quad 0

    .p2align 3
    .globl slot_lockdownd_client_new
slot_lockdownd_client_new:
    .quad 0

    .p2align 3
    .globl slot_lockdownd_client_new_with_handshake
slot_lockdownd_client_new_with_handshake:
    .quad 0

    .p2align 3
    .globl slot_lockdownd_client_set_label
slot_lockdownd_client_set_label:
    .quad 0

    .p2align 3
    .globl slot_lockdownd_cu_pairing_create
slot_lockdownd_cu_pairing_create:
    .quad 0

    .p2align 3
    .globl slot_lockdownd_cu_send_request_and_get_reply
slot_lockdownd_cu_send_request_and_get_reply:
    .quad 0

    .p2align 3
    .globl slot_lockdownd_data_classes_free
slot_lockdownd_data_classes_free:
    .quad 0

    .p2align 3
    .globl slot_lockdownd_deactivate
slot_lockdownd_deactivate:
    .quad 0

    .p2align 3
    .globl slot_lockdownd_enter_recovery
slot_lockdownd_enter_recovery:
    .quad 0

    .p2align 3
    .globl slot_lockdownd_get_device_name
slot_lockdownd_get_device_name:
    .quad 0

    .p2align 3
    .globl slot_lockdownd_get_device_udid
slot_lockdownd_get_device_udid:
    .quad 0

    .p2align 3
    .globl slot_lockdownd_get_sync_data_classes
slot_lockdownd_get_sync_data_classes:
    .quad 0

    .p2align 3
    .globl slot_lockdownd_get_value
slot_lockdownd_get_value:
    .quad 0

    .p2align 3
    .globl slot_lockdownd_get_value_cu
slot_lockdownd_get_value_cu:
    .quad 0

    .p2align 3
    .globl slot_lockdownd_goodbye
slot_lockdownd_goodbye:
    .quad 0

    .p2align 3
    .globl slot_lockdownd_pair
slot_lockdownd_pair:
    .quad 0

    .p2align 3
    .globl slot_lockdownd_pair_cu
slot_lockdownd_pair_cu:
    .quad 0

    .p2align 3
    .globl slot_lockdownd_pair_with_options
slot_lockdownd_pair_with_options:
    .quad 0

    .p2align 3
    .globl slot_lockdownd_query_type
slot_lockdownd_query_type:
    .quad 0

    .p2align 3
    .globl slot_lockdownd_receive
slot_lockdownd_receive:
    .quad 0

    .p2align 3
    .globl slot_lockdownd_remove_value
slot_lockdownd_remove_value:
    .quad 0

    .p2align 3
    .globl slot_lockdownd_send
slot_lockdownd_send:
    .quad 0

    .p2align 3
    .globl slot_lockdownd_service_descriptor_free
slot_lockdownd_service_descriptor_free:
    .quad 0

    .p2align 3
    .globl slot_lockdownd_set_value
slot_lockdownd_set_value:
    .quad 0

    .p2align 3
    .globl slot_lockdownd_start_service
slot_lockdownd_start_service:
    .quad 0

    .p2align 3
    .globl slot_lockdownd_start_service_with_escrow_bag
slot_lockdownd_start_service_with_escrow_bag:
    .quad 0

    .p2align 3
    .globl slot_lockdownd_start_session
slot_lockdownd_start_session:
    .quad 0

    .p2align 3
    .globl slot_lockdownd_stop_session
slot_lockdownd_stop_session:
    .quad 0

    .p2align 3
    .globl slot_lockdownd_strerror
slot_lockdownd_strerror:
    .quad 0

    .p2align 3
    .globl slot_lockdownd_unpair
slot_lockdownd_unpair:
    .quad 0

    .p2align 3
    .globl slot_lockdownd_validate_pair
slot_lockdownd_validate_pair:
    .quad 0

    .p2align 3
    .globl slot_misagent_client_free
slot_misagent_client_free:
    .quad 0

    .p2align 3
    .globl slot_misagent_client_new
slot_misagent_client_new:
    .quad 0

    .p2align 3
    .globl slot_misagent_client_start_service
slot_misagent_client_start_service:
    .quad 0

    .p2align 3
    .globl slot_misagent_copy
slot_misagent_copy:
    .quad 0

    .p2align 3
    .globl slot_misagent_copy_all
slot_misagent_copy_all:
    .quad 0

    .p2align 3
    .globl slot_misagent_get_status_code
slot_misagent_get_status_code:
    .quad 0

    .p2align 3
    .globl slot_misagent_install
slot_misagent_install:
    .quad 0

    .p2align 3
    .globl slot_misagent_remove
slot_misagent_remove:
    .quad 0

    .p2align 3
    .globl slot_mobile_image_mounter_free
slot_mobile_image_mounter_free:
    .quad 0

    .p2align 3
    .globl slot_mobile_image_mounter_hangup
slot_mobile_image_mounter_hangup:
    .quad 0

    .p2align 3
    .globl slot_mobile_image_mounter_lookup_image
slot_mobile_image_mounter_lookup_image:
    .quad 0

    .p2align 3
    .globl slot_mobile_image_mounter_mount_image
slot_mobile_image_mounter_mount_image:
    .quad 0

    .p2align 3
    .globl slot_mobile_image_mounter_mount_image_with_options
slot_mobile_image_mounter_mount_image_with_options:
    .quad 0

    .p2align 3
    .globl slot_mobile_image_mounter_new
slot_mobile_image_mounter_new:
    .quad 0

    .p2align 3
    .globl slot_mobile_image_mounter_query_developer_mode_status
slot_mobile_image_mounter_query_developer_mode_status:
    .quad 0

    .p2align 3
    .globl slot_mobile_image_mounter_query_nonce
slot_mobile_image_mounter_query_nonce:
    .quad 0

    .p2align 3
    .globl slot_mobile_image_mounter_query_personalization_identifiers
slot_mobile_image_mounter_query_personalization_identifiers:
    .quad 0

    .p2align 3
    .globl slot_mobile_image_mounter_query_personalization_manifest
slot_mobile_image_mounter_query_personalization_manifest:
    .quad 0

    .p2align 3
    .globl slot_mobile_image_mounter_roll_cryptex_nonce
slot_mobile_image_mounter_roll_cryptex_nonce:
    .quad 0

    .p2align 3
    .globl slot_mobile_image_mounter_roll_personalization_nonce
slot_mobile_image_mounter_roll_personalization_nonce:
    .quad 0

    .p2align 3
    .globl slot_mobile_image_mounter_start_service
slot_mobile_image_mounter_start_service:
    .quad 0

    .p2align 3
    .globl slot_mobile_image_mounter_unmount_image
slot_mobile_image_mounter_unmount_image:
    .quad 0

    .p2align 3
    .globl slot_mobile_image_mounter_upload_image
slot_mobile_image_mounter_upload_image:
    .quad 0

    .p2align 3
    .globl slot_mobileactivation_activate
slot_mobileactivation_activate:
    .quad 0

    .p2align 3
    .globl slot_mobileactivation_activate_with_session
slot_mobileactivation_activate_with_session:
    .quad 0

    .p2align 3
    .globl slot_mobileactivation_client_free
slot_mobileactivation_client_free:
    .quad 0

    .p2align 3
    .globl slot_mobileactivation_client_new
slot_mobileactivation_client_new:
    .quad 0

    .p2align 3
    .globl slot_mobileactivation_client_start_service
slot_mobileactivation_client_start_service:
    .quad 0

    .p2align 3
    .globl slot_mobileactivation_create_activation_info
slot_mobileactivation_create_activation_info:
    .quad 0

    .p2align 3
    .globl slot_mobileactivation_create_activation_info_with_session
slot_mobileactivation_create_activation_info_with_session:
    .quad 0

    .p2align 3
    .globl slot_mobileactivation_create_activation_session_info
slot_mobileactivation_create_activation_session_info:
    .quad 0

    .p2align 3
    .globl slot_mobileactivation_deactivate
slot_mobileactivation_deactivate:
    .quad 0

    .p2align 3
    .globl slot_mobileactivation_get_activation_state
slot_mobileactivation_get_activation_state:
    .quad 0

    .p2align 3
    .globl slot_mobilebackup2_client_free
slot_mobilebackup2_client_free:
    .quad 0

    .p2align 3
    .globl slot_mobilebackup2_client_new
slot_mobilebackup2_client_new:
    .quad 0

    .p2align 3
    .globl slot_mobilebackup2_client_start_service
slot_mobilebackup2_client_start_service:
    .quad 0

    .p2align 3
    .globl slot_mobilebackup2_receive_message
slot_mobilebackup2_receive_message:
    .quad 0

    .p2align 3
    .globl slot_mobilebackup2_receive_raw
slot_mobilebackup2_receive_raw:
    .quad 0

    .p2align 3
    .globl slot_mobilebackup2_send_message
slot_mobilebackup2_send_message:
    .quad 0

    .p2align 3
    .globl slot_mobilebackup2_send_raw
slot_mobilebackup2_send_raw:
    .quad 0

    .p2align 3
    .globl slot_mobilebackup2_send_request
slot_mobilebackup2_send_request:
    .quad 0

    .p2align 3
    .globl slot_mobilebackup2_send_status_response
slot_mobilebackup2_send_status_response:
    .quad 0

    .p2align 3
    .globl slot_mobilebackup2_version_exchange
slot_mobilebackup2_version_exchange:
    .quad 0

    .p2align 3
    .globl slot_mobilebackup_client_free
slot_mobilebackup_client_free:
    .quad 0

    .p2align 3
    .globl slot_mobilebackup_client_new
slot_mobilebackup_client_new:
    .quad 0

    .p2align 3
    .globl slot_mobilebackup_client_start_service
slot_mobilebackup_client_start_service:
    .quad 0

    .p2align 3
    .globl slot_mobilebackup_receive
slot_mobilebackup_receive:
    .quad 0

    .p2align 3
    .globl slot_mobilebackup_receive_restore_application_received
slot_mobilebackup_receive_restore_application_received:
    .quad 0

    .p2align 3
    .globl slot_mobilebackup_receive_restore_file_received
slot_mobilebackup_receive_restore_file_received:
    .quad 0

    .p2align 3
    .globl slot_mobilebackup_request_backup
slot_mobilebackup_request_backup:
    .quad 0

    .p2align 3
    .globl slot_mobilebackup_request_restore
slot_mobilebackup_request_restore:
    .quad 0

    .p2align 3
    .globl slot_mobilebackup_send
slot_mobilebackup_send:
    .quad 0

    .p2align 3
    .globl slot_mobilebackup_send_backup_file_received
slot_mobilebackup_send_backup_file_received:
    .quad 0

    .p2align 3
    .globl slot_mobilebackup_send_error
slot_mobilebackup_send_error:
    .quad 0

    .p2align 3
    .globl slot_mobilebackup_send_restore_complete
slot_mobilebackup_send_restore_complete:
    .quad 0

    .p2align 3
    .globl slot_mobilesync_acknowledge_changes_from_device
slot_mobilesync_acknowledge_changes_from_device:
    .quad 0

    .p2align 3
    .globl slot_mobilesync_actions_add
slot_mobilesync_actions_add:
    .quad 0

    .p2align 3
    .globl slot_mobilesync_actions_free
slot_mobilesync_actions_free:
    .quad 0

    .p2align 3
    .globl slot_mobilesync_actions_new
slot_mobilesync_actions_new:
    .quad 0

    .p2align 3
    .globl slot_mobilesync_anchors_free
slot_mobilesync_anchors_free:
    .quad 0

    .p2align 3
    .globl slot_mobilesync_anchors_new
slot_mobilesync_anchors_new:
    .quad 0

    .p2align 3
    .globl slot_mobilesync_cancel
slot_mobilesync_cancel:
    .quad 0

    .p2align 3
    .globl slot_mobilesync_clear_all_records_on_device
slot_mobilesync_clear_all_records_on_device:
    .quad 0

    .p2align 3
    .globl slot_mobilesync_client_free
slot_mobilesync_client_free:
    .quad 0

    .p2align 3
    .globl slot_mobilesync_client_new
slot_mobilesync_client_new:
    .quad 0

    .p2align 3
    .globl slot_mobilesync_client_start_service
slot_mobilesync_client_start_service:
    .quad 0

    .p2align 3
    .globl slot_mobilesync_finish
slot_mobilesync_finish:
    .quad 0

    .p2align 3
    .globl slot_mobilesync_get_all_records_from_device
slot_mobilesync_get_all_records_from_device:
    .quad 0

    .p2align 3
    .globl slot_mobilesync_get_changes_from_device
slot_mobilesync_get_changes_from_device:
    .quad 0

    .p2align 3
    .globl slot_mobilesync_ready_to_send_changes_from_computer
slot_mobilesync_ready_to_send_changes_from_computer:
    .quad 0

    .p2align 3
    .globl slot_mobilesync_receive
slot_mobilesync_receive:
    .quad 0

    .p2align 3
    .globl slot_mobilesync_receive_changes
slot_mobilesync_receive_changes:
    .quad 0

    .p2align 3
    .globl slot_mobilesync_remap_identifiers
slot_mobilesync_remap_identifiers:
    .quad 0

    .p2align 3
    .globl slot_mobilesync_send
slot_mobilesync_send:
    .quad 0

    .p2align 3
    .globl slot_mobilesync_send_changes
slot_mobilesync_send_changes:
    .quad 0

    .p2align 3
    .globl slot_mobilesync_start
slot_mobilesync_start:
    .quad 0

    .p2align 3
    .globl slot_np_client_free
slot_np_client_free:
    .quad 0

    .p2align 3
    .globl slot_np_client_new
slot_np_client_new:
    .quad 0

    .p2align 3
    .globl slot_np_client_start_service
slot_np_client_start_service:
    .quad 0

    .p2align 3
    .globl slot_np_observe_notification
slot_np_observe_notification:
    .quad 0

    .p2align 3
    .globl slot_np_observe_notifications
slot_np_observe_notifications:
    .quad 0

    .p2align 3
    .globl slot_np_post_notification
slot_np_post_notification:
    .quad 0

    .p2align 3
    .globl slot_np_set_notify_callback
slot_np_set_notify_callback:
    .quad 0

    .p2align 3
    .globl slot_ostrace_client_free
slot_ostrace_client_free:
    .quad 0

    .p2align 3
    .globl slot_ostrace_client_new
slot_ostrace_client_new:
    .quad 0

    .p2align 3
    .globl slot_ostrace_client_start_service
slot_ostrace_client_start_service:
    .quad 0

    .p2align 3
    .globl slot_ostrace_create_archive
slot_ostrace_create_archive:
    .quad 0

    .p2align 3
    .globl slot_ostrace_get_pid_list
slot_ostrace_get_pid_list:
    .quad 0

    .p2align 3
    .globl slot_ostrace_start_activity
slot_ostrace_start_activity:
    .quad 0

    .p2align 3
    .globl slot_ostrace_stop_activity
slot_ostrace_stop_activity:
    .quad 0

    .p2align 3
    .globl slot_preboard_client_free
slot_preboard_client_free:
    .quad 0

    .p2align 3
    .globl slot_preboard_client_new
slot_preboard_client_new:
    .quad 0

    .p2align 3
    .globl slot_preboard_client_start_service
slot_preboard_client_start_service:
    .quad 0

    .p2align 3
    .globl slot_preboard_commit_stashbag
slot_preboard_commit_stashbag:
    .quad 0

    .p2align 3
    .globl slot_preboard_create_stashbag
slot_preboard_create_stashbag:
    .quad 0

    .p2align 3
    .globl slot_preboard_receive
slot_preboard_receive:
    .quad 0

    .p2align 3
    .globl slot_preboard_receive_with_timeout
slot_preboard_receive_with_timeout:
    .quad 0

    .p2align 3
    .globl slot_preboard_send
slot_preboard_send:
    .quad 0

    .p2align 3
    .globl slot_property_list_service_client_free
slot_property_list_service_client_free:
    .quad 0

    .p2align 3
    .globl slot_property_list_service_client_new
slot_property_list_service_client_new:
    .quad 0

    .p2align 3
    .globl slot_property_list_service_disable_ssl
slot_property_list_service_disable_ssl:
    .quad 0

    .p2align 3
    .globl slot_property_list_service_enable_ssl
slot_property_list_service_enable_ssl:
    .quad 0

    .p2align 3
    .globl slot_property_list_service_get_service_client
slot_property_list_service_get_service_client:
    .quad 0

    .p2align 3
    .globl slot_property_list_service_receive_plist
slot_property_list_service_receive_plist:
    .quad 0

    .p2align 3
    .globl slot_property_list_service_receive_plist_with_timeout
slot_property_list_service_receive_plist_with_timeout:
    .quad 0

    .p2align 3
    .globl slot_property_list_service_send_binary_plist
slot_property_list_service_send_binary_plist:
    .quad 0

    .p2align 3
    .globl slot_property_list_service_send_xml_plist
slot_property_list_service_send_xml_plist:
    .quad 0

    .p2align 3
    .globl slot_restored_client_free
slot_restored_client_free:
    .quad 0

    .p2align 3
    .globl slot_restored_client_new
slot_restored_client_new:
    .quad 0

    .p2align 3
    .globl slot_restored_client_set_label
slot_restored_client_set_label:
    .quad 0

    .p2align 3
    .globl slot_restored_get_value
slot_restored_get_value:
    .quad 0

    .p2align 3
    .globl slot_restored_goodbye
slot_restored_goodbye:
    .quad 0

    .p2align 3
    .globl slot_restored_query_type
slot_restored_query_type:
    .quad 0

    .p2align 3
    .globl slot_restored_query_value
slot_restored_query_value:
    .quad 0

    .p2align 3
    .globl slot_restored_reboot
slot_restored_reboot:
    .quad 0

    .p2align 3
    .globl slot_restored_receive
slot_restored_receive:
    .quad 0

    .p2align 3
    .globl slot_restored_send
slot_restored_send:
    .quad 0

    .p2align 3
    .globl slot_restored_start_restore
slot_restored_start_restore:
    .quad 0

    .p2align 3
    .globl slot_reverse_proxy_client_create_with_port
slot_reverse_proxy_client_create_with_port:
    .quad 0

    .p2align 3
    .globl slot_reverse_proxy_client_create_with_service
slot_reverse_proxy_client_create_with_service:
    .quad 0

    .p2align 3
    .globl slot_reverse_proxy_client_free
slot_reverse_proxy_client_free:
    .quad 0

    .p2align 3
    .globl slot_reverse_proxy_client_set_data_callback
slot_reverse_proxy_client_set_data_callback:
    .quad 0

    .p2align 3
    .globl slot_reverse_proxy_client_set_log_callback
slot_reverse_proxy_client_set_log_callback:
    .quad 0

    .p2align 3
    .globl slot_reverse_proxy_client_set_status_callback
slot_reverse_proxy_client_set_status_callback:
    .quad 0

    .p2align 3
    .globl slot_reverse_proxy_client_start_proxy
slot_reverse_proxy_client_start_proxy:
    .quad 0

    .p2align 3
    .globl slot_reverse_proxy_get_type
slot_reverse_proxy_get_type:
    .quad 0

    .p2align 3
    .globl slot_sbservices_client_free
slot_sbservices_client_free:
    .quad 0

    .p2align 3
    .globl slot_sbservices_client_new
slot_sbservices_client_new:
    .quad 0

    .p2align 3
    .globl slot_sbservices_client_start_service
slot_sbservices_client_start_service:
    .quad 0

    .p2align 3
    .globl slot_sbservices_get_home_screen_wallpaper_pngdata
slot_sbservices_get_home_screen_wallpaper_pngdata:
    .quad 0

    .p2align 3
    .globl slot_sbservices_get_icon_pngdata
slot_sbservices_get_icon_pngdata:
    .quad 0

    .p2align 3
    .globl slot_sbservices_get_icon_state
slot_sbservices_get_icon_state:
    .quad 0

    .p2align 3
    .globl slot_sbservices_get_interface_orientation
slot_sbservices_get_interface_orientation:
    .quad 0

    .p2align 3
    .globl slot_sbservices_set_icon_state
slot_sbservices_set_icon_state:
    .quad 0

    .p2align 3
    .globl slot_screenshotr_client_free
slot_screenshotr_client_free:
    .quad 0

    .p2align 3
    .globl slot_screenshotr_client_new
slot_screenshotr_client_new:
    .quad 0

    .p2align 3
    .globl slot_screenshotr_client_start_service
slot_screenshotr_client_start_service:
    .quad 0

    .p2align 3
    .globl slot_screenshotr_take_screenshot
slot_screenshotr_take_screenshot:
    .quad 0

    .p2align 3
    .globl slot_service_client_factory_start_service
slot_service_client_factory_start_service:
    .quad 0

    .p2align 3
    .globl slot_service_client_free
slot_service_client_free:
    .quad 0

    .p2align 3
    .globl slot_service_client_new
slot_service_client_new:
    .quad 0

    .p2align 3
    .globl slot_service_disable_bypass_ssl
slot_service_disable_bypass_ssl:
    .quad 0

    .p2align 3
    .globl slot_service_disable_ssl
slot_service_disable_ssl:
    .quad 0

    .p2align 3
    .globl slot_service_enable_ssl
slot_service_enable_ssl:
    .quad 0

    .p2align 3
    .globl slot_service_get_connection
slot_service_get_connection:
    .quad 0

    .p2align 3
    .globl slot_service_receive
slot_service_receive:
    .quad 0

    .p2align 3
    .globl slot_service_receive_with_timeout
slot_service_receive_with_timeout:
    .quad 0

    .p2align 3
    .globl slot_service_send
slot_service_send:
    .quad 0

    .p2align 3
    .globl slot_syslog_relay_client_free
slot_syslog_relay_client_free:
    .quad 0

    .p2align 3
    .globl slot_syslog_relay_client_new
slot_syslog_relay_client_new:
    .quad 0

    .p2align 3
    .globl slot_syslog_relay_client_start_service
slot_syslog_relay_client_start_service:
    .quad 0

    .p2align 3
    .globl slot_syslog_relay_receive
slot_syslog_relay_receive:
    .quad 0

    .p2align 3
    .globl slot_syslog_relay_receive_with_timeout
slot_syslog_relay_receive_with_timeout:
    .quad 0

    .p2align 3
    .globl slot_syslog_relay_start_capture
slot_syslog_relay_start_capture:
    .quad 0

    .p2align 3
    .globl slot_syslog_relay_start_capture_raw
slot_syslog_relay_start_capture_raw:
    .quad 0

    .p2align 3
    .globl slot_syslog_relay_stop_capture
slot_syslog_relay_stop_capture:
    .quad 0

    .p2align 3
    .globl slot_webinspector_client_free
slot_webinspector_client_free:
    .quad 0

    .p2align 3
    .globl slot_webinspector_client_new
slot_webinspector_client_new:
    .quad 0

    .p2align 3
    .globl slot_webinspector_client_start_service
slot_webinspector_client_start_service:
    .quad 0

    .p2align 3
    .globl slot_webinspector_receive
slot_webinspector_receive:
    .quad 0

    .p2align 3
    .globl slot_webinspector_receive_with_timeout
slot_webinspector_receive_with_timeout:
    .quad 0

    .p2align 3
    .globl slot_webinspector_send
slot_webinspector_send:
    .quad 0
