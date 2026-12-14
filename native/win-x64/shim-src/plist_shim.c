/*
 * plist.dll —— 兼容转发层
 *
 * 其余 76 个导出由 .def 转发到 libplist-2.0.dll；
 * 这里只实现旧版（libplist 1.x）有、2.x 已删除的三个符号。
 *
 * 注意：不链接 libplist 的导入库，改为运行时 GetProcAddress，
 * 避免「同名符号既被转发又被本地定义」的冲突。
 */
#include <windows.h>

typedef void (*fn_dict_set)(void *dict, const char *key, void *item);
typedef void  (*fn_mem_free)(void *ptr);
typedef void  (*fn_free)(void *ptr);

static void *resolve(const char *module, const char *name)
{
    HMODULE h = GetModuleHandleA(module);
    if (h == NULL) h = LoadLibraryA(module);
    if (h == NULL) return NULL;
    return (void *)GetProcAddress(h, name);
}

/*
 * 旧 API：plist_dict_insert_item(dict, key, item)
 *
 * 直接转发给 plist_dict_set_item 即可，**绝不能**再补一次 plist_free：
 * libplist 2.x 的 set_item 是「接管所有权」（不额外 retain），
 * 再 free 会把已经挂进 dict 的节点释放掉 —— dict 里只剩 key、没有 value，
 * 之后 plist_to_xml 直接 assert（实测 xplist.c: (count % 2) == 0 失败）。
 */
void plist_dict_insert_item(void *dict, const char *key, void *item)
{
    static fn_dict_set p_set = NULL;

    if (p_set == NULL)
    {
        p_set = (fn_dict_set)resolve("libplist-2.0.dll", "plist_dict_set_item");
        if (p_set == NULL) p_set = (fn_dict_set)resolve("libplist-2.0.dll", "plist_dict_insert_item");
    }
    if (p_set == NULL) return;

    p_set(dict, key, item);
}

/* 2.x 把两个 *_free 合并成了 plist_mem_free */
static fn_mem_free mem_free(void)
{
    static fn_mem_free p = NULL;
    if (p == NULL)
    {
        p = (fn_mem_free)resolve("libplist-2.0.dll", "plist_mem_free");
        if (p == NULL) p = (fn_mem_free)resolve("msvcrt.dll", "free");
    }
    return p;
}

void plist_to_xml_free(void *xml)
{
    fn_mem_free f = mem_free();
    if (f != NULL && xml != NULL) f(xml);
}

void plist_to_bin_free(void *bin)
{
    fn_mem_free f = mem_free();
    if (f != NULL && bin != NULL) f(bin);
}
